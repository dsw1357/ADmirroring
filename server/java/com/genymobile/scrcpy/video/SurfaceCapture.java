// Modified for admirroring (2026); upstream Genymobile scrcpy 3.3.3, Apache-2.0.
package com.genymobile.scrcpy.video;

import com.genymobile.scrcpy.device.ConfigurationException;
import com.genymobile.scrcpy.device.Size;

import android.view.Surface;

import java.io.IOException;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * A video source which can be rendered on a Surface for encoding.
 */
public abstract class SurfaceCapture {

    public interface CaptureListener {
        void onInvalidated();
    }

    private volatile CaptureListener listener;

    /**
     * Notify the listener that the capture has been invalidated (for example, because its size changed).
     */
    protected void invalidate() {
        listener.onInvalidated();
    }

    // admirroring: live max-fps request shared between the control thread (writer) and the encoder thread (reader).
    private static final int ADMIRRORING_FPS_MAX = 120;
    private final Object fpsLock = new Object();
    private volatile float baseMaxFps; // value passed at launch (0 = unlimited)
    private volatile float wantedMaxFps; // latest accepted request (effective value)

    /** Called by the encoder constructor with the launch max_fps. */
    final void initMaxFps(float launchMaxFps) {
        synchronized (fpsLock) {
            baseMaxFps = launchMaxFps;
            wantedMaxFps = launchMaxFps;
        }
    }

    /** Latest wanted max fps (0 = unlimited). Read by the encoder at every (re)start boundary. */
    final float getWantedMaxFps() {
        return wantedMaxFps;
    }

    /**
     * Request a new encoder max fps. {@code fps == 0} restores the launch value; 1..120 sets it. Out-of-range values are rejected.
     * The newest request always wins; requests which do not change the wanted value do not restart the encoder.
     *
     * @return {@code true} if a restart was requested
     */
    public final boolean requestMaxFps(int fps) {
        if (fps < 0 || fps > ADMIRRORING_FPS_MAX) {
            return false;
        }
        synchronized (fpsLock) {
            float effective = fps == 0 ? baseMaxFps : fps;
            if (effective == wantedMaxFps) {
                return false;
            }
            // Publish the value first, then invalidate: the encoder consumes the reset flag before reading the value,
            // so it can never miss an update (worst case: one extra restart that applies the same value).
            wantedMaxFps = effective;
        }
        CaptureListener l = listener;
        if (l != null) {
            l.onInvalidated();
        }
        return true;
    }

    /** Applied by the encoder thread only (setMaxFps from an accepted type-20 request). 0 = unlimited. */
    final void setWantedMaxFps(float fps) {
        synchronized (fpsLock) {
            wantedMaxFps = fps;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------------------
    // admirroring: control message 20 (atomic size/fps/bitrate/sync request with ACK echoed in video packet headers).
    // The control thread only enqueues (latest wins, flags are OR-ed); the encoder thread is the only consumer.
    // reqLock is a leaf lock: it is never held while calling into CaptureReset/MediaCodec/fpsLock, so it cannot deadlock.
    // ---------------------------------------------------------------------------------------------------------------------------

    public static final int REQ_FLAG_SYNC = 1;
    public static final int REQ_FLAG_REBUILD = 2;

    /** Immutable merged request. {@code hasSettings == false} means "only a rejected request, nothing to apply". */
    static final class VideoRequest {
        final int reqId; // id of the LATEST submitted request (echoed)
        final boolean hasSettings;
        final boolean rejected; // the latest submitted request was invalid: apply earlier valid settings (if any), then ACK -1
        final int maxSize;
        final int fps;
        final int mbps;
        final int flags;

        VideoRequest(int reqId, boolean hasSettings, boolean rejected, int maxSize, int fps, int mbps, int flags) {
            this.reqId = reqId;
            this.hasSettings = hasSettings;
            this.rejected = rejected;
            this.maxSize = maxSize;
            this.fps = fps;
            this.mbps = mbps;
            this.flags = flags;
        }

        /** Merge: newer settings win, flags are OR-ed (a sync/rebuild request is never lost), reqId/rejected come from the newer one. */
        static VideoRequest merge(VideoRequest older, VideoRequest newer) {
            if (older == null) {
                return newer;
            }
            VideoRequest s = newer.hasSettings ? newer : older;
            return new VideoRequest(newer.reqId, s.hasSettings, newer.rejected, s.maxSize, s.fps, s.mbps, older.flags | newer.flags);
        }
    }

    private final Object reqLock = new Object();
    private VideoRequest pendingReq;
    private int lastSubmittedReqId;
    private volatile boolean requestPending;
    private volatile int currentMaxSize; // max size currently configured on the capture (0 = unlimited)

    final void initMaxSize(int launchMaxSize) {
        currentMaxSize = launchMaxSize;
    }

    final int getCurrentMaxSize() {
        return currentMaxSize;
    }

    final void setCurrentMaxSize(int maxSize) {
        currentMaxSize = maxSize;
    }

    /** Cheap check for the encoder loop. */
    final boolean hasRequest() {
        return requestPending;
    }

    /** Take (and clear) the merged pending request, or null. Encoder thread only. */
    final VideoRequest takeRequest() {
        synchronized (reqLock) {
            VideoRequest r = pendingReq;
            pendingReq = null;
            requestPending = false;
            return r;
        }
    }

    /** Give a taken request back (it will be merged under any newer request that arrived meanwhile). */
    final void putBackRequest(VideoRequest r) {
        synchronized (reqLock) {
            pendingReq = pendingReq == null ? r : VideoRequest.merge(r, pendingReq);
            requestPending = true;
        }
    }

    /**
     * Control thread entry for message type 20. Validation failures are NOT dropped: they are ACKed with result -1 by the encoder thread
     * (except reqId &lt; 1, which cannot be echoed and is ignored). A request with the same reqId as the previous one is a duplicate.
     */
    public final void submitVideoRequest(int reqId, int maxSize, int fps, int mbps, int flags) {
        if (reqId < 1) {
            return;
        }
        boolean valid = (maxSize == 0 || (maxSize >= 240 && maxSize <= 4320)) && fps >= 0 && fps <= 240 && mbps >= 1 && mbps <= 50
                && (flags & ~(REQ_FLAG_SYNC | REQ_FLAG_REBUILD)) == 0;
        VideoRequest r = valid
                ? new VideoRequest(reqId, true, false, maxSize, fps, mbps, flags)
                : new VideoRequest(reqId, false, true, 0, 0, 0, 0);
        synchronized (reqLock) {
            if (reqId == lastSubmittedReqId) {
                return;
            }
            lastSubmittedReqId = reqId;
            pendingReq = VideoRequest.merge(pendingReq, r);
            requestPending = true;
        }
    }

    // admirroring: control message 21 (independent IDR request). Coalesced flag, separate from the type 20 request/ACK machinery.
    private final AtomicBoolean syncFrameRequested = new AtomicBoolean();

    /** Control thread entry for message type 21: never blocks, repeated requests coalesce into one. */
    public final void requestSyncFrame() {
        syncFrameRequested.set(true);
    }

    /** Encoder thread only: returns true (and clears the flag) if a sync frame was requested. */
    final boolean consumeSyncFrameRequest() {
        return syncFrameRequested.getAndSet(false);
    }

    /**
     * Legacy control message 18 (max size alone): 0 or 240..4320. Applied immediately, followed by an invalidate (old behavior).
     */
    public final boolean requestMaxSize(int limit) {
        if (!(limit == 0 || (limit >= 240 && limit <= 4320)) || !setMaxSize(limit)) {
            return false;
        }
        currentMaxSize = limit;
        requestInvalidate();
        return true;
    }

    /**
     * Called once before the first capture starts.
     */
    public final void init(CaptureListener listener) throws ConfigurationException, IOException {
        this.listener = listener;
        init();
    }

    /**
     * Called once before the first capture starts.
     */
    protected abstract void init() throws ConfigurationException, IOException;

    /**
     * Called after the last capture ends (if and only if {@link #init()} has been called).
     */
    public abstract void release();

    /**
     * Called once before each capture starts, before {@link #getSize()}.
     */
    public void prepare() throws ConfigurationException, IOException {
        // empty by default
    }

    /**
     * Start the capture to the target surface.
     *
     * @param surface the surface which will be encoded
     */
    public abstract void start(Surface surface) throws IOException;

    /**
     * Stop the capture.
     */
    public void stop() {
        // Do nothing by default
    }

    /**
     * Return the video size
     *
     * @return the video size
     */
    public abstract Size getSize();

    /**
     * Set the maximum capture size (set by the encoder if it does not support the current size).
     *
     * @param maxSize Maximum size
     */
    public abstract boolean setMaxSize(int maxSize);

    /**
     * Indicate if the capture has been closed internally.
     *
     * @return {@code true} is the capture is closed, {@code false} otherwise.
     */
    public boolean isClosed() {
        return false;
    }

    /**
     * Manually request to invalidate (typically a user request).
     * <p>
     * The capture implementation is free to ignore the request and do nothing.
     */
    public abstract void requestInvalidate();
}
