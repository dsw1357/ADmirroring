using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Admirroring;

public sealed partial class Player : Window
{
    const int MaxPointers = 10, AndroidHome = 3, AndroidBack = 4, AndroidRecent = 187;
    const string Help = "키를 누른 뒤 영상에서 위치를 클릭하세요. 편집 중 게임 터치는 차단됩니다.\n"
        + "이동 스틱: WASD 중심 지정. 카메라 스틱: 별도 방향키와 중심 지정.\n"
        + "오토클릭: 목록의 클릭 키 선택 → 간격 설정. 같은 키를 다시 누르면 정지.\n"
        + "Esc: 취소/자동 입력 정지, F11: 전체 화면.";

    static SolidColorBrush Rgb(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    static readonly Brush Bg = Rgb("#14171E"), Raised = Rgb("#1D222C"), Fg = Rgb("#F3F6FC"), Dim = Rgb("#ABB6CA"), Mint = Rgb("#63E6BD");

    static readonly Brush Thermal=Rgb("#FFC476");
    readonly Settings _opt;
    bool _showKeys;
    readonly CheckBox _keysBox=new();
    internal bool Editing=>_editor.Visibility==Visibility.Visible||SequenceEditing;
    internal bool Holding=>(_used&~(AutoMask|SequenceIdleMask))!=0||_android.Count>0;
    internal event Action? RestoreRequested;
    internal Button RestoreButton=null!;
    readonly Surface _surface = new();
    readonly Border _stage = new(), _editor = new();
    readonly TextBlock _status = new(), _footText = new(), _note = new();
    readonly ListBox _list = new();
    readonly Dictionary<Key, (int Id, double X, double Y)> _held = new();   // 클릭 매핑 키 -> 눌린 터치
    readonly Dictionary<Key, int> _android = new();                          // 일반 모드에서 눌린 키 -> 안드로이드 코드
    readonly HashSet<Key> _wasd = new();
    FrameworkElement _toolbar = null!, _foot = null!;
    Button _screenBtn = null!;
    KeyMapData _map;
    int _vw, _vh, _used, _mouseId = -1, _stickId = -1;
    bool _screenOn, _full, _armStick;
    Key _armKey;
    WindowState _prevState;
    (double X, double Y) _last, _stickAt;

    public Player(Settings options)
    {
        _opt = options;
        _showKeys=options.ShowKeys;
        _screenOn = !options.ScreenOff;
        _map = KeyMapStore.Load(out var warn);
        Title = "admirroring";
        Width = 1280; Height = 760; MinWidth = 860; MinHeight = 480;
        Background = Bg; Foreground = Fg; FontFamily = new FontFamily("Malgun Gothic");
        Topmost = options.Topmost;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        InputMethod.SetIsInputMethodEnabled(this, false);   // 한글 조합 때문에 키가 ImeProcessed로 바뀌는 것을 막는다.
        Build();
        InitMacros();
        InitSequences();
        _surface.Mouse = OnMouse;
        _surface.SizeChanged += (_,_)=>{if(_vw>0) Native.flow_redraw();};
        StateChanged += (_,_)=>{if(_vw>0 && WindowState!=WindowState.Minimized) Native.flow_redraw();};
        _footText.Text = _opt.Mapping && _map.Total() == 0
            ? "키 매핑이 켜져 있지만 설정된 키가 없습니다. '키 편집'에서 추가하세요."
            : "마우스 오른쪽 버튼은 뒤로 가기, F11은 전체 화면, Esc는 전체 화면 해제입니다.";
        Loaded += (_, _) => { SetupOverlay(); FocusStage(); if (warn != null) Notify(warn); };
        Closed += (_,_)=>{StopSequences();StopMacros();CloseOverlay();};
    }

    // 영상 렌더링용 자식 창. Loaded 이후 유효하다.
    public IntPtr SurfaceHandle => _surface.Handle;

    // 4Hz로 호출. 영상 크기가 바뀌면 이전 크기에서 터치를 먼저 떼고, 아직 눌린 키/드래그는 새 크기에서 이어 간다.
    // 영상이 끊기면(0x0) 전부 뗀다. 전환(BeginVideoTransition) 중이면 크기만 기록하고 복원은 EndVideoTransition에서 한다.
    internal void SyncFrameDimensions(int width, int height)
    {
        width = Math.Max(0, width); height = Math.Max(0, height);
        ExpireTransition();
        if (width != _vw || height != _vh)
        {
            if (width <= 0 || height <= 0) { ReleaseInputs(); _vw = width; _vh = height; }
            else if (_transition) { _vw = width; _vh = height; }
            else { SuspendInputs(); _vw = width; _vh = height; ResumeInputs(); }
            RefreshOverlay();
        }
    }
    public void UpdateFrame(int width, int height, string status)
    {
        SyncFrameDimensions(width, height);
        var res = _vw > 0 ? $"{_vw}×{_vh}" : "영상 대기 중";
        Title = _vw > 0 ? $"admirroring  {res}" : "admirroring";
        _status.Foreground=status.Contains("제한 3단계")||status.Contains("제한 4단계")||status.Contains("제한 5단계")||status.Contains("제한 6단계")?Thermal:Dim;
        _status.Text = (_opt.ShowStats || _status.Foreground==Thermal) && !string.IsNullOrWhiteSpace(status) ? $"{res}   {status}" : res;
    }

    // 눌려 있는 모든 터치와 키를 뗀다.
    public void ReleaseInputs()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(ReleaseInputs); return; }
        StopSequences();
        StopMacros();
        foreach (var h in _held.Values) Touch(1, h.Id, h.X, h.Y);
        _held.Clear();
        if (_stickId >= 0) Touch(1, _stickId, _stickAt.X, _stickAt.Y);
        _stickId = -1;
        _wasd.Clear();
        _resumeKeys.Clear();   // 복원 대기 중인 논리 상태도 버린다 (AltTab, 편집, 연결 끊김 등)
        EndMouse(0, 0, false);
        foreach (var code in _android.Values) Native.flow_key(1, code, 0);
        _android.Clear();
        _used = 0;RefreshOverlay();
    }

    public void OpenEditor()
    {
        if (_vw <= 0 || _vh <= 0) { Notify("영상이 시작된 뒤에 키를 편집할 수 있습니다."); return; }
        if(SequenceEditing)CloseSequenceEditor();
        if(ShowActivated)Activate(); ReleaseInputs();
        _editor.Visibility = Visibility.Visible;
        if(!_showKeys)SetKeysVisible(true);
        RefreshList();
        Notify("키를 누른 뒤 영상에서 위치를 클릭하세요.");
        FocusStage();
    }

    void CloseEditor()
    {
        ReleaseInputs();
        _armKey = Key.None; _armStick = false; _armCamera=null;
        _editor.Visibility = Visibility.Collapsed;
        FocusStage();
    }

    // ---- 화면 구성 ----

    Button Btn(string text, string tip, Action act, bool primary = false)
    {
        var b = new Button { Content = text, ToolTip = tip, Margin = new Thickness(0, 0, 6, 6), MinWidth = 64 };
        if (primary && TryFindResource("Primary") is Style st) b.Style = st;
        b.Click += (_, _) => { act(); FocusStage(); };
        return b;
    }

    void Build()
    {
        _screenBtn = Btn(_screenOn ? "화면 끄기" : "화면 켜기", "기기 화면을 끄거나 켭니다.", ToggleScreen);
        var map = new CheckBox
        {
            Content = "키 매핑", IsChecked = _opt.Mapping, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 6),
            ToolTip = "켜면 설정한 키가 화면 터치로 바뀝니다. 끄면 키보드가 안드로이드 키로 전달됩니다.",
        };
        map.Checked += (_, _) => { SetMapping(true); FocusStage(); };
        map.Unchecked += (_, _) => { SetMapping(false); FocusStage(); };

        var tools = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 4, 2) };
        tools.Children.Add(Btn("뒤로", "뒤로 가기 (마우스 오른쪽 버튼)", () => {ReleaseInputs();Tap(AndroidBack);}));
        tools.Children.Add(Btn("홈", "홈 화면으로 이동", () => {ReleaseInputs();Tap(AndroidHome);}));
        tools.Children.Add(Btn("최근 앱", "안드로이드 멀티태스킹/앱 전환 화면", () => {ReleaseInputs();Tap(AndroidRecent);}));
        tools.Children.Add(_screenBtn);
        tools.Children.Add(map);
        _keysBox.Content="키 위치 표시";_keysBox.IsChecked=_showKeys;
        _keysBox.VerticalAlignment=VerticalAlignment.Center;_keysBox.Margin=new Thickness(0,0,12,6);
        _keysBox.ToolTip="매핑을 유지하면서 키 표시만 숨기거나 켭니다.";
        _keysBox.Click+=(_,_)=>{SetKeysVisible(_keysBox.IsChecked==true);FocusStage();};
        tools.Children.Add(_keysBox);
        tools.Children.Add(Btn("키 편집", "키 매핑을 편집합니다.", () => { if (_editor.Visibility == Visibility.Visible) CloseEditor(); else OpenEditor(); }, true));
        _sequenceButton=Btn("터치 매크로", "터치 녹화, 시간 편집, 프리셋", ToggleSequenceEditor);tools.Children.Add(_sequenceButton);
        tools.Children.Add(Btn("전체 화면", "전체 화면 전환 (F11)", ToggleFullscreen));
        RestoreButton=Btn("화질 복원","자동으로 낮춘 화면을 처음 설정으로 되돌립니다.",()=>RestoreRequested?.Invoke());
        RestoreButton.Visibility=Visibility.Collapsed;tools.Children.Add(RestoreButton);
        _status.Foreground = Dim; _status.VerticalAlignment = VerticalAlignment.Center;
        _status.TextTrimming = TextTrimming.CharacterEllipsis; _status.Margin = new Thickness(8, 0, 14, 0);
        _toolbar = new StackPanel { Background = Raised, Children = { tools, _status } };

        _stage.Background = Brushes.Black; _stage.Child = _surface;
        _stage.BorderThickness = new Thickness(2); _stage.BorderBrush = Brushes.Transparent;
        _stage.Focusable = true; _stage.FocusVisualStyle = null;
        _stage.GotKeyboardFocus += (_, _) => _stage.BorderBrush = Mint;    // 게임 입력이 켜진 상태 표시
        _stage.LostKeyboardFocus += (_, _) => _stage.BorderBrush = Brushes.Transparent;

        _note.TextWrapping = TextWrapping.Wrap; _note.Foreground = Mint; _note.MinHeight = 40; _note.Margin = new Thickness(0, 0, 0, 8);
        _list.Height = 156; _list.Margin = new Thickness(0, 0, 0, 8);
        _list.ToolTip = "항목을 고른 뒤 Delete 키로 삭제합니다.";
        _list.KeyDown += (_, e) => { if (e.Key == Key.Delete) { DeleteSelected(); e.Handled = true; } };
        var row = new WrapPanel();
        row.Children.Add(Btn("스틱 중심 지정", "영상을 클릭해 W A S D 이동 스틱의 중심을 정합니다.", () => { _armKey = Key.None; _armCamera=null; _armStick = true; Notify("스틱 중심으로 쓸 위치를 영상에서 클릭하세요. (Esc: 취소)"); }));
        row.Children.Add(Btn("카메라 스틱", "카메라 회전 키와 반지름을 지정하고 영상을 클릭해 중심을 정합니다.", ConfigureCamera));
        row.Children.Add(Btn("오토클릭 설정", "목록에서 일반 클릭 키를 선택해 반복 간격과 토글을 설정합니다.", ConfigureAuto));
        row.Children.Add(Btn("반지름 −", "스틱 이동 거리를 줄입니다.", () => Radius(-0.01)));
        row.Children.Add(Btn("반지름 +", "스틱 이동 거리를 늘립니다.", () => Radius(0.01)));
        row.Children.Add(Btn("선택 삭제", "목록에서 고른 항목을 삭제합니다.", DeleteSelected));
        row.Children.Add(Btn("전체 삭제", "모든 키 설정을 삭제합니다.", ClearAll));
        row.Children.Add(Btn("파일로 저장", "admirroring의 Presets 폴더에 게임별 키 배치를 저장합니다.", ExportProfile));
        row.Children.Add(Btn("불러오기", "admirroring에서 저장한 키 배치 파일을 엽니다.", ImportProfile));
        row.Children.Add(Btn("QtScrcpy 가져오기", "QtScrcpy 키 맵 JSON을 현재 설정에 합칩니다. 기존 설정은 유지됩니다.", ImportQt));
        row.Children.Add(Btn("닫기", "편집을 마칩니다.", CloseEditor, true));
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = "키 매핑 편집", FontSize = 16, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = Help, TextWrapping = TextWrapping.Wrap, Foreground = Dim, Margin = new Thickness(0, 8, 0, 8) });
        panel.Children.Add(_note); panel.Children.Add(_list); panel.Children.Add(row);
        _editor.Background = Raised; _editor.Width = 360; _editor.Visibility = Visibility.Collapsed;
        _editor.Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };

        _footText.Foreground = Dim; _footText.Margin = new Thickness(12, 6, 12, 6); _footText.TextTrimming = TextTrimming.CharacterEllipsis;
        _foot = new Border { Background = Raised, Child = _footText };

        var mid = new Grid();
        mid.ColumnDefinitions.Add(new ColumnDefinition());
        mid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_editor, 1);
        mid.Children.Add(_stage); mid.Children.Add(_editor);
        mid.ColumnDefinitions.Add(new ColumnDefinition {Width=GridLength.Auto});
        Grid.SetColumn(_sequenceEditor,2);mid.Children.Add(_sequenceEditor);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(mid, 1); Grid.SetRow(_foot, 2);
        root.Children.Add(_toolbar); root.Children.Add(mid); root.Children.Add(_foot);
        Content = root;
    }

    void Notify(string s) { _footText.Text = s; _note.Text = s; RefreshOverlay(); }
    void FocusStage() => Keyboard.Focus(_stage);
    bool StageFocused =>
#if CHECKS
        _transitionLog != null ||
#endif
        Keyboard.FocusedElement is null || Keyboard.FocusedElement == _stage || Keyboard.FocusedElement == this;
    static void Tap(int code) { Native.flow_key(0, code, 0); Native.flow_key(1, code, 0); }
    static string P(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);

    void ToggleScreen()
    {
        _screenOn = !_screenOn;
        Native.flow_power(_screenOn ? 1 : 0);
        _screenBtn.Content = _screenOn ? "화면 끄기" : "화면 켜기";
    }

    void SetKeysVisible(bool show)
    {
        _opt.ShowKeys=_showKeys=show; _keysBox.IsChecked=show;
        RefreshOverlay();
        try { _opt.Save(); } catch(IOException) {Notify("표시 설정을 저장할 수 없습니다.");} catch(UnauthorizedAccessException){Notify("표시 설정을 저장할 수 없습니다.");}
    }

    void SetMapping(bool on)
    {
        ReleaseInputs();
        _opt.Mapping = on;
        if(on){_keysBox.IsChecked=true;_showKeys=_opt.ShowKeys=true;}
        RefreshOverlay();
        try { _opt.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 저장 실패해도 이번 실행에는 영향 없음 */ }
        Notify(!on ? "키 매핑을 껐습니다. 키보드가 안드로이드 키로 전달됩니다."
            : _map.Total() == 0 ? "키 매핑을 켰습니다. 설정된 키가 없습니다. '키 편집'에서 추가하세요." : "키 매핑을 켰습니다.");
    }

    void ToggleFullscreen()
    {
        ReleaseInputs();
        _full = !_full;
        if (_full)
        {
            _prevState = WindowState;
            WindowState = WindowState.Normal; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; WindowState = WindowState.Maximized;
        }
        else { WindowStyle = WindowStyle.SingleBorderWindow; ResizeMode = ResizeMode.CanResize; WindowState = _prevState; }
        _toolbar.Visibility = _foot.Visibility = _full ? Visibility.Collapsed : Visibility.Visible;
        FocusStage();
    }

    // ---- 창 이벤트 ----

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); if (!IsKeyboardFocusWithin) FocusStage(); }
    protected override void OnDeactivated(EventArgs e) { base.OnDeactivated(e); ReleaseInputs(); }
    protected override void OnClosing(CancelEventArgs e) { base.OnClosing(e); ReleaseInputs(); }

    static Key Real(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey, Key.ImeProcessed => e.ImeProcessedKey, Key.DeadCharProcessed => e.DeadCharProcessedKey, var k => k,
    };

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var k = Real(e);
        if(k==Key.Escape&&SequenceEditing){e.Handled=true;if(_recording)EndRecording();else CloseSequenceEditor();return;}
        if(k==Key.Escape&&SequenceActive){e.Handled=true;CancelPlayback("매크로 정지");return;}
        if (k == Key.F11) { e.Handled = true; if (!e.IsRepeat) ToggleFullscreen(); return; }
        if (k == Key.Escape && (_armKey != Key.None || _armStick || _armCamera!=null || _auto.Count>0 || _cameraId>=0 || _full))
        {
            e.Handled = true;
            if (_armKey != Key.None || _armStick || _armCamera!=null) { _armKey = Key.None; _armStick = false; _armCamera=null; Notify("선택을 취소했습니다."); }
            else if (_auto.Count>0 || _cameraId>=0) { StopMacros(); Notify("자동 입력을 정지했습니다."); }
            else ToggleFullscreen();
            return;
        }
        // Alt 조합(Alt+F4 등)과 Tab(포커스 이동)은 건드리지 않고, 영상에 포커스가 있을 때만 키를 처리한다.
        if (e.Key == Key.System || k == Key.Tab || !StageFocused || _vw<=0 || _vh<=0) return;
        if(SequenceEditing){e.Handled=true;if(_recording&&!e.IsRepeat)RecordMappedKey(k,true);return;}
        if (_editor.Visibility == Visibility.Visible) { e.Handled = true; if (!e.IsRepeat) ArmKey(k); return; }
        if (_opt.Mapping && SequenceKeyDown(k,e.IsRepeat)) {e.Handled=true;return;}
        if(_opt.Mapping&&Conflict(k)){ManualActivity();if(MappedDown(k,e.IsRepeat)){e.Handled=true;RefreshOverlay();return;}}
        int code = AndroidCode(k);
        if (k == Key.Escape) code = AndroidBack;
        if (code == 0) return;
        ManualActivity();
        int meta = (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0x1 : 0) | (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? 0x1000 : 0);
        Native.flow_key(0, code, meta);
        _android[k] = code;
        e.Handled = true;
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        var k = Real(e);
        if(SequenceEditing&&_recording&&_recordKeys.ContainsKey(k)){RecordMappedKey(k,false);e.Handled=true;return;}
        if (KeyUpMapped(k)) e.Handled = true;
        RefreshOverlay();
    }

    // 키를 뗄 때의 상태 정리. 처리했으면 true. 전환 중에 뗀 키는 복원 대기에서 빼서 되살아나지 않게 한다.
    bool KeyUpMapped(Key k)
    {
        if (_held.Remove(k, out var h)) { Touch(1, h.Id, h.X, h.Y); Free(h.Id); return true; }
        if (_resumeKeys.Remove(k)) return true;
        if (_wasd.Remove(k)) { UpdateStick(); return true; }
        if (_cameraHeld.Remove(k)) return true;
        if (_map.Find(k)?.RepeatMs>0) return true;
        if (_sequenceTriggerKeys.Remove(k)) return true;
        if (_android.Remove(k, out var code)) { Native.flow_key(1, code, 0); return true; }
        return false;
    }

    // 매핑된 키만 처리한다. 처리하지 않은 키는 그대로 둔다.
    bool MappedDown(Key k, bool repeat)
    {
        if (_vw <= 0 || _vh <= 0) return false;
        if (_map.Stick != null && KeyMapData.IsWasd(k)) { if (_wasd.Add(k)) UpdateStick(); return true; }
        if (_map.Camera?.Uses(k)==true) { if(!repeat&&!_transition&&_cameraHeld.Add(k)) BeginCameraStroke(); return true; }
        if (_map.Find(k) is not { } b) return false;
        if(b.RepeatMs>0){if(!repeat&&!_transition)ToggleAuto(k,b);return true;}   // 매크로는 전환 중 시작/재시작하지 않는다
        if (!repeat && !_held.ContainsKey(k))
        {
            if (_transition) { _resumeKeys.Add(k); return true; }   // 전환 중에는 논리 상태만 기록
            int id = Acquire();
            if (id >= 0) { _held[k] = (id, b.X, b.Y); Touch(0, id, b.X, b.Y); }
        }
        return true;
    }

    // WASD 상태를 아날로그 스틱 터치로 바꾼다. 대각선은 길이를 1로 맞춘다.
    void UpdateStick()
    {
        if (_map.Stick is not { } s || _transition) return;   // 전환 중에는 _wasd 논리 상태만 유지, 복원 때 다시 그린다
        int dx =(_wasd.Contains(Key.D) ? 1 : 0) - (_wasd.Contains(Key.A) ? 1 : 0);
        int dy = (_wasd.Contains(Key.S) ? 1 : 0) - (_wasd.Contains(Key.W) ? 1 : 0);
        if (dx == 0 && dy == 0)
        {
            if (_stickId < 0) return;
            Touch(2, _stickId, _stickAt.X, _stickAt.Y); Touch(1, _stickId, _stickAt.X, _stickAt.Y);
            Free(_stickId); _stickId = -1;
            return;
        }
        if (_stickId < 0)
        {
            if (_vw <= 0 || (_stickId = Acquire()) < 0) return;
            _stickAt = (s.X, s.Y);
            Touch(0, _stickId, s.X, s.Y);
        }
        double len = Math.Sqrt(dx * dx + dy * dy);
        Touch(2, _stickId, s.X + dx / len * s.Radius * _vh / _vw, s.Y + dy / len * s.Radius);
    }

    static int AndroidCode(Key k)
    {
        if (k >= Key.A && k <= Key.Z) return 29 + (k - Key.A);
        if (k >= Key.D0 && k <= Key.D9) return 7 + (k - Key.D0);
        if (k >= Key.NumPad0 && k <= Key.NumPad9) return 144 + (k - Key.NumPad0);
        if (k >= Key.F1 && k <= Key.F12) return 131 + (k - Key.F1);
        return k switch
        {
            Key.Return => 66, Key.Space => 62, Key.Back => 67, Key.Delete => 112, Key.Up => 19, Key.Down => 20,
            Key.Left => 21, Key.Right => 22, Key.Home => 122, Key.End => 123, Key.Prior => 92, Key.Next => 93, Key.Insert => 124,
            Key.OemComma => 55, Key.OemPeriod => 56, Key.OemMinus => 69, Key.OemPlus => 70, Key.OemOpenBrackets => 71,
            Key.Oem6 => 72, Key.Oem5 => 73, Key.Oem1 => 74, Key.OemQuotes => 75, Key.Oem2 => 76, Key.OemTilde => 68,
            _ => 0,
        };
    }

    // ---- 포인터와 좌표 ----

    int Acquire()
    {
        for (int i = 0; i < MaxPointers; i++)
            if ((_used & (1 << i)) == 0) { _used |= 1 << i; return i; }
        return -1;
    }

    void Free(int id) => _used &= ~(1 << id);

    bool Touch(int action, int id, double nx, double ny)
    {
        if (_vw <= 0 || _vh <= 0 || _transition) return false;   // 전환 중에는 낡은/과도기 좌표를 보내지 않는다
        int x = Math.Clamp((int)Math.Round(nx * (_vw - 1)), 0, _vw - 1), y = Math.Clamp((int)Math.Round(ny * (_vh - 1)), 0, _vh - 1);
        #if CHECKS
        if(_transitionLog!=null){_transitionLog.Add((action,id,x,y));return true;}
        if(touchLog!=null){touchLog.Add((action,id,x,y));return true;}
#endif
        return Native.flow_touch(action, id, x, y, _vw, _vh)==0;
    }

    // 자식 창 클라이언트 픽셀 -> 영상 0..1. 레터박스 여백을 빼고 계산한다.
    bool ToNorm(int px, int py, bool clamp, out double nx, out double ny)
    {
        nx = ny = 0;
        if (_vw <= 0 || _vh <= 0 || !_surface.ClientSize(out int cw, out int ch)) return false;
        double s = Math.Min((double)cw / _vw, (double)ch / _vh), w = _vw * s, h = _vh * s;
        nx = (px - (cw - w) / 2) / w; ny = (py - (ch - h) / 2) / h;
        if (!clamp && (nx < 0 || nx > 1 || ny < 0 || ny > 1)) return false;
        nx = Math.Clamp(nx, 0, 1); ny = Math.Clamp(ny, 0, 1);
        return true;
    }

    bool OnMouse(int msg, int px, int py)
    {
        if(SequenceEditing)return SequenceMouse(msg,px,py);
        switch (msg)
        {
            case 0x203:
            case 0x201:   // WM_LBUTTONDOWN
                FocusStage();
                if (_map.Stick!=null && KeyMapData.IsWasd(_armKey)) { _armKey=Key.None; Notify("스틱 방향 선택을 해제했습니다."); }
                else if (_armKey != Key.None || _armStick || _armCamera!=null) PlaceArmed(px, py);
                else if (_editor.Visibility == Visibility.Visible) Notify("터치에 사용할 키를 먼저 누르세요.");
                else if (ToNorm(px, py, false, out var nx, out var ny)) MouseDown(nx, ny);
                break;
            case 0x200:   // WM_MOUSEMOVE
                if (ToNorm(px, py, true, out var mx, out var my)) MouseMove(mx, my);
                break;
            case 0x202: if(_mouseId>=0)ManualActivity(); EndMouse(px, py, true); break;   // WM_LBUTTONUP
            case 0x215: EndMouse(0, 0, false); break;    // WM_CAPTURECHANGED
            case 0x204:   // WM_RBUTTONDOWN: 편집 중 선택 취소, 아니면 뒤로 가기
                if (_armKey != Key.None || _armStick || _armCamera!=null) { _armKey = Key.None; _armStick = false; _armCamera=null; Notify("선택을 취소했습니다."); }
                else if (_editor.Visibility != Visibility.Visible) {ReleaseInputs();Tap(AndroidBack);}
                break;
        }
        return true;
    }

    // 전환 중에는 새 드래그를 시작하지 않는다(낡은 레터박스 좌표). 이미 눌린 드래그는 _resumeMouse로 유지한다.
    void MouseDown(double nx, double ny)
    {
        if (_mouseId >= 0 || _resumeMouse || _transition) return;
        ManualActivity();
        if ((_mouseId = Acquire()) < 0) return;
        _last = (nx, ny);
        _surface.Capture(true);
        Touch(0, _mouseId, nx, ny);
    }

    void MouseMove(double nx, double ny)
    {
        if (_mouseId >= 0) { _last = (nx, ny); Touch(2, _mouseId, nx, ny); }
        else if (_resumeMouse) _last = (nx, ny);   // 전환 중: 복원 위치만 갱신
    }

    void EndMouse(int px, int py, bool update)
    {
        if (_resumeMouse) { _resumeMouse = false; _surface.Capture(false); return; }   // 전환 중 뗌: 되살리지 않는다
        if (_mouseId < 0) return;
        if (update && ToNorm(px, py, true, out var nx, out var ny)) _last = (nx, ny);
        Touch(1, _mouseId, _last.X, _last.Y);
        Free(_mouseId); _mouseId = -1;
        _surface.Capture(false);
    }

    // ---- 편집 ----

    void ArmKey(Key k)
    {
        if(_armCamera!=null){Notify("카메라 중심을 영상에서 클릭하세요. Esc: 취소");return;}
        if (_map.Camera?.Uses(k)==true) {_armKey=Key.None;_armStick=false;Notify("이 키는 카메라 스틱에 사용 중입니다. 카메라 스틱 버튼에서 설정하세요.");return;}
        if (KeyMapStore.Reserved(k)) { Notify("이 키는 연결할 수 없습니다. (Esc, F11, Tab, Alt, Windows 키)"); return; }
        if (_map.Stick != null && KeyMapData.IsWasd(k)) { _armKey=k;_armStick=false; Notify("이동 스틱에서 누른 방향을 표시합니다. 중심은 스틱 중심 지정으로 옮기세요."); return; }
        _armKey = k; _armStick = false;
        Notify($"{KeyMapStore.Name(k)} 키를 골랐습니다. 터치할 위치를 영상에서 클릭하세요. (Esc: 취소)");
    }

    void PlaceArmed(int px, int py)
    {
        if (!ToNorm(px, py, false, out var nx, out var ny)) { Notify("영상이 보이는 영역 안을 클릭하세요."); return; }
        string msg;
        if(_armCamera is { } camera){camera.X=nx;camera.Y=ny;if(_map.CameraConflicts(camera)){Notify("카메라 키가 다른 설정과 겹칩니다.");return;}_map.Camera=camera;msg=$"카메라 중심을 ({P(nx)}, {P(ny)})로 지정했습니다.";}
        else if (_armStick)
        {
            if(_map.Camera is { } cam && Array.Exists(cam.Keys(),x=>KeyMapStore.TryParseKey(x,out var key)&&KeyMapData.IsWasd(key))){_armStick=false;Notify("카메라 키와 WASD가 겹칩니다. 카메라 키를 먼저 변경하세요.");return;}
            if (_map.Clicks.Exists(c=>KeyMapStore.TryParseKey(c.Key,out var key)&&KeyMapData.IsWasd(key)) &&
                MessageBox.Show(this,"W, A, S, D에 연결된 기존 터치를 지우고 이동 스틱으로 바꿀까요?", "admirroring", MessageBoxButton.YesNo, MessageBoxImage.Question)!=MessageBoxResult.Yes) { _armStick=false; Notify("스틱 설정을 취소했습니다."); return; }
            int removed = _map.SetStick(nx, ny);
            msg = $"이동 스틱 중심을 ({P(nx)}, {P(ny)})로 지정했습니다." + (removed > 0 ? $" 겹치는 W A S D 키 설정 {removed}개는 삭제했습니다." : "");
        }
        else
        {
            _map.SetClick(_armKey, nx, ny);
            msg = $"{KeyMapStore.Name(_armKey)} 키를 ({P(nx)}, {P(ny)}) 위치에 연결했습니다.";
        }
        _armKey = Key.None; _armStick = false; _armCamera=null;
        RefreshList();
        if (Persist()) Notify(msg);
    }

    bool Persist()
    {
        if (KeyMapStore.Save(_map, out var err)) return true;
        Notify(err ?? "키 설정을 저장하지 못했습니다.");
        return false;
    }

    void RefreshList()
    {
        _list.Items.Clear(); RefreshOverlay();
        if (_map.Stick is { } s) _list.Items.Add($"이동 WASD  {P(s.X)},{P(s.Y)}  R {s.Radius.ToString("0.00", CultureInfo.InvariantCulture)}");
        if(_map.Camera is { } cam)_list.Items.Add($"카메라 {string.Join("/",cam.Keys())}  반지름 {cam.Radius:0.00}");
        foreach (var c in _map.Clicks) _list.Items.Add($"{KeyMapStore.Name(c.Key)}   위치 {P(c.X)}, {P(c.Y)}"+(c.RepeatMs>0?$"  자동 {c.RepeatMs}ms":""));
    }

    void Radius(double delta)
    {
        if(_map.Camera is { } cam&&_list.SelectedIndex==(_map.Stick!=null?1:0)){cam.Radius=Math.Clamp(Math.Round(cam.Radius+delta,2),.03,.4);RefreshList();if(Persist())Notify($"카메라 반지름: {cam.Radius:0.00}");return;}
        if (_map.Stick is not { } s) { Notify("먼저 스틱 중심을 지정하세요."); return; }
        s.Radius = Math.Clamp(Math.Round(s.Radius + delta, 2), 0.03, 0.4);
        RefreshList();
        if (Persist()) Notify($"스틱 반지름: {s.Radius.ToString("0.00", CultureInfo.InvariantCulture)}");
    }

    void DeleteSelected()
    {
        int i = _list.SelectedIndex - (_map.Stick != null ? 1 : 0);
        if (_list.SelectedIndex < 0) { Notify("삭제할 항목을 목록에서 고르세요."); return; }
        if (i < 0) _map.Stick = null;
        else if(_map.Camera!=null&&i==0)_map.Camera=null;
        else _map.Clicks.RemoveAt(i-(_map.Camera!=null?1:0));
        RefreshList();
        if (Persist()) Notify("선택한 항목을 삭제했습니다.");
    }

    void ClearAll()
    {
        if (_map.Total() == 0) { Notify("삭제할 설정이 없습니다."); return; }
        if (MessageBox.Show(this, $"키 설정 {_map.Total()}개를 모두 삭제할까요?", "admirroring", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _map = new KeyMapData();
        RefreshList();
        if (Persist()) Notify("모든 키 설정을 삭제했습니다.");
    }

    void ImportQt()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "QtScrcpy 키 맵 가져오기", Filter = "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        var imp = KeyMapStore.ImportQtScrcpy(dlg.FileName);
        if (imp.Error != null) { Notify(imp.Error); return; }
        var merged = KeyMapStore.Merge(_map, imp, out int added, out int skipped);
        string ask = $"가져올 수 있는 항목: 클릭 {imp.Clicks.Count}개, 이동 스틱 {(imp.Stick != null ? 1 : 0)}개\n"
            + $"지원하지 않아 제외하는 항목: {imp.Unsupported}개\n"
            + $"현재 설정과 겹쳐 건너뛰는 항목: {skipped}개\n\n"
            + $"현재 설정은 그대로 두고 {added}개를 추가합니다. 계속할까요?";
        if (added == 0) { Notify($"추가할 항목이 없습니다. (지원하지 않음 {imp.Unsupported}개, 겹침 {skipped}개)"); return; }
        if (MessageBox.Show(this, ask, "admirroring", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { Notify("가져오기를 취소했습니다."); return; }
        _map = merged;
        RefreshList();
        if (Persist()) Notify($"{added}개를 추가했습니다. (지원하지 않음 {imp.Unsupported}개, 겹침 {skipped}개)");
    }

    // 렌더링용 자식 STATIC. SS_NOTIFY가 있어야 WM_NCHITTEST가 HTCLIENT를 돌려줘 마우스 메시지가 도착한다.
    sealed class Surface : HwndHost
    {
        public Func<int, int, int, bool>? Mouse;

        protected override HandleRef BuildWindowCore(HandleRef parent)
        {
            // WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN | SS_NOTIFY | SS_BLACKRECT
            var h = CreateWindowExW(0, "STATIC", "", 0x56000104, 0, 0, 16, 16, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new HandleRef(this, h);
        }

        protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (Mouse != null && ((msg >= 0x200 && msg <= 0x205) || msg == 0x215))
            {
                int l = unchecked((int)lParam.ToInt64());
                handled = Mouse(msg, (short)l, (short)(l >> 16));
                return IntPtr.Zero;
            }
            return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        }

        public void Capture(bool on)
        {
            if (on) SetCapture(Handle);
            else if (GetCapture() == Handle) ReleaseCapture();
        }

        public bool ClientSize(out int w, out int h)
        {
            w = h = 0;
            if (Handle == IntPtr.Zero || !GetClientRect(Handle, out var r)) return false;
            w = r.R; h = r.B;
            return w > 0 && h > 0;
        }

        [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int L, T, R, B; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateWindowExW(int ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr SetCapture(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetCapture();
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out NativeRect r);
    }
}
