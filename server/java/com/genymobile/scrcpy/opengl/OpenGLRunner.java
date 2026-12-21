// Modified for admirroring (2026); upstream Genymobile scrcpy 3.3.3, Apache-2.0.
// admirroring changes: optional "latest frame" mode (burst coalescing on the GL handler), safe partial-init cleanup.
package com.genymobile.scrcpy.opengl;

import com.genymobile.scrcpy.device.Size;

import android.graphics.SurfaceTexture;
import android.opengl.EGL14;
import android.opengl.EGLConfig;
import android.opengl.EGLContext;
import android.opengl.EGLDisplay;
import android.opengl.EGLExt;
import android.opengl.EGLSurface;
import android.opengl.GLES11Ext;
import android.opengl.GLES20;
import android.os.Handler;
import android.os.HandlerThread;
import android.view.Surface;

import java.util.concurrent.Semaphore;

public final class OpenGLRunner {

    private static HandlerThread handlerThread;
    private static Handler handler;
    private static boolean quit;

    private EGLDisplay eglDisplay;
    private EGLContext eglContext;
    private EGLSurface eglSurface;

    private final OpenGLFilter filter;
    private final float[] overrideTransformMatrix;

    // admirroring: when true, bursts of frames are coalesced so that only the newest pending frame is rendered to the encoder.
    private final boolean latestFrame;

    private SurfaceTexture surfaceTexture;
    private Surface inputSurface;
    private int textureId;

    private boolean stopped;

    // Resource state, only accessed from the GL handler thread
    private boolean contextCurrent;
    private boolean filterInitialized;

    // Latest frame state, only accessed from the GL handler thread
    private Size outputSize;
    private int pendingFrames;
    private boolean drainScheduled;
    private long lastPtsNs;
    private final float[] texMatrix = new float[16];
    private final Runnable drainTask = this::drainLatest;

    public OpenGLRunner(OpenGLFilter filter, float[] overrideTransformMatrix, boolean latestFrame) {
        this.filter = filter;
        this.overrideTransformMatrix = overrideTransformMatrix;
        this.latestFrame = latestFrame;
    }

    public OpenGLRunner(OpenGLFilter filter, float[] overrideTransformMatrix) {
        this(filter, overrideTransformMatrix, false);
    }

    public OpenGLRunner(OpenGLFilter filter) {
        this(filter, null, false);
    }

    public static synchronized void initOnce() {
        if (handlerThread == null) {
            if (quit) {
                throw new IllegalStateException("Could not init OpenGLRunner after it is quit");
            }
            handlerThread = new HandlerThread("OpenGLRunner");
            handlerThread.start();
            handler = new Handler(handlerThread.getLooper());
        }
    }

    public static void quit() {
        HandlerThread thread;
        synchronized (OpenGLRunner.class) {
            thread = handlerThread;
            quit = true;
        }
        if (thread != null) {
            thread.quitSafely();
        }
    }

    public static void join() throws InterruptedException {
        HandlerThread thread;
        synchronized (OpenGLRunner.class) {
            thread = handlerThread;
        }
        if (thread != null) {
            thread.join();
        }
    }

    public Surface start(Size inputSize, Size outputSize, Surface outputSurface) throws OpenGLException {
        initOnce();

        // Simulate CompletableFuture, but working for all Android versions
        final Semaphore sem = new Semaphore(0);
        Throwable[] throwableRef = new Throwable[1];

        // The whole OpenGL execution must be performed on a Handler, so that SurfaceTexture.setOnFrameAvailableListener() works correctly.
        // See <https://github.com/Genymobile/scrcpy/issues/5444>
        boolean posted = handler.post(() -> {
            try {
                run(inputSize, outputSize, outputSurface);
            } catch (Throwable throwable) {
                throwableRef[0] = throwable;
                // Do not leak partially initialized resources (the caller may fall back to another route)
                try {
                    releaseResources();
                } catch (Throwable ignored) {
                    // best effort
                }
            } finally {
                sem.release();
            }
        });

        if (!posted) {
            throw new OpenGLException("OpenGL handler has stopped");
        }
        sem.acquireUninterruptibly();

        Throwable throwable = throwableRef[0];
        if (throwable != null) {
            if (throwable instanceof OpenGLException) {
                throw (OpenGLException) throwable;
            }
            throw new OpenGLException("Asynchronous OpenGL runner init failed", throwable);
        }

        // Synchronization is ok: inputSurface is written before sem.release() and read after sem.acquire()
        return inputSurface;
    }

    private void run(Size inputSize, Size outputSize, Surface outputSurface) throws OpenGLException {
        this.outputSize = outputSize;

        eglDisplay = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY);
        if (eglDisplay == null || eglDisplay == EGL14.EGL_NO_DISPLAY) {
            eglDisplay = null;
            throw new OpenGLException("Unable to get EGL14 display");
        }

        int[] version = new int[2];
        if (!EGL14.eglInitialize(eglDisplay, version, 0, version, 1)) {
            eglDisplay = null;
            throw new OpenGLException("Unable to initialize EGL14");
        }

        // @formatter:off
        int[] attribList = {
                EGL14.EGL_RED_SIZE, 8,
                EGL14.EGL_GREEN_SIZE, 8,
                EGL14.EGL_BLUE_SIZE, 8,
                EGL14.EGL_ALPHA_SIZE, 8,
                EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
                EGL14.EGL_NONE
        };

        EGLConfig[] configs = new EGLConfig[1];
        int[] numConfigs = new int[1];
        EGL14.eglChooseConfig(eglDisplay, attribList, 0, configs, 0, configs.length, numConfigs, 0);
        if (numConfigs[0] <= 0) {
            throw new OpenGLException("Unable to find ES2 EGL config");
        }
        EGLConfig eglConfig = configs[0];

        // @formatter:off
        int[] contextAttribList = {
                EGL14.EGL_CONTEXT_CLIENT_VERSION, 2,
                EGL14.EGL_NONE
        };
        eglContext = EGL14.eglCreateContext(eglDisplay, eglConfig, EGL14.EGL_NO_CONTEXT, contextAttribList, 0);
        if (eglContext == null || eglContext == EGL14.EGL_NO_CONTEXT) {
            eglContext = null;
            throw new OpenGLException("Failed to create EGL context");
        }

        int[] surfaceAttribList = {
                EGL14.EGL_NONE
        };
        eglSurface = EGL14.eglCreateWindowSurface(eglDisplay, eglConfig, outputSurface, surfaceAttribList, 0);
        if (eglSurface == null || eglSurface == EGL14.EGL_NO_SURFACE) {
            eglSurface = null;
            throw new OpenGLException("Failed to create EGL window surface");
        }

        if (!EGL14.eglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext)) {
            throw new OpenGLException("Failed to make EGL context current");
        }
        contextCurrent = true;

        if (latestFrame) {
            // The encoder surface must never throttle on the display refresh: frames are presented with their own timestamps
            EGL14.eglSwapInterval(eglDisplay, 0);
        }

        int[] textures = new int[1];
        GLES20.glGenTextures(1, textures, 0);
        GLUtils.checkGlError();
        textureId = textures[0];

        if (latestFrame) {
            // Make sure the parameters below apply to our external texture
            GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, textureId);
            GLUtils.checkGlError();
        }

        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR);
        GLUtils.checkGlError();
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR);
        GLUtils.checkGlError();
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE);
        GLUtils.checkGlError();
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE);
        GLUtils.checkGlError();

        surfaceTexture = new SurfaceTexture(textureId);
        surfaceTexture.setDefaultBufferSize(inputSize.getWidth(), inputSize.getHeight());
        inputSurface = new Surface(surfaceTexture);

        filter.init();
        filterInitialized = true;

        surfaceTexture.setOnFrameAvailableListener(surfaceTexture -> {
            if (stopped) {
                // Make sure to never render after resources have been released
                return;
            }

            if (latestFrame) {
                onFrameAvailableLatest();
                return;
            }

            render(outputSize);
        }, handler);
    }

    private void render(Size outputSize) {
        GLES20.glViewport(0, 0, outputSize.getWidth(), outputSize.getHeight());
        GLUtils.checkGlError();

        surfaceTexture.updateTexImage();

        float[] matrix;
        if (overrideTransformMatrix != null) {
            matrix = overrideTransformMatrix;
        } else {
            matrix = new float[16];
            surfaceTexture.getTransformMatrix(matrix);
        }

        filter.draw(textureId, matrix);

        EGLExt.eglPresentationTimeANDROID(eglDisplay, eglSurface, surfaceTexture.getTimestamp());
        EGL14.eglSwapBuffers(eglDisplay, eglSurface);
    }

    /**
     * Latest frame mode: called on the GL handler for each frame queued by the producer.
     * <p>
     * Instead of rendering immediately, count the frame and schedule a single drain at the tail of the handler queue. All the frame callbacks
     * already queued by a burst run before the drain, so the drain sees the whole burst and renders only its newest frame.
     */
    private void onFrameAvailableLatest() {
        ++pendingFrames;
        if (!drainScheduled) {
            drainScheduled = true;
            handler.post(drainTask);
        }
    }

    private void drainLatest() {
        drainScheduled = false;
        int count = pendingFrames;
        pendingFrames = 0;
        if (stopped || count <= 0) {
            // Nothing new: never render again the same content (no busy loop on repeated frames)
            return;
        }

        // The platform may skip frames. Latch once per callback burst instead of replaying the callback count.
        surfaceTexture.updateTexImage();

        long pts = surfaceTexture.getTimestamp();
        if (pts <= 0) {
            // Invalid timestamp reported by the producer: use the current monotonic time, keeping timestamps strictly increasing
            pts = System.nanoTime();
            if (pts <= lastPtsNs) {
                pts = lastPtsNs + 1;
            }
        } else if (pts <= lastPtsNs) {
            // Same (or older) frame than the last presented one: do not present it again
            return;
        }

        GLES20.glViewport(0, 0, outputSize.getWidth(), outputSize.getHeight());
        GLUtils.checkGlError();

        float[] matrix;
        if (overrideTransformMatrix != null) {
            matrix = overrideTransformMatrix;
        } else {
            surfaceTexture.getTransformMatrix(texMatrix);
            matrix = texMatrix;
        }

        filter.draw(textureId, matrix);

        EGLExt.eglPresentationTimeANDROID(eglDisplay, eglSurface, pts);
        EGL14.eglSwapBuffers(eglDisplay, eglSurface);
        lastPtsNs = pts;
    }

    /**
     * Release everything which has been created so far. Must be called on the GL handler thread. Safe to call on partially initialized state, and
     * more than once.
     */
    private void releaseResources() {
        stopped = true;

        if (handler != null) {
            handler.removeCallbacks(drainTask);
        }
        pendingFrames = 0;
        drainScheduled = false;

        if (surfaceTexture != null) {
            surfaceTexture.setOnFrameAvailableListener(null, handler);
        }

        if (contextCurrent) {
            if (filterInitialized) {
                filter.release();
                filterInitialized = false;
            }

            if (textureId != 0) {
                int[] textures = {textureId};
                GLES20.glDeleteTextures(1, textures, 0);
                GLUtils.checkGlError();
                textureId = 0;
            }
        }

        if (eglDisplay != null && eglDisplay != EGL14.EGL_NO_DISPLAY) {
            if (contextCurrent) {
                EGL14.eglMakeCurrent(eglDisplay, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT);
                contextCurrent = false;
            }
            if (eglSurface != null && eglSurface != EGL14.EGL_NO_SURFACE) {
                EGL14.eglDestroySurface(eglDisplay, eglSurface);
            }
            if (eglContext != null && eglContext != EGL14.EGL_NO_CONTEXT) {
                EGL14.eglDestroyContext(eglDisplay, eglContext);
            }
            EGL14.eglTerminate(eglDisplay);
        }
        eglDisplay = EGL14.EGL_NO_DISPLAY;
        eglContext = EGL14.EGL_NO_CONTEXT;
        eglSurface = EGL14.EGL_NO_SURFACE;

        if (surfaceTexture != null) {
            surfaceTexture.release();
            surfaceTexture = null;
        }
        if (inputSurface != null) {
            inputSurface.release();
            inputSurface = null;
        }
    }

    public void stopAndRelease() {
        Handler h;
        synchronized (OpenGLRunner.class) {
            h = handler;
        }
        if (h == null) {
            // never started
            return;
        }

        final Semaphore sem = new Semaphore(0);

        boolean posted = h.post(() -> {
            try {
                releaseResources();
            } finally {
                sem.release();
            }
        });
        if (!posted) {
            // The handler thread is quitting: nothing more can be run on it
            return;
        }

        try {
            sem.acquire();
        } catch (InterruptedException e) {
            // Behave as if this method call was synchronous
            Thread.currentThread().interrupt();
        }
    }
}
