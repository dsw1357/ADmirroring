using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace Admirroring;

// 영상 크기/FPS 전환(type20 인코더 재설정) 중 입력 처리.
//
// 호출 규약 (모두 UI 스레드, 동기):
//   BeginVideoTransition()  실제 크기/fps 설정 명령(강제 재시작 포함) 직전. 이전 크기에서 활성 터치를 모두 뗀다.
//   EndVideoTransition()    요청한 크기의 영상 확인 또는 오류/시간 초과 시. 아직 눌려 있고 포커스가 있으면 새 크기에서 이어 간다.
// 전환 중에는 Touch()가 아무것도 보내지 않고(낡은 좌표 차단), 논리 상태(키 누름, WASD, 마우스 드래그)만 기록한다.
// 매크로/시퀀스/오토클릭/카메라 스트로크는 전환 시작 때 멈추며 절대 자동 재시작하지 않는다.
// Begin은 멱등(중복 호출은 시계만 갱신), End는 Begin 없이 호출해도 무해하다. End가 오지 않아도 20초 후 UpdateFrame에서 스스로 풀린다.
public sealed partial class Player
{
    const long TransitionTimeoutMs = 20000;
    bool _transition;
    long _transitionStart;
    readonly HashSet<Key> _resumeKeys = new();   // 전환으로 터치를 뗐지만 논리적으로 눌려 있는 클릭 매핑 키
    bool _resumeMouse;                           // 전환으로 터치를 뗐지만 마우스 버튼이 눌려 있음 (캡처 유지, _last가 복원 위치)

    internal void BeginVideoTransition()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(BeginVideoTransition); return; }
        _transitionStart = Environment.TickCount64;
        if (_transition) return;
        SuspendInputs();     // _transition 켜기 전에: 이전 크기 좌표로 up이 나가야 한다
        _transition = true;
        RefreshOverlay();
    }

    internal void EndVideoTransition()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(EndVideoTransition); return; }
        if (!_transition) return;
        _transition = false;
        ResumeInputs();
        RefreshOverlay();
    }

    void ExpireTransition()
    {
        if (_transition && Environment.TickCount64 - _transitionStart > TransitionTimeoutMs) EndVideoTransition();
    }

    // 활성 터치를 현재(이전) 크기에서 떼고 포인터를 반환한다. 논리 상태는 보존한다. 매크로/시퀀스는 기존처럼 정지.
    void SuspendInputs()
    {
        StopSequences();
        StopMacros();
        foreach (var kv in _held) { Touch(1, kv.Value.Id, kv.Value.X, kv.Value.Y); Free(kv.Value.Id); _resumeKeys.Add(kv.Key); }
        _held.Clear();
        if (_stickId >= 0) { Touch(1, _stickId, _stickAt.X, _stickAt.Y); Free(_stickId); _stickId = -1; }   // _wasd는 유지
        if (_mouseId >= 0) { Touch(1, _mouseId, _last.X, _last.Y); Free(_mouseId); _mouseId = -1; _resumeMouse = true; }
    }

    // 아직 눌려 있고 포커스/매핑/영상이 유효할 때만 새 크기에서 정규화 좌표로 다시 누른다. 아니면 논리 상태를 버린다.
    void ResumeInputs()
    {
        var keys = _resumeKeys.ToArray(); _resumeKeys.Clear();
        bool mouse = _resumeMouse; _resumeMouse = false;
        if (_transition || Editing || !StageFocused || _vw <= 0 || _vh <= 0)
        {
            _wasd.Clear();
            if (mouse) _surface.Capture(false);
            return;
        }
        foreach (var k in keys)
        {
            if (!_opt.Mapping || _held.ContainsKey(k) || _map.Find(k) is not { } b || b.RepeatMs > 0) continue;
            int id = Acquire();
            if (id < 0) continue;
            if (Touch(0, id, b.X, b.Y)) _held[k] = (id, b.X, b.Y); else Free(id);
        }
        if (_opt.Mapping && _wasd.Count > 0) UpdateStick(); else _wasd.Clear();
        if (mouse)
        {
            int id = Acquire();
            if (id >= 0 && Touch(0, id, _last.X, _last.Y)) _mouseId = id;
            else { if (id >= 0) Free(id); _surface.Capture(false); }
        }
    }

#if CHECKS
    List<(int Action, int Id, int X, int Y)>? _transitionLog;

    static (int X, int Y) CheckPx(double nx, double ny, int w, int h) =>
        (Math.Clamp((int)Math.Round(nx * (w - 1)), 0, w - 1), Math.Clamp((int)Math.Round(ny * (h - 1)), 0, h - 1));

    // 기기/실데이터 입력 없음: Touch()를 _transitionLog로 가로채고, 키맵/프리셋은 메모리상 값으로 교체한다.
    // (Player 생성자가 키맵/매크로 파일을 읽기만 하며, 저장은 하지 않는다.)
    public static async System.Threading.Tasks.Task CheckTransition()
    {
        void Need(bool ok, string what) { if (!ok) throw new InvalidOperationException("CheckTransition: " + what); }
        Player Make()
        {
            var opt = new Settings(); opt.Mapping = true;
            var p = new Player(opt);
            p._map = new KeyMapData(); p._presets = new();
            p._map.SetClick(Key.J, .8, .5); p._map.SetClick(Key.K, .2, .3); p._map.SetStick(.2, .7);
            p._transitionLog = new();
            p.UpdateFrame(1280, 720, "");
            p._transitionLog.Clear();
            return p;
        }
        var old = (W: 1280, H: 720); var nw = (W: 1920, H: 1080);

        {   // 1. 눌린 클릭 키: 이전 크기에서 up, 전환 중 주입 없음, 새 크기에서 복원. 전환 중 누른 키도 유지.
            var p = Make(); var log = p._transitionLog!;
            Need(p.MappedDown(Key.J, false) && log.Count == 1 && log[0].Action == 0 && p.Holding, "J down");
            int id = log[0].Id; var at = CheckPx(.8, .5, old.W, old.H);
            log.Clear();
            p.BeginVideoTransition(); p.BeginVideoTransition();   // 멱등
            Need(log.Count == 1 && log[0].Action == 1 && log[0].Id == id && (log[0].X, log[0].Y) == at, "이전 크기에서 up");
            Need(!p.Holding && p._used == 0, "Begin 후 포인터 반환");
            Need(p.MappedDown(Key.K, false) && log.Count == 1 && p._used == 0, "전환 중 K는 논리 상태만");
            Need(!p.Touch(0, 0, .5, .5) && log.Count == 1, "전환 중 Touch 차단");
            p.UpdateFrame(nw.W, nw.H, "");
            Need(log.Count == 1, "전환 중 크기 변경도 주입 없음");
            p.EndVideoTransition(); p.EndVideoTransition();
            Need(log.Count == 3 && log.Skip(1).All(e => e.Action == 0), "End: 두 키 복원");
            Need(log.Skip(1).Any(e => (e.X, e.Y) == CheckPx(.8, .5, nw.W, nw.H)) && log.Skip(1).Any(e => (e.X, e.Y) == CheckPx(.2, .3, nw.W, nw.H)), "새 크기 좌표");
            Need(log.Skip(1).Select(e => e.Id).Distinct().Count() == 2, "포인터 충돌 없음");
            Need(p.KeyUpMapped(Key.J) && p.KeyUpMapped(Key.K) && log.Count == 5 && log.Skip(3).All(e => e.Action == 1) && p._used == 0, "정상 up");
        }
        {   // 2. 전환 중 키를 떼면 되살아나지 않음 (추가 press 없음)
            var p = Make(); var log = p._transitionLog!;
            p.MappedDown(Key.J, false); p.BeginVideoTransition(); int n = log.Count;
            Need(p.KeyUpMapped(Key.J), "전환 중 key up 처리");
            p.EndVideoTransition();
            Need(log.Count == n && !p.Holding && p._used == 0 && p._resumeKeys.Count == 0, "되살아남 없음");
        }
        {   // 3. WASD: 전환 중 방향 변경, 복원, 해제
            var p = Make(); var log = p._transitionLog!;
            p.MappedDown(Key.W, false);
            Need(log.Count == 2 && log[0].Action == 0 && log[1].Action == 2, "스틱 down+move");
            p.BeginVideoTransition();
            Need(log.Count == 3 && log[2].Action == 1 && (log[2].X, log[2].Y) == CheckPx(.2, .7, old.W, old.H) && p._stickId < 0, "스틱 up(이전 크기)");
            p.MappedDown(Key.D, false); p.KeyUpMapped(Key.W);
            Need(log.Count == 3 && p._wasd.Count == 1, "전환 중 주입 없음, 논리 상태 갱신");
            p.UpdateFrame(nw.W, nw.H, ""); p.EndVideoTransition();
            Need(log.Count == 5 && log[3].Action == 0 && (log[3].X, log[3].Y) == CheckPx(.2, .7, nw.W, nw.H) && log[4].Action == 2, "스틱 복원(새 크기)");
            Need(p.KeyUpMapped(Key.D) && log[^1].Action == 1 && p._stickId < 0 && p._wasd.Count == 0 && p._used == 0, "스틱 해제");
            // 전환 중 모두 뗌 -> 복원 없음
            p.MappedDown(Key.A, false); p.BeginVideoTransition(); int n = log.Count;
            p.KeyUpMapped(Key.A); p.EndVideoTransition();
            Need(log.Count == n && p._used == 0, "WASD 해제 후 복원 없음");
        }
        {   // 4. 마우스 드래그: 새 드래그 거부(포인터 충돌 없음), 위치 추적, 복원, 전환 중 뗌
            var p = Make(); var log = p._transitionLog!;
            p.MouseDown(.3, .4); Need(log.Count == 1 && p._mouseId >= 0, "mouse down");
            p.BeginVideoTransition();
            Need(log.Count == 2 && log[1].Action == 1 && (log[1].X, log[1].Y) == CheckPx(.3, .4, old.W, old.H) && p._mouseId < 0 && p._resumeMouse, "mouse up(이전 크기)");
            p.MouseDown(.6, .6); p.MouseMove(.35, .45);
            Need(log.Count == 2 && p._mouseId < 0, "전환 중 새 드래그/이동 주입 없음");
            p.UpdateFrame(nw.W, nw.H, ""); p.EndVideoTransition();
            Need(log.Count == 3 && log[2].Action == 0 && (log[2].X, log[2].Y) == CheckPx(.35, .45, nw.W, nw.H) && p._mouseId >= 0, "mouse 복원");
            p.EndMouse(0, 0, false); Need(log.Count == 4 && log[3].Action == 1 && p._used == 0, "mouse up");
            p.MouseDown(.3, .4); p.BeginVideoTransition(); int n = log.Count;
            p.EndMouse(0, 0, false); p.EndVideoTransition();
            Need(log.Count == n && p._used == 0 && !p._resumeMouse && p._mouseId < 0, "전환 중 mouse up 후 복원 없음");
        }
        {   // 5. AltTab/편집기/연결 끊김/시간 초과
            var p = Make(); var log = p._transitionLog!;
            p.MappedDown(Key.J, false); p.MappedDown(Key.W, false); p.MouseDown(.5, .5);
            p.BeginVideoTransition(); int n = log.Count;
            p.ReleaseInputs(); p.EndVideoTransition();
            Need(log.Count == n && !p.Holding && p._wasd.Count == 0 && p._resumeKeys.Count == 0 && !p._resumeMouse, "AltTab(ReleaseInputs) 후 복원 없음");

            p.MappedDown(Key.J, false); p.MappedDown(Key.W, false); p.BeginVideoTransition(); n = log.Count;
            p._editor.Visibility = Visibility.Visible; p.EndVideoTransition();
            Need(log.Count == n && p._wasd.Count == 0 && p._used == 0, "편집기 열림: 복원 없음");
            p._editor.Visibility = Visibility.Collapsed;

            p.MappedDown(Key.J, false); p.BeginVideoTransition(); n = log.Count;
            p.UpdateFrame(0, 0, ""); p.EndVideoTransition();
            Need(log.Count == n && p._resumeKeys.Count == 0 && !p.Holding, "연결 끊김: 복원 없음");
            p.UpdateFrame(old.W, old.H, "");

            p.MappedDown(Key.J, false); p.BeginVideoTransition(); p._transitionStart -= TransitionTimeoutMs + 1000;
            p.UpdateFrame(old.W, old.H, "");
            Need(!p._transition && p.Holding, "시간 초과 시 스스로 해제하고 복원");
            p.KeyUpMapped(Key.J);
            Need(p._used == 0, "정리");
        }
        {   // 6. 카메라/매크로는 자동 재시작하지 않음
            var p = Make(); var log = p._transitionLog!;
            p._map.Camera = new CameraBinding { X = .5, Y = .5, Up = "Up", Down = "Down", Left = "Left", Right = "Right", Radius = .1, SwipeMs = 200 };
            Need(p.MappedDown(Key.Right, false) && p._cameraId >= 0 && log.Count == 1, "카메라 스트로크");
            p.BeginVideoTransition();
            Need(log.Count == 2 && log[1].Action == 1 && p._cameraId < 0 && p._cameraHeld.Count == 0, "카메라 정지(up)");
            p.MappedDown(Key.Right, true); p.MappedDown(Key.Right, false); p.EndVideoTransition();
            p.MappedDown(Key.Right, true);
            Need(log.Count == 2 && p._cameraId < 0 && p._cameraHeld.Count == 0 && p._used == 0, "카메라 재시작 없음");

            var pr = new TouchPreset { Name = "t", Steps = new() { new() { Action = SequenceAction.Down, X = .5, Y = .5 }, new() { Action = SequenceAction.Up, X = .5, Y = .5 } } };
            p.StartPlayback(pr); Need(p.SequenceActive, "전환 밖에서는 매크로 시작");
            p.BeginVideoTransition(); Need(!p.SequenceActive, "Begin이 매크로 정지");
            p.StartPlayback(pr); Need(!p.SequenceActive, "전환 중 매크로 시작 거부");
            p.EndVideoTransition(); Need(!p.SequenceActive && p._used == 0, "매크로 재시작 없음");
        }
        {   // 7. 전환이 없을 때는 일반 키를 건드리지 않음. 예기치 않은 크기 변경은 즉시 복원.
            var p = Make(); var log = p._transitionLog!;
            p.MappedDown(Key.J, false); log.Clear();
            p.UpdateFrame(old.W, old.H, "상태");
            Need(log.Count == 0 && p.Holding, "같은 크기: 간섭 없음");
            p.UpdateFrame(nw.W, nw.H, "");
            Need(log.Count == 2 && log[0].Action == 1 && (log[0].X, log[0].Y) == CheckPx(.8, .5, old.W, old.H)
                && log[1].Action == 0 && (log[1].X, log[1].Y) == CheckPx(.8, .5, nw.W, nw.H), "전환 없이 크기 변경: 이전 크기 up 후 새 크기 down");
            Need(p.KeyUpMapped(Key.J) && p._used == 0, "정상 up");
            p.EndVideoTransition();   // Begin 없는 End는 무해
            Need(!p._transition, "End 단독 무해");
        }
        await System.Threading.Tasks.Task.CompletedTask;
    }
#endif
}
