//! mock_stream.rs - flow.dll 회귀 시험용 가짜 adb + 가짜 scrcpy 서버 (std only).
//! 빌드: rustc --edition=2021 -O mock_stream.rs -o mock_stream.exe
//!
//! flow.dll 이 adb 로 호출하는 형태만 처리한다 (serial 은 반드시 MOCK, 그 외는 exit 1):
//!   adb -s MOCK push <jar> <remote>                    -> exit 0 (아무 것도 하지 않음)
//!   adb -s MOCK reverse localabstract:scrcpy_<scid8> tcp:<port> -> mock_state.txt 에 기록
//!   adb -s MOCK reverse --remove <name>                -> exit 0
//!   adb -s MOCK shell rm -f <path>                     -> exit 0 (실제 삭제 없음)
//!   adb -s MOCK shell CLASSPATH=.. app_process / com.genymobile.scrcpy.Server 3.3.3 k=v ..
//!        -> 가짜 서버: 127.0.0.1:<reverse 로 기록된 포트> 에 video -> control 순서로 접속
//!
//! 파일은 현재 작업 폴더(시험이 만든 임시 폴더)의 상대 경로만 쓴다:
//!   읽기: fixture.h264 (AnnexB, AUD 로 프레임 분리), mock_cfg.txt (선택, key=value)
//!   쓰기: mock_state.txt, mock_log.txt
//!
//! 비디오: NAR3 스트림 헤더 + 32바이트 BE 패킷 헤더 (pts/flags 8, len 4, emitted_us 8,
//!   reqId 4, fpsLimit 2, targetMbps 2, result 4). 60fps 페이싱, 지정 구간에 +spike_ms 지연 후 회복.
//! 컨트롤: type 20(12바이트) 처리/ack, 그 외 알려진 타입은 길이만큼 소비하고 로그.
//!   mock 규칙: setParameters 경로(크기/fps 불변, rebuild 없음)에서 mbps==50 이면 result=-2 (동적 제어 실패 모사).
//!   reqId 는 유효하면 항상 최신값을 에코하고 fps/mbps/size 는 result==1 일 때만 갱신한다.

use std::collections::HashMap;
use std::fs;
use std::io::{Read, Write};
use std::net::{Shutdown, SocketAddr, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

const SERIAL: &str = "MOCK";
const STATE: &str = "mock_state.txt";
const LOG: &str = "mock_log.txt";
const CFG: &str = "mock_cfg.txt";
const FIXTURE: &str = "fixture.h264";
const CODEC_NAR3: u32 = 0x4e41_5233;
const WIDTH: u32 = 1920;
const HEIGHT: u32 = 824;
const FPS: f64 = 60.0;
const BASE_US: i64 = 5_000_000;

#[cfg(windows)]
#[link(name = "winmm")]
extern "system" {
    fn timeBeginPeriod(p: u32) -> u32;
}

#[cfg(windows)]
fn fine_timer() {
    unsafe {
        timeBeginPeriod(1);
    }
}

#[cfg(not(windows))]
fn fine_timer() {}

fn log(m: &str) {
    if let Ok(mut f) = fs::OpenOptions::new().create(true).append(true).open(LOG) {
        let _ = writeln!(f, "{}", m);
    }
}

fn main() {
    let a: Vec<String> = std::env::args().skip(1).collect();
    std::process::exit(dispatch(&a));
}

fn dispatch(a: &[String]) -> i32 {
    if a.len() < 3 || a[0] != "-s" || a[1] != SERIAL {
        return 1;
    }
    let r = &a[3..];
    match a[2].as_str() {
        "push" if r.len() == 2 => {
            log("ADB push");
            0
        }
        "reverse" => reverse(r),
        "shell" => shell(r),
        _ => 1,
    }
}

fn reverse(r: &[String]) -> i32 {
    if r.len() == 2 && r[0] == "--remove" {
        log("ADB reverse_remove");
        return 0;
    }
    if r.len() != 2 {
        return 1;
    }
    let name_ok = r[0]
        .strip_prefix("localabstract:scrcpy_")
        .map_or(false, |s| s.len() == 8 && s.bytes().all(|b| b.is_ascii_hexdigit()));
    let port = r[1]
        .strip_prefix("tcp:")
        .and_then(|p| p.parse::<u16>().ok())
        .filter(|p| *p >= 1024);
    match (name_ok, port) {
        (true, Some(p)) => {
            if fs::write(STATE, format!("name={}\nport={}\n", r[0], p)).is_err() {
                return 1;
            }
            log(&format!("ADB reverse port={}", p));
            0
        }
        _ => {
            log("ADB reverse_bad");
            1
        }
    }
}

fn shell(r: &[String]) -> i32 {
    if r.len() == 3 && r[0] == "rm" && r[1] == "-f" {
        log("ADB shell_rm");
        return 0;
    }
    if r.len() < 5
        || !r[0].starts_with("CLASSPATH=")
        || r[1] != "app_process"
        || r[2] != "/"
        || r[3] != "com.genymobile.scrcpy.Server"
    {
        log("ADB shell_bad");
        return 1;
    }
    server(&r[4], &r[5..])
}

struct Cfg {
    spike_start: u64,
    spike_len: u64,
    spike_ms: f64,
    max_s: f64,
    spike_link: bool,
}

fn load_cfg() -> Cfg {
    let mut m: HashMap<String, f64> = HashMap::new();
    if let Ok(t) = fs::read_to_string(CFG) {
        for l in t.lines() {
            if let Some((k, v)) = l.split_once('=') {
                if let Ok(x) = v.trim().parse::<f64>() {
                    m.insert(k.trim().to_string(), x);
                }
            }
        }
    }
    let g = |k: &str, d: f64| *m.get(k).unwrap_or(&d);
    Cfg {
        spike_start: g("spike_start", 300.0) as u64,
        spike_len: g("spike_len", 120.0) as u64,
        spike_ms: g("spike_ms", 300.0),
        max_s: g("max_seconds", 45.0),
        spike_link: g("spike_link", 0.0) != 0.0,
    }
}

/// 프레임 n 의 전송 예정 지연(ms): 스파이크 구간은 일정(+spike_ms), 이후 120fps 속도로 따라잡으며 회복.
fn offset_ms(n: u64, c: &Cfg) -> f64 {
    let end = c.spike_start + c.spike_len;
    if n < c.spike_start {
        0.0
    } else if n < end {
        c.spike_ms
    } else {
        (c.spike_ms - (n - end) as f64 * (1000.0 / 120.0)).max(0.0)
    }
}

#[derive(Clone, Copy)]
struct Ack {
    req: u32,
    size: u32,
    fps: u32,
    mbps: u32,
    result: i32,
}

/// AUD(00 00 00 01 09) 기준 프레임 분리: (시작, 끝, IDR 포함 여부).
fn split_frames(x: &[u8]) -> Vec<(usize, usize, bool)> {
    let mut starts = Vec::new();
    let mut i = 0;
    while i + 5 <= x.len() {
        if x[i] == 0 && x[i + 1] == 0 && x[i + 2] == 0 && x[i + 3] == 1 && x[i + 4] == 9 {
            starts.push(i);
            i += 5;
        } else {
            i += 1;
        }
    }
    if starts.is_empty() {
        return Vec::new();
    }
    starts.push(x.len());
    starts.windows(2).map(|w| (w[0], w[1], has_idr(&x[w[0]..w[1]]))).collect()
}

fn has_idr(f: &[u8]) -> bool {
    let mut i = 0;
    while i + 4 <= f.len() {
        if f[i] == 0 && f[i + 1] == 0 && f[i + 2] == 1 && f[i + 3] & 0x1f == 5 {
            return true;
        }
        i += 1;
    }
    false
}

fn wait_until(at: Instant, stop: &AtomicBool) -> bool {
    loop {
        if stop.load(Ordering::Relaxed) {
            return false;
        }
        let now = Instant::now();
        if now >= at {
            return true;
        }
        let rem = at - now;
        if rem > Duration::from_millis(3) {
            thread::sleep((rem - Duration::from_millis(2)).min(Duration::from_millis(20)));
        } else {
            std::hint::spin_loop();
            thread::yield_now();
        }
    }
}

fn server(ver: &str, kv: &[String]) -> i32 {
    log(&format!("START version={} args={}", ver, kv.join(" ")));
    if ver != "3.3.3" {
        log("ERR bad_version");
        return 1;
    }
    let mut m: HashMap<&str, &str> = HashMap::new();
    for s in kv {
        if let Some((k, v)) = s.split_once('=') {
            m.insert(k, v);
        }
    }
    let num = |k: &str| m.get(k).and_then(|v| v.parse::<u32>().ok()).unwrap_or(0);
    if m.get("audio") != Some(&"false") || m.get("video_codec") != Some(&"h264") || m.get("control") != Some(&"true") {
        log("ERR unsupported_args");
        return 1;
    }
    // reverse 로 기록된 이름/포트와 scid 가 일치해야만 접속한다 (127.0.0.1 고정).
    let st = fs::read_to_string(STATE).unwrap_or_default();
    let (mut name, mut port) = ("", 0u16);
    for l in st.lines() {
        if let Some(v) = l.strip_prefix("name=") {
            name = v;
        }
        if let Some(v) = l.strip_prefix("port=") {
            port = v.parse().unwrap_or(0);
        }
    }
    let scid_ok = m.get("scid").map_or(false, |s| name == format!("localabstract:scrcpy_{}", s));
    if port < 1024 || !scid_ok {
        log("ERR state_mismatch");
        return 1;
    }
    let data = match fs::read(FIXTURE) {
        Ok(d) if d.len() <= (256 << 20) => d,
        _ => {
            log("ERR fixture");
            return 1;
        }
    };
    let frames = split_frames(&data);
    if frames.is_empty() {
        log("ERR fixture_no_aud");
        return 1;
    }
    let first_key = frames.iter().position(|f| f.2).unwrap_or(0);
    log(&format!(
        "FIXTURE frames={} keys={} first_key={}",
        frames.len(),
        frames.iter().filter(|f| f.2).count(),
        first_key
    ));
    let cfg = load_cfg();

    let addr = SocketAddr::from(([127, 0, 0, 1], port));
    let mut video = match TcpStream::connect_timeout(&addr, Duration::from_secs(3)) {
        Ok(s) => s,
        Err(_) => {
            log("ERR connect_video");
            return 1;
        }
    };
    let control = match TcpStream::connect_timeout(&addr, Duration::from_secs(3)) {
        Ok(s) => s,
        Err(_) => {
            log("ERR connect_control");
            return 1;
        }
    };
    let _ = video.set_nodelay(true);
    let _ = control.set_nodelay(true);

    let mut hdr = vec![0u8; 76];
    hdr[..4].copy_from_slice(b"MOCK");
    hdr[64..68].copy_from_slice(&CODEC_NAR3.to_be_bytes());
    hdr[68..72].copy_from_slice(&WIDTH.to_be_bytes());
    hdr[72..76].copy_from_slice(&HEIGHT.to_be_bytes());
    if video.write_all(&hdr).is_err() {
        log("ERR header_write");
        return 1;
    }

    let ack = Arc::new(Mutex::new(Ack {
        req: 0,
        size: num("max_size"),
        fps: num("max_fps"),
        mbps: num("video_bit_rate") / 1_000_000,
        result: 0,
    }));
    let sync = Arc::new(AtomicBool::new(false));
    let stop = Arc::new(AtomicBool::new(false));
    {
        let (a, s, p) = (ack.clone(), sync.clone(), stop.clone());
        thread::spawn(move || control_loop(control, a, s, p));
    }

    fine_timer();
    let t0 = Instant::now();
    let deadline = t0 + Duration::from_secs_f64(cfg.max_s);
    let (mut pos, mut n, mut prev) = (0usize, 0u64, t0);
    let reason = loop {
        let sched = t0 + Duration::from_secs_f64(n as f64 / FPS + offset_ms(n, &cfg) / 1000.0);
        let at = sched.max(prev);
        if at > deadline {
            break "timeout";
        }
        if !wait_until(at, &stop) {
            break "control_closed";
        }
        if sync.swap(false, Ordering::SeqCst) {
            pos = first_key; // 새 IDR 부터 다시 송출
        }
        let (s, e, key) = frames[pos];
        let now = Instant::now();
        let emitted = if cfg.spike_link { BASE_US + (n as i64) * 1_000_000 / 60 } else { BASE_US + now.duration_since(t0).as_micros() as i64 };
        let pts = BASE_US + (n as i64) * 1_000_000 / 60;
        let a = *ack.lock().unwrap_or_else(|e| e.into_inner());
        let mut pkt = Vec::with_capacity(32 + e - s);
        let flags = ((key as u64) << 62) | (pts as u64 & ((1u64 << 62) - 1));
        pkt.extend_from_slice(&flags.to_be_bytes());
        pkt.extend_from_slice(&((e - s) as u32).to_be_bytes());
        pkt.extend_from_slice(&emitted.to_be_bytes());
        pkt.extend_from_slice(&a.req.to_be_bytes());
        pkt.extend_from_slice(&(a.fps.min(65535) as u16).to_be_bytes());
        pkt.extend_from_slice(&(a.mbps.min(65535) as u16).to_be_bytes());
        pkt.extend_from_slice(&a.result.to_be_bytes());
        pkt.extend_from_slice(&data[s..e]);
        if video.write_all(&pkt).is_err() {
            break "video_closed";
        }
        prev = now;
        n += 1;
        pos = (pos + 1) % frames.len();
    };
    log(&format!("EXIT reason={} frames={}", reason, n));
    let _ = video.shutdown(Shutdown::Both);
    0
}

fn control_loop(mut s: TcpStream, ack: Arc<Mutex<Ack>>, sync: Arc<AtomicBool>, stop: Arc<AtomicBool>) {
    let mut t = [0u8; 1];
    while s.read_exact(&mut t).is_ok() {
        let need = match t[0] {
            0 => 13,
            2 => 31,
            10 => 1,
            18 | 19 => 2,
            20 => 11,
            21 => 0,
            x => {
                log(&format!("UNKNOWN control type={}", x));
                break;
            }
        };
        let mut b = [0u8; 32];
        if s.read_exact(&mut b[..need]).is_err() {
            break;
        }
        match t[0] {
            20 => on_flow(&b[..11], &ack, &sync),
            21 => {
                log("SYNC autonomous");
                sync.store(true, Ordering::SeqCst);
            }
            x => log(&format!("CTL type={} len={}", x, need + 1)),
        }
    }
    log("CONTROL_EOF");
    stop.store(true, Ordering::SeqCst);
}

/// type 20: reqId u32, maxSize u16, fps u16, Mbps u16, flags u8 (bit0 sync, bit1 force rebuild).
fn on_flow(b: &[u8], ack: &Mutex<Ack>, sync: &AtomicBool) {
    let req = u32::from_be_bytes([b[0], b[1], b[2], b[3]]);
    let size = u16::from_be_bytes([b[4], b[5]]) as u32;
    let fps = u16::from_be_bytes([b[6], b[7]]) as u32;
    let mbps = u16::from_be_bytes([b[8], b[9]]) as u32;
    let flags = b[10];
    let req_ok = (1..=i32::MAX as u32).contains(&req);
    let valid = req_ok
        && (size == 0 || (240..=4320).contains(&size))
        && fps <= 240
        && (1..=50).contains(&mbps)
        && flags <= 3;
    let rebuild = flags & 2 != 0;
    let mut a = ack.lock().unwrap_or_else(|e| e.into_inner());
    let path = if !valid {
        "invalid"
    } else if rebuild {
        "rebuild"
    } else if size == a.size && fps == a.fps {
        "setparams"
    } else {
        "restart"
    };
    let result = if !valid {
        -1
    } else if path == "setparams" && mbps == 50 {
        -2
    } else {
        1
    };
    if req_ok {
        a.req = req;
    }
    if result == 1 {
        a.size = size;
        a.fps = fps;
        a.mbps = mbps;
    }
    a.result = result;
    drop(a);
    if result == 1 {
        if flags & 1 != 0 {
            log(&format!("SYNC req={} explicit=1", req));
            sync.store(true, Ordering::SeqCst);
        } else if path != "setparams" {
            sync.store(true, Ordering::SeqCst); // 새 인코더는 IDR 로 시작
        }
    }
    log(&format!(
        "T20 req={} size={} fps={} mbps={} flags={} path={} result={}",
        req, size, fps, mbps, flags, path, result
    ));
}
