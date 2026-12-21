// Modified for admirroring (2026); upstream Genymobile scrcpy 3.3.3, Apache-2.0.
// admirroring changes to scrcpy 3.3.3 (Apache-2.0): in-session video tuning and diagnostics.
package com.genymobile.scrcpy.video;

import com.genymobile.scrcpy.AndroidVersions;
import com.genymobile.scrcpy.AsyncProcessor;
import com.genymobile.scrcpy.Options;
import com.genymobile.scrcpy.device.ConfigurationException;
import com.genymobile.scrcpy.device.Size;
import com.genymobile.scrcpy.device.Streamer;
import com.genymobile.scrcpy.util.Codec;
import com.genymobile.scrcpy.util.CodecOption;
import com.genymobile.scrcpy.util.CodecUtils;
import com.genymobile.scrcpy.util.IO;
import com.genymobile.scrcpy.util.Ln;
import com.genymobile.scrcpy.util.LogUtils;

import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Bundle;
import android.os.Looper;
import android.os.SystemClock;
import android.view.Surface;

import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.List;
import java.util.concurrent.atomic.AtomicBoolean;

public class SurfaceEncoder implements AsyncProcessor {

    private static final int DEFAULT_I_FRAME_INTERVAL = 10; // seconds
    private static final int REPEAT_FRAME_DELAY_US = 100_000; // repeat after 100ms
    private static final String KEY_MAX_FPS_TO_ENCODER = "max-fps-to-encoder";

    // Keep the values in descending order
    private static final int[] MAX_SIZE_FALLBACK = {2560, 1920, 1600, 1280, 1024, 800};
    private static final int MAX_CONSECUTIVE_ERRORS = 3;

    private final SurfaceCapture capture;
    private final Streamer streamer;
    private final String encoderName;
    private final List<CodecOption> codecOptions;
    private static final int POLL_TIMEOUT_US = 30_000; // wake up regularly (static screen) to consume control requests
    private static final long REBUILD_EOS_TIMEOUT_MS = 200; // max wait for the EOS after a forced reset

    private final float maxFps;
    private final boolean downsizeOnError;

    // Encoder-thread state: what the running (or about to start) encoder is configured with
    private int curBitRate; // bps
    private float appliedFps; // 0 = unlimited

    private boolean firstFrameSent;
    private int consecutiveErrors;

    private Thread thread;
    private final AtomicBoolean stopped = new AtomicBoolean();

    private final CaptureReset reset = new CaptureReset();

    public SurfaceEncoder(SurfaceCapture capture, Streamer streamer, Options options) {
        this.capture = capture;
        this.streamer = streamer;
        this.curBitRate = options.getVideoBitRate();
        this.maxFps = options.getMaxFps();
        this.appliedFps = this.maxFps;
        this.codecOptions = options.getVideoCodecOptions();
        this.encoderName = options.getVideoEncoder();
        this.downsizeOnError = options.getDownsizeOnError();
        capture.initMaxFps(this.maxFps);
        // Config initialized from the startup options: bitrate-only / sync requests never need a restart, and the
        // initial echo (reqId 0, result 0) already carries the real launch settings.
        capture.initMaxSize(options.getMaxSize());
        streamer.setVideoAck(0, echoFps(appliedFps), echoMbps(curBitRate), 0);
    }

    private static int echoFps(float fps) {
        return Math.max(0, Math.min(65535, Math.round(fps)));
    }

    private static int echoMbps(int bitRate) {
        return (int) Math.max(0L, Math.min(65535L, ((long) bitRate + 500_000L) / 1_000_000L));
    }

    private void ack(int reqId, int result) {
        streamer.setVideoAck(reqId, echoFps(appliedFps), echoMbps(curBitRate), result);
    }

    // admirroring: format for the given max fps (0 = unlimited) and current bitrate, with optional low-latency tuning.
    private MediaFormat buildFormat(Codec codec, boolean tuned, float fps) {
        MediaFormat format = createFormat(codec.getMimeType(), curBitRate, fps, codecOptions);
        if (tuned) {
            format.setInteger(MediaFormat.KEY_PRIORITY, 0);
            format.setInteger(MediaFormat.KEY_LATENCY, 1);
            format.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
        }
        return format;
    }

    private void streamCapture() throws IOException, ConfigurationException {
        Codec codec = streamer.getCodec();
        MediaCodec mediaCodec = createMediaCodec(codec, encoderName);
        boolean tuned = Build.VERSION.SDK_INT >= 29;
        int formatBitRate = curBitRate;
        MediaFormat format = buildFormat(codec, tuned, appliedFps);
        capture.init(reset);

        try {
            boolean alive;
            boolean headerWritten = false;

            do {
                reset.consumeReset(); // If a capture reset was requested, it is implicitly fulfilled

                // admirroring (type 20): consume the merged pending request BEFORE prepare(), so size + fps + bitrate are applied by
                // this single (re)build. The request stays "in flight" (not ACKed) until the encoder has started successfully.
                // Previous values are kept to revert if the new configuration cannot start.
                final int prevMaxSize = capture.getCurrentMaxSize();
                final float prevFps = appliedFps;
                final int prevBitRate = curBitRate;
                SurfaceCapture.VideoRequest inFlight = capture.takeRequest();
                if (inFlight != null) {
                    if (!inFlight.hasSettings) {
                        ack(inFlight.reqId, -1); // invalid request: settings untouched
                        inFlight = null;
                    } else if (inFlight.maxSize != prevMaxSize && !capture.setMaxSize(inFlight.maxSize)) {
                        ack(inFlight.reqId, -1); // capture refused the size: nothing applied
                        inFlight = null;
                    } else {
                        capture.setCurrentMaxSize(inFlight.maxSize);
                        capture.setWantedMaxFps(inFlight.fps);
                        curBitRate = inFlight.mbps * 1_000_000;
                    }
                }

                // admirroring: read the newest requested fps AFTER consuming the reset flag (a request publishes the value before
                // raising the flag, so no update can be lost). Rapid changes collapse into the latest value here.
                float wantedFps = capture.getWantedMaxFps();
                if (wantedFps != appliedFps || curBitRate != formatBitRate) {
                    appliedFps = wantedFps;
                    formatBitRate = curBitRate;
                    format = buildFormat(codec, tuned, appliedFps);
                    Ln.i("Encoder max fps -> " + (appliedFps > 0 ? String.valueOf(appliedFps) : "unlimited") + ", bitrate " + curBitRate);
                }
                capture.prepare();
                Size size = capture.getSize();
                if (!headerWritten) {
                    streamer.writeVideoHeader(size);
                    headerWritten = true;
                }

                format.setInteger(MediaFormat.KEY_WIDTH, size.getWidth());
                format.setInteger(MediaFormat.KEY_HEIGHT, size.getHeight());

                Surface surface = null;
                boolean mediaCodecStarted = false;
                boolean captureStarted = false;
                try {
                    mediaCodec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
                    surface = mediaCodec.createInputSurface();

                    capture.start(surface);
                    captureStarted = true;

                    mediaCodec.start();
                    mediaCodecStarted = true;
                    capture.consumeSyncFrameRequest(); // a fresh encoder starts with an IDR: drop a request that predates it

                    // Set the MediaCodec instance to "interrupt" (by signaling an EOS) on reset
                    reset.setRunningMediaCodec(mediaCodec);

                    // The encoder started with the requested settings: now (and only now) they become the echoed config.
                    // result 1 = accepted and configured, NOT a measured FPS. A rejected latest request is ACKed -1 with the new
                    // (earlier valid) settings it did not invalidate.
                    if (inFlight != null) {
                        ack(inFlight.reqId, inFlight.rejected ? -1 : 1);
                        inFlight = null;
                    } else {
                        streamer.setVideoSettings(echoFps(appliedFps), echoMbps(curBitRate)); // e.g. legacy type 19 change
                    }

                    if (stopped.get()) {
                        alive = false;
                    } else {
                        boolean resetRequested = reset.consumeReset();
                        if (!resetRequested) {
                            // If a reset is requested during encode(), it will interrupt the encoding by an EOS
                            encode(mediaCodec, streamer);
                        }
                        // The capture might have been closed internally (for example if the camera is disconnected)
                        alive = !stopped.get() && !capture.isClosed();
                    }
                } catch (IllegalStateException | IllegalArgumentException | IOException e) {
                    if (IO.isBrokenPipe(e)) {
                        // Do not retry on broken pipe, which is expected on close because the socket is closed by the client
                        throw e;
                    }
                    Ln.e("Capture/encoding error: " + e.getClass().getName() + ": " + e.getMessage());
                    if (inFlight != null) {
                        // The requested configuration could not start: revert to the last working settings and report -1.
                        // (The next iteration rebuilds with the old values; a failure there goes through the usual retry path.)
                        if (capture.getCurrentMaxSize() != prevMaxSize) {
                            capture.setMaxSize(prevMaxSize);
                            capture.setCurrentMaxSize(prevMaxSize);
                        }
                        capture.setWantedMaxFps(prevFps);
                        curBitRate = prevBitRate;
                        // appliedFps/formatBitRate still hold the failed values, so the next iteration rebuilds the format
                        streamer.setVideoAck(inFlight.reqId, echoFps(prevFps), echoMbps(prevBitRate), -1);
                        inFlight = null;
                    } else if (tuned) {
                        tuned = false;
                        format = buildFormat(codec, false, appliedFps);
                    } else if (!prepareRetry(size)) {
                        throw e;
                    }
                    alive = true;
                } finally {
                    reset.setRunningMediaCodec(null);
                    if (captureStarted) {
                        capture.stop();
                    }
                    if (mediaCodecStarted) {
                        try {
                            mediaCodec.stop();
                        } catch (IllegalStateException e) {
                            // ignore (just in case)
                        }
                    }
                    mediaCodec.reset();
                    if (surface != null) {
                        surface.release();
                    }
                }
            } while (alive);
        } finally {
            mediaCodec.release();
            capture.release();
        }
    }

    private boolean prepareRetry(Size currentSize) {
        if (firstFrameSent) {
            ++consecutiveErrors;
            if (consecutiveErrors >= MAX_CONSECUTIVE_ERRORS) {
                // Definitively fail
                return false;
            }

            // Wait a bit to increase the probability that retrying will fix the problem
            SystemClock.sleep(50);
            return true;
        }

        if (!downsizeOnError) {
            // Must fail immediately
            return false;
        }

        // Downsizing on error is only enabled if an encoding failure occurs before the first frame (downsizing later could be surprising)

        int newMaxSize = chooseMaxSizeFallback(currentSize);
        if (newMaxSize == 0) {
            // Must definitively fail
            return false;
        }

        boolean accepted = capture.setMaxSize(newMaxSize);
        if (!accepted) {
            return false;
        }
        capture.setCurrentMaxSize(newMaxSize); // keep type 20 change detection in sync with the real capture size

        // Retry with a smaller size
        Ln.i("Retrying with -m" + newMaxSize + "...");
        return true;
    }

    private static int chooseMaxSizeFallback(Size failedSize) {
        int currentMaxSize = Math.max(failedSize.getWidth(), failedSize.getHeight());
        for (int value : MAX_SIZE_FALLBACK) {
            if (value < currentMaxSize) {
                // We found a smaller value to reduce the video size
                return value;
            }
        }
        // No fallback, fail definitively
        return 0;
    }

    private void encode(MediaCodec codec, Streamer streamer) throws IOException {
        MediaCodec.BufferInfo bufferInfo = new MediaCodec.BufferInfo();

        boolean eos = false;
        boolean rebuildRequested = false;
        long rebuildDeadline = 0; // uptime ms after which we stop waiting for the forced EOS
        do {
            // Finite timeout: on a static screen no frame may come out, but control requests must still be consumed
            int outputBufferId = codec.dequeueOutputBuffer(bufferInfo, POLL_TIMEOUT_US);
            // After a forced reset (EOS signaled once), give up draining if the EOS never arrives: stale frames are not sent anymore
            boolean drainExpired = rebuildRequested && SystemClock.uptimeMillis() >= rebuildDeadline;
            try {
                // bufferInfo is only meaningful when a buffer was returned (negative = TRY_AGAIN/format change: flags are stale)
                if (outputBufferId >= 0) {
                    eos = (bufferInfo.flags & MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0;
                    // On EOS, there might be data or not, depending on bufferInfo.size
                    if (bufferInfo.size > 0 && (eos || !drainExpired)) {
                        ByteBuffer codecBuffer = codec.getOutputBuffer(outputBufferId);

                        boolean isConfig = (bufferInfo.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0;
                        if (!isConfig) {
                            // If this is not a config packet, then it contains a frame
                            firstFrameSent = true;
                            consecutiveErrors = 0;
                        }

                        streamer.writePacket(codecBuffer, bufferInfo);
                    }
                }
            } finally {
                if (outputBufferId >= 0) {
                    codec.releaseOutputBuffer(outputBufferId, false);
                }
            }

            if (!eos && drainExpired) {
                // The forced EOS did not come in time: return to the outer loop, which consumes the reset flag and applies the
                // put-back request by rebuilding the encoder (stop()/reset() on the codec happen in its finally block)
                Ln.w("Encoder EOS not received after forced reset, rebuilding anyway");
                return;
            }

            if (!eos && !rebuildRequested) {
                if (capture.hasRequest()) {
                    rebuildRequested = handleRequestInPlace(codec);
                    if (rebuildRequested) {
                        rebuildDeadline = SystemClock.uptimeMillis() + REBUILD_EOS_TIMEOUT_MS;
                    }
                }
                if (!rebuildRequested && capture.consumeSyncFrameRequest()) {
                    // type 21: independent IDR request, encoder thread only, best effort (no ACK, no rebuild)
                    requestSyncFrame(codec);
                }
            }
        } while (!eos);
    }

    private static void requestSyncFrame(MediaCodec codec) {
        try {
            Bundle params = new Bundle();
            params.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
            codec.setParameters(params);
        } catch (RuntimeException e) {
            // Unsupported or encoder in a bad state: ignore safely
            Ln.d("Sync frame request ignored: " + e.getMessage());
        }
    }

    /**
     * Encoder thread, running encoder. Rate/sync-only requests use MediaCodec.setParameters() (no restart). Anything needing a new
     * configuration (size, fps, rebuild flag) is put back and an EOS is signaled: the outer loop then applies it before prepare().
     *
     * @return true if a rebuild was triggered (do not trigger again)
     */
    private boolean handleRequestInPlace(MediaCodec codec) {
        SurfaceCapture.VideoRequest req = capture.takeRequest();
        if (req == null) {
            return false;
        }
        if (!req.hasSettings) {
            ack(req.reqId, -1);
            return false;
        }

        boolean rebuild = (req.flags & SurfaceCapture.REQ_FLAG_REBUILD) != 0
                || req.maxSize != capture.getCurrentMaxSize()
                || (float) req.fps != appliedFps;
        if (rebuild) {
            capture.putBackRequest(req); // merged under any newer request; reset() never blocks (signalEndOfInputStream)
            reset.reset();
            return true;
        }

        int bitRate = req.mbps * 1_000_000;
        boolean rateChange = bitRate != curBitRate;
        boolean sync = (req.flags & SurfaceCapture.REQ_FLAG_SYNC) != 0;
        if (rateChange || sync) {
            Bundle params = new Bundle();
            if (rateChange) {
                params.putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitRate);
            }
            if (sync) {
                params.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
            }
            try {
                codec.setParameters(params);
            } catch (RuntimeException e) {
                // Unsupported/failed: settings retained, the client may resend with the rebuild flag as a fallback
                Ln.w("Dynamic encoder parameters failed: " + e.getMessage());
                ack(req.reqId, -2);
                return false;
            }
            if (rateChange) {
                curBitRate = bitRate;
            }
        }
        ack(req.reqId, req.rejected ? -1 : 1);
        return false;
    }

    private static MediaCodec createMediaCodec(Codec codec, String encoderName) throws IOException, ConfigurationException {
        if (encoderName != null) {
            Ln.d("Creating encoder by name: '" + encoderName + "'");
            try {
                MediaCodec mediaCodec = MediaCodec.createByCodecName(encoderName);
                String mimeType = Codec.getMimeType(mediaCodec);
                if (!codec.getMimeType().equals(mimeType)) {
                    Ln.e("Video encoder type for \"" + encoderName + "\" (" + mimeType + ") does not match codec type (" + codec.getMimeType() + ")");
                    throw new ConfigurationException("Incorrect encoder type: " + encoderName);
                }
                return mediaCodec;
            } catch (IllegalArgumentException e) {
                Ln.e("Video encoder '" + encoderName + "' for " + codec.getName() + " not found\n" + LogUtils.buildVideoEncoderListMessage());
                throw new ConfigurationException("Unknown encoder: " + encoderName);
            } catch (IOException e) {
                Ln.e("Could not create video encoder '" + encoderName + "' for " + codec.getName() + "\n" + LogUtils.buildVideoEncoderListMessage());
                throw e;
            }
        }

        try {
            MediaCodec mediaCodec = MediaCodec.createEncoderByType(codec.getMimeType());
            Ln.d("Using video encoder: '" + mediaCodec.getName() + "'");
            return mediaCodec;
        } catch (IOException | IllegalArgumentException e) {
            Ln.e("Could not create default video encoder for " + codec.getName() + "\n" + LogUtils.buildVideoEncoderListMessage());
            throw e;
        }
    }

    private static MediaFormat createFormat(String videoMimeType, int bitRate, float maxFps, List<CodecOption> codecOptions) {
        MediaFormat format = new MediaFormat();
        format.setString(MediaFormat.KEY_MIME, videoMimeType);
        format.setInteger(MediaFormat.KEY_BIT_RATE, bitRate);
        // must be present to configure the encoder, but does not impact the actual frame rate, which is variable
        format.setInteger(MediaFormat.KEY_FRAME_RATE, 60);
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
        if (Build.VERSION.SDK_INT >= AndroidVersions.API_24_ANDROID_7_0) {
            format.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED);
        }
        format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, DEFAULT_I_FRAME_INTERVAL);
        // display the very first frame, and recover from bad quality when no new frames
        format.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, REPEAT_FRAME_DELAY_US); // µs
        if (maxFps > 0) {
            // The key existed privately before Android 10:
            // <https://android.googlesource.com/platform/frameworks/base/+/625f0aad9f7a259b6881006ad8710adce57d1384%5E%21/>
            // <https://github.com/Genymobile/scrcpy/issues/488#issuecomment-567321437>
            format.setFloat(KEY_MAX_FPS_TO_ENCODER, maxFps);
        }

        if (codecOptions != null) {
            for (CodecOption option : codecOptions) {
                String key = option.getKey();
                Object value = option.getValue();
                CodecUtils.setCodecOption(format, key, value);
                Ln.d("Video codec option set: " + key + " (" + value.getClass().getSimpleName() + ") = " + value);
            }
        }

        return format;
    }

    @Override
    public void start(TerminationListener listener) {
        thread = new Thread(() -> {
            // Some devices (Meizu) deadlock if the video encoding thread has no Looper
            // <https://github.com/Genymobile/scrcpy/issues/4143>
            Looper.prepare();

            try {
                streamCapture();
            } catch (ConfigurationException e) {
                // Do not print stack trace, a user-friendly error-message has already been logged
            } catch (IOException e) {
                // Broken pipe is expected on close, because the socket is closed by the client
                if (!IO.isBrokenPipe(e)) {
                    Ln.e("Video encoding error", e);
                }
            } finally {
                Ln.d("Screen streaming stopped");
                listener.onTerminated(true);
            }
        }, "video");
        thread.start();
    }

    @Override
    public void stop() {
        if (thread != null) {
            stopped.set(true);
            reset.reset();
        }
    }

    @Override
    public void join() throws InterruptedException {
        if (thread != null) {
            thread.join();
        }
    }
}
