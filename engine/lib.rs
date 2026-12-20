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
//! 상태: 오류로 끝난 세션은 flow_stop 이후에도 state=-1/error 코드를 유지하고, 다음 flow_start 때 초기화된다.

mod audio;
use std::collections::{HashMap, HashSet, VecDeque};
use std::ffi::{c_char, c_int, c_void, CStr};
use std::io::{self, Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, TryLockError};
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
const CODEC_H264: u32 = 0x4e41_5232; // NAR2 (AVC + server monotonic timestamps)
const STREAM_HEADER_LEN: usize = 64 + 12;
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
#[no_mangle]
pub extern "C" fn flow_diag(index:i32)->i32 {
    match index {
        0=>AUDIO.load(Ordering::Relaxed),
        1=>DEVICE_MS.load(Ordering::Relaxed),
        2=>LINK_MS.load(Ordering::Relaxed),
        3=>FPS_REQ.load(Ordering::Relaxed),
        4=>FPS_SENT.load(Ordering::Relaxed),
        _=>-1,
    }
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

struct Packet {
    emitted:i64,
    data: Vec<u8>,
    pts: i64,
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
/// sink가 false를 반환하면(중단) Err(0).
fn pump<R: Read>(
    r: &mut R,
    stop: &AtomicBool,
    sink: &mut dyn FnMut(Packet) -> bool,
) -> Result<(), i32> {
    let mut cfg: Vec<u8> = Vec::new();
    loop {
        let mut hb = [0u8; 12];
        read_part(r, &mut hb, stop)?;
        let h = parse_packet_header(&hb).ok_or(ERR_PROTOCOL)?;
        let mut tb=[0u8;8]; read_part(r,&mut tb,stop)?;
        let emitted=i64::from_be_bytes(tb);
        if !(0..=i64::MAX/4).contains(&emitted){return Err(ERR_PROTOCOL);}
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
            continue;
        }
        let off = cfg.len();
        let mut data = Vec::with_capacity(off + h.size);
        data.extend_from_slice(&cfg);
        data.resize(off + h.size, 0);
        read_part(r, &mut data[off..], stop)?;
        cfg.clear();
        if !sink(Packet { data, pts: h.pts, emitted }) {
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
    fn push(&self, p: Packet, stop: &AtomicBool) -> bool {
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
        g.bytes += p.data.len();
        g.q.push_back(p);
        drop(g);
        self.not_empty.notify_one();
        true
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
        g.q.push_back(Packet{data:Vec::new(), pts:0,emitted:0});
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
}

const FPS_MAX: i32 = 120;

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
fn server_args(serial: &str, remote: &str, scid: u32, mbps: u32, size: u32, fps: u32,with_audio:bool) -> Vec<String> {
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
    let sargs = server_args(serial, &remote, scid, cfg.mbps, cfg.size, cfg.fps, cfg.with_audio);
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
    let mut sink = |p: Packet| -> bool {
        let arrival = start.elapsed().as_micros() as i64;
        DEVICE_MS.store(device.update(p.emitted,p.pts),Ordering::Relaxed);
        LINK_MS.store(link.update(arrival,p.emitted),Ordering::Relaxed);
        STATS.delay_ms.store(delay.update(arrival, p.pts), Ordering::Relaxed);
        STATS.received.fetch_add(1, Ordering::Relaxed);
        VQ.push(p, &STOP)
    };
    if !STOP.load(Ordering::SeqCst) {
        if let Err(c) = pump(&mut video, &STOP, &mut sink) {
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
        s.extend(pkt_hdr(1 << 63, 5)); s.extend(100i64.to_be_bytes());
        s.extend([0, 0, 0, 1, 0x67]);
        s.extend(pkt_hdr(1000, 3)); s.extend(1200i64.to_be_bytes());
        s.extend([1, 2, 3]);
        s.extend(pkt_hdr((1u64 << 62) | 2000, 2)); s.extend(2300i64.to_be_bytes());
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
        s.extend(vec![0u8; 8]);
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
            assert!(q.push(Packet { data: vec![0; 10], emitted:0, pts: i as i64 }, &stop));
        }
        let (q2, s2) = (q.clone(), stop.clone());
        let t = thread::spawn(move || q2.push(Packet { data: vec![0; 10], emitted:0, pts: 99 }, &s2));
        thread::sleep(Duration::from_millis(150));
        let (p, remaining) = q.pop(&stop).unwrap();
        assert_eq!(p.pts, 0);
        assert_eq!(remaining, VQ_MAX_PACKETS - 1);
        assert!(t.join().unwrap()); // 공간이 생겨 대기하던 push 성공

        let (q3, s3) = (q.clone(), stop.clone());
        let t = thread::spawn(move || q3.push(Packet { data: vec![0; 10], emitted:0, pts: 100 }, &s3));
        thread::sleep(Duration::from_millis(150));
        stop.store(true, Ordering::SeqCst);
        assert!(!t.join().unwrap());
        assert!(q.pop(&stop).is_none());
    }

    #[test]
    fn server_args_are_unquoted_and_complete() {
        let a = server_args("emulator-5554", "/data/local/tmp/x.jar", 0x1234abc, 8, 1280, 60,true);
        assert!(a.contains(&"audio=true".to_string()));
        assert!(a.iter().all(|s| !s.contains('"') && !s.contains('\'') && !s.contains(' ')));
        assert_eq!(&a[..3], &["-s", "emulator-5554", "shell"]);
        assert!(a.contains(&"CLASSPATH=/data/local/tmp/x.jar".to_string()));
        assert!(a.contains(&"scid=01234abc".to_string()));
        assert!(a.contains(&"video_bit_rate=8000000".to_string()));
        assert!(a.contains(&"max_size=1280".to_string()));
        assert!(a.contains(&"max_fps=60".to_string()));
        assert!(a.contains(&"cleanup=false".to_string()));
        let b = server_args("s", "/r.jar", 1, 4, 0, 0,false);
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
}
