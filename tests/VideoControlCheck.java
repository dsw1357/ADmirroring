package com.genymobile.scrcpy.video;

import com.genymobile.scrcpy.control.ControlMessage;
import com.genymobile.scrcpy.control.ControlMessageReader;
import com.genymobile.scrcpy.device.Size;
import com.genymobile.scrcpy.video.SurfaceCapture.VideoRequest;

import android.view.Surface;

import java.io.ByteArrayInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.Arrays;

/**
 * Stand-alone check harness (no JUnit, no reflection, no Android API calls).
 * Exercises the real ControlMessageReader (types 20/21 + truncation) and the pure request logic of the real SurfaceCapture
 * through a tiny fake subclass. Exit code 0 = all checks passed, 1 = at least one failure.
 *
 * Same package as SurfaceCapture on purpose: takeRequest()/putBackRequest()/VideoRequest/... are package-private.
 */
public final class VideoControlCheck {

    private static int checks;
    private static int failures;

    private VideoControlCheck() {
    }

    // ------------------------------------------------------------------------------------------------------------------
    // tiny assertion helpers
    // ------------------------------------------------------------------------------------------------------------------

    private static void check(String name, boolean cond) {
        ++checks;
        if (!cond) {
            ++failures;
            System.out.println("FAIL: " + name);
        }
    }

    private static void eq(String name, long expected, long actual) {
        ++checks;
        if (expected != actual) {
            ++failures;
            System.out.println("FAIL: " + name + " expected=" + expected + " actual=" + actual);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // wire helpers
    // ------------------------------------------------------------------------------------------------------------------

    /** 12 bytes, big-endian: type(1) reqId(u32) maxSize(u16) fps(u16) mbps(u16) flags(u8). */
    private static byte[] msg20(int reqId, int maxSize, int fps, int mbps, int flags) {
        ByteBuffer b = ByteBuffer.allocate(12); // big-endian by default
        b.put((byte) ControlMessage.TYPE_ADMIRRORING_VIDEO);
        b.putInt(reqId);
        b.putShort((short) maxSize);
        b.putShort((short) fps);
        b.putShort((short) mbps);
        b.put((byte) flags);
        return b.array();
    }

    private static byte[] msg21() {
        return new byte[] {(byte) ControlMessage.TYPE_ADMIRRORING_SYNC};
    }

    /** Inject keycode: type(1) action(u8) keycode(i32) repeat(i32) meta(i32) = 14 bytes. */
    private static byte[] msgKey(int action, int keycode, int repeat, int meta) {
        ByteBuffer b = ByteBuffer.allocate(14);
        b.put((byte) ControlMessage.TYPE_INJECT_KEYCODE);
        b.put((byte) action);
        b.putInt(keycode);
        b.putInt(repeat);
        b.putInt(meta);
        return b.array();
    }

    private static byte[] cat(byte[]... parts) {
        int n = 0;
        for (byte[] p : parts) {
            n += p.length;
        }
        byte[] out = new byte[n];
        int o = 0;
        for (byte[] p : parts) {
            System.arraycopy(p, 0, out, o, p.length);
            o += p.length;
        }
        return out;
    }

    private static ControlMessageReader readerOf(byte[] data) {
        return new ControlMessageReader(new ByteArrayInputStream(data));
    }

    private static void expectEof(String name, ControlMessageReader r) {
        try {
            r.read();
            check(name + " (expected EOFException, got a message)", false);
        } catch (EOFException e) {
            check(name, true);
        } catch (IOException e) {
            check(name + " (expected EOFException, got " + e + ")", false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // fake capture: no hardware, no Android calls
    // ------------------------------------------------------------------------------------------------------------------

    private static final class FakeCapture extends SurfaceCapture {
        int invalidations; // CaptureListener.onInvalidated() calls
        int requestInvalidateCalls; // requestInvalidate() calls
        int lastSetMaxSize = -1;
        int setMaxSizeCalls;
        boolean setMaxSizeResult = true;

        FakeCapture() {
        }

        @Override
        protected void init() {
        }

        @Override
        public void release() {
        }

        @Override
        public void start(Surface surface) {
            throw new UnsupportedOperationException("not used by this harness");
        }

        @Override
        public Size getSize() {
            return null;
        }

        @Override
        public boolean setMaxSize(int maxSize) {
            ++setMaxSizeCalls;
            lastSetMaxSize = maxSize;
            return setMaxSizeResult;
        }

        @Override
        public void requestInvalidate() {
            ++requestInvalidateCalls;
        }

        /** Attach a listener counting invalidations. */
        FakeCapture attach() {
            try {
                init(new CaptureListener() {
                    @Override
                    public void onInvalidated() {
                        ++invalidations;
                    }
                });
            } catch (Exception e) {
                throw new RuntimeException(e);
            }
            return this;
        }
    }

    private static void expectValid(String name, VideoRequest r, int id, int maxSize, int fps, int mbps, int flags) {
        check(name + ": request present", r != null);
        if (r == null) {
            return;
        }
        eq(name + ": reqId", id, r.reqId);
        check(name + ": hasSettings", r.hasSettings);
        check(name + ": not rejected", !r.rejected);
        eq(name + ": maxSize", maxSize, r.maxSize);
        eq(name + ": fps", fps, r.fps);
        eq(name + ": mbps", mbps, r.mbps);
        eq(name + ": flags", flags, r.flags);
    }

    private static void expectRejected(String name, VideoRequest r, int id) {
        check(name + ": request present", r != null);
        if (r == null) {
            return;
        }
        eq(name + ": reqId echoed", id, r.reqId);
        check(name + ": rejected", r.rejected);
        check(name + ": no settings", !r.hasSettings);
        eq(name + ": flags cleared", 0, r.flags);
    }

    /** Submit one request on a fresh capture and take it. */
    private static VideoRequest submitOne(int id, int maxSize, int fps, int mbps, int flags) {
        FakeCapture c = new FakeCapture();
        c.submitVideoRequest(id, maxSize, fps, mbps, flags);
        return c.takeRequest();
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 1. ControlMessageReader: type 20
    // ------------------------------------------------------------------------------------------------------------------

    private static void testReaderType20() throws IOException {
        // Byte order and field mapping: every field has a distinct multi-byte pattern.
        byte[] raw = new byte[] {20, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B};
        eq("type20 raw length", 12, raw.length);
        ControlMessageReader r = readerOf(raw);
        ControlMessage m = r.read();
        eq("type20 type", ControlMessage.TYPE_ADMIRRORING_VIDEO, m.getType());
        eq("type20 reqId BE", 0x01020304, m.getReqId());
        eq("type20 maxSize BE", 0x0506, m.getReqMaxSize());
        eq("type20 fps BE", 0x0708, m.getReqFps());
        eq("type20 mbps BE", 0x090A, m.getReqMbps());
        eq("type20 flags", 0x0B, m.getReqFlags());
        expectEof("type20 exact 12 bytes consumed (next read is EOF)", r);

        // Helper-built message, typical values.
        m = readerOf(msg20(7, 1080, 60, 8, 1)).read();
        eq("type20 typical reqId", 7, m.getReqId());
        eq("type20 typical maxSize", 1080, m.getReqMaxSize());
        eq("type20 typical fps", 60, m.getReqFps());
        eq("type20 typical mbps", 8, m.getReqMbps());
        eq("type20 typical flags", 1, m.getReqFlags());

        // Zeros (sync flag 0, maxSize 0, fps 0 are all decodable; validation belongs to the capture).
        m = readerOf(msg20(1, 0, 0, 1, 0)).read();
        eq("type20 zero maxSize", 0, m.getReqMaxSize());
        eq("type20 zero fps", 0, m.getReqFps());
        eq("type20 zero flags", 0, m.getReqFlags());

        // Upper limits of the wire fields: u16 must stay unsigned, u8 must stay unsigned, reqId is a signed int.
        m = readerOf(msg20(0x7FFFFFFF, 0xFFFF, 0xFFFF, 0xFFFF, 0xFF)).read();
        eq("type20 max reqId", Integer.MAX_VALUE, m.getReqId());
        eq("type20 u16 maxSize unsigned", 65535, m.getReqMaxSize());
        eq("type20 u16 fps unsigned", 65535, m.getReqFps());
        eq("type20 u16 mbps unsigned", 65535, m.getReqMbps());
        eq("type20 u8 flags unsigned", 255, m.getReqFlags());

        // Reader does not validate reqId: 0 and negative ids decode (validation is done by the capture).
        eq("type20 reqId 0 decoded", 0, readerOf(msg20(0, 720, 30, 4, 0)).read().getReqId());
        eq("type20 reqId 0xFFFFFFFF decoded as -1", -1, readerOf(msg20(0xFFFFFFFF, 720, 30, 4, 0)).read().getReqId());
        eq("type20 reqId MIN_VALUE decoded", Integer.MIN_VALUE, readerOf(msg20(Integer.MIN_VALUE, 720, 30, 4, 0)).read().getReqId());

        // Back-to-back type 20 messages stay in sync.
        r = readerOf(cat(msg20(1, 720, 30, 4, 0), msg20(2, 1080, 60, 8, 1), msg20(3, 0, 0, 50, 3)));
        eq("type20 stream #1", 1, r.read().getReqId());
        m = r.read();
        eq("type20 stream #2 reqId", 2, m.getReqId());
        eq("type20 stream #2 maxSize", 1080, m.getReqMaxSize());
        m = r.read();
        eq("type20 stream #3 reqId", 3, m.getReqId());
        eq("type20 stream #3 mbps", 50, m.getReqMbps());
        eq("type20 stream #3 flags", 3, m.getReqFlags());
        expectEof("type20 stream end", r);

        // A message the capture will reject (reqId 0, out-of-range values) is still fully consumed: no desync.
        r = readerOf(cat(msg20(0, 5, 999, 0, 0xF0), msg21()));
        eq("type20 bad then ok: bad type", ControlMessage.TYPE_ADMIRRORING_VIDEO, r.read().getType());
        eq("type20 bad then 21: next type", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 2. ControlMessageReader: type 21 + following key
    // ------------------------------------------------------------------------------------------------------------------

    private static void testReaderType21() throws IOException {
        // 21 is exactly one byte: nothing after it is swallowed.
        ControlMessage m = readerOf(msg21()).read();
        eq("type21 type", ControlMessage.TYPE_ADMIRRORING_SYNC, m.getType());

        // 21 followed by a key event: the key must be decoded intact.
        ControlMessageReader r = readerOf(cat(msg21(), msgKey(1, 0x01020304, 5, 0x00007000)));
        m = r.read();
        eq("21+key: first is 21", ControlMessage.TYPE_ADMIRRORING_SYNC, m.getType());
        m = r.read();
        eq("21+key: second is key", ControlMessage.TYPE_INJECT_KEYCODE, m.getType());
        eq("21+key: action", 1, m.getAction());
        eq("21+key: keycode", 0x01020304, m.getKeycode());
        eq("21+key: repeat", 5, m.getRepeat());
        eq("21+key: meta", 0x00007000, m.getMetaState());
        expectEof("21+key: end", r);

        // key, 21, key: 21 between keys does not corrupt either.
        r = readerOf(cat(msgKey(0, 29, 0, 0), msg21(), msgKey(1, 29, 0, 1)));
        m = r.read();
        eq("key,21,key: key1 keycode", 29, m.getKeycode());
        eq("key,21,key: key1 action", 0, m.getAction());
        eq("key,21,key: 21", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
        m = r.read();
        eq("key,21,key: key2 keycode", 29, m.getKeycode());
        eq("key,21,key: key2 action", 1, m.getAction());
        eq("key,21,key: key2 meta", 1, m.getMetaState());
        expectEof("key,21,key: end", r);

        // Repeated 21s are separate one-byte messages at the wire level (coalescing is the capture's job).
        r = readerOf(cat(msg21(), msg21(), msg21()));
        for (int i = 0; i < 3; ++i) {
            eq("21x3 #" + i, ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
        }
        expectEof("21x3 end", r);

        // 20, 21, key mixed.
        r = readerOf(cat(msg20(9, 1280, 45, 6, 1), msg21(), msgKey(0, 66, 0, 0)));
        eq("20,21,key: 20", ControlMessage.TYPE_ADMIRRORING_VIDEO, r.read().getType());
        eq("20,21,key: 21", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
        eq("20,21,key: key", 66, r.read().getKeycode());
        expectEof("20,21,key: end", r);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 3. Truncation handling and unknown types
    // ------------------------------------------------------------------------------------------------------------------

    private static void testReaderTruncation() throws IOException {
        // Empty stream.
        expectEof("empty stream", readerOf(new byte[0]));

        // Every strict prefix of a type 20 message (1..11 bytes) must end in EOFException, never a bogus message.
        byte[] full = msg20(0x11223344, 1080, 60, 8, 1);
        for (int len = 1; len < full.length; ++len) {
            expectEof("type20 truncated to " + len + " bytes", readerOf(Arrays.copyOf(full, len)));
        }

        // Same, but a complete message precedes the truncated one: first decodes, second is EOF.
        for (int len = 1; len < full.length; ++len) {
            ControlMessageReader r = readerOf(cat(msg21(), Arrays.copyOf(full, len)));
            eq("21 then type20 trunc " + len + ": 21 decoded", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
            expectEof("21 then type20 trunc " + len + ": EOF", r);
        }

        // A complete 20 followed by a truncated 20.
        ControlMessageReader r = readerOf(cat(full, Arrays.copyOf(full, 11)));
        eq("20 then trunc20: first reqId", 0x11223344, r.read().getReqId());
        expectEof("20 then trunc20: EOF", r);

        // 21 followed by a truncated key (type byte only .. 13 of 14 bytes).
        byte[] key = msgKey(1, 4, 0, 0);
        for (int len = 1; len < key.length; ++len) {
            r = readerOf(cat(msg21(), Arrays.copyOf(key, len)));
            eq("21 then key trunc " + len + ": 21 decoded", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
            expectEof("21 then key trunc " + len + ": EOF", r);
        }

        // 21 as last byte: the following read is a clean EOF.
        r = readerOf(msg21());
        eq("lone 21 decoded", ControlMessage.TYPE_ADMIRRORING_SYNC, r.read().getType());
        expectEof("lone 21 then EOF", r);

        // Unknown type: IOException (ControlProtocolException) but NOT an EOFException.
        try {
            readerOf(new byte[] {22, 0, 0, 0}).read();
            check("unknown type 22 must throw", false);
        } catch (EOFException e) {
            check("unknown type 22 must not look like EOF", false);
        } catch (IOException e) {
            check("unknown type 22 throws protocol error", true);
        }
        try {
            readerOf(new byte[] {(byte) 0xFF}).read();
            check("unknown type 255 must throw", false);
        } catch (EOFException e) {
            check("unknown type 255 must not look like EOF", false);
        } catch (IOException e) {
            check("unknown type 255 throws protocol error", true);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 4. SurfaceCapture: type 20 validation / limits / sync flag
    // ------------------------------------------------------------------------------------------------------------------

    private static void testRequestValidation() {
        // Nominal.
        expectValid("nominal", submitOne(1, 1080, 60, 8, 0), 1, 1080, 60, 8, 0);

        // Fresh capture: nothing pending.
        FakeCapture c = new FakeCapture();
        check("fresh: hasRequest false", !c.hasRequest());
        check("fresh: takeRequest null", c.takeRequest() == null);

        // reqId < 1 cannot be echoed: silently ignored (nothing queued, not even a rejection).
        int[] badIds = {0, -1, Integer.MIN_VALUE};
        for (int id : badIds) {
            c = new FakeCapture();
            c.submitVideoRequest(id, 720, 30, 4, 0);
            check("reqId " + id + " ignored: no pending flag", !c.hasRequest());
            check("reqId " + id + " ignored: nothing to take", c.takeRequest() == null);
        }
        // reqId limits that ARE accepted.
        expectValid("reqId 1", submitOne(1, 720, 30, 4, 0), 1, 720, 30, 4, 0);
        expectValid("reqId INT_MAX", submitOne(Integer.MAX_VALUE, 720, 30, 4, 0), Integer.MAX_VALUE, 720, 30, 4, 0);

        // maxSize: 0 or 240..4320.
        int[] okSizes = {0, 240, 241, 1080, 4319, 4320};
        for (int v : okSizes) {
            expectValid("maxSize " + v, submitOne(1, v, 30, 4, 0), 1, v, 30, 4, 0);
        }
        int[] badSizes = {-1, 1, 239, 4321, 65535, Integer.MAX_VALUE};
        for (int v : badSizes) {
            expectRejected("maxSize " + v, submitOne(3, v, 30, 4, 0), 3);
        }

        // fps: 0..240 (0 = launch value).
        int[] okFps = {0, 1, 120, 240};
        for (int v : okFps) {
            expectValid("fps " + v, submitOne(1, 720, v, 4, 0), 1, 720, v, 4, 0);
        }
        int[] badFps = {-1, 241, 65535};
        for (int v : badFps) {
            expectRejected("fps " + v, submitOne(4, 720, v, 4, 0), 4);
        }

        // mbps: 1..50.
        int[] okMbps = {1, 2, 49, 50};
        for (int v : okMbps) {
            expectValid("mbps " + v, submitOne(1, 720, 30, v, 0), 1, 720, 30, v, 0);
        }
        int[] badMbps = {-1, 0, 51, 65535};
        for (int v : badMbps) {
            expectRejected("mbps " + v, submitOne(5, 720, 30, v, 0), 5);
        }

        // flags: only SYNC(1)|REBUILD(2) allowed. 0 is valid (plain settings change, no sync).
        eq("REQ_FLAG_SYNC", 1, SurfaceCapture.REQ_FLAG_SYNC);
        eq("REQ_FLAG_REBUILD", 2, SurfaceCapture.REQ_FLAG_REBUILD);
        int[] okFlags = {0, 1, 2, 3};
        for (int v : okFlags) {
            expectValid("flags " + v, submitOne(1, 720, 30, 4, v), 1, 720, 30, 4, v);
        }
        int[] badFlags = {4, 8, 0x10, 0x80, 0xFF, -1};
        for (int v : badFlags) {
            expectRejected("flags " + v, submitOne(6, 720, 30, 4, v), 6);
        }

        // Rejected request sets the pending flag (the ACK -1 has to be produced by the encoder thread).
        c = new FakeCapture();
        c.submitVideoRequest(11, 5, 30, 4, 0);
        check("rejected: hasRequest true", c.hasRequest());
        expectRejected("rejected taken", c.takeRequest(), 11);
        check("take clears hasRequest", !c.hasRequest());
        check("second take null", c.takeRequest() == null);

        // Everything at its lower limit / upper limit simultaneously.
        expectValid("all min", submitOne(1, 0, 0, 1, 0), 1, 0, 0, 1, 0);
        expectValid("all max", submitOne(Integer.MAX_VALUE, 4320, 240, 50, 3), Integer.MAX_VALUE, 4320, 240, 50, 3);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 5. SurfaceCapture: duplicates
    // ------------------------------------------------------------------------------------------------------------------

    private static void testRequestDuplicates() {
        FakeCapture c = new FakeCapture();
        c.submitVideoRequest(5, 720, 30, 4, 0);
        c.submitVideoRequest(5, 1080, 60, 8, 1); // duplicate id: ignored entirely, including its flags
        expectValid("duplicate while pending keeps first", c.takeRequest(), 5, 720, 30, 4, 0);

        // Duplicate after the request was taken: still ignored (lastSubmittedReqId survives takeRequest()).
        c.submitVideoRequest(5, 1080, 60, 8, 1);
        check("duplicate after take: nothing queued", !c.hasRequest());
        check("duplicate after take: nothing to take", c.takeRequest() == null);

        // Next id is accepted.
        c.submitVideoRequest(6, 1080, 60, 8, 1);
        expectValid("next id accepted", c.takeRequest(), 6, 1080, 60, 8, 1);

        // Duplicate of a rejected request is ignored too (no second ACK).
        c = new FakeCapture();
        c.submitVideoRequest(7, 1, 1, 1, 0); // invalid maxSize
        c.submitVideoRequest(7, 720, 30, 4, 0); // same id, now valid: still a duplicate
        expectRejected("duplicate of rejected keeps rejection", c.takeRequest(), 7);
        c.submitVideoRequest(7, 720, 30, 4, 0);
        check("duplicate of rejected after take ignored", c.takeRequest() == null);

        // Only the immediately previous id counts as duplicate: A, B, A again is accepted (documents actual behaviour).
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, 0);
        c.submitVideoRequest(2, 1080, 60, 8, 0);
        c.submitVideoRequest(1, 480, 15, 2, 0);
        expectValid("A,B,A: A accepted again as newest", c.takeRequest(), 1, 480, 15, 2, 0);

        // A reqId < 1 never touches lastSubmittedReqId nor the pending request.
        c = new FakeCapture();
        c.submitVideoRequest(3, 720, 30, 4, 1);
        c.submitVideoRequest(0, 1080, 60, 8, 2);
        c.submitVideoRequest(-5, 1080, 60, 8, 2);
        expectValid("ignored ids do not disturb pending", c.takeRequest(), 3, 720, 30, 4, 1);
        c.submitVideoRequest(3, 720, 30, 4, 1);
        check("ignored ids did not reset the duplicate id", c.takeRequest() == null);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 6. SurfaceCapture: coalescing (merge) and put-back
    // ------------------------------------------------------------------------------------------------------------------

    private static void testRequestCoalescing() {
        // Latest settings win, flags are OR-ed, reqId is the newest.
        FakeCapture c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        c.submitVideoRequest(2, 1080, 60, 8, 0);
        expectValid("coalesce sync then plain", c.takeRequest(), 2, 1080, 60, 8, SurfaceCapture.REQ_FLAG_SYNC);
        check("coalesce: single take drained both", !c.hasRequest() && c.takeRequest() == null);

        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, 0);
        c.submitVideoRequest(2, 1080, 60, 8, 0);
        expectValid("coalesce flag 0 + flag 0 stays 0 (no sync invented)", c.takeRequest(), 2, 1080, 60, 8, 0);

        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        c.submitVideoRequest(2, 1080, 60, 8, SurfaceCapture.REQ_FLAG_REBUILD);
        c.submitVideoRequest(3, 0, 0, 50, 0);
        expectValid("coalesce 3 requests OR flags, newest settings", c.takeRequest(), 3, 0, 0, 50,
                SurfaceCapture.REQ_FLAG_SYNC | SurfaceCapture.REQ_FLAG_REBUILD);

        // Many requests: result is the last, flags OR of all.
        c = new FakeCapture();
        for (int i = 1; i <= 100; ++i) {
            c.submitVideoRequest(i, 240 + i, 1 + (i % 240), 1 + (i % 50), i == 40 ? SurfaceCapture.REQ_FLAG_SYNC : 0);
        }
        expectValid("coalesce 100 requests", c.takeRequest(), 100, 340, 101, 1, SurfaceCapture.REQ_FLAG_SYNC);

        // valid, then rejected: earlier valid settings are kept, but reqId/rejected come from the newer (ACK -1 for id 2).
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        c.submitVideoRequest(2, 1, 1, 1, 0); // invalid maxSize
        VideoRequest r = c.takeRequest();
        check("valid+rejected: present", r != null);
        if (r != null) {
            eq("valid+rejected: reqId is newest", 2, r.reqId);
            check("valid+rejected: rejected", r.rejected);
            check("valid+rejected: earlier settings kept", r.hasSettings);
            eq("valid+rejected: maxSize kept", 720, r.maxSize);
            eq("valid+rejected: fps kept", 30, r.fps);
            eq("valid+rejected: mbps kept", 4, r.mbps);
            eq("valid+rejected: earlier sync flag kept", SurfaceCapture.REQ_FLAG_SYNC, r.flags);
        }

        // rejected, then valid: the newer valid request clears the rejection.
        c = new FakeCapture();
        c.submitVideoRequest(1, 1, 1, 1, 0); // rejected
        c.submitVideoRequest(2, 1080, 60, 8, 0);
        expectValid("rejected+valid", c.takeRequest(), 2, 1080, 60, 8, 0);

        // rejected, rejected: stays a bare rejection with newest id.
        c = new FakeCapture();
        c.submitVideoRequest(1, 1, 1, 1, 0);
        c.submitVideoRequest(2, 720, 999, 4, 0);
        expectRejected("rejected+rejected", c.takeRequest(), 2);

        // valid, rejected, valid: newest valid wins, flags from the first still OR-ed.
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        c.submitVideoRequest(2, 720, 30, 99, 0);
        c.submitVideoRequest(3, 1280, 24, 6, 0);
        expectValid("valid+rejected+valid", c.takeRequest(), 3, 1280, 24, 6, SurfaceCapture.REQ_FLAG_SYNC);

        // Static merge(): null older returns newer itself; settings of newer win only when it has settings.
        VideoRequest a = new VideoRequest(1, true, false, 720, 30, 4, 1);
        VideoRequest b = new VideoRequest(2, true, false, 1080, 60, 8, 2);
        check("merge(null,x) == x", VideoRequest.merge(null, a) == a);
        expectValid("merge(a,b)", VideoRequest.merge(a, b), 2, 1080, 60, 8, 3);
        expectValid("merge(b,a) newest is a", VideoRequest.merge(b, a), 1, 720, 30, 4, 3);

        // takeRequest / putBackRequest.
        c = new FakeCapture();
        c.putBackRequest(a);
        check("putBack into empty: hasRequest", c.hasRequest());
        check("putBack into empty: same object back", c.takeRequest() == a);
        check("putBack into empty: cleared after take", !c.hasRequest());

        // Put back under a newer pending request: newer settings/id win, flags OR-ed.
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        VideoRequest taken = c.takeRequest();
        c.submitVideoRequest(2, 1080, 60, 8, 0); // arrived while the encoder was busy
        c.putBackRequest(taken);
        check("putBack under newer: hasRequest", c.hasRequest());
        expectValid("putBack under newer", c.takeRequest(), 2, 1080, 60, 8, SurfaceCapture.REQ_FLAG_SYNC);

        // Put back under a newer REJECTED request: older settings survive, rejection + newer id win.
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_REBUILD);
        taken = c.takeRequest();
        c.submitVideoRequest(2, 1, 1, 1, 0);
        c.putBackRequest(taken);
        r = c.takeRequest();
        check("putBack under rejected: present", r != null);
        if (r != null) {
            eq("putBack under rejected: reqId", 2, r.reqId);
            check("putBack under rejected: rejected", r.rejected);
            check("putBack under rejected: settings kept", r.hasSettings);
            eq("putBack under rejected: maxSize", 720, r.maxSize);
            eq("putBack under rejected: flags", SurfaceCapture.REQ_FLAG_REBUILD, r.flags);
        }

        // A duplicate of the taken (and put-back) request is still a duplicate.
        c = new FakeCapture();
        c.submitVideoRequest(8, 720, 30, 4, 0);
        taken = c.takeRequest();
        c.putBackRequest(taken);
        c.submitVideoRequest(8, 1080, 60, 8, 1);
        expectValid("duplicate after putBack ignored", c.takeRequest(), 8, 720, 30, 4, 0);

        // Submitting a type 20 request never invokes the invalidation listener (the encoder polls hasRequest()).
        c = new FakeCapture().attach();
        c.submitVideoRequest(1, 720, 30, 4, 1);
        c.submitVideoRequest(2, 1, 1, 1, 0);
        eq("type20 does not call listener", 0, c.invalidations);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 7. SurfaceCapture: type 21 sync-frame request is independent and coalesced
    // ------------------------------------------------------------------------------------------------------------------

    private static void testSyncFrameRequest() {
        FakeCapture c = new FakeCapture();
        check("sync: initially not requested", !c.consumeSyncFrameRequest());

        c.requestSyncFrame();
        check("sync: first consume true", c.consumeSyncFrameRequest());
        check("sync: second consume false (cleared)", !c.consumeSyncFrameRequest());

        for (int i = 0; i < 50; ++i) {
            c.requestSyncFrame();
        }
        check("sync: 50 requests coalesce -> consume true", c.consumeSyncFrameRequest());
        check("sync: ... and only once", !c.consumeSyncFrameRequest());

        // Independent from the type 20 machinery in both directions.
        c = new FakeCapture();
        c.requestSyncFrame();
        check("sync: type21 does not create a type20 request", !c.hasRequest() && c.takeRequest() == null);
        check("sync: flag still set after take of type20", c.consumeSyncFrameRequest());

        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, SurfaceCapture.REQ_FLAG_SYNC);
        check("sync: type20 SYNC flag does not set the type21 flag", !c.consumeSyncFrameRequest());
        VideoRequest r = c.takeRequest();
        check("sync: type20 SYNC flag stays in the request", r != null && (r.flags & SurfaceCapture.REQ_FLAG_SYNC) != 0);

        // Flag 0 means "no sync requested" and must stay 0 after the merge with nothing else.
        c = new FakeCapture();
        c.submitVideoRequest(1, 720, 30, 4, 0);
        r = c.takeRequest();
        check("sync: flags==0 has no SYNC bit", r != null && (r.flags & SurfaceCapture.REQ_FLAG_SYNC) == 0);
        check("sync: flags==0 does not set type21 flag", !c.consumeSyncFrameRequest());
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 8. SurfaceCapture: related pure helpers (max fps and legacy max size), still no hardware
    // ------------------------------------------------------------------------------------------------------------------

    private static void testMaxFpsAndMaxSize() {
        // requestMaxFps with launch value 60.
        FakeCapture c = new FakeCapture().attach();
        c.initMaxFps(60f);
        check("fps: 0 == launch -> no restart", !c.requestMaxFps(0));
        check("fps: -1 rejected", !c.requestMaxFps(-1));
        check("fps: 121 rejected", !c.requestMaxFps(121));
        eq("fps: rejections did not invalidate", 0, c.invalidations);
        check("fps: 30 accepted", c.requestMaxFps(30));
        check("fps: wanted 30", c.getWantedMaxFps() == 30f);
        eq("fps: one invalidation", 1, c.invalidations);
        check("fps: same value again -> no restart", !c.requestMaxFps(30));
        eq("fps: still one invalidation", 1, c.invalidations);
        check("fps: 0 restores launch value", c.requestMaxFps(0));
        check("fps: wanted back to 60", c.getWantedMaxFps() == 60f);
        check("fps: 120 accepted (limit)", c.requestMaxFps(120));
        check("fps: 1 accepted (limit)", c.requestMaxFps(1));
        eq("fps: invalidations counted", 4, c.invalidations);

        // Unlimited launch value (0), and no listener attached: must not throw.
        c = new FakeCapture();
        c.initMaxFps(0f);
        check("fps(unlimited): 0 -> no change", !c.requestMaxFps(0));
        check("fps(unlimited): 30 accepted without listener", c.requestMaxFps(30));
        check("fps(unlimited): 0 restores unlimited", c.requestMaxFps(0));
        check("fps(unlimited): wanted 0", c.getWantedMaxFps() == 0f);

        // Legacy requestMaxSize.
        c = new FakeCapture();
        c.initMaxSize(1920);
        eq("size: launch value", 1920, c.getCurrentMaxSize());
        check("size: 0 accepted", c.requestMaxSize(0));
        eq("size: current 0", 0, c.getCurrentMaxSize());
        eq("size: requestInvalidate called", 1, c.requestInvalidateCalls);
        check("size: 240 accepted (limit)", c.requestMaxSize(240));
        check("size: 4320 accepted (limit)", c.requestMaxSize(4320));
        eq("size: current 4320", 4320, c.getCurrentMaxSize());
        int callsBefore = c.setMaxSizeCalls;
        check("size: 239 rejected", !c.requestMaxSize(239));
        check("size: 4321 rejected", !c.requestMaxSize(4321));
        check("size: -1 rejected", !c.requestMaxSize(-1));
        eq("size: rejected values never reach setMaxSize()", callsBefore, c.setMaxSizeCalls);
        eq("size: current unchanged after rejections", 4320, c.getCurrentMaxSize());
        c.setMaxSizeResult = false;
        int invBefore = c.requestInvalidateCalls;
        check("size: capture refusing -> false", !c.requestMaxSize(1080));
        eq("size: current unchanged when capture refuses", 4320, c.getCurrentMaxSize());
        eq("size: no invalidate when capture refuses", invBefore, c.requestInvalidateCalls);
    }

    // ------------------------------------------------------------------------------------------------------------------
    // 9. End to end: bytes -> ControlMessageReader -> SurfaceCapture
    // ------------------------------------------------------------------------------------------------------------------

    private static void feed(FakeCapture c, ControlMessage m) {
        if (m.getType() == ControlMessage.TYPE_ADMIRRORING_VIDEO) {
            c.submitVideoRequest(m.getReqId(), m.getReqMaxSize(), m.getReqFps(), m.getReqMbps(), m.getReqFlags());
        } else if (m.getType() == ControlMessage.TYPE_ADMIRRORING_SYNC) {
            c.requestSyncFrame();
        }
    }

    private static void testEndToEnd() throws IOException {
        byte[] stream = cat(
                msg20(1, 720, 30, 4, 1),
                msg21(),
                msg20(2, 1080, 60, 8, 0),
                msgKey(0, 29, 0, 0),
                msg20(0, 1080, 60, 8, 0), // ignored by the capture (reqId 0), but fully consumed by the reader
                msg20(3, 9999, 60, 8, 0), // rejected
                msg21(),
                msg21());
        ControlMessageReader r = readerOf(stream);
        FakeCapture c = new FakeCapture();
        int keys = 0;
        int total = 0;
        while (true) {
            ControlMessage m;
            try {
                m = r.read();
            } catch (EOFException e) {
                break;
            }
            ++total;
            if (m.getType() == ControlMessage.TYPE_INJECT_KEYCODE) {
                ++keys;
            }
            feed(c, m);
        }
        eq("e2e: total messages", 8, total);
        eq("e2e: key events", 1, keys);
        VideoRequest req = c.takeRequest();
        check("e2e: request present", req != null);
        if (req != null) {
            eq("e2e: newest id is the rejected 3", 3, req.reqId);
            check("e2e: rejected", req.rejected);
            check("e2e: settings of id 2 kept", req.hasSettings);
            eq("e2e: maxSize from id 2", 1080, req.maxSize);
            eq("e2e: fps from id 2", 60, req.fps);
            eq("e2e: mbps from id 2", 8, req.mbps);
            eq("e2e: sync flag from id 1 kept", SurfaceCapture.REQ_FLAG_SYNC, req.flags);
        }
        check("e2e: sync frame coalesced", c.consumeSyncFrameRequest());
        check("e2e: sync frame consumed once", !c.consumeSyncFrameRequest());
    }

    // ------------------------------------------------------------------------------------------------------------------

    private interface Group {
        void run() throws Exception;
    }

    private static void run(String name, Group g) {
        int before = failures;
        try {
            g.run();
        } catch (Throwable t) {
            ++failures;
            System.out.println("FAIL: " + name + " threw " + t);
            t.printStackTrace(System.out);
        }
        System.out.println((failures == before ? "ok   " : "FAIL ") + name);
    }

    public static void main(String[] args) {
        run("reader type 20", new Group() {
            public void run() throws Exception {
                testReaderType20();
            }
        });
        run("reader type 21 + key", new Group() {
            public void run() throws Exception {
                testReaderType21();
            }
        });
        run("reader truncation / unknown type", new Group() {
            public void run() throws Exception {
                testReaderTruncation();
            }
        });
        run("capture validation / limits / flags", new Group() {
            public void run() {
                testRequestValidation();
            }
        });
        run("capture duplicates", new Group() {
            public void run() {
                testRequestDuplicates();
            }
        });
        run("capture coalescing / put-back", new Group() {
            public void run() {
                testRequestCoalescing();
            }
        });
        run("capture sync frame (type 21)", new Group() {
            public void run() {
                testSyncFrameRequest();
            }
        });
        run("capture max fps / legacy max size", new Group() {
            public void run() {
                testMaxFpsAndMaxSize();
            }
        });
        run("end to end bytes -> capture", new Group() {
            public void run() throws Exception {
                testEndToEnd();
            }
        });

        System.out.println(checks + " checks, " + failures + " failures");
        System.exit(failures == 0 ? 0 : 1);
    }
}
