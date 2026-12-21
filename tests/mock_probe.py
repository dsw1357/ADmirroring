"""mock_probe.py - 실제 flow.dll 을 가짜 adb/서버(mock_stream.exe)에 붙이는 Windows x64 회귀 시험.
물리 기기/외부 네트워크/외부 의존성 없음 (127.0.0.1 루프백 + 임시 폴더만 사용, 입력/오디오 없음).
사용: python -I mock_probe.py <flow.dll+video.dll 폴더> <mock_stream.exe 절대경로> <synthetic.h264 절대경로> [auto] [latest] [software]
"""
import ctypes as c, os, shutil, sys, tempfile, threading, time
from pathlib import Path

NONE = 2**31 - 1
START, LEN, MS = 300, 120, 300   # mock 과 공유: 지연 스파이크 시작 프레임, 길이(프레임), 지연(ms)
TOTAL = START + LEN + 180        # 수신 프레임이 이 값에 도달하면 관측 종료
fails = []


def check(ok, msg):
    print(('PASS ' if ok else 'FAIL ') + msg, flush=True)
    if not ok:
        fails.append(msg)


def warn(ok, msg):
    if not ok:
        print('WARN ' + msg, flush=True)


def run(dll, hwnd, mock, src, opts):
    d = dll.flow_diag
    a = (c.c_int * 12)()
    M = dict.fromkeys((9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 'delay', 'base13'), 0)

    def st():
        dll.flow_stats(a, 12)
        return list(a)   # 0 state,1 w,2 h,3 received,4 presented,5 last_us,6 mode,7 skipped,8 error,9 delay,10 cost,11 decoded

    def sample():
        s = st()
        if s[3] > 0:
            for k in (9, 10, 11, 12, 13, 14, 15, 17, 18):
                M[k] = max(M[k], d(k))
            age = d(16)
            if age != NONE:
                M[16] = max(M[16], age)
            M['delay'] = max(M['delay'], s[9])
            if START - 60 <= s[3] <= START - 5:       # 스파이크 직전 기준선 구간
                M['base13'] = max(M['base13'], d(13))
        return s

    def wait(pred, timeout):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            s = sample()
            if s[0] < 0 or pred(s):
                return s
            time.sleep(0.01)
        return None

    def ack(req, timeout=4.0):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            sample()
            if d(5) == req:
                time.sleep(0.05)   # 같은 패킷의 6/7/8 이 안정되도록
                return tuple(d(k) for k in (5, 6, 7, 8))
            time.sleep(0.01)
        return None

    def cfg(req, size, fps, mbps, flags):
        r = dll.flow_config(req, size, fps, mbps, flags)
        check(r == 0, f'flow_config({req},{size},{fps},{mbps},{flags}) 큐 적재 rc={r}')
        return r == 0

    # --- 임시 폴더 안의 fixture/설정/더미 jar ---
    shutil.copyfile(src, 'fixture.h264')
    Path('mock_cfg.txt').write_text(f'spike_start={START}\nspike_len={LEN}\nspike_ms={MS}\nmax_seconds=45\n')
    jar = Path('dummy.jar').resolve()
    jar.write_bytes(b'PK\x05\x06' + bytes(18))

    check(dll.flow_config(1, 0, 60, 8, 0) < 0, '세션 시작 전 flow_config 는 실패(<0)')
    dll.flow_options(int('latest' in opts), int('auto' in opts))
    rc = dll.flow_start(os.fsencode(mock), os.fsencode(jar), b'MOCK', hwnd, 0, 60, 16, int('software' in opts), 0, 0)
    check(rc == 0, f'flow_start rc={rc}')
    if rc != 0:
        return
    stopped = False
    try:
        s = wait(lambda s: s[0] == 2 and s[4] >= 30, 25)
        check(bool(s) and s[0] == 2 and s[4] >= 30, f'영상 시작/표시 stats={s}')
        if not s or s[0] != 2:
            return
        check((d(5), d(6), d(7), d(8)) == (0, 60, 16, 0), f'초기 ack(id,fps,Mbps,result)={(d(5), d(6), d(7), d(8))}')
        # 서버가 거절해야 하는 잘못된 인자는 DLL 단계에서 <0 이어야 하고 mock 에 도달하면 안 된다.
        for bad in ((0, 0, 60, 8, 0), (9, 100, 60, 8, 0), (9, 0, 241, 8, 0), (9, 0, 60, 0, 0), (9, 0, 60, 51, 0)):
            check(dll.flow_config(*bad) < 0, f'flow_config{bad} 는 실패(<0)')

        # type 20: 비트레이트만 변경 -> ack, 동기 프레임 요청, 동적 제어 실패(-2) 후 설정 유지, rebuild 폴백
        def step(args, exp, what):
            if cfg(*args):
                got = ack(args[0])
                check(got == exp, f'{what}: ack(id,fps,Mbps,result) 기대 {exp} 실제 {got}')

        step((1, 0, 60, 8, 0), (1, 60, 8, 1), '비트레이트 전용')
        step((2, 0, 60, 8, 1), (2, 60, 8, 1), 'sync 프레임 요청')
        step((3, 0, 60, 50, 0), (3, 60, 8, -2), '동적 제어 실패 -2 + 직전 설정 유지')
        step((4, 0, 60, 50, 2), (4, 60, 50, 1), 'rebuild 폴백')
        step((5, 0, 60, 16, 0), (5, 60, 16, 1), '설정 복원')

        # 스파이크(+300ms, 2초) 와 회복 관측
        s = wait(lambda s: s[3] >= TOTAL, 40)
        check(bool(s) and s[0] >= 0 and s[3] >= TOTAL, f'{TOTAL} 프레임 수신 stats={s}')
        time.sleep(0.3)
        s = sample()
        print('METRICS', {k: M[k] for k in M}, 'diag12', d(12), 'stats', s, flush=True)
        check(M['base13'] < 250, f'스파이크 전 기준선 diag13 최대 {M["base13"]}ms < 250')
        check(M['delay'] >= 250, f'stats delay_ms 가 스파이크를 반영(세션 최소값 유지) 최대 {M["delay"]}ms >= 250')
        for k in (13, 14, 17):
            check(M[k] >= 1000, f'diag{k} 연속 지연 지속시간 최대 {M[k]}ms >= 1000')
        check(250 <= M[15] <= 1500, f'diag15 30s 최대 지연 {M[15]}ms (250..1500)')
        check(d(13) == 0 and d(14) == 0 and d(17) == 0 and s[9] < 150,
              f'회복 후 diag13/14/17={d(13)}/{d(14)}/{d(17)} delay_ms={s[9]} 모두 정상')
        check(0 < M[16] < 1000, f'diag16 마지막 패킷 경과 최대 {M[16]}ms (0..1000)')
        warn(M[11] >= 150, f'diag11 롤링 P95 가 스파이크를 반영하지 않음({M[11]})')
        warn(M[18] > 0, f'diag18 30s 평균이 0 ({M[18]})')
        warn(M[9] >= 0 and M[10] >= 0, f'diag9/10 음수 ({M[9]}/{M[10]})')
        check(s[0] == 2 and s[8] == 0, f'세션 정상 state={s[0]} error={s[8]}')
        check(s[1] == 1920 and s[2] == 824, f'디코드 해상도 {s[1]}x{s[2]}')
        check(s[4] >= 300 and s[11] >= 300, f'표시/디코드 프레임 presented={s[4]} decoded={s[11]} received={s[3]}')

        # 종료는 제한 시간 안에
        stopped = True
        t = time.perf_counter()
        th = threading.Thread(target=dll.flow_stop, daemon=True)
        th.start()
        th.join(15)
        dt = time.perf_counter() - t
        if th.is_alive():
            print('FAIL flow_stop 15초 내 반환 안 함', flush=True)
            os._exit(3)
        check(dt < 5.0, f'flow_stop 소요 {dt:.2f}s < 5s')
        s = st()
        check(s[0] == 0 and s[8] == 0, f'종료 후 state={s[0]} error={s[8]}')
    finally:
        if not stopped:
            dll.flow_stop()

    # --- mock 로그 검증 ---
    lines = Path('mock_log.txt').read_text(errors='replace').splitlines() if Path('mock_log.txt').exists() else []
    has = lambda t: any(t in l for l in lines)
    start = next((l for l in lines if l.startswith('START ')), '')
    check('version=3.3.3' in start and ' video_codec=h264' in start and ' audio=false' in start,
          'mock 이 받은 서버 인자: 3.3.3/h264/audio=false')
    check('video_bit_rate=16000000' in start and 'max_fps=60' in start, 'mock 이 받은 서버 인자: 16Mbps/60fps')
    check(('latest_frame=true' in start) == ('latest' in opts), f'latest_frame 옵션 전달 일치 (latest={"latest" in opts})')
    t20 = [l for l in lines if l.startswith('T20 ')]
    check(len(t20) == 5 if 'auto' not in opts else len(t20) >= 5, f'type 20 수신 {len(t20)}건 (잘못된 인자는 전송 안 됨)')
    check(has('T20 req=1 size=0 fps=60 mbps=8 flags=0 path=setparams result=1'), 'log: 비트레이트 전용 setparams')
    check(has('SYNC req=2 explicit=1'), 'log: 동기 프레임 요청(type 20 flags bit0) 수신')
    check(has('SYNC autonomous') == ('auto' in opts), 'type 21 자동 재동기화 설정 확인')
    check(has('T20 req=3 size=0 fps=60 mbps=50 flags=0 path=setparams result=-2'), 'log: 동적 제어 실패 -2')
    check(has('T20 req=4 size=0 fps=60 mbps=50 flags=2 path=rebuild result=1'), 'log: rebuild 폴백 수락')
    check(not has('UNKNOWN') and not has('ERR '), 'log: 알 수 없는 컨트롤 타입/mock 오류 없음')
    check(has('EXIT reason='), 'log: mock 이 소켓 종료로 스스로 정상 종료(강제 kill 아님)')
    if fails:
        print('--- mock_log tail ---\n' + '\n'.join(lines[-25:]), flush=True)


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2
    dlldir, mock, src = (Path(p) for p in sys.argv[1:4])
    opts = {x.lower() for x in sys.argv[4:]}
    if not (dlldir.is_dir() and (dlldir / 'flow.dll').is_file() and mock.is_absolute() and mock.is_file()
            and src.is_absolute() and src.is_file()):
        print('인자 오류: argv[1]=flow.dll 폴더, argv[2]/argv[3]=존재하는 절대경로')
        return 2
    dlldir = dlldir.resolve()
    os.add_dll_directory(str(dlldir))
    dll = c.CDLL(str(dlldir / 'flow.dll'))
    try:
        dll.flow_options.argtypes = [c.c_int, c.c_int]
        dll.flow_options.restype = None
        dll.flow_config.argtypes = [c.c_int] * 5
        dll.flow_config.restype = c.c_int
    except AttributeError as e:
        print('FAIL 새 C ABI 내보내기 누락:', e)
        return 2
    dll.flow_diag.argtypes = [c.c_int]
    dll.flow_diag.restype = c.c_int
    dll.flow_start.argtypes = [c.c_char_p] * 3 + [c.c_void_p] + [c.c_int] * 6
    dll.flow_start.restype = c.c_int
    dll.flow_stats.argtypes = [c.POINTER(c.c_int), c.c_int]
    dll.flow_stop.argtypes = []

    u = c.WinDLL('user32')
    u.CreateWindowExW.restype = c.c_void_p
    u.CreateWindowExW.argtypes = [c.c_uint, c.c_wchar_p, c.c_wchar_p, c.c_uint, c.c_int, c.c_int, c.c_int, c.c_int,
                                  c.c_void_p, c.c_void_p, c.c_void_p, c.c_void_p]
    u.DestroyWindow.argtypes = [c.c_void_p]
    hwnd = u.CreateWindowExW(0x08000080, "STATIC", "admirroring mock test", 0x90000004, -20000, -20000, 1280, 720,
                             None, None, None, None)
    if not hwnd:
        print('FAIL 숨김 창 생성 실패')
        return 2
    old = os.getcwd()
    kw = {'ignore_cleanup_errors': True} if sys.version_info >= (3, 10) else {}
    try:
        with tempfile.TemporaryDirectory(prefix='flowmock_', **kw) as td:
            os.chdir(td)          # mock 이 상속받는 작업 폴더 = 격리된 임시 폴더
            try:
                run(dll, hwnd, mock, src, opts)
            finally:
                os.chdir(old)
    finally:
        u.DestroyWindow(c.c_void_p(hwnd))
    print('RESULT', 'FAIL' if fails else 'PASS', flush=True)
    return 1 if fails else 0


if __name__ == '__main__':
    sys.exit(main())
