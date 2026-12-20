// Modified for admirroring (2026); upstream Genymobile scrcpy 3.3.3, Apache-2.0.
package com.genymobile.scrcpy.video;

import com.genymobile.scrcpy.device.ConfigurationException;
import com.genymobile.scrcpy.device.Size;

import android.view.Surface;

import java.io.IOException;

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
