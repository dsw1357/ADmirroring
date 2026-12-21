//! flow.dll - scrcpy 3.3.3 서버를 직접 구동하는 저지연 미러링 엔진 (Windows x64, std only).
//!
//! 스레드 구성 (세션당 1개, 단일 세션):
//!   - flow-session : adb push/reverse/shell 준비 -> accept -> 핸드셰이크 -> 비디오 소켓 읽기(pump)
//!   - flow-decode  : vid_open/vid_push/vid_close 전담 (UI 스레드 밖에서 디코드+렌더)
//!   - flow-control : 키/터치/전원 메시지 송신, 종료 시 눌린 키/터치 해제 + 화면 복구
//!   - flow-drain   : 컨트롤 소켓 수신 버퍼 비우기(서버 -> 클라이언트 메시지 폐기)
//!
//! 오류 코드 (flow_stats data[8], 첫 오류만 기록):
//!    0 없음            1 adb push 실패/타임아웃     2 리스너 bind 실패
//!    3 adb reverse 실패  4 서버(adb shell) 실행 실패  5 video 소켓 accept 타임아웃
//!    6 control accept 타임아웃  7 스트림 헤더 오류/타임아웃  8 video 소켓 종료/IO 오류
//!    9 vid_open 실패    10 디코드 연속 실패          11 패킷 프로토콜 위반
//!   12 내부 panic      13 서버 프로세스가 연결 전에 종료  14 control 소켓 쓰기 실패
//!   15 스레드 생성 실패
//!
//! flow_start 반환값: 0 시작됨, -1 널/비UTF8 인자, -2 adb/jar 경로 무효, -3 serial 무효,
//!   -4 숫자 인자 범위 오류, -5 사용 중(busy), -6 스레드 생성 실패, -7 hwnd 널, -99 내부 panic.
//! flow_touch/flow_key: 0 큐에 넣음, -1 세션 비활성, -2 인자 무효, -3 큐 가득(move 드롭 등).
//! flow_stats: 0 성공, -1 널 포인터, -2 len < 12.
//!
//! 비디오 코덱 매직 NAR3: 모든 비디오 패킷 헤더는 32바이트 BE(원본 20 + reqId u32, fpsLimit u16, targetMbps u16, result i32).
//! 컨트롤: type 18/19 유지, type 20(12바이트 flow_config), type 21(1바이트 자동 sync). flow_config/flow_options/flow_diag(0..=18) 참고.
//!
//! 상태: 오류로 끝난 세션은 flow_stop 이후에도 state=-1/error 코드를 유지하고, 다음 flow_start 때 초기화된다.

mod audio;
use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::{c_char, c_int, c_void, CStr};
use std::io::{self, Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicI64, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, OnceLock, TryLockError};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

// ---------------------------------------------------------------------------
// video.dll 브리지
// ---------------------------------------------------------------------------

mod vid {
    use std::ffi::{c_int, c_void};

    #[cfg(not(test))]
    mod ffi {
        use std::ffi::{c_int, c_uchar, c_void};

        #[link(name = "video")]
        extern "C" {
            pub fn vid_open(hwnd: *mut c_void, software: c_int) -> *mut c_void;
            pub fn vid_push(
                ctx: *mut c_void,
                bytes: *const c_uchar,
                size: c_int,
                pts: i64,
                present: c_int,
                w: *mut c_int,
                h: *mut c_int,
            ) -> c_int;
            pub fn vid_close(ctx: *mut c_void);
            pub fn vid_mode(ctx: *mut c_void) -> c_int;
        }
    }

    /// 테스트 빌드는 video.dll 없이 링크되도록 스텁을 사용한다.
    #[cfg(test)]
    mod ffi {
        use std::ffi::{c_int, c_uchar, c_void};

        pub unsafe fn vid_open(_hwnd: *mut c_void, _software: c_int) -> *mut c_void {
            1usize as *mut c_void
        }
        pub unsafe fn vid_push(
            _ctx: *mut c_void,
            _bytes: *const c_uchar,
            _size: c_int,
            _pts: i64,
            present: c_int,
            w: *mut c_int,
            h: *mut c_int,
        ) -> c_int {
            *w = 0;
            *h = 0;
            present
        }
        pub unsafe fn vid_close(_ctx: *mut c_void) {}
        pub unsafe fn vid_mode(_ctx: *mut c_void) -> c_int {
            2
        }
    }

    /// vid_open 컨텍스트 소유자. 생성한 스레드에서만 사용하고 Drop에서 vid_close 호출.
    pub struct Decoder {
        ctx: *mut c_void,
    }

    impl Decoder {
        pub fn open(hwnd: usize, software: bool) -> Option<Decoder> {
            let ctx = unsafe { ffi::vid_open(hwnd as *mut c_void, software as c_int) };
            if ctx.is_null() {
                None
            } else {
                Some(Decoder { ctx })
            }
        }

        /// (반환값, width, height). width/height는 디코드된 프레임이 있을 때만 > 0.
        pub fn push(&mut self, data: &[u8], pts: i64, present: bool) -> (i32, i32, i32) {
            let mut w: c_int = 0;
            let mut h: c_int = 0;
            let r = unsafe {
                ffi::vid_push(
                    self.ctx,
                    data.as_ptr(),
                    data.len() as c_int,
                    pts,
                    present as c_int,
                    &mut w,
                    &mut h,
                )
            };
            (r, w, h)
        }

        pub fn mode(&self) -> i32 {
            unsafe { ffi::vid_mode(self.ctx) }
        }
    }

    impl Drop for Decoder {
        fn drop(&mut self) {
            unsafe { ffi::vid_close(self.ctx) };
        }
    }
}

// ---------------------------------------------------------------------------
// 상수
// ---------------------------------------------------------------------------

const ERR_PUSH: i32 = 1;
const ERR_BIND: i32 = 2;
const ERR_REVERSE: i32 = 3;
const ERR_LAUNCH: i32 = 4;
const ERR_ACCEPT_VIDEO: i32 = 5;
const ERR_ACCEPT_CONTROL: i32 = 6;
const ERR_HANDSHAKE: i32 = 7;
const ERR_STREAM: i32 = 8;
const ERR_VID_OPEN: i32 = 9;
const ERR_DECODE: i32 = 10;
const ERR_PROTOCOL: i32 = 11;
const ERR_PANIC: i32 = 12;
const ERR_SERVER_EXIT: i32 = 13;
const ERR_CONTROL_IO: i32 = 14;
const ERR_THREAD: i32 = 15;

const SERVER_VERSION: &str = "3.3.3";
const CODEC_H264: u32 = 0x4e41_5233; // NAR3 (AVC + 타임스탬프 + 32바이트 패킷 헤더/요청 에코)
const STREAM_HEADER_LEN: usize = 64 + 12;
/// 비디오 패킷 헤더(BE): pts+flags 8, length 4, emitted_us 8, reqId u32, fpsLimit u16, targetMbps u16, result i32.
const VIDEO_HEADER_LEN: usize = 32;

/// 롤링 지연 윈도: 30초, 패킷당 1샘플, 상한 16384개(240fps*30s=7200 여유 포함).
const DELAY_WIN_MS: i64 = 30_000;
const DELAY_WIN_CAP: usize = 16_384;
/// P95용 정수 ms 히스토그램(0..=4095, 초과는 마지막 버킷). 정렬 없이 O(버킷) 스캔.
const DELAY_HIST: usize = 4096;
const P95_REFRESH_MS: i64 = 100;
/// 연속 지연 임계값(ms): 70, 120, 150(자동 복구), 250.
const RUN_TH: [i32; 4] = [70, 120, 150, 250];
/// 비디오 패킷 사이 간격이 이 값(ms)을 초과하거나 시계가 거꾸로 가면 연속 구간(streak)을 모두 끊는다.
/// 재개 직후 오래된 고지연 패킷 때문에 즉시 sync/강등이 일어나지 않게 한다(지연 윈도는 유지).
const RUN_GAP_RESET_MS: i64 = 500;
/// 자동 복구: 지연 >=150ms 가 이 시간 이상 지속되면 sync 요청.
const RECOVER_SUSTAIN_MS: i32 = 200;
const SYNC_MIN_GAP_MS: i64 = 2000;
/// sync 요청 이후 이 시간 동안 도착하는 검증된 IDR에서 큐를 비울 수 있다.
const RECOVER_ARM_MS: i64 = 2500;
/// 호스트 flow_config 직후에는 자동 sync를 보내지 않는다(서버 설정과 경합 방지).
const HOST_CFG_SETTLE_MS: i64 = 1000;
const HOST_CFG_HOLD_MS: i64 = 4000;
const MAX_PACKET: usize = 16 * 1024 * 1024;
const MAX_CONFIG: usize = 64 * 1024;
const MAX_DIM: u32 = 16384;

const VQ_MAX_PACKETS: usize = 6;
const VQ_MAX_BYTES: usize = 24 * 1024 * 1024;
/// 백로그가 있어도 이 간격 이상 표시가 없었다면 반드시 표시한다(디스플레이 굶김 방지).
const PRESENT_MAX_GAP: Duration = Duration::from_millis(40);
const DECODE_MAX_CONSECUTIVE_FAIL: u32 = 8;

const CTL_SOFT_MAX: usize = 256;
const CTL_HARD_MAX: usize = 1024;

const PUSH_TIMEOUT: Duration = Duration::from_secs(60);
const REVERSE_TIMEOUT: Duration = Duration::from_secs(15);
const ACCEPT_VIDEO_TIMEOUT: Duration = Duration::from_secs(20);
const ACCEPT_CONTROL_TIMEOUT: Duration = Duration::from_secs(10);
const HEADER_TIMEOUT: Duration = Duration::from_secs(10);
const POLL: Duration = Duration::from_millis(100);

// ---------------------------------------------------------------------------
// 전역 상태 (세션은 하나뿐이며 새 세션은 이전 스레드가 join 된 뒤에만 시작된다)
// ---------------------------------------------------------------------------

struct Stats {
    state: AtomicI32,
    width: AtomicI32,
    height: AtomicI32,
    received: AtomicI32,
    presented: AtomicI32,
    last_us: AtomicI32,
    mode: AtomicI32,
    skipped: AtomicI32,
    error: AtomicI32,
    delay_ms: AtomicI32,
    cost_us: AtomicI32,
    decoded: AtomicI32,
}

impl Stats {
    const fn new() -> Self {
        Stats {
            state: AtomicI32::new(0),
            width: AtomicI32::new(0),
            height: AtomicI32::new(0),
            received: AtomicI32::new(0),
            presented: AtomicI32::new(0),
            last_us: AtomicI32::new(0),
            mode: AtomicI32::new(0),
            skipped: AtomicI32::new(0),
            error: AtomicI32::new(0),
            delay_ms: AtomicI32::new(0),
            decoded: AtomicI32::new(0), cost_us: AtomicI32::new(0),
        }
    }

    fn reset(&self) {
        for a in [
            &self.state,
            &self.width,
            &self.height,
            &self.received,
            &self.presented,
            &self.last_us,
            &self.mode,
            &self.skipped,
            &self.error,
            &self.delay_ms, &self.cost_us, &self.decoded,
        ] {
            a.store(0, Ordering::SeqCst);
        }
    }

    fn snapshot(&self) -> [i32; 12] {
        let r = Ordering::Relaxed;
        [
            self.state.load(r),
            self.width.load(r),
            self.height.load(r),
            self.received.load(r),
            self.presented.load(r),
            self.last_us.load(r),
            self.mode.load(r),
            self.skipped.load(r),
            self.error.load(r),
            self.delay_ms.load(r),
            self.cost_us.load(r),self.decoded.load(r),
        ]
    }
}

static STATS: Stats = Stats::new();
static AUDIO: AtomicI32 = AtomicI32::new(0);
static DEVICE_MS: AtomicI32 = AtomicI32::new(0);
static LINK_MS: AtomicI32 = AtomicI32::new(0);
/// 시작 시 max_fps(0 = 무제한). 와이어 값 0(=시작값 복원)의 실효값 계산과 진단에 쓴다.
static FPS_LAUNCH: AtomicI32 = AtomicI32::new(0);
/// 마지막으로 큐에 넣은 FPS 요청의 실효값(0 = 무제한).
static FPS_REQ: AtomicI32 = AtomicI32::new(0);
/// 마지막으로 컨트롤 소켓에 실제 기록한 FPS 명령의 실효값. 서버의 적용 확인(ack)은 아니다.
static FPS_SENT: AtomicI32 = AtomicI32::new(0);

/// 단조 시계(ms). 프로세스 내 첫 호출 시점이 0.
fn now_ms() -> i64 {
    static EPOCH: OnceLock<Instant> = OnceLock::new();
    EPOCH.get_or_init(Instant::now).elapsed().as_millis() as i64
}

/// 비디오 패킷 헤더가 에코한 최신 요청 상태 + 롤링 지연 진단(패킷마다 갱신).
struct DiagStore {
    ack_id: AtomicI32,
    ack_fps: AtomicI32,
    ack_mbps: AtomicI32,
    ack_result: AtomicI32,
    p95: AtomicI32,
    max: AtomicI32,
    mean: AtomicI32,
    run70: AtomicI32,
    run120: AtomicI32,
    run250: AtomicI32,
    flushes: AtomicI32,
}

impl DiagStore {
    const fn new() -> Self {
        DiagStore {
            ack_id: AtomicI32::new(0),
            ack_fps: AtomicI32::new(0),
            ack_mbps: AtomicI32::new(0),
            ack_result: AtomicI32::new(0),
            p95: AtomicI32::new(0),
            max: AtomicI32::new(0),
            mean: AtomicI32::new(0),
            run70: AtomicI32::new(0),
            run120: AtomicI32::new(0),
            run250: AtomicI32::new(0),
            flushes: AtomicI32::new(0),
        }
    }

    fn reset(&self) {
        for a in [
            &self.ack_id, &self.ack_fps, &self.ack_mbps, &self.ack_result, &self.p95, &self.max,
            &self.mean, &self.run70, &self.run120, &self.run250, &self.flushes,
        ] {
            a.store(0, Ordering::Relaxed);
        }
    }
}

static DIAG: DiagStore = DiagStore::new();
/// 마지막 비디오 패킷 수신 시각(now_ms), 없으면 -1.
static LAST_PKT_MS: AtomicI64 = AtomicI64::new(-1);
/// 마지막으로 큐에 넣은 flow_config 요청 id(0 = 없음)와 그 시각(없으면 -1).
static FLOW_LAST_REQ: AtomicI32 = AtomicI32::new(0);
static FLOW_SUBMIT_MS: AtomicI64 = AtomicI64::new(-1);
/// flow_options: 다음 flow_start 에 반영(latest = 실험적 SurfaceTexture, automatic = 반응형 키프레임 복구).
static OPT_LATEST: AtomicBool = AtomicBool::new(false);
static OPT_AUTO: AtomicBool = AtomicBool::new(false);

/// 헤더 에코 게시. fps/mbps/result 를 먼저 쓰고 id 를 마지막에 Release 로 저장한다.
/// 독자는 id 를 Acquire 로 먼저 읽으면(flow_diag(5)) 부분적으로만 갱신된 ACK 를 보지 않는다.
fn publish_ack(d: &DiagStore, m: &VideoMeta) {
    let r = Ordering::Relaxed;
    d.ack_fps.store(m.fps_limit as i32, r);
    d.ack_mbps.store(m.mbps as i32, r);
    d.ack_result.store(m.result, r);
    d.ack_id.store(m.req_id, Ordering::Release);
}

/// (id, fps, mbps, result). id 를 Acquire 로 먼저 읽는다.
#[cfg(test)]
fn read_ack(d: &DiagStore) -> (i32, i32, i32, i32) {
    let id = d.ack_id.load(Ordering::Acquire);
    let r = Ordering::Relaxed;
    (id, d.ack_fps.load(r), d.ack_mbps.load(r), d.ack_result.load(r))
}

/// 마지막 패킷 이후 경과 ms. 패킷이 없었다면 i32::MAX.
fn packet_age_ms(now: i64, last: i64) -> i32 {
    if last < 0 {
        i32::MAX
    } else {
        (now - last).clamp(0, i32::MAX as i64) as i32
    }
}

/// 30초 윈도 값: 마지막 패킷이 윈도보다 오래됐으면 윈도가 비었으므로 0.
fn windowed(v: &AtomicI32) -> i32 {
    let age = packet_age_ms(now_ms(), LAST_PKT_MS.load(Ordering::Relaxed));
    if age as i64 >= DELAY_WIN_MS {
        0
    } else {
        v.load(Ordering::Relaxed)
    }
}

#[no_mangle]
pub extern "C" fn flow_diag(index:i32)->i32 {
    let r = Ordering::Relaxed;
    match index {
        0=>AUDIO.load(r),
        1=>DEVICE_MS.load(r),
        2=>LINK_MS.load(r),
        3=>FPS_REQ.load(r),
        4=>FPS_SENT.load(r),
        5=>DIAG.ack_id.load(Ordering::Acquire), // publish_ack 의 Release 저장과 짝: 이후 6..8 은 같은 요청 이상
        6=>DIAG.ack_fps.load(r),
        7=>DIAG.ack_mbps.load(r),
        8=>DIAG.ack_result.load(r),
        9=>VQ.depth(),
        10=>VQ.oldest_wait_ms(Instant::now()),
        11=>windowed(&DIAG.p95),
        12=>DIAG.flushes.load(r),
        13=>DIAG.run70.load(r),
        14=>DIAG.run120.load(r),
        15=>windowed(&DIAG.max),
        16=>packet_age_ms(now_ms(), LAST_PKT_MS.load(r)),
        17=>DIAG.run250.load(r),
        18=>windowed(&DIAG.mean),
        _=>-1,
    }
}

/// 다음 flow_start 직전에 호출. latest != 0: 서버 latest_frame=true(실험적), automatic != 0: 반응형 키프레임 복구.
#[no_mangle]
pub extern "C" fn flow_options(latest: c_int, automatic: c_int) {
    OPT_LATEST.store(latest != 0, Ordering::Relaxed);
    OPT_AUTO.store(automatic != 0, Ordering::Relaxed);
}

/// 비디오 설정 요청(type 20). req 1..=i32::MAX, size 0|240..=4320, fps 0..=240, mbps 1..=50,
/// flags bit0 = sync 프레임, bit1 = 비디오 재빌드 1회(폴백). 반환: 0 큐에 넣음, -1 세션 비활성, -2 범위 오류, -3 큐 가득.
/// 대기 중인 이전 요청은 최신 요청으로 합쳐지며 flags 는 OR 된다.
#[no_mangle]
pub extern "C" fn flow_config(req: c_int, size: c_int, fps: c_int, mbps: c_int, flags: c_int) -> c_int {
    let m = match make_flow_config(req, size, fps, mbps, flags) {
        Ok(m) => m,
        Err(e) => return e,
    };
    let r = ctl_submit(m);
    if r == 0 {
        FLOW_SUBMIT_MS.store(now_ms(), Ordering::Relaxed);
        FLOW_LAST_REQ.store(req, Ordering::Relaxed);
        FPS_REQ.store(fps, Ordering::Relaxed);
    }
    r
}
/// 동적 캡처/인코더 max-FPS 변경. fps 0 = 시작 시 max_fps 복원, 1..=120 = 지정값.
/// 반환: 0 큐에 넣음, -1 세션 비활성, -2 범위 오류, -3 큐 가득.
/// 대기 중인 이전 FPS 요청이 있으면 덮어써서(최신값만 유지) 빠른 연속 변경이 합쳐진다.
#[no_mangle]
pub extern "C" fn flow_capture_fps(fps:i32)->i32 {
    let m=match make_capture_fps(fps){Ok(m)=>m,Err(e)=>return e};
    let r=ctl_submit(m);
    if r==0 {FPS_REQ.store(effective_fps(fps as u16,FPS_LAUNCH.load(Ordering::Relaxed)),Ordering::Relaxed);}
    r
}
#[no_mangle]
pub extern "C" fn flow_resize(size:i32)->i32 {
    if size!=0 && !(240..=4320).contains(&size){return -2;}
    ctl_submit(Ctl::Resize(size as u16))
}
static STOP: AtomicBool = AtomicBool::new(false);
static CTL_OPEN: AtomicBool = AtomicBool::new(false);
static SESSION: Mutex<Option<JoinHandle<()>>> = Mutex::new(None);
static VIDEO_SOCK: Mutex<Option<TcpStream>> = Mutex::new(None);
static VQ: VideoQueue = VideoQueue::new();
static CTL: CtlQueue = CtlQueue::new();

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

fn wake_all() {
    VQ.not_empty.notify_all();
    VQ.not_full.notify_all();
    CTL.cv.notify_all();
}

/// 모든 스레드에 종료를 알린다. 비디오 소켓은 shutdown 하여 블로킹 read를 즉시 깨운다.
/// 컨트롤 소켓은 컨트롤 스레드가 해제 메시지를 보낸 뒤 직접 닫는다.
fn signal_stop() {
    STOP.store(true, Ordering::SeqCst);
    CTL_OPEN.store(false, Ordering::SeqCst);
    wake_all();
    if let Some(s) = lock(&VIDEO_SOCK).as_ref() {
        let _ = s.shutdown(Shutdown::Both);
    }
}

/// 첫 번째 종료 사유만 인정한다(사용자 stop 이후의 정리 중 오류는 무시).
fn fail(code: i32) {
    if STOP
        .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
        .is_ok()
    {
        STATS.error.store(code, Ordering::SeqCst);
        STATS.state.store(-1, Ordering::SeqCst);
        signal_stop();
    }
}

#[cfg(windows)]
fn boost_priority() {
    extern "system" {
        fn GetCurrentThread() -> isize;
        fn SetThreadPriority(h: isize, p: i32) -> i32;
    }
    // THREAD_PRIORITY_ABOVE_NORMAL
    unsafe {
        SetThreadPriority(GetCurrentThread(), 1);
    }
}

#[cfg(not(windows))]
fn boost_priority() {}

fn spawn_named<F: FnOnce() + Send + 'static>(name: &str, f: F) -> Option<JoinHandle<()>> {
    thread::Builder::new().name(name.to_string()).spawn(f).ok()
}

// ---------------------------------------------------------------------------
// 프로토콜 파싱
// ---------------------------------------------------------------------------

#[derive(Debug, PartialEq)]
struct StreamHeader {
    name: String,
    width: u32,
    height: u32,
}

fn be32(b: &[u8]) -> u32 {
    u32::from_be_bytes([b[0], b[1], b[2], b[3]])
}

/// 64바이트 장치 이름 + codec id(4) + width(4) + height(4), 모두 BE.
fn parse_stream_header(b: &[u8; STREAM_HEADER_LEN]) -> Option<StreamHeader> {
    let name_end = b[..64].iter().position(|&c| c == 0).unwrap_or(64);
    let name = String::from_utf8_lossy(&b[..name_end]).into_owned();
    let codec = be32(&b[64..68]);
    let width = be32(&b[68..72]);
    let height = be32(&b[72..76]);
    if codec != CODEC_H264 || width == 0 || height == 0 || width > MAX_DIM || height > MAX_DIM {
        return None;
    }
    Some(StreamHeader { name, width, height })
}

#[derive(Debug, PartialEq)]
struct PacketHeader {
    pts: i64,
    config: bool,
    key: bool,
    size: usize,
}

/// 12바이트: u64 BE (bit63 config, bit62 key, 하위 62비트 PTS us) + u32 BE 길이.
fn parse_packet_header(b: &[u8; 12]) -> Option<PacketHeader> {
    let v = u64::from_be_bytes([b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7]]);
    let size = be32(&b[8..12]) as usize;
    if size > MAX_PACKET {
        return None;
    }
    Some(PacketHeader {
        pts: (v & ((1u64 << 62) - 1)) as i64,
        config: v >> 63 != 0,
        key: (v >> 62) & 1 != 0,
        size,
    })
}

#[derive(Default)]
struct Packet {
    emitted:i64,
    data: Vec<u8>,
    pts: i64,
    /// 헤더의 key 플래그.
    key: bool,
    /// 현재 유효한(SPS+PPS 확인된) 캐시 config. 복구 시 IDR 앞에 붙인다.
    cfg: Option<Arc<Vec<u8>>>,
    /// 큐 적재 시각(대기 시간 진단용).
    t_enq: Option<Instant>,
}

/// 패킷 헤더 확장 필드(서버가 에코하는 최신 요청 상태).
#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct VideoMeta {
    req_id: i32,
    fps_limit: u16,
    mbps: u16,
    result: i32,
}

#[derive(Debug, PartialEq)]
struct VideoHeader {
    pkt: PacketHeader,
    emitted: i64,
    meta: VideoMeta,
}

/// 32바이트 BE 헤더. reqId 는 i32::MAX 이하, result 는 -2..=1, emitted 는 0..=i64::MAX/4.
fn parse_video_header(b: &[u8; VIDEO_HEADER_LEN]) -> Option<VideoHeader> {
    let h12: &[u8; 12] = (&b[0..12]).try_into().ok()?;
    let pkt = parse_packet_header(h12)?;
    let emitted = i64::from_be_bytes([b[12], b[13], b[14], b[15], b[16], b[17], b[18], b[19]]);
    if !(0..=i64::MAX / 4).contains(&emitted) {
        return None;
    }
    let req = be32(&b[20..24]);
    if req > i32::MAX as u32 {
        return None;
    }
    let result = i32::from_be_bytes([b[28], b[29], b[30], b[31]]);
    if !(-2..=1).contains(&result) {
        return None;
    }
    Some(VideoHeader {
        pkt,
        emitted,
        meta: VideoMeta {
            req_id: req as i32,
            fps_limit: u16::from_be_bytes([b[24], b[25]]),
            mbps: u16::from_be_bytes([b[26], b[27]]),
            result,
        },
    })
}

#[allow(dead_code)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct NalScan {
    sps: bool,
    pps: bool,
    idr: bool,
    /// 첫 VCL(slice) NAL(type 1..=5)을 만났는지. 만나면 스캔을 멈춘다.
    slice: bool,
}

/// Annex-B(00 00 01 / 00 00 00 01) NAL 타입 스캔. 첫 slice NAL 에서 중단하므로 대형 IDR 도 싸다.
fn scan_nals(d: &[u8]) -> NalScan {
    let mut s = NalScan::default();
    let n = d.len();
    let mut i = 0;
    while i + 3 < n {
        let c = d[i + 2];
        if c > 1 {
            i += 3;
            continue;
        }
        if c == 1 && d[i] == 0 && d[i + 1] == 0 {
            match d[i + 3] & 0x1f {
                7 => s.sps = true,
                8 => s.pps = true,
                5 => {
                    s.idr = true;
                    s.slice = true;
                    return s;
                }
                1..=4 => {
                    s.slice = true;
                    return s;
                }
                _ => {}
            }
            i += 4;
        } else {
            i += 1;
        }
    }
    s
}

/// 독립 디코드 가능한 실제 IDR 인지 확인한다(key 플래그 + Annex-B IDR NAL).
/// IDR 자신이 SPS+PPS 를 인라인으로 가지면 캐시 config 없이도 true(데이터 불변).
/// 인라인 SPS/PPS 가 없으면 검증된 캐시 config 가 있을 때만 앞에 붙이고 true, 없으면 false.
/// false 면 패킷은 변경되지 않는다.
fn prepare_recovery_idr(p: &mut Packet) -> bool {
    if !p.key || p.data.is_empty() {
        return false;
    }
    let s = scan_nals(&p.data);
    if !s.idr {
        return false;
    }
    if s.sps && s.pps {
        return true;
    }
    let cfg = match p.cfg.as_ref() {
        Some(c) => Arc::clone(c),
        None => return false,
    };
    let mut v = Vec::with_capacity(cfg.len() + p.data.len());
    v.extend_from_slice(&cfg);
    v.extend_from_slice(&p.data);
    p.data = v;
    true
}

#[derive(Debug, PartialEq)]
enum ReadErr {
    Stop,
    Timeout,
    Eof,
    Io,
}

/// 소켓 read 타임아웃(WouldBlock/TimedOut)을 stop 플래그 폴링 주기로 사용한다.
/// 유휴 화면(패킷 없음)은 정상이므로 deadline=None이면 무기한 대기.
fn read_full<R: Read>(
    r: &mut R,
    buf: &mut [u8],
    deadline: Option<Instant>,
    stop: &AtomicBool,
) -> Result<(), ReadErr> {
    let mut off = 0;
    while off < buf.len() {
        if stop.load(Ordering::SeqCst) {
            return Err(ReadErr::Stop);
        }
        if let Some(d) = deadline {
            if Instant::now() >= d {
                return Err(ReadErr::Timeout);
            }
        }
        match r.read(&mut buf[off..]) {
            Ok(0) => return Err(ReadErr::Eof),
            Ok(n) => off += n,
            Err(e) => match e.kind() {
                io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut | io::ErrorKind::Interrupted => {}
                _ => return Err(ReadErr::Io),
            },
        }
    }
    Ok(())
}

/// Err(0) = 정상 중단, 그 외는 오류 코드.
fn read_part<R: Read>(r: &mut R, buf: &mut [u8], stop: &AtomicBool) -> Result<(), i32> {
    match read_full(r, buf, None, stop) {
        Ok(()) => Ok(()),
        Err(ReadErr::Stop) => Err(0),
        Err(_) => Err(if stop.load(Ordering::SeqCst) { 0 } else { ERR_STREAM }),
    }
}

/// 패킷 스트림을 읽어 sink로 전달한다. config 패킷은 보관했다가 다음 미디어 패킷 앞에 붙인다.
/// sink가 false를 반환하면(중단) Err(0). 테스트 전용 래퍼.
#[cfg(test)]
fn pump<R: Read>(
    r: &mut R,
    stop: &AtomicBool,
    sink: &mut dyn FnMut(Packet) -> bool,
) -> Result<(), i32> {
    pump_meta(r, stop, &mut |_m: &VideoMeta| {}, sink)
}

/// pump + 모든 패킷(config/빈 패킷 포함)의 헤더 에코(VideoMeta)를 on_meta 로 전달한다.
/// 유효한 SPS+PPS config 는 현재 config 로 캐시되어 각 Packet.cfg 에 공유된다.
fn pump_meta<R: Read>(
    r: &mut R,
    stop: &AtomicBool,
    on_meta: &mut dyn FnMut(&VideoMeta),
    sink: &mut dyn FnMut(Packet) -> bool,
) -> Result<(), i32> {
    let mut cfg: Vec<u8> = Vec::new();
    let mut active: Option<Arc<Vec<u8>>> = None;
    loop {
        let mut hb = [0u8; VIDEO_HEADER_LEN];
        read_part(r, &mut hb, stop)?;
        let vh = parse_video_header(&hb).ok_or(ERR_PROTOCOL)?;
        on_meta(&vh.meta);
        let h = vh.pkt;
        let emitted = vh.emitted;
        if h.size == 0 {
            continue;
        }
        if h.config {
            if h.size > MAX_CONFIG {
                return Err(ERR_PROTOCOL);
            }
            cfg.clear();
            cfg.resize(h.size, 0);
            read_part(r, &mut cfg, stop)?;
            let s = scan_nals(&cfg);
            active = if s.sps && s.pps { Some(Arc::new(cfg.clone())) } else { None };
            continue;
        }
        let off = cfg.len();
        let mut data = Vec::with_capacity(off + h.size);
        data.extend_from_slice(&cfg);
        data.resize(off + h.size, 0);
        read_part(r, &mut data[off..], stop)?;
        cfg.clear();
        if !sink(Packet { data, pts: h.pts, emitted, key: h.key, cfg: active.clone(), t_enq: None }) {
            return Err(0);
        }
    }
}

/// PTS와 도착 시각의 차이(arrival - pts)가 관측된 최소값 대비 얼마나 늘었는지(ms).
struct DelayTracker {
    min: Option<i64>,
}

impl DelayTracker {
    fn new() -> Self {
        DelayTracker { min: None }
    }

    fn update(&mut self, arrival_us: i64, pts_us: i64) -> i32 {
        let d = arrival_us - pts_us;
        let m = match self.min {
            Some(m) if m <= d => m,
            _ => {
                self.min = Some(d);
                d
            }
        };
        ((d - m) / 1000).clamp(0, i32::MAX as i64) as i32
    }
}

fn hist_bucket(d: i32) -> usize {
    (d.max(0) as usize).min(DELAY_HIST - 1)
}

/// 최근 30초 상대 지연 샘플(패킷당 1개)의 유한 윈도.
/// 합계/히스토그램/단조 max 큐를 증분 갱신하므로 프레임마다 재정렬하지 않는다.
struct DelayWindow {
    ring: VecDeque<(i64, i32)>,
    /// ring 맨 앞 샘플의 일련번호.
    base_seq: u64,
    /// 슬라이딩 윈도 최대값용 단조 감소 큐 (일련번호, 값).
    maxq: VecDeque<(u64, i32)>,
    hist: Vec<u32>,
    sum: i64,
}

impl DelayWindow {
    fn new() -> Self {
        DelayWindow {
            ring: VecDeque::with_capacity(1024),
            base_seq: 0,
            maxq: VecDeque::with_capacity(64),
            hist: vec![0; DELAY_HIST],
            sum: 0,
        }
    }

    fn evict_front(&mut self) {
        if let Some((_, d)) = self.ring.pop_front() {
            self.sum -= d as i64;
            self.hist[hist_bucket(d)] -= 1;
            if self.maxq.front().map_or(false, |&(s, _)| s == self.base_seq) {
                self.maxq.pop_front();
            }
            self.base_seq += 1;
        }
    }

    /// now_ms 기준 30초보다 오래된 샘플 제거.
    fn expire(&mut self, now: i64) {
        while let Some(&(t, _)) = self.ring.front() {
            if now - t >= DELAY_WIN_MS {
                self.evict_front();
            } else {
                break;
            }
        }
    }

    fn push(&mut self, now: i64, d: i32) {
        let d = d.max(0);
        self.expire(now);
        if self.ring.len() >= DELAY_WIN_CAP {
            self.evict_front();
        }
        let seq = self.base_seq + self.ring.len() as u64;
        while self.maxq.back().map_or(false, |&(_, v)| v <= d) {
            self.maxq.pop_back();
        }
        self.maxq.push_back((seq, d));
        self.ring.push_back((now, d));
        self.sum += d as i64;
        self.hist[hist_bucket(d)] += 1;
    }

    #[cfg(test)]
    fn len(&self) -> usize {
        self.ring.len()
    }

    fn max(&self) -> i32 {
        self.maxq.front().map_or(0, |&(_, v)| v)
    }

    fn mean(&self) -> i32 {
        if self.ring.is_empty() {
            0
        } else {
            (self.sum / self.ring.len() as i64) as i32
        }
    }

    /// nearest-rank P95 (정수 ms, 4095 상한 버킷). 히스토그램 스캔이라 정렬이 없다.
    fn p95(&self) -> i32 {
        let n = self.ring.len() as u64;
        if n == 0 {
            return 0;
        }
        let rank = (n * 95 + 99) / 100;
        let mut acc = 0u64;
        for (i, &c) in self.hist.iter().enumerate() {
            acc += c as u64;
            if acc >= rank {
                return i as i32;
            }
        }
        (DELAY_HIST - 1) as i32
    }
}

/// 임계값별 "연속으로 >= 임계값" 구간의 시작 시각.
struct RunTracker {
    since: [Option<i64>; 4],
    /// 마지막 샘플 시각. 간격 > RUN_GAP_RESET_MS 이거나 시간 역행이면 streak 를 끊는다.
    last: Option<i64>,
}

impl RunTracker {
    fn new() -> Self {
        RunTracker { since: [None; 4], last: None }
    }

    fn update(&mut self, now: i64, d: i32) {
        if let Some(l) = self.last {
            if now < l || now.saturating_sub(l) > RUN_GAP_RESET_MS {
                self.since = [None; 4];
            }
        }
        self.last = Some(now);
        for (i, th) in RUN_TH.iter().enumerate() {
            if d >= *th {
                if self.since[i].is_none() {
                    self.since[i] = Some(now);
                }
            } else {
                self.since[i] = None;
            }
        }
    }

    fn dur(&self, i: usize, now: i64) -> i32 {
        self.since[i].map_or(0, |s| (now - s).clamp(0, i32::MAX as i64) as i32)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct DelaySnap {
    p95: i32,
    max: i32,
    mean: i32,
    run70: i32,
    run120: i32,
    run150: i32,
    run250: i32,
}

/// 윈도 + 연속 구간 추적 + P95 캐시(P95_REFRESH_MS 마다 재계산).
struct DelayMonitor {
    win: DelayWindow,
    runs: RunTracker,
    p95: i32,
    p95_at: Option<i64>,
}

impl DelayMonitor {
    fn new() -> Self {
        DelayMonitor { win: DelayWindow::new(), runs: RunTracker::new(), p95: 0, p95_at: None }
    }

    fn sample(&mut self, now: i64, d: i32) -> DelaySnap {
        self.win.push(now, d);
        self.runs.update(now, d);
        if self.p95_at.map_or(true, |t| now < t || now - t >= P95_REFRESH_MS) {
            self.p95 = self.win.p95();
            self.p95_at = Some(now);
        }
        DelaySnap {
            p95: self.p95,
            max: self.win.max(),
            mean: self.win.mean(),
            run70: self.runs.dur(0, now),
            run120: self.runs.dur(1, now),
            run150: self.runs.dur(2, now),
            run250: self.runs.dur(3, now),
        }
    }
}

fn publish_delay(s: &DelaySnap) {
    let r = Ordering::Relaxed;
    DIAG.p95.store(s.p95, r);
    DIAG.max.store(s.max, r);
    DIAG.mean.store(s.mean, r);
    DIAG.run70.store(s.run70, r);
    DIAG.run120.store(s.run120, r);
    DIAG.run250.store(s.run250, r);
}

/// 호스트 flow_config 가 서버에 적용되는 중인지: 제출 직후 SETTLE 동안, 또는 ack 가 아직 최신 id 와
/// 다르면 HOLD 까지. 이때는 자동 sync 를 보내지 않는다(설정 경합 방지).
fn host_cfg_busy(last_req: i32, ack_id: i32, submit_ms: i64, now: i64) -> bool {
    if last_req == 0 || submit_ms < 0 {
        return false;
    }
    let el = now - submit_ms;
    el < HOST_CFG_SETTLE_MS || (ack_id != last_req && el < HOST_CFG_HOLD_MS)
}

/// 반응형 키프레임 복구 판단(순수 상태기계, 대기/busy-wait 없음: 패킷 도착 시에만 평가).
struct Recovery {
    enabled: bool,
    last_sync: Option<i64>,
    armed_until: i64,
}

impl Recovery {
    fn new(enabled: bool) -> Self {
        Recovery { enabled, last_sync: None, armed_until: i64::MIN }
    }

    /// 지연 >=150ms 가 RECOVER_SUSTAIN_MS 이상 지속되고 마지막 sync 로부터 2초 이상 지났으며
    /// 호스트 설정이 진행 중이 아니면 true(= type 21 요청 필요).
    fn want_sync(&mut self, now: i64, run150: i32, host_busy: bool) -> bool {
        if !self.enabled || host_busy || run150 < RECOVER_SUSTAIN_MS {
            return false;
        }
        if self.last_sync.map_or(false, |t| now - t < SYNC_MIN_GAP_MS) {
            return false;
        }
        self.last_sync = Some(now);
        self.armed_until = now + RECOVER_ARM_MS;
        true
    }

    /// 검증된 IDR 에서 큐를 비워도 되는 상황: sync 요청 직후 또는 지연이 여전히 지속 중.
    fn flush_allowed(&self, now: i64, run150: i32) -> bool {
        self.enabled && (now < self.armed_until || run150 >= RECOVER_SUSTAIN_MS)
    }
}

// ---------------------------------------------------------------------------
// 비디오 큐 (패킷 수/바이트 모두 상한, 가득 차면 읽기 측이 대기 -> TCP 역압)
// ---------------------------------------------------------------------------

struct VqInner {
    q: VecDeque<Packet>,
    bytes: usize,
}

struct VideoQueue {
    inner: Mutex<VqInner>,
    not_empty: Condvar,
    not_full: Condvar,
}

impl VideoQueue {
    const fn new() -> Self {
        VideoQueue {
            inner: Mutex::new(VqInner { q: VecDeque::new(), bytes: 0 }),
            not_empty: Condvar::new(),
            not_full: Condvar::new(),
        }
    }

    /// 공간이 생길 때까지 대기. stop이면 false.
    fn push(&self, mut p: Packet, stop: &AtomicBool) -> bool {
        let mut g = lock(&self.inner);
        loop {
            if stop.load(Ordering::SeqCst) {
                return false;
            }
            if g.q.len() < VQ_MAX_PACKETS && (g.q.is_empty() || g.bytes + p.data.len() <= VQ_MAX_BYTES) {
                break;
            }
            g = self
                .not_full
                .wait_timeout(g, POLL)
                .unwrap_or_else(|e| e.into_inner())
                .0;
        }
        p.t_enq = Some(Instant::now());
        g.bytes += p.data.len();
        g.q.push_back(p);
        drop(g);
        self.not_empty.notify_one();
        true
    }

    /// 복구 전용: 검증된 IDR(독립 디코드 가능, SPS/PPS 포함)을 대기 없이 넣으면서 더 오래된 대기 패킷을
    /// 모두 버린다. 가득 찬 백로그에서도 블로킹하지 않는다(데드락 없음). stop 이면 None, 아니면 버린 개수.
    fn push_flush(&self, mut p: Packet, stop: &AtomicBool) -> Option<usize> {
        let mut g = lock(&self.inner);
        if stop.load(Ordering::SeqCst) {
            return None;
        }
        p.t_enq = Some(Instant::now());
        let dropped = g.q.len();
        g.q.clear();
        g.bytes = p.data.len();
        g.q.push_back(p);
        drop(g);
        self.not_empty.notify_one();
        self.not_full.notify_all();
        Some(dropped)
    }

    /// 압축(디코드 전) 큐 깊이.
    fn depth(&self) -> i32 {
        lock(&self.inner).q.len().min(i32::MAX as usize) as i32
    }

    /// 가장 오래 기다린 패킷의 대기 ms (없으면 0).
    fn oldest_wait_ms(&self, now: Instant) -> i32 {
        let g = lock(&self.inner);
        g.q.front()
            .and_then(|p| p.t_enq)
            .map_or(0, |t| now.saturating_duration_since(t).as_millis().min(i32::MAX as u128) as i32)
    }

    /// (패킷, 꺼낸 뒤 남은 개수). stop이면 None.
    fn pop(&self, stop: &AtomicBool) -> Option<(Packet, usize)> {
        let mut g = lock(&self.inner);
        loop {
            if stop.load(Ordering::SeqCst) {
                return None;
            }
            if let Some(p) = g.q.pop_front() {
                g.bytes -= p.data.len();
                let remaining = g.q.len();
                drop(g);
                self.not_full.notify_one();
                return Some((p, remaining));
            }
            g = self
                .not_empty
                .wait_timeout(g, POLL)
                .unwrap_or_else(|e| e.into_inner())
                .0;
        }
    }

    fn clear(&self) {
        let mut g = lock(&self.inner);
        g.q.clear();
        g.bytes = 0;
    }
}

/// 디코드는 절대 건너뛰지 않는다. 백로그가 있을 때만 표시를 건너뛰되, 마지막 표시 후
/// PRESENT_MAX_GAP 이상 지나면 강제로 표시하고, 큐가 비는 마지막 패킷은 항상 표시한다.
fn decide_present(remaining: usize, since_last: Option<Duration>) -> bool {
    remaining == 0 || since_last.map_or(true, |d| d >= PRESENT_MAX_GAP)
}

// 창 크기만 바뀐 경우에는 마지막 프레임을 재사용한다. 영상 통계와 분리한다.
#[no_mangle]
pub extern "C" fn flow_redraw() {
    if STATS.state.load(Ordering::Relaxed)!=2 || STOP.load(Ordering::Relaxed) { return; }
    let mut g=lock(&VQ.inner);
    if g.q.is_empty() {
        g.q.push_back(Packet{data:Vec::new(), pts:0,emitted:0, ..Packet::default()});
        VQ.not_empty.notify_one();
    }
}

fn decode_thread(hwnd: usize, software: bool) {
    match catch_unwind(AssertUnwindSafe(|| decode_loop(hwnd, software))) {
        Ok(Ok(())) => {}
        Ok(Err(c)) => fail(c),
        Err(_) => fail(ERR_PANIC),
    }
}

fn decode_loop(hwnd: usize, software: bool) -> Result<(), i32> {
    boost_priority();
    let mut dec = vid::Decoder::open(hwnd, software).ok_or(ERR_VID_OPEN)?;
    STATS.mode.store(dec.mode(), Ordering::Relaxed);
    let _ = STATS
        .state
        .compare_exchange(1, 2, Ordering::SeqCst, Ordering::SeqCst);

    let mut last_present: Option<Instant> = None;
    let mut bad = 0u32;
    while let Some((pkt, remaining)) = VQ.pop(&STOP) {
        if pkt.data.is_empty() {if remaining==0 {let _ = dec.push(&[],0,true);} continue;}
        let present = decide_present(remaining, last_present.map(|t| t.elapsed()));
        let t0 = Instant::now();
        let (r, w, h) = dec.push(&pkt.data, pkt.pts, present);
        let us = t0.elapsed().as_micros().min(i32::MAX as u128) as i32;
        STATS.last_us.store(us, Ordering::Relaxed);
        STATS.cost_us.fetch_add(us,Ordering::Relaxed);
        STATS.decoded.fetch_add(1,Ordering::Relaxed);
        STATS.mode.store(dec.mode(), Ordering::Relaxed);
        if w > 0 && h > 0 {
            STATS.width.store(w, Ordering::Relaxed);
            STATS.height.store(h, Ordering::Relaxed);
        }
        if r < 0 {
            bad += 1;
            if bad >= DECODE_MAX_CONSECUTIVE_FAIL {
                return Err(ERR_DECODE);
            }
            continue;
        }
        bad = 0;
        if r==1 {
            last_present = Some(Instant::now());
        } else {
            STATS.skipped.fetch_add(1, Ordering::Relaxed);
        }
        if r == 1 {
            STATS.presented.fetch_add(1, Ordering::Relaxed);
        }
    }
    Ok(())
}

// ---------------------------------------------------------------------------
// 컨트롤 메시지
// ---------------------------------------------------------------------------

#[derive(Clone, Copy, Debug, PartialEq)]
enum Ctl {
    Key { action: u8, code: u32, meta: u32 },
    Touch { action: u8, id: u64, x: u32, y: u32, w: u16, h: u16 },
    Tap { id: u64, x: u32, y: u32, w: u16, h: u16 },
    MacroTouch { action:u8,id:u64,x:u32,y:u32,w:u16,h:u16 },
    ReleaseMacro(u64),
    Power(bool),
    Resize(u16),
    /// 서버 type 19: u16 BE fps (0 = 시작값 복원).
    CaptureFps(u16),
    /// 서버 type 20 (12바이트): reqId u32, maxSize u16, fps u16, Mbps u16, flags u8 (bit0 sync, bit1 재빌드 1회).
    Flow { req: u32, size: u16, fps: u16, mbps: u16, flags: u8 },
    /// 서버 type 21 (1바이트, 파라미터 없음): 엔진 자동 복구용 sync 프레임 요청. type 20 과 독립.
    Sync,
}

const FPS_MAX: i32 = 120;

fn make_flow_config(req: i32, size: i32, fps: i32, mbps: i32, flags: i32) -> Result<Ctl, i32> {
    if req < 1
        || !(size == 0 || (240..=4320).contains(&size))
        || !(0..=240).contains(&fps)
        || !(1..=50).contains(&mbps)
        || !(0..=3).contains(&flags)
    {
        return Err(-2);
    }
    Ok(Ctl::Flow { req: req as u32, size: size as u16, fps: fps as u16, mbps: mbps as u16, flags: flags as u8 })
}

fn encode_flow(req: u32, size: u16, fps: u16, mbps: u16, flags: u8) -> [u8; 12] {
    let mut b = [0u8; 12];
    b[0] = 20;
    b[1..5].copy_from_slice(&req.to_be_bytes());
    b[5..7].copy_from_slice(&size.to_be_bytes());
    b[7..9].copy_from_slice(&fps.to_be_bytes());
    b[9..11].copy_from_slice(&mbps.to_be_bytes());
    b[11] = flags;
    b
}

/// 와이어 값 -> 서버가 적용하게 될 실효 FPS (0 = 시작값 복원, 시작값 0은 무제한).
fn effective_fps(wire: u16, launch: i32) -> i32 {
    if wire == 0 { launch } else { wire as i32 }
}

fn make_capture_fps(fps: i32) -> Result<Ctl, i32> {
    if !(0..=FPS_MAX).contains(&fps) {
        return Err(-2);
    }
    Ok(Ctl::CaptureFps(fps as u16))
}

fn encode_key(action: u8, code: u32, meta: u32) -> [u8; 14] {
    let mut b = [0u8; 14];
    b[0] = 0;
    b[1] = action;
    b[2..6].copy_from_slice(&code.to_be_bytes());
    // b[6..10] repeat = 0
    b[10..14].copy_from_slice(&meta.to_be_bytes());
    b
}

fn encode_touch(action: u8, id: u64, x: u32, y: u32, w: u16, h: u16) -> [u8; 32] {
    let pressure: u16 = if action == 1 { 0 } else { 0xFFFF };
    let mut b = [0u8; 32];
    b[0] = 2;
    b[1] = action;
    b[2..10].copy_from_slice(&id.to_be_bytes());
    b[10..14].copy_from_slice(&x.to_be_bytes());
    b[14..18].copy_from_slice(&y.to_be_bytes());
    b[18..20].copy_from_slice(&w.to_be_bytes());
    b[20..22].copy_from_slice(&h.to_be_bytes());
    b[22..24].copy_from_slice(&pressure.to_be_bytes());
    // b[24..28] action_button = 0, b[28..32] buttons = 0 (손가락)
    b
}

fn write_ctl<W: Write>(out: &mut W, m: &Ctl) -> io::Result<()> {
    match *m {
        Ctl::Key { action, code, meta } => out.write_all(&encode_key(action, code, meta)),
        Ctl::Touch { action, id, x, y, w, h } => out.write_all(&encode_touch(action, id, x, y, w, h)),
        Ctl::MacroTouch { action,id,x,y,w,h }=>out.write_all(&encode_touch(action,id,x,y,w,h)),
        Ctl::ReleaseMacro(_)=>Ok(()), // resolved against sent state by CtlState
        Ctl::Tap { id,x,y,w,h } => { out.write_all(&encode_touch(0,id,x,y,w,h))?; out.write_all(&encode_touch(1,id,x,y,w,h)) },
        Ctl::Resize(n) => out.write_all(&[18,(n>>8) as u8,n as u8]),
        Ctl::CaptureFps(n) => out.write_all(&[19,(n>>8) as u8,n as u8]),
        Ctl::Flow { req, size, fps, mbps, flags } => out.write_all(&encode_flow(req, size, fps, mbps, flags)),
        Ctl::Sync => out.write_all(&[21]),
        Ctl::Power(on) => out.write_all(&[10, on as u8]),
    }
}

fn make_touch(action: i32, id: i32, x: i32, y: i32, width: i32, height: i32) -> Result<Ctl, i32> {
    if !(0..=2).contains(&action) || id < 0 || !(1..=65535).contains(&width) || !(1..=65535).contains(&height) {
        return Err(-2);
    }
    Ok(Ctl::Touch {
        action: action as u8,
        id: id as u64,
        x: x.clamp(0, width - 1) as u32,
        y: y.clamp(0, height - 1) as u32,
        w: width as u16,
        h: height as u16,
    })
}

fn make_key(action: i32, code: i32, meta: i32) -> Result<Ctl, i32> {
    if !(0..=1).contains(&action) || code <= 0 {
        return Err(-2);
    }
    Ok(Ctl::Key { action: action as u8, code: code as u32, meta: meta as u32 })
}

struct CtlQueue {
    q: Mutex<VecDeque<Ctl>>,
    cv: Condvar,
}

impl CtlQueue {
    const fn new() -> Self {
        CtlQueue { q: Mutex::new(VecDeque::new()), cv: Condvar::new() }
    }

    /// 0 큐 적재, -3 가득. 같은 id의 연속 move는 마지막 값으로 합쳐 지연 누적을 막는다.
    fn push(&self, m: Ctl) -> i32 {
        let mut g = lock(&self.q);
        if let Ctl::Touch { action: 2, id, .. } = m {
            let same = matches!(g.back(), Some(Ctl::Touch { action: 2, id: last, .. }) if *last == id);
            if same {
                if let Some(back) = g.back_mut() {
                    *back = m;
                }
                drop(g);
                self.cv.notify_one();
                return 0;
            }
        }
        // 대기 중인 FPS 요청이 있으면 제자리에서 최신값으로 교체한다(입력 순서에는 영향 없음, 큐 상한과 무관).
        if let Ctl::CaptureFps(_) = m {
            if let Some(slot) = g.iter_mut().find(|c| matches!(c, Ctl::CaptureFps(_))) {
                *slot = m;
                drop(g);
                self.cv.notify_one();
                return 0;
            }
        }
        // 대기 중인 type 20 요청은 최신 설정으로 합치되 flags(sync/재빌드)는 OR 하여 유실을 막는다.
        if let Ctl::Flow { req, size, fps, mbps, flags } = m {
            if let Some(slot) = g.iter_mut().find(|c| matches!(c, Ctl::Flow { .. })) {
                let old = if let Ctl::Flow { flags: f, .. } = *slot { f } else { 0 };
                *slot = Ctl::Flow { req, size, fps, mbps, flags: old | flags };
                drop(g);
                self.cv.notify_one();
                return 0;
            }
        }
        // 자동 복구 sync(type 21)는 대기 중이면 중복 적재하지 않는다.
        if let Ctl::Sync = m {
            if g.iter().any(|c| matches!(c, Ctl::Sync)) {
                return 0;
            }
        }
        if matches!(m,Ctl::MacroTouch{..}) && g.len()>=32 {return -3;}
        if let Ctl::Tap { id, .. } = m {
            // No backlog of auto pulses: never queue more than one pulse for a pointer, and yield to input.
            if g.len() >= 16 || g.iter().any(|c| matches!(c,Ctl::Tap{id:other,..} if *other==id)) { return -3; }
        }
        let is_move = matches!(m, Ctl::Touch { action: 2, .. });
        if g.len() >= CTL_HARD_MAX || (is_move && g.len() >= CTL_SOFT_MAX) {
            return -3;
        }
        g.push_back(m);
        drop(g);
        self.cv.notify_one();
        0
    }

    /// 메시지 하나 또는 (타임아웃/stop 시) None.
    fn pop_wait(&self, stop: &AtomicBool, timeout: Duration) -> Option<Ctl> {
        let mut g = lock(&self.q);
        if stop.load(Ordering::SeqCst) {
            return None;
        }
        if let Some(m) = g.pop_front() {
            return Some(m);
        }
        g = self.cv.wait_timeout(g, timeout).unwrap_or_else(|e| e.into_inner()).0;
        if stop.load(Ordering::SeqCst) {
            return None;
        }
        g.pop_front()
    }

    fn macro_pending(&self,id:u64)->usize { lock(&self.q).iter().filter(|m|matches!(m,Ctl::MacroTouch{id:other,..} if *other==id)).count() }
    fn cancel_macro(&self,id:u64) {
        let mut g=lock(&self.q);
        g.retain(|m| !matches!(m,Ctl::MacroTouch{id:other,..}|Ctl::ReleaseMacro(other) if *other==id));
        g.push_back(Ctl::ReleaseMacro(id));drop(g);self.cv.notify_one();
    }
    fn cancel_taps(&self,id:u64) { lock(&self.q).retain(|m| !matches!(m,Ctl::Tap{id:other,..} if *other==id)); }
    fn clear(&self) {
        lock(&self.q).clear();
    }
}

fn ctl_submit(m: Ctl) -> i32 {
    if !CTL_OPEN.load(Ordering::SeqCst) {
        return -1;
    }
    CTL.push(m)
}

/// 실제로 기록된 눌림 상태. 종료 시 stuck key/touch 방지와 화면 복구에 사용.
#[derive(Default)]
struct CtlState {
    keys: HashSet<u32>,
    touches: HashMap<u64, (u32, u32, u16, u16)>,
    screen_off: bool,
}

impl CtlState {
    fn send<W: Write>(&mut self, out: &mut W, m: Ctl) -> io::Result<()> {
        // Tap is a complete down/up pair. Track each edge for normal release-all safety.
        if let Ctl::MacroTouch{action,id,x,y,w,h}=m {return self.send(out,Ctl::Touch{action,id,x,y,w,h});}
        if let Ctl::ReleaseMacro(id)=m {
            if let Some(&(x,y,w,h))=self.touches.get(&id) {return self.send(out,Ctl::Touch{action:1,id,x,y,w,h});}
            return Ok(());
        }
        if let Ctl::Tap{id,x,y,w,h}=m {
            self.send(out,Ctl::Touch{action:0,id,x,y,w,h})?;
            return self.send(out,Ctl::Touch{action:1,id,x,y,w,h});
        }
        write_ctl(out, &m)?;
        match m {
            Ctl::Key { action, code, .. } => {
                if action == 0 {
                    self.keys.insert(code);
                } else {
                    self.keys.remove(&code);
                }
            }
            Ctl::Touch { action, id, x, y, w, h } => match action {
                0 => {
                    self.touches.insert(id, (x, y, w, h));
                }
                2 => {
                    if let Some(e) = self.touches.get_mut(&id) {
                        *e = (x, y, w, h);
                    }
                }
                _ => {
                    self.touches.remove(&id);
                }
            },
            Ctl::Tap{..}|Ctl::MacroTouch{..}|Ctl::ReleaseMacro(_) => unreachable!(),
            Ctl::Resize(_) => {},
            Ctl::CaptureFps(_) => {},
            Ctl::Flow { .. } | Ctl::Sync => {},
            Ctl::Power(on) => self.screen_off = !on,
        }
        Ok(())
    }

    /// 눌린 터치/키를 모두 up 처리하고 우리가 끈 화면을 다시 켠다.
    fn release_all<W: Write>(&mut self, out: &mut W) -> io::Result<()> {
        let touches: Vec<_> = self.touches.drain().collect();
        for (id, (x, y, w, h)) in touches {
            write_ctl(out, &Ctl::Touch { action: 1, id, x, y, w, h })?;
        }
        let keys: Vec<u32> = self.keys.drain().collect();
        for code in keys {
            write_ctl(out, &Ctl::Key { action: 1, code, meta: 0 })?;
        }
        if self.screen_off {
            write_ctl(out, &Ctl::Power(true))?;
            self.screen_off = false;
        }
        Ok(())
    }
}

fn control_thread(mut s: TcpStream, drained: Arc<AtomicBool>, screenoff: bool) {
    match catch_unwind(AssertUnwindSafe(|| control_loop(&mut s, &drained, screenoff))) {
        Ok(Ok(())) => {}
        Ok(Err(c)) => fail(c),
        Err(_) => fail(ERR_PANIC),
    }
    let _ = s.shutdown(Shutdown::Both);
}

fn control_loop(s: &mut TcpStream, drained: &AtomicBool, screenoff: bool) -> Result<(), i32> {
    boost_priority();
    let mut st = CtlState::default();
    if screenoff && st.send(s, Ctl::Power(false)).is_err() {
        return Err(ERR_CONTROL_IO);
    }
    while !STOP.load(Ordering::SeqCst) {
        if let Some(m) = CTL.pop_wait(&STOP, POLL) {
            if st.send(s, m).is_err() {
                return Err(ERR_CONTROL_IO);
            }
            if let Ctl::CaptureFps(n) = m {
                FPS_SENT.store(effective_fps(n, FPS_LAUNCH.load(Ordering::Relaxed)), Ordering::Relaxed);
            }
            if let Ctl::Flow { fps, .. } = m {
                FPS_SENT.store(fps as i32, Ordering::Relaxed);
            }
        }
    }
    // 종료: 눌린 입력 해제 + 화면 복구 (best effort), 서버가 소켓을 닫을 때까지 잠시 대기
    if st.release_all(s).is_ok() {
        let _ = s.flush();
        let _ = s.shutdown(Shutdown::Write);
        let end = Instant::now() + Duration::from_millis(300);
        while !drained.load(Ordering::SeqCst) && Instant::now() < end {
            thread::sleep(Duration::from_millis(5));
        }
    }
    Ok(())
}

/// 서버 -> 클라이언트 control 메시지(클립보드 등)를 읽어 버린다.
fn drain_thread(mut s: TcpStream, drained: Arc<AtomicBool>) {
    let mut buf = [0u8; 512];
    let mut stop_at: Option<Instant> = None;
    loop {
        match s.read(&mut buf) {
            Ok(0) => break,
            Ok(_) => {}
            Err(e) => match e.kind() {
                io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut | io::ErrorKind::Interrupted => {}
                _ => break,
            },
        }
        if STOP.load(Ordering::SeqCst) {
            let t = *stop_at.get_or_insert_with(Instant::now);
            if t.elapsed() > Duration::from_millis(600) {
                break;
            }
        }
    }
    drained.store(true, Ordering::SeqCst);
}

// ---------------------------------------------------------------------------
// adb 서브프로세스
// ---------------------------------------------------------------------------

#[derive(Debug)]
enum AdbErr {
    Spawn,
    Timeout,
    Stopped,
}

fn base_command(adb: &Path, args: &[&str]) -> Command {
    let mut cmd = Command::new(adb);
    cmd.args(args).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        cmd.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    cmd
}

/// adb를 실행하고 종료까지 대기한다. Ok(성공 여부). stop이 주어지면 즉시 kill 후 Stopped.
fn run_adb(adb: &Path, args: &[&str], timeout: Duration, stop: Option<&AtomicBool>) -> Result<bool, AdbErr> {
    let mut child = base_command(adb, args).spawn().map_err(|_| AdbErr::Spawn)?;
    let deadline = Instant::now() + timeout;
    loop {
        match child.try_wait() {
            Ok(Some(st)) => return Ok(st.success()),
            Ok(None) => {}
            Err(_) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(AdbErr::Spawn);
            }
        }
        if stop.map_or(false, |s| s.load(Ordering::SeqCst)) {
            let _ = child.kill();
            let _ = child.wait();
            return Err(AdbErr::Stopped);
        }
        if Instant::now() >= deadline {
            let _ = child.kill();
            let _ = child.wait();
            return Err(AdbErr::Timeout);
        }
        thread::sleep(Duration::from_millis(5));
    }
}

/// Err(0) = 사용자 중단.
fn adb_step(adb: &Path, args: &[&str], timeout: Duration, code: i32) -> Result<(), i32> {
    match run_adb(adb, args, timeout, Some(&STOP)) {
        Ok(true) => Ok(()),
        Err(AdbErr::Stopped) => Err(0),
        _ => Err(code),
    }
}

/// 이 세션이 만든 자원만 정리한다: adb shell 자식, 자신의 reverse, 자신의 임시 jar.
struct Guard<'a> {
    adb: &'a Path,
    serial: &'a str,
    remote: Option<String>,
    reverse: Option<String>,
    child: Option<Child>,
}

impl Drop for Guard<'_> {
    fn drop(&mut self) {
        if let Some(mut c) = self.child.take() {
            // 소켓이 닫혔으므로 서버는 곧 스스로 종료한다. 안 하면 kill.
            let end = Instant::now() + Duration::from_millis(1500);
            loop {
                match c.try_wait() {
                    Ok(Some(_)) => break,
                    Ok(None) if Instant::now() < end => thread::sleep(Duration::from_millis(10)),
                    _ => {
                        let _ = c.kill();
                        let _ = c.wait();
                        break;
                    }
                }
            }
        }
        if let Some(name) = self.reverse.take() {
            let _ = run_adb(
                self.adb,
                &["-s", self.serial, "reverse", "--remove", &name],
                Duration::from_secs(5),
                None,
            );
        }
        if let Some(path) = self.remote.take() {
            let _ = run_adb(
                self.adb,
                &["-s", self.serial, "shell", "rm", "-f", &path],
                Duration::from_secs(8),
                None,
            );
        }
    }
}

fn gen_scid() -> u32 {
    static CTR: AtomicU32 = AtomicU32::new(0);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let c = CTR.fetch_add(1, Ordering::Relaxed) as u64;
    let mut x = nanos ^ ((std::process::id() as u64) << 32) ^ c.wrapping_mul(0x9E37_79B9_7F4A_7C15);
    // splitmix64
    x = x.wrapping_add(0x9E37_79B9_7F4A_7C15);
    let mut z = x;
    z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    z ^= z >> 31;
    let v = ((z >> 33) as u32) & 0x7FFF_FFFF;
    if v == 0 {
        1
    } else {
        v
    }
}

fn remote_path(scid: u32) -> String {
    format!("/data/local/tmp/flow-{:08x}-{:x}.jar", scid, std::process::id())
}

/// `adb shell` 인자. 장치 쉘이 공백으로 합치므로 모든 값은 검증된 안전 문자만 포함하며 따옴표를 쓰지 않는다.
fn server_args(serial: &str, remote: &str, scid: u32, mbps: u32, size: u32, fps: u32,with_audio:bool,latest_frame:bool) -> Vec<String> {
    let mut v: Vec<String> = vec![
        "-s".into(),
        serial.into(),
        "shell".into(),
        format!("CLASSPATH={}", remote),
        "app_process".into(),
        "/".into(),
        "com.genymobile.scrcpy.Server".into(),
        SERVER_VERSION.into(),
        format!("scid={:08x}", scid),
        format!("audio={}",with_audio),
        "audio_codec=raw".into(),
        "audio_source=output".into(),
        "control=true".into(),
        "video_codec=h264".into(),
        format!("video_bit_rate={}", mbps * 1_000_000),
    ];
    // 0 = 서버 기본값(원본 크기/무제한)이므로 생략한다.
    if size > 0 {
        v.push(format!("max_size={}", size));
    }
    if fps > 0 {
        v.push(format!("max_fps={}", fps));
    }
    // 실험적 옵션: 기본(false)에서는 인자를 보내지 않는다.
    if latest_frame {
        v.push("latest_frame=true".into());
    }
    v.push("clipboard_autosync=false".into());
    v.push("power_on=false".into());
    v.push("cleanup=false".into());
    v
}

// ---------------------------------------------------------------------------
// 세션
// ---------------------------------------------------------------------------

struct Config {
    adb: PathBuf,
    jar: String,
    serial: String,
    hwnd: usize,
    size: u32,
    fps: u32,
    mbps: u32,
    software: bool,
    screenoff: bool,
    with_audio: bool,
    /// 서버 latest_frame=true (실험적 SurfaceTexture).
    latest: bool,
    /// 반응형 키프레임 복구.
    auto_recover: bool,
}

fn session_main(cfg: Config) {
    match catch_unwind(AssertUnwindSafe(|| run_session(&cfg))) {
        Ok(Ok(())) | Ok(Err(0)) => {}
        Ok(Err(c)) => fail(c),
        Err(_) => fail(ERR_PANIC),
    }
    CTL_OPEN.store(false, Ordering::SeqCst);
    *lock(&VIDEO_SOCK) = None;
    CTL.clear();
    VQ.clear();
    if STATS.state.load(Ordering::SeqCst) != -1 {
        STATS.state.store(0, Ordering::SeqCst);
    }
}

fn accept_one(
    l: &TcpListener,
    child: &mut Option<Child>,
    timeout: Duration,
    code: i32,
) -> Result<TcpStream, i32> {
    let deadline = Instant::now() + timeout;
    loop {
        if STOP.load(Ordering::SeqCst) {
            return Err(0);
        }
        match l.accept() {
            Ok((s, _)) => {
                s.set_nonblocking(false).map_err(|_| ERR_HANDSHAKE)?;
                return Ok(s);
            }
            Err(e) if e.kind() == io::ErrorKind::WouldBlock || e.kind() == io::ErrorKind::Interrupted => {}
            Err(_) => return Err(code),
        }
        if let Some(c) = child.as_mut() {
            if let Ok(Some(_)) = c.try_wait() {
                return Err(ERR_SERVER_EXIT);
            }
        }
        if Instant::now() >= deadline {
            return Err(code);
        }
        thread::sleep(Duration::from_millis(2));
    }
}

fn run_session(cfg: &Config) -> Result<(), i32> {
    let scid = gen_scid();
    let remote = remote_path(scid);
    let reverse_name = format!("localabstract:scrcpy_{:08x}", scid);
    let serial = cfg.serial.as_str();
    let mut guard = Guard { adb: &cfg.adb, serial, remote: None, reverse: None, child: None };

    // 1) jar push (실패/중단 시에도 부분 파일을 지우도록 먼저 등록)
    guard.remote = Some(remote.clone());
    adb_step(&cfg.adb, &["-s", serial, "push", &cfg.jar, &remote], PUSH_TIMEOUT, ERR_PUSH)?;

    // 2) 리스너 + reverse
    let listener = TcpListener::bind(("127.0.0.1", 0)).map_err(|_| ERR_BIND)?;
    let port = listener.local_addr().map_err(|_| ERR_BIND)?.port();
    listener.set_nonblocking(true).map_err(|_| ERR_BIND)?;
    guard.reverse = Some(reverse_name.clone());
    let tcp = format!("tcp:{}", port);
    adb_step(&cfg.adb, &["-s", serial, "reverse", &reverse_name, &tcp], REVERSE_TIMEOUT, ERR_REVERSE)?;

    // 3) 서버 실행 (자신의 adb shell 자식만 보관)
    let sargs = server_args(serial, &remote, scid, cfg.mbps, cfg.size, cfg.fps, cfg.with_audio, cfg.latest);
    let sargs_ref: Vec<&str> = sargs.iter().map(|s| s.as_str()).collect();
    if STOP.load(Ordering::SeqCst) {
        return Err(0);
    }
    guard.child = Some(base_command(&cfg.adb, &sargs_ref).spawn().map_err(|_| ERR_LAUNCH)?);

    // 4) video -> control 순서로 accept
    let mut video = accept_one(&listener, &mut guard.child, ACCEPT_VIDEO_TIMEOUT, ERR_ACCEPT_VIDEO)?;
    let audio_sock=if cfg.with_audio {
        Some(accept_one(&listener,&mut guard.child,ACCEPT_CONTROL_TIMEOUT,ERR_ACCEPT_CONTROL)?)
    } else {None};
    let control = accept_one(&listener, &mut guard.child, ACCEPT_CONTROL_TIMEOUT, ERR_ACCEPT_CONTROL)?;
    drop(listener);
    let _ = video.set_nodelay(true);
    let _ = control.set_nodelay(true);
    video.set_read_timeout(Some(POLL)).map_err(|_| ERR_HANDSHAKE)?;
    control.set_read_timeout(Some(POLL)).map_err(|_| ERR_HANDSHAKE)?;
    control.set_write_timeout(Some(Duration::from_secs(2))).map_err(|_| ERR_HANDSHAKE)?;

    // 5) 스트림 헤더 (reverse 모드: dummy byte 없음)
    let mut hdr = [0u8; STREAM_HEADER_LEN];
    match read_full(&mut video, &mut hdr, Some(Instant::now() + HEADER_TIMEOUT), &STOP) {
        Ok(()) => {}
        Err(ReadErr::Stop) => return Err(0),
        Err(_) => return Err(ERR_HANDSHAKE),
    }
    let sh = parse_stream_header(&hdr).ok_or(ERR_HANDSHAKE)?;
    STATS.width.store(sh.width as i32, Ordering::Relaxed);
    STATS.height.store(sh.height as i32, Ordering::Relaxed);

    *lock(&VIDEO_SOCK) = video.try_clone().ok();
    if STOP.load(Ordering::SeqCst) {
        return Err(0);
    }

    // 6) 워커 시작 (이후 구간에는 `?` 사용 금지: 반드시 join 까지 도달해야 한다)
    VQ.clear();
    CTL.clear();
    let drained = Arc::new(AtomicBool::new(false));
    let mut workers: Vec<JoinHandle<()>> = Vec::new();
    let mut spawn_failed = false;

    if let Some(s)=audio_sock {
        if let Some(h)=spawn_named("flow-audio",move || audio::run(s,&STOP,&AUDIO)) {workers.push(h);}
        else {AUDIO.store(-2,Ordering::Relaxed);}
    }
    match control.try_clone() {
        Ok(drain_sock) => {
            CTL_OPEN.store(true, Ordering::SeqCst);
            let (d1, d2) = (drained.clone(), drained.clone());
            let screenoff = cfg.screenoff;
            match spawn_named("flow-control", move || control_thread(control, d1, screenoff)) {
                Some(h) => workers.push(h),
                None => spawn_failed = true,
            }
            match spawn_named("flow-drain", move || drain_thread(drain_sock, d2)) {
                Some(h) => workers.push(h),
                None => spawn_failed = true,
            }
        }
        Err(_) => spawn_failed = true,
    }
    let (hwnd, software) = (cfg.hwnd, cfg.software);
    match spawn_named("flow-decode", move || decode_thread(hwnd, software)) {
        Some(h) => workers.push(h),
        None => spawn_failed = true,
    }
    if spawn_failed {
        fail(ERR_THREAD);
    }

    // 7) 읽기 루프 (이 스레드)
    let start = Instant::now();
    let mut delay = DelayTracker::new();
    let mut device = DelayTracker::new();
    let mut link = DelayTracker::new();
    let mut monitor = DelayMonitor::new();
    let mut recovery = Recovery::new(cfg.auto_recover);
    // 모든 패킷(config 포함)의 헤더 에코를 진단에 반영한다.
    let mut on_meta = |m: &VideoMeta| publish_ack(&DIAG, m);
    let mut sink = |mut p: Packet| -> bool {
        let arrival = start.elapsed().as_micros() as i64;
        DEVICE_MS.store(device.update(p.emitted,p.pts),Ordering::Relaxed);
        LINK_MS.store(link.update(arrival,p.emitted),Ordering::Relaxed);
        let d = delay.update(arrival, p.pts);
        STATS.delay_ms.store(d, Ordering::Relaxed);
        let now = now_ms();
        let snap = monitor.sample(now, d);
        publish_delay(&snap);
        LAST_PKT_MS.store(now, Ordering::Relaxed);
        STATS.received.fetch_add(1, Ordering::Relaxed);
        if recovery.enabled {
            let busy = host_cfg_busy(
                FLOW_LAST_REQ.load(Ordering::Relaxed),
                DIAG.ack_id.load(Ordering::Acquire),
                FLOW_SUBMIT_MS.load(Ordering::Relaxed),
                now,
            );
            if recovery.want_sync(now, snap.run150, busy) {
                let _ = ctl_submit(Ctl::Sync);
            }
            // 검증된 IDR 에서만 오래된 대기 패킷을 버린다(추측성 inter 프레임 드롭 금지).
            if recovery.flush_allowed(now, snap.run150) && prepare_recovery_idr(&mut p) {
                return match VQ.push_flush(p, &STOP) {
                    Some(n) => {
                        if n > 0 {
                            DIAG.flushes.fetch_add(1, Ordering::Relaxed);
                        }
                        true
                    }
                    None => false,
                };
            }
        }
        VQ.push(p, &STOP)
    };
    if !STOP.load(Ordering::SeqCst) {
        if let Err(c) = pump_meta(&mut video, &STOP, &mut on_meta, &mut sink) {
            if c != 0 {
                fail(c);
            }
        }
    }

    // 8) 종료: 컨트롤 스레드가 해제 메시지를 보낸 뒤 모두 join
    signal_stop();
    for h in workers {
        let _ = h.join();
    }
    let _ = video.shutdown(Shutdown::Both);
    *lock(&VIDEO_SOCK) = None;
    Ok(())
}

// ---------------------------------------------------------------------------
// 입력 검증
// ---------------------------------------------------------------------------

fn valid_serial(s: &str) -> bool {
    !s.is_empty()
        && s.len() <= 128
        && !s.starts_with('-')
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b':' | b'_' | b'-'))
}

fn valid_file(p: &str) -> bool {
    let path = Path::new(p);
    path.is_absolute() && path.is_file()
}

unsafe fn cstr<'a>(p: *const c_char) -> Option<&'a str> {
    if p.is_null() {
        None
    } else {
        CStr::from_ptr(p).to_str().ok()
    }
}

// ---------------------------------------------------------------------------
// 외부 API
// ---------------------------------------------------------------------------

#[no_mangle]
pub unsafe extern "C" fn flow_start(
    adb: *const c_char,
    jar: *const c_char,
    serial: *const c_char,
    hwnd: *mut c_void,
    size: c_int,
    fps: c_int,
    mbps: c_int,
    software: c_int,
    screenoff: c_int,
    with_audio:c_int,
) -> c_int {
    let (adb_s, jar_s, serial_s) = match (cstr(adb), cstr(jar), cstr(serial)) {
        (Some(a), Some(j), Some(s)) => (a.to_string(), j.to_string(), s.to_string()),
        _ => return -1,
    };
    catch_unwind(AssertUnwindSafe(|| {
        if hwnd.is_null() {
            return -7;
        }
        if !valid_file(&adb_s) || !valid_file(&jar_s) {
            return -2;
        }
        if !valid_serial(&serial_s) {
            return -3;
        }
        if !(size == 0 || (100..=16384).contains(&size))
            || !(0..=240).contains(&fps)
            || !(1..=200).contains(&mbps)
            || !(0..=1).contains(&software)
            || !(0..=1).contains(&screenoff)
        {
            return -4;
        }

        let mut slot = match SESSION.try_lock() {
            Ok(g) => g,
            Err(TryLockError::Poisoned(p)) => p.into_inner(),
            Err(TryLockError::WouldBlock) => return -5,
        };
        if slot.as_ref().map_or(false, |h| !h.is_finished()) {
            return -5;
        }
        if let Some(h) = slot.take() {
            let _ = h.join();
        }

        STOP.store(false, Ordering::SeqCst);
        CTL_OPEN.store(false, Ordering::SeqCst);
        AUDIO.store(if with_audio!=0{1}else{0},Ordering::Relaxed);
        DEVICE_MS.store(0,Ordering::Relaxed);LINK_MS.store(0,Ordering::Relaxed);
        FPS_LAUNCH.store(fps,Ordering::Relaxed);FPS_REQ.store(fps,Ordering::Relaxed);FPS_SENT.store(fps,Ordering::Relaxed);
        DIAG.reset();
        LAST_PKT_MS.store(-1,Ordering::Relaxed);
        FLOW_LAST_REQ.store(0,Ordering::Relaxed);
        FLOW_SUBMIT_MS.store(-1,Ordering::Relaxed);
        STATS.reset();
        STATS.state.store(1, Ordering::SeqCst);
        VQ.clear();
        CTL.clear();

        let cfg = Config {
            adb: PathBuf::from(adb_s),
            jar: jar_s,
            serial: serial_s,
            hwnd: hwnd as usize,
            size: size as u32,
            fps: fps as u32,
            mbps: mbps as u32,
            software: software == 1,
            screenoff: screenoff == 1,
            with_audio: with_audio!=0,
            latest: OPT_LATEST.load(Ordering::Relaxed),
            auto_recover: OPT_AUTO.load(Ordering::Relaxed),
        };
        match spawn_named("flow-session", move || session_main(cfg)) {
            Some(h) => {
                *slot = Some(h);
                0
            }
            None => {
                STATS.state.store(0, Ordering::SeqCst);
                -6
            }
        }
    }))
    .unwrap_or(-99)
}

/// 세션 스레드를 종료시키고 join 한다(정리 포함 수 초 걸릴 수 있으므로 UI 스레드에서 호출 금지).
#[no_mangle]
pub extern "C" fn flow_stop() {
    let mut slot = lock(&SESSION);
    if let Some(h) = slot.take() {
        signal_stop();
        let _ = h.join();
    }
}

#[no_mangle]
pub unsafe extern "C" fn flow_stats(data: *mut c_int, len: c_int) -> c_int {
    if data.is_null() {
        return -1;
    }
    if len < 12 {
        return -2;
    }
    let snap = STATS.snapshot();
    std::ptr::copy_nonoverlapping(snap.as_ptr(), data, 12);
    0
}

#[no_mangle]
pub extern "C" fn flow_touch(action: c_int, id: c_int, x: c_int, y: c_int, width: c_int, height: c_int) -> c_int {
    match make_touch(action, id, x, y, width, height) {
        Ok(m) => ctl_submit(m),
        Err(e) => e,
    }
}

#[no_mangle]
pub extern "C" fn flow_tap(id:c_int,x:c_int,y:c_int,width:c_int,height:c_int)->c_int {
    match make_touch(0,id,x,y,width,height) {
        Ok(Ctl::Touch{id,x,y,w,h,..})=>ctl_submit(Ctl::Tap{id,x,y,w,h}),
        _=>-2,
    }
}
#[no_mangle]
pub extern "C" fn flow_macro_touch(action:c_int,id:c_int,x:c_int,y:c_int,width:c_int,height:c_int)->c_int {
    match make_touch(action,id,x,y,width,height) {
        Ok(Ctl::Touch{action,id,x,y,w,h})=>ctl_submit(Ctl::MacroTouch{action,id,x,y,w,h}),
        _=>-2,
    }
}
#[no_mangle]
pub extern "C" fn flow_macro_pending(id:c_int)->c_int {if id<0{-2}else{CTL.macro_pending(id as u64) as c_int}}
#[no_mangle]
pub extern "C" fn flow_macro_cancel(id:c_int) {
    if id>=0&&CTL_OPEN.load(Ordering::SeqCst){CTL.cancel_macro(id as u64);}
}
#[no_mangle]
pub extern "C" fn flow_cancel_taps(id:c_int) {
    if id>=0 { CTL.cancel_taps(id as u64); }
}
#[no_mangle]
pub extern "C" fn flow_key(action: c_int, androidcode: c_int, meta: c_int) -> c_int {
    match make_key(action, androidcode, meta) {
        Ok(m) => ctl_submit(m),
        Err(e) => e,
    }
}

#[no_mangle]
pub extern "C" fn flow_power(on: c_int) {
    let _ = ctl_submit(Ctl::Power(on != 0));
}

// ---------------------------------------------------------------------------
// 테스트
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn pkt_hdr(flags: u64, size: u32) -> Vec<u8> {
        let mut v = flags.to_be_bytes().to_vec();
        v.extend_from_slice(&size.to_be_bytes());
        v
    }

    #[test]
    fn stream_header_parse() {
        let mut b = [0u8; STREAM_HEADER_LEN];
        b[..4].copy_from_slice(b"Pixe");
        b[64..68].copy_from_slice(&CODEC_H264.to_be_bytes());
        b[68..72].copy_from_slice(&1080u32.to_be_bytes());
        b[72..76].copy_from_slice(&2400u32.to_be_bytes());
        let h = parse_stream_header(&b).unwrap();
        assert_eq!(h, StreamHeader { name: "Pixe".into(), width: 1080, height: 2400 });
        b[64] = 0;
        assert!(parse_stream_header(&b).is_none());
        b[64..68].copy_from_slice(&CODEC_H264.to_be_bytes());
        b[68..72].copy_from_slice(&0u32.to_be_bytes());
        assert!(parse_stream_header(&b).is_none());
    }

    #[test]
    fn packet_header_flags() {
        let h = parse_packet_header(pkt_hdr((1u64 << 63) | 5, 10).as_slice().try_into().unwrap()).unwrap();
        assert_eq!(h, PacketHeader { pts: 5, config: true, key: false, size: 10 });
        let h = parse_packet_header(pkt_hdr((1u64 << 62) | 123456, 7).as_slice().try_into().unwrap()).unwrap();
        assert_eq!(h, PacketHeader { pts: 123456, config: false, key: true, size: 7 });
        let big = pkt_hdr(0, (MAX_PACKET + 1) as u32);
        assert!(parse_packet_header(big.as_slice().try_into().unwrap()).is_none());
    }

    #[test]
    fn pump_prepends_config_to_next_packet_only() {
        let mut s = Vec::new();
        s.extend(pkt_hdr(1 << 63, 5)); s.extend(100i64.to_be_bytes()); s.extend([0u8; 12]);
        s.extend([0, 0, 0, 1, 0x67]);
        s.extend(pkt_hdr(1000, 3)); s.extend(1200i64.to_be_bytes()); s.extend([0u8; 12]);
        s.extend([1, 2, 3]);
        s.extend(pkt_hdr((1u64 << 62) | 2000, 2)); s.extend(2300i64.to_be_bytes()); s.extend([0u8; 12]);
        s.extend([4, 5]);
        let mut c = Cursor::new(s);
        let stop = AtomicBool::new(false);
        let mut got: Vec<Packet> = Vec::new();
        let r = pump(&mut c, &stop, &mut |p: Packet| {
            got.push(p);
            true
        });
        assert_eq!(r, Err(ERR_STREAM));
        assert_eq!(got.len(), 2);
        assert_eq!(got[0].data, vec![0, 0, 0, 1, 0x67, 1, 2, 3]);
        assert_eq!(got[0].pts, 1000);
        assert_eq!(got[1].emitted,2300);
        assert_eq!(got[1].data, vec![4, 5]);
    }

    #[test]
    fn pump_rejects_oversize_config() {
        let mut s = pkt_hdr(1 << 63, (MAX_CONFIG + 1) as u32);
        s.extend(vec![0u8; 20]);
        let stop = AtomicBool::new(false);
        let r = pump(&mut Cursor::new(s), &stop, &mut |_p: Packet| true);
        assert_eq!(r, Err(ERR_PROTOCOL));
    }

    struct Flaky {
        data: Vec<u8>,
        pos: usize,
        tick: bool,
    }

    impl Read for Flaky {
        fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
            self.tick = !self.tick;
            if self.tick {
                return Err(io::ErrorKind::WouldBlock.into());
            }
            if self.pos >= self.data.len() {
                return Ok(0);
            }
            buf[0] = self.data[self.pos];
            self.pos += 1;
            Ok(1)
        }
    }

    #[test]
    fn read_full_survives_timeouts_and_short_reads() {
        let mut r = Flaky { data: vec![9, 8, 7, 6], pos: 0, tick: false };
        let mut b = [0u8; 4];
        let stop = AtomicBool::new(false);
        assert_eq!(read_full(&mut r, &mut b, None, &stop), Ok(()));
        assert_eq!(b, [9, 8, 7, 6]);
        assert_eq!(read_full(&mut r, &mut b, None, &stop), Err(ReadErr::Eof));
        stop.store(true, Ordering::SeqCst);
        let mut r = Flaky { data: vec![1], pos: 0, tick: false };
        assert_eq!(read_full(&mut r, &mut b, None, &stop), Err(ReadErr::Stop));
    }

    #[test]
    fn delay_tracker_growth() {
        let mut d = DelayTracker::new();
        assert_eq!(d.update(5_000, 1_000), 0);
        assert_eq!(d.update(25_000, 17_000), 4); // d=8000, min=4000
        assert_eq!(d.update(10_000, 7_000), 0); // 새 최소
        assert_eq!(d.update(110_000, 10_000), 97);
    }

    #[test]
    fn key_and_touch_encoding() {
        assert_eq!(
            encode_key(1, 0x0102_0304, 0x10),
            [0, 1, 1, 2, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0x10]
        );
        let t = encode_touch(0, 7, 100, 200, 1080, 2400);
        assert_eq!(t.len(), 32);
        assert_eq!(t[0], 2);
        assert_eq!(t[1], 0);
        assert_eq!(&t[2..10], &7u64.to_be_bytes());
        assert_eq!(&t[10..14], &100u32.to_be_bytes());
        assert_eq!(&t[14..18], &200u32.to_be_bytes());
        assert_eq!(&t[18..20], &1080u16.to_be_bytes());
        assert_eq!(&t[20..22], &2400u16.to_be_bytes());
        assert_eq!(&t[22..24], &[0xFF, 0xFF]);
        assert_eq!(&t[24..32], &[0u8; 8]);
        assert_eq!(&encode_touch(1, 7, 1, 2, 3, 4)[22..24], &[0, 0]);
        let mut out = Vec::new();
        let mut size=Vec::new();write_ctl(&mut size,&Ctl::Resize(1920)).unwrap();assert_eq!(size,[18,7,128]);
        write_ctl(&mut out, &Ctl::Power(true)).unwrap();
        assert_eq!(out, vec![10, 1]);
    }

    #[test]
    fn touch_and_key_validation() {
        assert_eq!(make_touch(3, 0, 0, 0, 10, 10), Err(-2));
        assert_eq!(make_touch(0, -1, 0, 0, 10, 10), Err(-2));
        assert_eq!(make_touch(0, 0, 0, 0, 0, 10), Err(-2));
        assert_eq!(make_touch(0, 0, 0, 0, 70000, 10), Err(-2));
        assert_eq!(
            make_touch(2, 1, -5, 99, 10, 20),
            Ok(Ctl::Touch { action: 2, id: 1, x: 0, y: 19, w: 10, h: 20 })
        );
        assert_eq!(make_key(2, 4, 0), Err(-2));
        assert_eq!(make_key(0, 0, 0), Err(-2));
        assert_eq!(make_key(0, 4, 0), Ok(Ctl::Key { action: 0, code: 4, meta: 0 }));
    }

    #[test]
    fn ctl_queue_coalesces_moves_and_limits() {
        let q = CtlQueue::new();
        let mv = |x| Ctl::Touch { action: 2, id: 0, x, y: 0, w: 100, h: 100 };
        assert_eq!(q.push(Ctl::Touch { action: 0, id: 0, x: 1, y: 0, w: 100, h: 100 }), 0);
        assert_eq!(q.push(mv(2)), 0);
        assert_eq!(q.push(mv(3)), 0);
        assert_eq!(lock(&q.q).len(), 2);
        assert_eq!(lock(&q.q).back().copied(), Some(mv(3)));
        // 다른 id가 끼면 합치지 않는다
        assert_eq!(q.push(Ctl::Touch { action: 2, id: 1, x: 0, y: 0, w: 100, h: 100 }), 0);
        assert_eq!(q.push(mv(4)), 0);
        assert_eq!(lock(&q.q).len(), 4);
        // 상한: move는 소프트, 키는 하드 상한까지
        let q = CtlQueue::new();
        for _ in 0..CTL_SOFT_MAX {
            assert_eq!(q.push(Ctl::Key { action: 0, code: 4, meta: 0 }), 0);
        }
        assert_eq!(q.push(mv(1)), -3);
        assert_eq!(q.push(Ctl::Key { action: 1, code: 4, meta: 0 }), 0);
    }

    #[test]
    fn ctl_state_releases_everything() {
        let mut st = CtlState::default();
        let mut out = Vec::new();
        st.send(&mut out, Ctl::Touch { action: 0, id: 3, x: 5, y: 6, w: 100, h: 200 }).unwrap();
        st.send(&mut out, Ctl::Touch { action: 2, id: 3, x: 7, y: 8, w: 100, h: 200 }).unwrap();
        st.send(&mut out, Ctl::Key { action: 0, code: 29, meta: 0 }).unwrap();
        st.send(&mut out, Ctl::Key { action: 0, code: 30, meta: 0 }).unwrap();
        st.send(&mut out, Ctl::Key { action: 1, code: 30, meta: 0 }).unwrap();
        st.send(&mut out, Ctl::Power(false)).unwrap();
        let before = out.len();
        st.release_all(&mut out).unwrap();
        let tail = &out[before..];
        assert_eq!(tail.len(), 32 + 14 + 2);
        assert_eq!(&tail[..32], &encode_touch(1, 3, 7, 8, 100, 200)[..]);
        assert_eq!(&tail[32..46], &encode_key(1, 29, 0)[..]);
        assert_eq!(&tail[46..], &[10, 1]);
        let n = out.len();
        st.release_all(&mut out).unwrap();
        assert_eq!(out.len(), n);
    }

    #[test]
    fn sequence_cancel_releases_sent_pointer_and_purges_only_macro() {
        let mut bytes=Vec::new();let mut st=CtlState::default();
        let d=Ctl::MacroTouch{action:0,id:7,x:2,y:4,w:100,h:100};
        st.send(&mut bytes,d).unwrap();assert!(st.touches.contains_key(&7));
        let q=CtlQueue::new();assert_eq!(q.push(d),0);
        let key=Ctl::Key{action:0,code:187,meta:0};assert_eq!(q.push(key),0);
        q.cancel_macro(7);let g=lock(&q.q);assert_eq!(g.len(),2);assert_eq!(g[0],key);
        st.send(&mut bytes,g[1]).unwrap();assert!(!st.touches.contains_key(&7));assert_eq!(bytes[33],1);
        assert_eq!(flow_macro_touch(3,1,0,0,100,100),-2);
    }
    #[test]
    fn auto_tap_pair_bounded_and_cancelled() {
        let tap=Ctl::Tap{id:7,x:100,y:200,w:1080,h:2400};
        let mut bytes=Vec::new();let mut state=CtlState::default();
        state.send(&mut bytes,tap).unwrap();assert_eq!(bytes.len(),64);
        assert_eq!(bytes[1],0);assert_eq!(bytes[33],1);assert!(state.touches.is_empty());
        let q=CtlQueue::new();assert_eq!(q.push(tap),0);assert_eq!(q.push(tap),-3);
        let key=Ctl::Key{action:0,code:4,meta:0};assert_eq!(q.push(key),0);
        q.cancel_taps(7);assert_eq!(lock(&q.q).len(),1);assert_eq!(lock(&q.q)[0],key);
        assert_eq!(flow_tap(-1,1,1,100,100),-2);
    }

    #[test]
    fn capture_fps_encoding_and_validation() {
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::CaptureFps(30)).unwrap();
        assert_eq!(b, [19, 0, 30]);
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::CaptureFps(120)).unwrap();
        assert_eq!(b, [19, 0, 120]);
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::CaptureFps(0)).unwrap();
        assert_eq!(b, [19, 0, 0]);
        // 기존 resize 인코딩은 그대로(type 18)
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::Resize(1920)).unwrap();
        assert_eq!(b, [18, 7, 128]);
        assert_eq!(make_capture_fps(0), Ok(Ctl::CaptureFps(0)));
        assert_eq!(make_capture_fps(1), Ok(Ctl::CaptureFps(1)));
        assert_eq!(make_capture_fps(40), Ok(Ctl::CaptureFps(40)));
        assert_eq!(make_capture_fps(120), Ok(Ctl::CaptureFps(120)));
        assert_eq!(make_capture_fps(-1), Err(-2));
        assert_eq!(make_capture_fps(121), Err(-2));
        assert_eq!(make_capture_fps(65536), Err(-2));
        assert_eq!(make_capture_fps(i32::MIN), Err(-2));
    }

    #[test]
    fn effective_fps_restores_launch_value() {
        assert_eq!(effective_fps(0, 60), 60);
        assert_eq!(effective_fps(0, 144), 144); // 120 초과 시작값도 0 으로 복원 가능
        assert_eq!(effective_fps(0, 0), 0); // 무제한 시작
        assert_eq!(effective_fps(30, 60), 30);
        assert_eq!(effective_fps(120, 0), 120);
    }

    #[test]
    fn capture_fps_requests_coalesce_without_disturbing_other_messages() {
        let q = CtlQueue::new();
        let key = Ctl::Key { action: 0, code: 4, meta: 0 };
        assert_eq!(q.push(Ctl::CaptureFps(30)), 0);
        assert_eq!(q.push(key), 0);
        assert_eq!(q.push(Ctl::Resize(1280)), 0);
        assert_eq!(q.push(Ctl::CaptureFps(40)), 0);
        assert_eq!(q.push(Ctl::CaptureFps(60)), 0);
        // 대기 중인 FPS 요청은 하나뿐이고 최신값이며, 다른 메시지의 순서/개수는 그대로
        let g = lock(&q.q);
        assert_eq!(g.len(), 3);
        assert_eq!(g[0], Ctl::CaptureFps(60));
        assert_eq!(g[1], key);
        assert_eq!(g[2], Ctl::Resize(1280));
        drop(g);
        // 꺼낸 뒤의 새 요청은 새 항목으로 들어간다
        let stop = AtomicBool::new(false);
        assert_eq!(q.pop_wait(&stop, Duration::from_millis(1)), Some(Ctl::CaptureFps(60)));
        assert_eq!(q.push(Ctl::CaptureFps(30)), 0);
        assert_eq!(lock(&q.q).len(), 3);
        assert_eq!(lock(&q.q).back().copied(), Some(Ctl::CaptureFps(30)));
    }

    #[test]
    fn capture_fps_not_blocked_by_full_move_queue_and_keeps_moves_coalesced() {
        let q = CtlQueue::new();
        for _ in 0..CTL_SOFT_MAX {
            assert_eq!(q.push(Ctl::Key { action: 0, code: 4, meta: 0 }), 0);
        }
        // 소프트 상한에서 move 는 거절되지만 FPS 요청은 하드 상한 전까지 받아들인다
        let mv = Ctl::Touch { action: 2, id: 0, x: 1, y: 1, w: 10, h: 10 };
        assert_eq!(q.push(mv), -3);
        assert_eq!(q.push(Ctl::CaptureFps(30)), 0);
        assert_eq!(q.push(Ctl::CaptureFps(0)), 0); // 합쳐짐
        assert_eq!(lock(&q.q).len(), CTL_SOFT_MAX + 1);
        // 같은 id의 연속 move 병합은 FPS 요청이 끼지 않은 경우 기존대로 동작
        let q = CtlQueue::new();
        assert_eq!(q.push(Ctl::Touch { action: 0, id: 0, x: 0, y: 0, w: 10, h: 10 }), 0);
        assert_eq!(q.push(mv), 0);
        assert_eq!(q.push(mv), 0);
        assert_eq!(lock(&q.q).len(), 2);
    }

    #[test]
    fn capture_fps_rejected_when_inactive_or_out_of_range() {
        CTL_OPEN.store(false, Ordering::SeqCst);
        assert_eq!(flow_capture_fps(30), -1);
        assert_eq!(flow_capture_fps(0), -1);
        assert_eq!(flow_capture_fps(-5), -2);
        assert_eq!(flow_capture_fps(121), -2);
    }

    #[test]
    fn present_policy() {
        assert!(decide_present(0, Some(Duration::ZERO)));
        assert!(decide_present(3, None));
        assert!(!decide_present(1, Some(Duration::from_millis(5))));
        assert!(decide_present(1, Some(PRESENT_MAX_GAP)));
    }

    #[test]
    fn video_queue_is_bounded_and_stoppable() {
        let q = Arc::new(VideoQueue::new());
        let stop = Arc::new(AtomicBool::new(false));
        for i in 0..VQ_MAX_PACKETS {
            assert!(q.push(Packet { data: vec![0; 10], emitted:0, pts: i as i64, ..Packet::default() }, &stop));
        }
        let (q2, s2) = (q.clone(), stop.clone());
        let t = thread::spawn(move || q2.push(Packet { data: vec![0; 10], emitted:0, pts: 99, ..Packet::default() }, &s2));
        thread::sleep(Duration::from_millis(150));
        let (p, remaining) = q.pop(&stop).unwrap();
        assert_eq!(p.pts, 0);
        assert_eq!(remaining, VQ_MAX_PACKETS - 1);
        assert!(t.join().unwrap()); // 공간이 생겨 대기하던 push 성공

        let (q3, s3) = (q.clone(), stop.clone());
        let t = thread::spawn(move || q3.push(Packet { data: vec![0; 10], emitted:0, pts: 100, ..Packet::default() }, &s3));
        thread::sleep(Duration::from_millis(150));
        stop.store(true, Ordering::SeqCst);
        assert!(!t.join().unwrap());
        assert!(q.pop(&stop).is_none());
    }

    #[test]
    fn server_args_are_unquoted_and_complete() {
        let a = server_args("emulator-5554", "/data/local/tmp/x.jar", 0x1234abc, 8, 1280, 60,true,false);
        assert!(a.contains(&"audio=true".to_string()));
        assert!(a.iter().all(|s| !s.contains('"') && !s.contains('\'') && !s.contains(' ')));
        assert_eq!(&a[..3], &["-s", "emulator-5554", "shell"]);
        assert!(a.contains(&"CLASSPATH=/data/local/tmp/x.jar".to_string()));
        assert!(a.contains(&"scid=01234abc".to_string()));
        assert!(a.contains(&"video_bit_rate=8000000".to_string()));
        assert!(a.contains(&"max_size=1280".to_string()));
        assert!(a.contains(&"max_fps=60".to_string()));
        assert!(a.contains(&"cleanup=false".to_string()));
        assert!(!a.iter().any(|s| s.starts_with("latest_frame")));
        let l = server_args("s", "/r.jar", 1, 4, 0, 0, false, true);
        assert!(l.contains(&"latest_frame=true".to_string()));
        assert!(l.iter().all(|s| !s.contains(' ')));
        let b = server_args("s", "/r.jar", 1, 4, 0, 0,false,false);
        assert!(b.contains(&"audio=false".to_string()));
        assert!(!b.iter().any(|s| s.starts_with("max_size") || s.starts_with("max_fps")));
    }

    #[test]
    fn scid_positive_and_unique() {
        let v: Vec<u32> = (0..16).map(|_| gen_scid()).collect();
        assert!(v.iter().all(|&s| s > 0 && s <= 0x7FFF_FFFF));
        let set: HashSet<u32> = v.iter().copied().collect();
        assert_eq!(set.len(), v.len());
        assert_eq!(remote_path(0xab).starts_with("/data/local/tmp/flow-000000ab-"), true);
    }

    #[test]
    fn serial_validation() {
        assert!(valid_serial("emulator-5554"));
        assert!(valid_serial("192.168.0.10:5555"));
        assert!(valid_serial("adb-ABC123._adb-tls-connect._tcp"));
        assert!(!valid_serial(""));
        assert!(!valid_serial("-s"));
        assert!(!valid_serial("a b"));
        assert!(!valid_serial("a\"b"));
        assert!(!valid_serial("a;b"));
    }

    #[test]
    fn stats_snapshot_layout() {
        let s = Stats::new();
        s.state.store(2, Ordering::Relaxed);
        s.width.store(1080, Ordering::Relaxed);
        s.height.store(2400, Ordering::Relaxed);
        s.delay_ms.store(42, Ordering::Relaxed);
        s.error.store(8, Ordering::Relaxed);
        let a = s.snapshot();
        assert_eq!((a[0], a[1], a[2], a[8], a[9], a[10], a[11]), (2, 1080, 2400, 8, 42, 0, 0));
    }

    #[test]
    fn exported_input_rejected_when_inactive() {
        CTL_OPEN.store(false, Ordering::SeqCst);
        assert_eq!(flow_touch(0, 0, 1, 1, 10, 10), -1);
        assert_eq!(flow_touch(9, 0, 1, 1, 10, 10), -2);
        assert_eq!(flow_key(0, 4, 0), -1);
        let mut d = [0i32; 4];
        assert_eq!(unsafe { flow_stats(d.as_mut_ptr(), 4) }, -2);
        assert_eq!(unsafe { flow_stats(std::ptr::null_mut(), 12) }, -1);
    }

    // ---- NAR3 헤더/메타데이터 -------------------------------------------------

    const CFG: [u8; 16] = [0, 0, 0, 1, 0x67, 0x42, 0, 0x1f, 0, 0, 0, 1, 0x68, 0xce, 0x3c, 0x80];
    const IDR: [u8; 8] = [0, 0, 0, 1, 0x65, 0x88, 0x84, 0];
    const PFRAME: [u8; 7] = [0, 0, 0, 1, 0x41, 0x9a, 0];

    fn vhdr(flags: u64, size: u32, emitted: i64, req: u32, fps: u16, mbps: u16, result: i32) -> Vec<u8> {
        let mut v = pkt_hdr(flags, size);
        v.extend(emitted.to_be_bytes());
        v.extend(req.to_be_bytes());
        v.extend(fps.to_be_bytes());
        v.extend(mbps.to_be_bytes());
        v.extend(result.to_be_bytes());
        assert_eq!(v.len(), VIDEO_HEADER_LEN);
        v
    }

    fn keypkt(cfg: bool) -> Packet {
        let mut d = Vec::new();
        if cfg {
            d.extend_from_slice(&CFG);
        }
        d.extend_from_slice(&IDR);
        Packet { data: d, key: true, cfg: Some(Arc::new(CFG.to_vec())), ..Packet::default() }
    }

    #[test]
    fn codec_magic_is_nar3() {
        assert_eq!(CODEC_H264, 0x4e41_5233);
        let mut b = [0u8; STREAM_HEADER_LEN];
        b[64..68].copy_from_slice(&0x4e41_5232u32.to_be_bytes());
        b[68..72].copy_from_slice(&720u32.to_be_bytes());
        b[72..76].copy_from_slice(&1280u32.to_be_bytes());
        assert!(parse_stream_header(&b).is_none()); // NAR2 거부
        b[64..68].copy_from_slice(b"NAR3");
        assert!(parse_stream_header(&b).is_some());
    }

    #[test]
    fn video_header_32_bytes_big_endian() {
        let b = vhdr((1u64 << 62) | 777, 100, 9_000_000, 0x0102_0304, 0x0140, 0x0008, 1);
        let h = parse_video_header(b.as_slice().try_into().unwrap()).unwrap();
        assert_eq!(h.pkt, PacketHeader { pts: 777, config: false, key: true, size: 100 });
        assert_eq!(h.emitted, 9_000_000);
        assert_eq!(h.meta, VideoMeta { req_id: 0x0102_0304, fps_limit: 320, mbps: 8, result: 1 });
        // 거절/미지원 결과와 초기값
        for r in [0, -1, -2] {
            let b = vhdr(0, 1, 0, 3, 60, 8, r);
            assert_eq!(parse_video_header(b.as_slice().try_into().unwrap()).unwrap().meta.result, r);
        }
        // 위반: result 범위, reqId > INT_MAX, 음수 emitted, 과대 길이
        for bad in [
            vhdr(0, 1, 0, 1, 0, 1, 2),
            vhdr(0, 1, 0, 1, 0, 1, -3),
            vhdr(0, 1, 0, 0x8000_0000, 0, 1, 0),
            vhdr(0, 1, -1, 1, 0, 1, 0),
            vhdr(0, (MAX_PACKET + 1) as u32, 0, 1, 0, 1, 0),
        ] {
            assert!(parse_video_header(bad.as_slice().try_into().unwrap()).is_none());
        }
    }

    #[test]
    fn pump_reports_meta_for_every_packet_and_caches_config() {
        let mut s = Vec::new();
        s.extend(vhdr(1 << 63, CFG.len() as u32, 10, 5, 60, 8, 1));
        s.extend(CFG);
        s.extend(vhdr(0, 0, 11, 6, 60, 8, -1)); // 빈 패킷도 에코는 갱신
        s.extend(vhdr((1u64 << 62) | 1, IDR.len() as u32, 12, 7, 30, 6, 1));
        s.extend(IDR);
        s.extend(vhdr(2, PFRAME.len() as u32, 13, 7, 30, 6, 1));
        s.extend(PFRAME);
        let stop = AtomicBool::new(false);
        let mut metas: Vec<VideoMeta> = Vec::new();
        let mut got: Vec<Packet> = Vec::new();
        let r = pump_meta(
            &mut Cursor::new(s),
            &stop,
            &mut |m: &VideoMeta| metas.push(*m),
            &mut |p: Packet| {
                got.push(p);
                true
            },
        );
        assert_eq!(r, Err(ERR_STREAM));
        assert_eq!(metas.len(), 4);
        assert_eq!(metas[0], VideoMeta { req_id: 5, fps_limit: 60, mbps: 8, result: 1 });
        assert_eq!(metas[1].result, -1); // 거절 후에도 값은 그대로 전달(최신 상태 에코)
        assert_eq!(metas[3], VideoMeta { req_id: 7, fps_limit: 30, mbps: 6, result: 1 });
        assert_eq!(got.len(), 2);
        assert!(got[0].key && !got[1].key);
        assert_eq!(got[0].cfg.as_deref().map(|v| v.as_slice()), Some(&CFG[..]));
        assert_eq!(got[1].cfg.as_deref().map(|v| v.as_slice()), Some(&CFG[..]));
        // config 는 첫 패킷에만 붙는다
        assert_eq!(&got[0].data[..CFG.len()], &CFG[..]);
        assert_eq!(got[1].data, PFRAME.to_vec());
    }

    #[test]
    fn pump_drops_cached_config_when_new_config_lacks_sps_pps() {
        let mut s = Vec::new();
        s.extend(vhdr(1 << 63, CFG.len() as u32, 0, 1, 0, 1, 0));
        s.extend(CFG);
        s.extend(vhdr(1 << 63, 4, 0, 1, 0, 1, 0));
        s.extend([0, 0, 0, 1]);
        s.extend(vhdr(1 << 62, PFRAME.len() as u32, 0, 1, 0, 1, 0));
        s.extend(PFRAME);
        let stop = AtomicBool::new(false);
        let mut got: Vec<Packet> = Vec::new();
        let _ = pump(&mut Cursor::new(s), &stop, &mut |p: Packet| {
            got.push(p);
            true
        });
        assert_eq!(got.len(), 1);
        assert!(got[0].cfg.is_none());
    }

    #[test]
    fn pump_rejects_bad_header_fields() {
        let stop = AtomicBool::new(false);
        let s = vhdr(0, 1, 0, 1, 0, 1, 5);
        assert_eq!(pump(&mut Cursor::new(s), &stop, &mut |_p: Packet| true), Err(ERR_PROTOCOL));
        let s = vhdr(0, 1, 0, 0xFFFF_FFFF, 0, 1, 0);
        assert_eq!(pump(&mut Cursor::new(s), &stop, &mut |_p: Packet| true), Err(ERR_PROTOCOL));
    }

    // ---- 컨트롤 type 20/21 ----------------------------------------------------

    #[test]
    fn flow_config_wire_format() {
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::Flow { req: 0x0102_0304, size: 1280, fps: 60, mbps: 8, flags: 3 }).unwrap();
        assert_eq!(b, [20, 1, 2, 3, 4, 0x05, 0x00, 0, 60, 0, 8, 3]);
        assert_eq!(b.len(), 12);
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::Flow { req: i32::MAX as u32, size: 0, fps: 0, mbps: 50, flags: 0 }).unwrap();
        assert_eq!(b, [20, 0x7f, 0xff, 0xff, 0xff, 0, 0, 0, 0, 0, 50, 0]);
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::Sync).unwrap();
        assert_eq!(b, [21]);
        // 기존 type 18/19 불변
        let mut b = Vec::new();
        write_ctl(&mut b, &Ctl::Resize(1080)).unwrap();
        write_ctl(&mut b, &Ctl::CaptureFps(90)).unwrap();
        assert_eq!(b, [18, 4, 56, 19, 0, 90]);
    }

    #[test]
    fn flow_config_validation() {
        assert_eq!(
            make_flow_config(1, 0, 0, 1, 0),
            Ok(Ctl::Flow { req: 1, size: 0, fps: 0, mbps: 1, flags: 0 })
        );
        assert_eq!(
            make_flow_config(i32::MAX, 4320, 240, 50, 3),
            Ok(Ctl::Flow { req: i32::MAX as u32, size: 4320, fps: 240, mbps: 50, flags: 3 })
        );
        assert!(make_flow_config(1, 240, 1, 8, 1).is_ok());
        for (r, s, f, m, fl) in [
            (0, 0, 0, 8, 0),
            (-1, 0, 0, 8, 0),
            (1, 239, 0, 8, 0),
            (1, 100, 0, 8, 0),
            (1, 4321, 0, 8, 0),
            (1, -240, 0, 8, 0),
            (1, 0, -1, 8, 0),
            (1, 0, 241, 8, 0),
            (1, 0, 0, 0, 0),
            (1, 0, 0, 51, 0),
            (1, 0, 0, 8, 4),
            (1, 0, 0, 8, -1),
        ] {
            assert_eq!(make_flow_config(r, s, f, m, fl), Err(-2), "{r} {s} {f} {m} {fl}");
        }
        CTL_OPEN.store(false, Ordering::SeqCst);
        assert_eq!(flow_config(1, 0, 0, 8, 0), -1);
        assert_eq!(flow_config(0, 0, 0, 8, 0), -2);
        assert_eq!(flow_config(1, 0, 0, 8, 9), -2);
    }

    #[test]
    fn flow_requests_coalesce_with_flag_or_and_sync_dedupes() {
        let q = CtlQueue::new();
        let key = Ctl::Key { action: 0, code: 4, meta: 0 };
        let f = |req, size, flags| Ctl::Flow { req, size, fps: 60, mbps: 8, flags };
        assert_eq!(q.push(f(1, 1280, 2)), 0);
        assert_eq!(q.push(key), 0);
        assert_eq!(q.push(f(2, 1920, 1)), 0);
        assert_eq!(q.push(Ctl::Sync), 0);
        assert_eq!(q.push(Ctl::Sync), 0);
        assert_eq!(q.push(Ctl::Sync), 0);
        let g = lock(&q.q);
        assert_eq!(g.len(), 3);
        assert_eq!(g[0], f(2, 1920, 3)); // 최신 설정, flags OR
        assert_eq!(g[1], key);
        assert_eq!(g[2], Ctl::Sync);
        drop(g);
        // type 20 과 type 21 은 서로 독립
        let stop = AtomicBool::new(false);
        assert_eq!(q.pop_wait(&stop, Duration::from_millis(1)), Some(f(2, 1920, 3)));
        assert_eq!(q.push(f(3, 0, 0)), 0);
        assert_eq!(lock(&q.q).len(), 3);
    }

    #[test]
    fn flow_ctl_does_not_touch_pressed_state() {
        let mut st = CtlState::default();
        let mut out = Vec::new();
        st.send(&mut out, Ctl::Flow { req: 1, size: 0, fps: 0, mbps: 8, flags: 0 }).unwrap();
        st.send(&mut out, Ctl::Sync).unwrap();
        assert_eq!(out.len(), 13);
        assert!(st.touches.is_empty() && st.keys.is_empty() && !st.screen_off);
        let n = out.len();
        st.release_all(&mut out).unwrap();
        assert_eq!(out.len(), n);
    }

    #[test]
    fn options_and_diag_indices() {
        flow_options(1, 1);
        assert!(OPT_LATEST.load(Ordering::Relaxed) && OPT_AUTO.load(Ordering::Relaxed));
        flow_options(0, 0);
        assert!(!OPT_LATEST.load(Ordering::Relaxed) && !OPT_AUTO.load(Ordering::Relaxed));

        DIAG.ack_id.store(7, Ordering::Relaxed);
        DIAG.ack_fps.store(60, Ordering::Relaxed);
        DIAG.ack_mbps.store(8, Ordering::Relaxed);
        DIAG.ack_result.store(1, Ordering::Relaxed);
        DIAG.flushes.store(3, Ordering::Relaxed);
        DIAG.run70.store(71, Ordering::Relaxed);
        DIAG.run120.store(121, Ordering::Relaxed);
        DIAG.run250.store(251, Ordering::Relaxed);
        assert_eq!((flow_diag(5), flow_diag(6), flow_diag(7), flow_diag(8)), (7, 60, 8, 1));
        assert_eq!((flow_diag(12), flow_diag(13), flow_diag(14), flow_diag(17)), (3, 71, 121, 251));
        assert_eq!(flow_diag(19), -1);
        assert_eq!(flow_diag(-1), -1);

        // 패킷이 없었으면 age = i32::MAX, 윈도 값은 0
        LAST_PKT_MS.store(-1, Ordering::Relaxed);
        DIAG.p95.store(42, Ordering::Relaxed);
        DIAG.max.store(99, Ordering::Relaxed);
        DIAG.mean.store(30, Ordering::Relaxed);
        assert_eq!(flow_diag(16), i32::MAX);
        assert_eq!((flow_diag(11), flow_diag(15), flow_diag(18)), (0, 0, 0));
        LAST_PKT_MS.store(now_ms(), Ordering::Relaxed);
        assert_eq!((flow_diag(11), flow_diag(15), flow_diag(18)), (42, 99, 30));
        assert!(flow_diag(16) >= 0 && flow_diag(16) < 5000);
        DIAG.reset();
        LAST_PKT_MS.store(-1, Ordering::Relaxed);
    }

    #[test]
    fn packet_age_and_staleness() {
        assert_eq!(packet_age_ms(100, -1), i32::MAX);
        assert_eq!(packet_age_ms(100, 40), 60);
        assert_eq!(packet_age_ms(10, 40), 0);
        assert_eq!(packet_age_ms(i64::MAX, 0), i32::MAX);
        assert!(packet_age_ms(40_000, 5_000) as i64 >= DELAY_WIN_MS);
    }

    // ---- 롤링 지연 윈도 -------------------------------------------------------

    #[test]
    fn delay_window_stats() {
        let mut w = DelayWindow::new();
        assert_eq!((w.p95(), w.max(), w.mean(), w.len()), (0, 0, 0, 0));
        for i in 1..=100 {
            w.push(i as i64 * 10, i);
        }
        assert_eq!((w.p95(), w.max(), w.mean(), w.len()), (95, 100, 50, 100));
        w.push(2000, -5); // 음수는 0으로
        assert_eq!(w.len(), 101);
        // 큰 값은 마지막 버킷으로 클램프되지만 max 는 정확
        let mut w = DelayWindow::new();
        w.push(0, 10_000);
        assert_eq!((w.p95(), w.max()), (DELAY_HIST as i32 - 1, 10_000));
    }

    #[test]
    fn delay_window_expires_by_time_and_sliding_max() {
        let mut w = DelayWindow::new();
        w.push(0, 9);
        w.push(10_000, 3);
        w.push(20_000, 7);
        assert_eq!(w.max(), 9);
        w.push(29_999, 1);
        assert_eq!((w.len(), w.max()), (4, 9)); // 30초 미만이면 유지
        w.push(30_000, 2); // t=0 샘플 만료
        assert_eq!((w.len(), w.max()), (4, 7));
        w.push(60_000, 4); // 이전 샘플 전부 만료
        assert_eq!((w.len(), w.max(), w.mean(), w.p95()), (1, 4, 4, 4));
        w.expire(90_000);
        assert_eq!((w.len(), w.max(), w.mean(), w.p95()), (0, 0, 0, 0));
    }

    #[test]
    fn delay_window_is_bounded_and_consistent() {
        let mut w = DelayWindow::new();
        for i in 0..(DELAY_WIN_CAP + 500) {
            w.push(0, (i % 97) as i32);
        }
        assert_eq!(w.len(), DELAY_WIN_CAP);
        assert_eq!(w.sum, w.ring.iter().map(|&(_, d)| d as i64).sum::<i64>());
        assert_eq!(w.max(), w.ring.iter().map(|&(_, d)| d).max().unwrap());
        assert_eq!(w.hist.iter().map(|&c| c as usize).sum::<usize>(), DELAY_WIN_CAP);
        assert!(w.maxq.len() <= DELAY_WIN_CAP);
    }

    #[test]
    fn run_tracker_durations_reset_on_dip() {
        let mut r = RunTracker::new();
        r.update(0, 80);
        r.update(100, 130);
        r.update(200, 160);
        r.update(300, 300);
        assert_eq!((r.dur(0, 300), r.dur(1, 300), r.dur(2, 300), r.dur(3, 300)), (300, 200, 100, 0));
        r.update(400, 100); // 70 이상은 유지, 나머지는 끊김
        assert_eq!((r.dur(0, 400), r.dur(1, 400), r.dur(2, 400), r.dur(3, 400)), (400, 0, 0, 0));
        r.update(500, 10);
        assert_eq!((r.dur(0, 500), r.dur(1, 500)), (0, 0));
    }

    #[test]
    fn run_tracker_resets_after_gap_over_500ms_and_on_time_reversal() {
        let mut r = RunTracker::new();
        r.update(0, 300);
        r.update(100, 300);
        assert_eq!((r.dur(0, 100), r.dur(2, 100), r.dur(3, 100)), (100, 100, 100));
        // 정확히 500ms 간격은 유지
        r.update(600, 300);
        assert_eq!(r.dur(3, 600), 600);
        // 500ms 초과 공백 뒤 고지연 패킷은 새 streak 의 시작(길이 0)
        r.update(1101, 300);
        assert_eq!((r.dur(0, 1101), r.dur(1, 1101), r.dur(2, 1101), r.dur(3, 1101)), (0, 0, 0, 0));
        r.update(1201, 300);
        assert_eq!(r.dur(3, 1201), 100);
        // 시간 역행: streak 를 끊고 새로 시작
        r.update(1000, 300);
        assert_eq!((r.dur(0, 1000), r.dur(3, 1000)), (0, 0));
        r.update(1100, 300);
        assert_eq!(r.dur(2, 1100), 100);
        // 공백 뒤 저지연 패킷은 어떤 streak 도 만들지 않는다
        r.update(5000, 10);
        assert_eq!((r.dur(0, 5000), r.dur(3, 5000)), (0, 0));
    }

    #[test]
    fn delay_monitor_stale_high_delay_does_not_trigger_immediate_recovery() {
        let mut m = DelayMonitor::new();
        let mut rec = Recovery::new(true);
        m.sample(0, 300);
        m.sample(100, 300);
        let s = m.sample(250, 300);
        assert!(s.run150 >= RECOVER_SUSTAIN_MS); // 공백 전에는 정당하게 지속 지연
        // 1초 공백 후 재개: 높은 지연 패킷이 와도 즉시 sync/flush 허용 안 됨
        let s = m.sample(1250, 300);
        assert_eq!((s.run70, s.run120, s.run150, s.run250), (0, 0, 0, 0));
        assert!(!rec.want_sync(1250, s.run150, false));
        assert!(!rec.flush_allowed(1250, s.run150));
        // 지연 윈도는 유지된다(리셋되지 않음)
        assert_eq!(m.win.len(), 4);
        assert_eq!((s.max, s.mean), (300, 300));
        // 재개 후 실제로 200ms 지속되면 다시 요청 가능
        let s = m.sample(1450, 300);
        assert!(rec.want_sync(1450, s.run150, false));
        // 시간 역행도 streak 만 끊고 윈도는 유지, P95 는 다시 계산된다
        let s = m.sample(1000, 20);
        assert_eq!((s.run70, s.run150), (0, 0));
        assert_eq!(m.win.len(), 6);
        assert_eq!(s.max, 300);
        assert_eq!(m.p95_at, Some(1000));
    }

    #[test]
    fn ack_is_published_id_last_with_release_acquire() {
        let d = DiagStore::new();
        publish_ack(&d, &VideoMeta { req_id: 9, fps_limit: 60, mbps: 8, result: -1 });
        assert_eq!(read_ack(&d), (9, 60, 8, -1));
        // 동시 게시: id 를 Acquire 로 읽은 뒤의 필드는 항상 같은 요청 이상(부분 갱신 없음)
        const N: i32 = 20_000;
        let d = Arc::new(DiagStore::new());
        let w = d.clone();
        let t = thread::spawn(move || {
            for n in 1..=N {
                publish_ack(&w, &VideoMeta { req_id: n, fps_limit: n as u16, mbps: n as u16, result: n });
            }
        });
        loop {
            let (id, fps, mbps, res) = read_ack(&d);
            assert!(fps >= id && mbps >= id && res >= id, "partial ACK: {id} {fps} {mbps} {res}");
            if id == N {
                break;
            }
            std::hint::spin_loop();
        }
        t.join().unwrap();
    }

    #[test]
    fn delay_monitor_caches_p95_but_not_max() {
        let mut m = DelayMonitor::new();
        assert_eq!(m.sample(0, 10).p95, 10);
        let s = m.sample(50, 1000);
        assert_eq!((s.p95, s.max), (10, 1000)); // P95 는 100ms 간격으로만 재계산
        let s = m.sample(100, 1000);
        assert_eq!(s.p95, 1000);
        assert_eq!(s.run70, 50); // 연속 구간은 t=50 첫 고지연 샘플부터
        assert_eq!(s.run250, 50);
        assert_eq!(s.mean, 670);
    }

    // ---- 복구 상태기계 / IDR 검증 ----------------------------------------------

    #[test]
    fn recovery_requires_sustained_delay_and_gates_sync() {
        let mut r = Recovery::new(true);
        assert!(!r.want_sync(1000, RECOVER_SUSTAIN_MS - 1, false));
        assert!(r.want_sync(1000, RECOVER_SUSTAIN_MS, false));
        assert!(!r.want_sync(1000 + SYNC_MIN_GAP_MS - 1, 5000, false));
        assert!(r.want_sync(1000 + SYNC_MIN_GAP_MS, 5000, false));
        // 호스트 설정 진행 중에는 요청하지 않고 게이트도 소모하지 않는다
        let mut r = Recovery::new(true);
        assert!(!r.want_sync(0, 1000, true));
        assert!(r.want_sync(1, 1000, false));
        // 비활성이면 절대 요청/flush 하지 않는다
        let mut r = Recovery::new(false);
        assert!(!r.want_sync(0, 10_000, false));
        assert!(!r.flush_allowed(0, 10_000));
    }

    #[test]
    fn recovery_flush_window() {
        let mut r = Recovery::new(true);
        assert!(!r.flush_allowed(0, 0));
        assert!(r.flush_allowed(0, RECOVER_SUSTAIN_MS)); // 자연 IDR + 지속 지연
        assert!(r.want_sync(100, RECOVER_SUSTAIN_MS, false));
        assert!(r.flush_allowed(100 + RECOVER_ARM_MS - 1, 0)); // sync 직후 도착한 IDR
        assert!(!r.flush_allowed(100 + RECOVER_ARM_MS, 0));
    }

    #[test]
    fn host_config_busy_window() {
        assert!(!host_cfg_busy(0, 0, -1, 10_000));
        assert!(host_cfg_busy(5, 5, 1000, 1500)); // 적용 직후 안정화 구간
        assert!(!host_cfg_busy(5, 5, 1000, 2000)); // ack 완료 + 안정화 종료
        assert!(host_cfg_busy(5, 4, 1000, 4999)); // ack 대기 중
        assert!(!host_cfg_busy(5, 4, 1000, 5000)); // 보류 한도 초과
    }

    #[test]
    fn nal_scan_detects_idr_sps_pps() {
        let mut d = CFG.to_vec();
        d.extend_from_slice(&IDR);
        assert_eq!(scan_nals(&d), NalScan { sps: true, pps: true, idr: true, slice: true });
        assert_eq!(scan_nals(&CFG), NalScan { sps: true, pps: true, idr: false, slice: false });
        assert_eq!(scan_nals(&PFRAME), NalScan { sps: false, pps: false, idr: false, slice: true });
        // 3바이트 start code
        assert!(scan_nals(&[0, 0, 1, 0x65, 1, 2]).idr);
        // start code 가 없거나 잘린 경우
        assert_eq!(scan_nals(&[1, 2, 3, 4, 5, 6, 7]), NalScan::default());
        assert_eq!(scan_nals(&[0, 0, 0, 1]), NalScan::default());
        assert_eq!(scan_nals(&[]), NalScan::default());
        // 첫 slice 이후 데이터는 보지 않는다(inter 프레임 뒤의 IDR 바이트 패턴에 속지 않음)
        let mut p = PFRAME.to_vec();
        p.extend_from_slice(&IDR);
        assert!(!scan_nals(&p).idr);
    }

    #[test]
    fn recovery_idr_prepends_cached_config_only_when_needed() {
        let mut p = keypkt(false);
        assert!(prepare_recovery_idr(&mut p));
        let mut want = CFG.to_vec();
        want.extend_from_slice(&IDR);
        assert_eq!(p.data, want);
        let mut p = keypkt(true);
        assert!(prepare_recovery_idr(&mut p));
        assert_eq!(p.data, want); // 이미 포함되어 있으면 중복 추가 안 함
    }

    #[test]
    fn recovery_idr_with_inline_sps_pps_needs_no_cached_config() {
        let mut p = keypkt(true);
        p.cfg = None;
        let before = p.data.clone();
        assert!(prepare_recovery_idr(&mut p));
        assert_eq!(p.data, before); // 변경/중복 추가 없음
        // 3바이트 start code 의 인라인 SPS/PPS + IDR
        let d = vec![0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 1, 0x65, 3];
        let mut p = Packet { data: d.clone(), key: true, ..Packet::default() };
        assert!(prepare_recovery_idr(&mut p));
        assert_eq!(p.data, d);
        // flush 경로에서도 큐가 IDR 하나만 남는다
        let q = VideoQueue::new();
        let stop = AtomicBool::new(false);
        assert!(q.push(Packet { data: vec![0; 4], ..Packet::default() }, &stop));
        let mut p = keypkt(true);
        p.cfg = None;
        assert!(prepare_recovery_idr(&mut p));
        assert_eq!(q.push_flush(p, &stop), Some(1));
        assert_eq!(q.depth(), 1);
    }

    #[test]
    fn recovery_rejects_non_idr_and_unverified_packets() {
        // key 플래그 없음
        let mut p = keypkt(true);
        p.key = false;
        assert!(!prepare_recovery_idr(&mut p));
        // 인라인 SPS/PPS 없는 IDR + 캐시 config 없음 -> 거절, 데이터 불변
        let mut p = keypkt(false);
        p.cfg = None;
        let before = p.data.clone();
        assert!(!prepare_recovery_idr(&mut p));
        assert_eq!(p.data, before);
        // SPS 만 있고 PPS 없는 IDR + 캐시 없음 -> 거절
        let mut d = vec![0, 0, 0, 1, 0x67, 0x42];
        d.extend_from_slice(&IDR);
        let mut p = Packet { data: d.clone(), key: true, ..Packet::default() };
        assert!(!prepare_recovery_idr(&mut p));
        assert_eq!(p.data, d);
        // 인라인 SPS/PPS 가 있어도 non-IDR(key 플래그만) 이면 캐시 유무와 무관하게 거절
        let mut d = CFG.to_vec();
        d.extend_from_slice(&PFRAME);
        let mut p = Packet { data: d.clone(), key: true, ..Packet::default() };
        assert!(!prepare_recovery_idr(&mut p));
        p.cfg = Some(Arc::new(CFG.to_vec()));
        assert!(!prepare_recovery_idr(&mut p));
        assert_eq!(p.data, d);
        // 인라인 SPS/PPS IDR 이라도 key 플래그가 없으면 거절
        let mut p = keypkt(true);
        p.key = false;
        p.cfg = None;
        assert!(!prepare_recovery_idr(&mut p));
        // key 플래그만 있고 실제로는 inter 프레임
        let mut p = Packet { data: PFRAME.to_vec(), key: true, cfg: Some(Arc::new(CFG.to_vec())), ..Packet::default() };
        assert!(!prepare_recovery_idr(&mut p));
        assert_eq!(p.data, PFRAME.to_vec()); // 변경 없음
        // 빈 패킷
        let mut p = Packet { key: true, cfg: Some(Arc::new(CFG.to_vec())), ..Packet::default() };
        assert!(!prepare_recovery_idr(&mut p));
    }

    #[test]
    fn push_flush_discards_backlog_without_blocking() {
        let q = VideoQueue::new();
        let stop = AtomicBool::new(false);
        for i in 0..VQ_MAX_PACKETS {
            assert!(q.push(Packet { data: vec![0; 10], pts: i as i64, ..Packet::default() }, &stop));
        }
        assert_eq!(q.depth(), VQ_MAX_PACKETS as i32);
        // 가득 찬 큐에서도 대기하지 않고 IDR 하나만 남긴다
        let mut p = keypkt(false);
        p.pts = 99;
        assert!(prepare_recovery_idr(&mut p));
        let len = p.data.len();
        assert_eq!(q.push_flush(p, &stop), Some(VQ_MAX_PACKETS));
        assert_eq!(q.depth(), 1);
        assert_eq!(lock(&q.inner).bytes, len);
        // 이후 일반 push 가 다시 가능(굶김 없음)
        assert!(q.push(Packet { data: vec![1; 3], pts: 100, ..Packet::default() }, &stop));
        let (a, rem) = q.pop(&stop).unwrap();
        assert_eq!((a.pts, rem), (99, 1));
        let (b, rem) = q.pop(&stop).unwrap();
        assert_eq!((b.pts, rem), (100, 0));
        assert_eq!(lock(&q.inner).bytes, 0);
        // stop 이면 즉시 None
        stop.store(true, Ordering::SeqCst);
        assert_eq!(q.push_flush(Packet { data: vec![1], ..Packet::default() }, &stop), None);
    }

    #[test]
    fn push_flush_wakes_blocked_producer_and_empty_queue_counts_zero() {
        let q = Arc::new(VideoQueue::new());
        let stop = Arc::new(AtomicBool::new(false));
        assert_eq!(q.push_flush(Packet { data: vec![1; 2], ..Packet::default() }, &stop), Some(0));
        for _ in 1..VQ_MAX_PACKETS {
            assert!(q.push(Packet { data: vec![0; 2], ..Packet::default() }, &stop));
        }
        let (q2, s2) = (q.clone(), stop.clone());
        let t = thread::spawn(move || q2.push(Packet { data: vec![0; 2], pts: 5, ..Packet::default() }, &s2));
        thread::sleep(Duration::from_millis(50));
        assert_eq!(q.push_flush(Packet { data: vec![9; 2], pts: 6, ..Packet::default() }, &stop), Some(VQ_MAX_PACKETS));
        assert!(t.join().unwrap()); // 대기 중이던 생산자가 풀려 정상 적재
        assert_eq!(q.depth(), 2);
    }

    #[test]
    fn queue_depth_and_oldest_wait() {
        let q = VideoQueue::new();
        let stop = AtomicBool::new(false);
        assert_eq!((q.depth(), q.oldest_wait_ms(Instant::now())), (0, 0));
        assert!(q.push(Packet { data: vec![0; 4], ..Packet::default() }, &stop));
        assert!(q.push(Packet { data: vec![0; 4], ..Packet::default() }, &stop));
        assert_eq!(q.depth(), 2);
        let w = q.oldest_wait_ms(Instant::now() + Duration::from_millis(250));
        assert!(w >= 250 && w < 5000);
        let _ = q.pop(&stop);
        assert_eq!(q.depth(), 1);
    }
}
