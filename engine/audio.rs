//! scrcpy 3.3.3 raw PCM 오디오 수신 + winmm waveOut 재생 (Windows x64, std 전용).
//!
//! 스트림 형식: [codec id: u32 BE] 이후 반복 [pts_flags: u64 BE][len: u32 BE][payload].
//! payload = PCM S16LE, 스테레오, 48000 Hz.
//!
//! 지연 설계: 10 ms 버퍼 6개 링(최대 60 ms) + 스테이징 최대 10 ms.
//! 링이 가득 차면 새 데이터를 버리고(쌓아두지 않음), 언더런이 나면 일시정지 후
//! PREFILL 개가 찰 때까지 기다렸다가 재개한다.

use std::convert::Infallible;
use std::ffi::c_void;
use std::io::Read;
use std::net::TcpStream;
use std::sync::atomic::{AtomicBool, AtomicI32, Ordering};
use std::time::{Duration, Instant};

const ST_WAITING: i32 = 1;
const ST_PLAYING: i32 = 2;
const ST_DISABLED: i32 = -1;
const ST_AUDIO_ERROR: i32 = -2;
const ST_DISCONNECTED: i32 = -3;

const CODEC_RAW: u32 = 0x0072_6177; // 3.3.3 uses NUL + raw
const MAX_PACKET_LEN: usize = 1 << 20;
const PTS_CONFIG_FLAG: u64 = 1 << 63;
const PTS_KEY_FRAME_FLAG: u64 = 1 << 62;
const PTS_MASK: u64 = PTS_KEY_FRAME_FLAG - 1;

const SAMPLE_RATE: u32 = 48_000;
const CHANNELS: u16 = 2;
const BITS_PER_SAMPLE: u16 = 16;
const FRAME_BYTES: usize = (CHANNELS as usize) * (BITS_PER_SAMPLE as usize / 8);
const BUF_FRAMES: usize = 480; // 10 ms
const BUF_BYTES: usize = BUF_FRAMES * FRAME_BYTES;
const NUM_BUFS: usize = 6;
const PREFILL: usize = 2;

const READ_TIMEOUT: Duration = Duration::from_millis(100);
const REOPEN_INTERVAL: Duration = Duration::from_secs(2);
const SCRATCH_BYTES: usize = 4096;

// ---------------------------------------------------------------------------
// 프로토콜 파싱 (순수 함수)
// ---------------------------------------------------------------------------

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
enum Codec {
    Raw,
    Disabled,
    Unknown(u32),
}

fn parse_codec(b: [u8; 4]) -> Codec {
    match u32::from_be_bytes(b) {
        CODEC_RAW => Codec::Raw,
        0 | 1 => Codec::Disabled,
        other => Codec::Unknown(other),
    }
}

#[allow(dead_code)]
#[derive(Debug, PartialEq, Eq, Clone, Copy)]
struct PacketHeader {
    pts: u64,
    config: bool,
    key_frame: bool,
    len: usize,
}

fn parse_header(b: &[u8; 12]) -> Option<PacketHeader> {
    let mut f = [0u8; 8];
    f.copy_from_slice(&b[..8]);
    let pts_flags = u64::from_be_bytes(f);
    let len = u32::from_be_bytes([b[8], b[9], b[10], b[11]]) as usize;
    if len > MAX_PACKET_LEN {
        return None;
    }
    Some(PacketHeader {
        pts: pts_flags & PTS_MASK,
        config: pts_flags & PTS_CONFIG_FLAG != 0,
        key_frame: pts_flags & PTS_KEY_FRAME_FLAG != 0,
        len,
    })
}

// ---------------------------------------------------------------------------
// winmm FFI (x64 ABI)
// ---------------------------------------------------------------------------

type Hwaveout = *mut c_void;

// 헤더는 pack(1) 이지만 모든 필드가 자연 정렬 위치라 오프셋이 같다. 크기 18 -> 20 이어도
// winmm 은 앞 16/18 바이트만 읽으므로 안전하다.
#[repr(C)]
struct WaveFormatEx {
    format_tag: u16,
    channels: u16,
    samples_per_sec: u32,
    avg_bytes_per_sec: u32,
    block_align: u16,
    bits_per_sample: u16,
    cb_size: u16,
}

#[repr(C)]
struct WaveHdr {
    lp_data: *mut u8,
    dw_buffer_length: u32,
    dw_bytes_recorded: u32,
    dw_user: usize,
    dw_flags: u32,
    dw_loops: u32,
    lp_next: *mut WaveHdr,
    reserved: usize,
}

#[cfg(target_pointer_width = "64")]
const _: () = assert!(std::mem::size_of::<WaveHdr>() == 48);
const _: () = assert!(std::mem::size_of::<WaveFormatEx>() >= 18);

const WAVE_MAPPER: u32 = 0xFFFF_FFFF;
const WAVE_FORMAT_PCM: u16 = 1;
const CALLBACK_NULL: u32 = 0;
const WHDR_DONE: u32 = 0x0000_0001;
const WHDR_PREPARED: u32 = 0x0000_0002;
const MMSYSERR_NOERROR: u32 = 0;
const WAVERR_STILLPLAYING: u32 = 33;
const HDR_SIZE: u32 = std::mem::size_of::<WaveHdr>() as u32;

#[allow(non_snake_case)]
#[link(name = "winmm")]
extern "system" {
    fn waveOutOpen(
        phwo: *mut Hwaveout,
        device_id: u32,
        pwfx: *const WaveFormatEx,
        callback: usize,
        instance: usize,
        flags: u32,
    ) -> u32;
    fn waveOutClose(hwo: Hwaveout) -> u32;
    fn waveOutPrepareHeader(hwo: Hwaveout, pwh: *mut WaveHdr, cbwh: u32) -> u32;
    fn waveOutUnprepareHeader(hwo: Hwaveout, pwh: *mut WaveHdr, cbwh: u32) -> u32;
    fn waveOutWrite(hwo: Hwaveout, pwh: *mut WaveHdr, cbwh: u32) -> u32;
    fn waveOutReset(hwo: Hwaveout) -> u32;
    fn waveOutPause(hwo: Hwaveout) -> u32;
    fn waveOutRestart(hwo: Hwaveout) -> u32;
}

// ---------------------------------------------------------------------------
// waveOut 플레이어
// ---------------------------------------------------------------------------

/// 헤더/PCM 버퍼는 힙에 고정 할당되며 Player 가 이동해도 주소가 변하지 않는다.
/// 큐에 들어간 버퍼는 링 순서(head 부터 queued 개)로만 쓰고, DONE 확인 후에만 재사용한다.
struct Player {
    hwo: Hwaveout,
    hdrs: *mut WaveHdr,
    pcm: *mut u8,
    head: usize,
    queued: usize,
    staging: [u8; BUF_BYTES],
    fill: usize,
    paused: bool,
    submitted: bool,
}

impl Player {
    fn open() -> Result<Player, u32> {
        let fmt = WaveFormatEx {
            format_tag: WAVE_FORMAT_PCM,
            channels: CHANNELS,
            samples_per_sec: SAMPLE_RATE,
            avg_bytes_per_sec: SAMPLE_RATE * FRAME_BYTES as u32,
            block_align: FRAME_BYTES as u16,
            bits_per_sample: BITS_PER_SAMPLE,
            cb_size: 0,
        };
        let mut hwo: Hwaveout = std::ptr::null_mut();
        let r = unsafe { waveOutOpen(&mut hwo, WAVE_MAPPER, &fmt, 0, 0, CALLBACK_NULL) };
        if r != MMSYSERR_NOERROR {
            return Err(r);
        }
        if hwo.is_null() {
            return Err(u32::MAX);
        }

        let pcm = Box::into_raw(vec![0u8; NUM_BUFS * BUF_BYTES].into_boxed_slice()) as *mut u8;
        let hdrs: Box<[WaveHdr]> = (0..NUM_BUFS)
            .map(|i| WaveHdr {
                lp_data: unsafe { pcm.add(i * BUF_BYTES) },
                dw_buffer_length: BUF_BYTES as u32,
                dw_bytes_recorded: 0,
                dw_user: 0,
                dw_flags: 0,
                dw_loops: 0,
                lp_next: std::ptr::null_mut(),
                reserved: 0,
            })
            .collect::<Vec<_>>()
            .into_boxed_slice();
        let hdrs = Box::into_raw(hdrs) as *mut WaveHdr;

        // 이후 실패 시 Drop 이 reset/unprepare/close/해제를 담당한다.
        let p = Player {
            hwo,
            hdrs,
            pcm,
            head: 0,
            queued: 0,
            staging: [0; BUF_BYTES],
            fill: 0,
            paused: false,
            submitted: false,
        };
        for i in 0..NUM_BUFS {
            let r = unsafe { waveOutPrepareHeader(p.hwo, p.hdr(i), HDR_SIZE) };
            if r != MMSYSERR_NOERROR {
                return Err(r);
            }
        }
        // 프리필을 위해 정지 상태로 시작
        let r = unsafe { waveOutPause(p.hwo) };
        if r != MMSYSERR_NOERROR {
            return Err(r);
        }
        let mut p = p;
        p.paused = true;
        Ok(p)
    }

    fn hdr(&self, i: usize) -> *mut WaveHdr {
        debug_assert!(i < NUM_BUFS);
        unsafe { self.hdrs.add(i) }
    }

    fn flags(&self, i: usize) -> u32 {
        unsafe { std::ptr::read_volatile(std::ptr::addr_of!((*self.hdr(i)).dw_flags)) }
    }

    /// 완료된 버퍼 회수. 큐가 비면(언더런) 일시정지로 전환한다.
    fn reap(&mut self) -> Result<(), u32> {
        while self.queued > 0 && self.flags(self.head) & WHDR_DONE != 0 {
            self.head = (self.head + 1) % NUM_BUFS;
            self.queued -= 1;
        }
        if self.queued == 0 && !self.paused && self.submitted {
            let r = unsafe { waveOutPause(self.hwo) };
            if r != MMSYSERR_NOERROR {
                return Err(r);
            }
            self.paused = true;
        }
        Ok(())
    }

    fn resume(&mut self) -> Result<(), u32> {
        let r = unsafe { waveOutRestart(self.hwo) };
        if r != MMSYSERR_NOERROR {
            return Err(r);
        }
        self.paused = false;
        Ok(())
    }

    fn submit(&mut self) -> Result<(), u32> {
        self.reap()?;
        if self.queued == NUM_BUFS {
            // 장치가 바쁨: 쌓지 않고 버린다.
            self.fill = 0;
            return Ok(());
        }
        let idx = (self.head + self.queued) % NUM_BUFS;
        let h = self.hdr(idx);
        let r = unsafe {
            std::ptr::copy_nonoverlapping(self.staging.as_ptr(), (*h).lp_data, BUF_BYTES);
            waveOutWrite(self.hwo, h, HDR_SIZE)
        };
        if r != MMSYSERR_NOERROR {
            return Err(r);
        }
        self.queued += 1;
        self.fill = 0;
        self.submitted = true;
        if self.paused && self.queued >= PREFILL {
            self.resume()?;
        }
        Ok(())
    }

    fn push(&mut self, mut data: &[u8]) -> Result<(), u32> {
        while !data.is_empty() {
            let n = (BUF_BYTES - self.fill).min(data.len());
            self.staging[self.fill..self.fill + n].copy_from_slice(&data[..n]);
            self.fill += n;
            data = &data[n..];
            if self.fill == BUF_BYTES {
                self.submit()?;
            }
        }
        Ok(())
    }

    /// 데이터가 없는 틱: 회수하고, 프리필 대기 중 멈춘 큐를 재개한다.
    fn idle(&mut self) -> Result<(), u32> {
        self.reap()?;
        if self.paused && self.queued > 0 {
            self.resume()?;
        }
        Ok(())
    }
}

impl Drop for Player {
    fn drop(&mut self) {
        let mut buffers_free = true;
        unsafe {
            waveOutReset(self.hwo); // 큐의 모든 버퍼를 DONE 으로 반환
            for i in 0..NUM_BUFS {
                if self.flags(i) & WHDR_PREPARED == 0 {
                    continue;
                }
                let mut tries = 0;
                loop {
                    let r = waveOutUnprepareHeader(self.hwo, self.hdr(i), HDR_SIZE);
                    if r == MMSYSERR_NOERROR {
                        break;
                    }
                    if r == WAVERR_STILLPLAYING && tries < 25 {
                        tries += 1;
                        waveOutReset(self.hwo);
                        std::thread::sleep(Duration::from_millis(2));
                        continue;
                    }
                    buffers_free = false;
                    break;
                }
            }
            for _ in 0..25 {
                if waveOutClose(self.hwo) != WAVERR_STILLPLAYING {
                    break;
                }
                waveOutReset(self.hwo);
                std::thread::sleep(Duration::from_millis(2));
            }
            if buffers_free {
                drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(self.hdrs, NUM_BUFS)));
                drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(
                    self.pcm,
                    NUM_BUFS * BUF_BYTES,
                )));
            }
            // buffers_free == false 면 winmm 이 아직 포인터를 쥐고 있을 수 있으므로 의도적으로 누수시킨다.
        }
    }
}

// ---------------------------------------------------------------------------
// 출력 싱크: 재생 실패 시에도 스트림은 계속 소비하고 주기적으로 재오픈
// ---------------------------------------------------------------------------

struct Sink<'a> {
    status: &'a AtomicI32,
    player: Option<Player>,
    next_open: Instant,
    playing: bool,
}

impl<'a> Sink<'a> {
    fn new(status: &'a AtomicI32) -> Self {
        Sink { status, player: None, next_open: Instant::now(), playing: false }
    }

    fn fail(&mut self) {
        self.player = None;
        self.playing = false;
        self.next_open = Instant::now() + REOPEN_INTERVAL;
        self.status.store(ST_AUDIO_ERROR, Ordering::Relaxed);
    }

    fn push(&mut self, data: &[u8]) {
        if self.player.is_none() {
            if Instant::now() < self.next_open {
                return;
            }
            match Player::open() {
                Ok(p) => self.player = Some(p),
                Err(_) => {
                    self.fail();
                    return;
                }
            }
        }
        let (ok, submitted) = match self.player.as_mut() {
            Some(p) => (p.push(data).is_ok(), p.submitted),
            None => return,
        };
        if !ok {
            self.fail();
        } else if submitted && !self.playing {
            self.playing = true;
            self.status.store(ST_PLAYING, Ordering::Relaxed);
        }
    }

    fn idle(&mut self) {
        let ok = match self.player.as_mut() {
            Some(p) => p.idle().is_ok(),
            None => true,
        };
        if !ok {
            self.fail();
        }
    }
}

// ---------------------------------------------------------------------------
// 소켓 읽기
// ---------------------------------------------------------------------------

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
enum End {
    Stop,
    Disabled,
    Lost,
    BadProtocol,
}

/// 최소 1바이트를 읽는다. 타임아웃마다 stop 확인 및 idle 호출.
fn read_some(
    s: &mut TcpStream,
    buf: &mut [u8],
    stop: &AtomicBool,
    idle: &mut dyn FnMut(),
) -> Result<usize, End> {
    debug_assert!(!buf.is_empty());
    use std::io::ErrorKind::{Interrupted, TimedOut, WouldBlock};
    loop {
        if stop.load(Ordering::Relaxed) {
            return Err(End::Stop);
        }
        match s.read(buf) {
            Ok(0) => return Err(End::Lost),
            Ok(n) => return Ok(n),
            Err(e) => match e.kind() {
                WouldBlock | TimedOut => idle(),
                Interrupted => {}
                _ => return Err(End::Lost),
            },
        }
    }
}

fn read_full(
    s: &mut TcpStream,
    buf: &mut [u8],
    stop: &AtomicBool,
    idle: &mut dyn FnMut(),
) -> Result<(), End> {
    let mut filled = 0;
    while filled < buf.len() {
        filled += read_some(s, &mut buf[filled..], stop, idle)?;
    }
    Ok(())
}

fn session(
    s: &mut TcpStream,
    stop: &AtomicBool,
    status: &AtomicI32,
) -> Result<Infallible, End> {
    let mut id = [0u8; 4];
    read_full(s, &mut id, stop, &mut || {})?;
    match parse_codec(id) {
        Codec::Raw => {}
        Codec::Disabled => return Err(End::Disabled),
        Codec::Unknown(_) => return Err(End::BadProtocol),
    }

    let mut sink = Sink::new(status);
    let mut scratch = [0u8; SCRATCH_BYTES];
    loop {
        let mut raw = [0u8; 12];
        read_full(s, &mut raw, stop, &mut || sink.idle())?;
        let h = parse_header(&raw).ok_or(End::BadProtocol)?;

        let mut remaining = h.len;
        while remaining > 0 {
            let want = remaining.min(SCRATCH_BYTES);
            let n = read_some(s, &mut scratch[..want], stop, &mut || sink.idle())?;
            remaining -= n;
            // config 패킷은 raw 에서 쓰이지 않으므로 버린다. 스트림은 연속 바이트로 취급(프레임 경계 무관).
            if !h.config {
                sink.push(&scratch[..n]);
            }
        }
    }
}

/// scrcpy 오디오 소켓을 읽어 재생한다. stop 이 설정되거나 연결이 끊길 때까지 반환하지 않는다.
/// status: 1=대기 2=재생 -1=기기 오디오 비활성 -2=Windows 오디오 출력 오류 -3=연결 끊김/프로토콜 오류
pub fn run(mut s: TcpStream, stop: &AtomicBool, status: &AtomicI32) {
    status.store(ST_WAITING, Ordering::Relaxed);
    if s.set_read_timeout(Some(READ_TIMEOUT)).is_err() {
        status.store(ST_DISCONNECTED, Ordering::Relaxed);
        return;
    }
    let end = match session(&mut s, stop, status) {
        Err(e) => e,
        Ok(never) => match never {},
    };
    match end {
        End::Stop => {}
        End::Disabled => status.store(ST_DISABLED, Ordering::Relaxed),
        End::Lost | End::BadProtocol => status.store(ST_DISCONNECTED, Ordering::Relaxed),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;
    use std::net::TcpListener;

    fn pair() -> (TcpStream, TcpStream) {
        let l = TcpListener::bind("127.0.0.1:0").unwrap();
        let c = TcpStream::connect(l.local_addr().unwrap()).unwrap();
        let (s, _) = l.accept().unwrap();
        (c, s)
    }

    fn run_with(bytes: &[u8]) -> i32 {
        let (mut client, server) = pair();
        client.write_all(bytes).unwrap();
        drop(client);
        let stop = AtomicBool::new(false);
        let status = AtomicI32::new(0);
        run(server, &stop, &status);
        status.load(Ordering::Relaxed)
    }

    fn header(pts_flags: u64, len: u32) -> Vec<u8> {
        let mut v = pts_flags.to_be_bytes().to_vec();
        v.extend_from_slice(&len.to_be_bytes());
        v
    }

    #[test]
    fn codec_ids() {
        assert_eq!(parse_codec(*b"\0raw"), Codec::Raw);
        assert_eq!(parse_codec([0, 0, 0, 0]), Codec::Disabled);
        assert_eq!(parse_codec([0, 0, 0, 1]), Codec::Disabled);
        assert_eq!(parse_codec(*b"opus"), Codec::Unknown(0x6F70_7573));
    }

    #[test]
    fn header_fields() {
        let h = parse_header(header(PTS_CONFIG_FLAG | 5, 7).as_slice().try_into().unwrap()).unwrap();
        assert_eq!(h, PacketHeader { pts: 5, config: true, key_frame: false, len: 7 });
        let h = parse_header(header(PTS_KEY_FRAME_FLAG | 123_456, 1920).as_slice().try_into().unwrap())
            .unwrap();
        assert_eq!(h, PacketHeader { pts: 123_456, config: false, key_frame: true, len: 1920 });
    }

    #[test]
    fn header_rejects_oversize() {
        let ok = header(0, MAX_PACKET_LEN as u32);
        assert!(parse_header(ok.as_slice().try_into().unwrap()).is_some());
        let bad = header(0, MAX_PACKET_LEN as u32 + 1);
        assert!(parse_header(bad.as_slice().try_into().unwrap()).is_none());
    }

    #[test]
    fn layout() {
        assert_eq!(BUF_BYTES % FRAME_BYTES, 0);
        assert!(PREFILL < NUM_BUFS);
    }

    #[test]
    fn read_full_handles_short_reads_and_timeouts() {
        let (mut client, mut server) = pair();
        server.set_read_timeout(Some(Duration::from_millis(10))).unwrap();
        let t = std::thread::spawn(move || {
            for b in 0u8..12 {
                client.write_all(&[b]).unwrap();
                client.flush().unwrap();
                std::thread::sleep(Duration::from_millis(25));
            }
        });
        let stop = AtomicBool::new(false);
        let mut idles = 0;
        let mut buf = [0u8; 12];
        read_full(&mut server, &mut buf, &stop, &mut || idles += 1).unwrap();
        assert_eq!(buf, [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]);
        assert!(idles > 0);
        t.join().unwrap();
    }

    #[test]
    fn disabled_codec() {
        assert_eq!(run_with(&[0, 0, 0, 0]), ST_DISABLED);
        assert_eq!(run_with(&[0, 0, 0, 1]), ST_DISABLED);
    }

    #[test]
    fn bad_codec_and_early_eof() {
        assert_eq!(run_with(b"h264"), ST_DISCONNECTED);
        assert_eq!(run_with(&[0x72, 0x61]), ST_DISCONNECTED);
    }

    #[test]
    fn oversize_packet_is_protocol_error() {
        let mut v = b"\0raw".to_vec();
        v.extend(header(0, MAX_PACKET_LEN as u32 + 1));
        assert_eq!(run_with(&v), ST_DISCONNECTED);
    }

    #[test]
    fn config_and_empty_packets_are_skipped_without_device() {
        let mut v = b"\0raw".to_vec();
        v.extend(header(PTS_CONFIG_FLAG, 4));
        v.extend([1, 2, 3, 4]);
        v.extend(header(0, 0));
        // 이후 EOF -> 연결 끊김. 재생 장치는 열리지 않는다.
        assert_eq!(run_with(&v), ST_DISCONNECTED);
    }

    #[test]
    fn stop_exits_quickly() {
        let (client, server) = pair();
        let stop = AtomicBool::new(false);
        let status = AtomicI32::new(0);
        std::thread::scope(|sc| {
            let (stop_r, status_r) = (&stop, &status);
            let h = sc.spawn(move || run(server, stop_r, status_r));
            std::thread::sleep(Duration::from_millis(100));
            stop.store(true, Ordering::Relaxed);
            let t = Instant::now();
            h.join().unwrap();
            assert!(t.elapsed() < Duration::from_millis(500));
        });
        assert_eq!(status.load(Ordering::Relaxed), ST_WAITING);
        drop(client);
    }
}
