using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Admirroring;

// 영상 HWND 위에 올리는 투명 클릭 통과 키 표시. 공개 API는 SetupOverlay / RefreshOverlay / CloseOverlay 뿐이다.
public sealed partial class Player
{
    HwndSource? _ovSrc, _ovOwnerSrc;
    OverlayLayer? _ovEl;
    IntPtr _ovOwner, _ovHwnd;
    int _ovX, _ovY, _ovW, _ovH;
    long _ovSig;
    bool _ovShown, _ovPending;

    // Loaded에서 한 번 호출. 소유 창(WS_POPUP + owner)을 만들어 숨겨 둔다.
    public void SetupOverlay()
    {
        if (_ovSrc != null) return;
        _ovOwner = new WindowInteropHelper(this).Handle;
        if (_ovOwner == IntPtr.Zero) return;
        // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE. WS_VISIBLE는 주지 않는다.
        var sp = new HwndSourceParameters("AdmirroringKeyOverlay", 1, 1)
        {
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80000 | 0x20 | 0x80 | 0x08000000,
            ParentWindow = _ovOwner, UsesPerPixelOpacity = true, AdjustSizingForNonClientArea = false,
        };
        _ovEl = new OverlayLayer(this);
        _ovSrc = new HwndSource(sp) { RootVisual = _ovEl };
        _ovHwnd = _ovSrc.Handle;
        _ovSrc.AddHook(OverlayHook);
        _ovOwnerSrc = HwndSource.FromHwnd(_ovOwner);
        _ovOwnerSrc?.AddHook(OwnerHook);
        _surface.LayoutUpdated += OverlayEvent; StateChanged += OverlayEvent;
        IsVisibleChanged += OverlayVis; _editor.IsVisibleChanged += OverlayVis; _list.SelectionChanged += OverlaySel;
        OverlaySchedule();
    }

    // 크기/상태/맵/눌림/편집기/표시 변경 때 호출. 달라진 것이 없으면 아무것도 그리지 않는다.
    public void RefreshOverlay()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke((Action)RefreshOverlay); return; }
        OverlayPlace();
    }

    // Closed에서 한 번 호출. 중복 호출해도 안전하다.
    public void CloseOverlay()
    {
        var src = _ovSrc;
        if (src == null) return;
        _ovSrc = null; _ovEl = null; _ovShown = _ovPending = false;
        _surface.LayoutUpdated -= OverlayEvent; StateChanged -= OverlayEvent;
        IsVisibleChanged -= OverlayVis; _editor.IsVisibleChanged -= OverlayVis; _list.SelectionChanged -= OverlaySel;
        _ovOwnerSrc?.RemoveHook(OwnerHook); _ovOwnerSrc = null;
        src.RemoveHook(OverlayHook);
        if (!src.IsDisposed) src.Dispose();   // 소유자가 먼저 파괴되면 이미 정리되어 있다.
    }

    void OverlayEvent(object? s, EventArgs e) => OverlaySchedule();
    void OverlayVis(object s, DependencyPropertyChangedEventArgs e) => RefreshOverlay();
    void OverlaySel(object s, SelectionChangedEventArgs e) => RefreshOverlay();

    // HwndHost가 자식 창을 옮기는 시점은 레이아웃 이후이므로, 레이아웃 변화는 한 번으로 모아 나중에 반영한다.
    void OverlaySchedule()
    {
        if (_ovPending || _ovSrc == null) return;
        _ovPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)OverlayPlace);
    }

    // 소유 창 이동/크기/최소화/DPI 변경은 즉시 따라간다.
    IntPtr OwnerHook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg is 0x47 or 0x18 or 0x2E0 or 0x232) { OverlayPlace(); OverlaySchedule(); }   // WINDOWPOSCHANGED, SHOWWINDOW, DPICHANGED, EXITSIZEMOVE
        return IntPtr.Zero;
    }

    IntPtr OverlayHook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        switch (msg)
        {
            case 0x84: handled = true; return new IntPtr(-1);   // WM_NCHITTEST -> HTTRANSPARENT
            case 0x21: handled = true; return new IntPtr(3);    // WM_MOUSEACTIVATE -> MA_NOACTIVATE
            case 0x46:                                          // WM_WINDOWPOSCHANGING: 어떤 경로로도 활성화되지 않게 SWP_NOACTIVATE를 강제
                int off = IntPtr.Size * 2 + 16;
                Marshal.WriteInt32(l, off, Marshal.ReadInt32(l, off) | 0x10);
                break;
        }
        return IntPtr.Zero;
    }

    bool OverlayWanted() => _showKeys && (_opt.Mapping || _editor.Visibility == Visibility.Visible)
        && _vw > 0 && _vh > 0 && _map.Total() > 0 && IsVisible && WindowState != WindowState.Minimized;

    // 영상 자식 창의 클라이언트 영역을 화면 물리 픽셀로 얻는다.
    bool OverlayBox(out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        var sh = _surface.Handle;
        if (!OverlayWanted() || sh == IntPtr.Zero || OvNative.IsIconic(_ovOwner) || !OvNative.IsWindowVisible(sh)
            || !OvNative.GetClientRect(sh, out var rc)) return false;
        var p = new OvNative.Pt();
        if (!OvNative.ClientToScreen(sh, ref p)) return false;
        (x, y, w, h) = (p.X, p.Y, rc.R, rc.B);
        return w > 0 && h > 0;
    }

    static bool OvTop(IntPtr h) => (OvNative.GetWindowLongW(h, -20) & 0x8) != 0;   // WS_EX_TOPMOST

    void OverlayPlace()
    {
        _ovPending = false;
        if (_ovSrc == null || _ovSrc.IsDisposed || _ovEl == null) return;
        if (!OverlayBox(out int x, out int y, out int w, out int h)) { OverlayHide(); return; }
        bool show = !_ovShown;
        if (show || x != _ovX || y != _ovY || w != _ovW || h != _ovH)
        {
            // 소유 창이라 평소 z순서는 OS가 소유자 바로 위로 유지한다. 숨김에서 올라올 때만 소유자 위로 맞추고 TOPMOST는 쓰지 않는다.
            var after = IntPtr.Zero;
            bool keepZ = true;
            if (show)
            {
                var prev = OvNative.GetWindow(_ovOwner, 3);   // GW_HWNDPREV
                if (prev != _ovHwnd && (prev == IntPtr.Zero || OvTop(prev) == OvTop(_ovOwner))) { after = prev; keepZ = false; }
            }
            // SWP_NOACTIVATE | SWP_NOOWNERZORDER | (SWP_NOZORDER) | (SWP_SHOWWINDOW)
            OvNative.SetWindowPos(_ovHwnd, after, x, y, w, h, 0x10u | 0x200u | (keepZ ? 0x4u : 0) | (show ? 0x40u : 0));
            (_ovX, _ovY, _ovW, _ovH, _ovShown) = (x, y, w, h, true);
        }
        long sig = OverlaySig(w, h);
        if (show || sig != _ovSig)
        {
            _ovSig = sig; _ovEl.Cw = w; _ovEl.Ch = h;
            _ovEl.InvalidateVisual();
        }
    }

    void OverlayHide()
    {
        if (_ovShown && _ovSrc is { IsDisposed: false }) OvNative.ShowWindow(_ovHwnd, 0);   // SW_HIDE
        _ovShown = false;
    }

    // 그림에 영향을 주는 상태만 섞은 해시. 화면 위치는 제외(이동만으로는 다시 그리지 않는다).
    long OverlaySig(int cw, int ch)
    {
        long h = 1469598103934665603L;
        void M(long v) => h = (h ^ v) * 1099511628211L;
        M(cw); M(ch); M(_vw); M(_vh); M(_stickId >= 0 ? 1 : 0);
        M(_editor.Visibility == Visibility.Visible ? 1 : 0); M((int)_armKey); M(_armStick ? 1 : 0); M(_list.SelectedIndex);
        long set = 0;
        foreach (var k in _wasd) set += ((long)k + 1) * 2654435761L;
        M(set); set = 0;
        foreach (var k in _held.Keys) set += ((long)k + 1) * 40503L;
        M(set);set=0;foreach(var k in _auto.Keys)set+=((long)k+1)*19139L;M(set);set=0;foreach(var k in _cameraHeld)set+=((long)k+1)*2179L;M(set);M(_cameraId>=0?1:0);M(_armCamera!=null?1:0);
        if(_map.Camera is { } cam){M(cam.Up.GetHashCode());M(cam.Down.GetHashCode());M(cam.Left.GetHashCode());M(cam.Right.GetHashCode());M(BitConverter.DoubleToInt64Bits(cam.X));M(BitConverter.DoubleToInt64Bits(cam.Y));M(BitConverter.DoubleToInt64Bits(cam.Radius));}
        if (_map.Stick is { } s) { M(1); M(BitConverter.DoubleToInt64Bits(s.X)); M(BitConverter.DoubleToInt64Bits(s.Y)); M(BitConverter.DoubleToInt64Bits(s.Radius)); }
        foreach (var c in _map.Clicks) { M(c.Key.GetHashCode()); M(BitConverter.DoubleToInt64Bits(c.X)); M(BitConverter.DoubleToInt64Bits(c.Y)); M(c.RepeatMs); }
        return h;
    }

    static class OvNative
    {
        [StructLayout(LayoutKind.Sequential)] public struct Rc { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct Pt { public int X, Y; }
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out Rc r);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref Pt p);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr h, int index);
    }

    // 가벼운 커스텀 요소. 모든 좌표는 물리 픽셀이고, 변환 하나로 DIP에 맞춘다.
    sealed class OverlayLayer : FrameworkElement
    {
        static Brush Fill(byte a, byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
        static Pen Stroke(Brush b, double t) { var p = new Pen(b, t); p.Freeze(); return p; }

        static readonly Brush CapBg = Fill(0x9A, 0x10, 0x14, 0x1C), CapSel = Fill(0xB8, 0x14, 0x3A, 0x32), CapHot = Fill(0xF4, 0x63, 0xE6, 0xBD),
            TextOff = Fill(0xFF, 0xEE, 0xF0, 0xF4), TextHot = Fill(0xFF, 0x08, 0x1A, 0x14), Halo = Fill(0xB0, 0, 0, 0),
            Dot = Fill(0xFF, 0xF4, 0xF6, 0xFA), MintB = Fill(0xFF, 0x63, 0xE6, 0xBD);
        static readonly Pen Edge = Stroke(Fill(0xC8, 255, 255, 255), 1), EdgeHot = Stroke(Fill(0xFF, 0xE8, 0xFF, 0xF6), 1), EdgeSel = Stroke(MintB, 2),
            Ring = Stroke(Fill(0x48, 255, 255, 255), 1), RingHot = Stroke(Fill(0xD0, 0x63, 0xE6, 0xBD), 1.5);
        static readonly Typeface Face = new(new FontFamily("Segoe UI, Malgun Gothic"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        readonly Player _p;
        public int Cw, Ch;

        public OverlayLayer(Player p) { _p = p; IsHitTestVisible = false; Focusable = false; SnapsToDevicePixels = true; UseLayoutRounding = true; }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) { base.OnDpiChanged(oldDpi, newDpi); InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            int vw = _p._vw, vh = _p._vh;
            if (Cw <= 0 || Ch <= 0 || vw <= 0 || vh <= 0) return;
            // 이 창이 실제로 쓰는(모니터별) DIP->장치 배율의 역수로 물리 픽셀 좌표계를 만든다.
            var m = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            dc.PushTransform(new ScaleTransform(1 / m.M11, 1 / m.M22));
            // 레터박스: 영상이 실제로 차지하는 영역 (ToNorm과 같은 계산)
            double s = Math.Min((double)Cw / vw, (double)Ch / vh), w = vw * s, h = vh * s, ox = (Cw - w) / 2, oy = (Ch - h) / 2;
            double u = Math.Clamp(h * 0.04, 20, 44);
            var map = _p._map;
            bool edit = _p._editor.Visibility == Visibility.Visible;
            int off = map.Stick != null ? 1 : 0, sel = edit ? _p._list.SelectedIndex : -1;

            if (map.Stick is { } st)
            {
                var c = new Point(ox + st.X * w, oy + st.Y * h);
                double r = st.Radius * h;   // 반지름은 영상 높이 기준
                bool on = _p._stickId >= 0, mark = on || (edit && (_p._armStick || (sel == 0 && off == 1)));
                dc.DrawEllipse(null, mark ? RingHot : Ring, c, r, r);
                Marker(dc, c, mark);
                bool all = edit && (_p._armStick || (sel == 0 && off == 1));
                Cap(dc, "W", new Point(c.X, c.Y - r), u, _p._wasd.Contains(Key.W) || (edit && _p._armKey==Key.W), all);
                Cap(dc, "A", new Point(c.X - r, c.Y), u, _p._wasd.Contains(Key.A) || (edit && _p._armKey==Key.A), all);
                Cap(dc, "S", new Point(c.X, c.Y + r), u, _p._wasd.Contains(Key.S) || (edit && _p._armKey==Key.S), all);
                Cap(dc, "D", new Point(c.X + r, c.Y), u, _p._wasd.Contains(Key.D) || (edit && _p._armKey==Key.D), all);
            }
            if (map.Camera is { } cam)
            {
                var c=new Point(ox+cam.X*w,oy+cam.Y*h);
                double r=cam.Radius*h;
                bool on=_p._cameraId>=0, mark=edit&&(_p._armCamera!=null||sel==off);
                dc.DrawEllipse(null,on||mark?RingHot:Ring,c,r,r);
                Marker(dc,c,on||mark);
                Cap(dc,"CAM",c,u,on,mark);
                string[] names=cam.Keys();
                Point[] loc={new(c.X,c.Y-r),new(c.X,c.Y+r),new(c.X-r,c.Y),new(c.X+r,c.Y)};
                for(int k=0;k<4;k++){
                    bool active=KeyMapStore.TryParseKey(names[k],out var key)&&_p._cameraHeld.Contains(key);
                    Cap(dc,KeyMapStore.Name(names[k]),loc[k],u,active,mark);
                }
                off++;
            }
            for (int i = 0; i < map.Clicks.Count; i++)
            {
                var b = map.Clicks[i];
                bool ok = KeyMapStore.TryParseKey(b.Key, out var key);
                bool hot = ok && (_p._held.ContainsKey(key)||_p._auto.ContainsKey(key)||(edit && key==_p._armKey)), pick = edit && ((ok && key == _p._armKey) || sel - off == i);
                var pt = new Point(ox + b.X * w, oy + b.Y * h);
                Marker(dc, pt, hot || pick);
                double cy = pt.Y - 7 - u / 2;   // 표시 지점을 가리지 않게 위쪽에, 공간이 없으면 아래쪽에 둔다.
                if (cy - u / 2 < 0) cy = pt.Y + 7 + u / 2;
                Cap(dc, (ok ? Label(key) : b.Key)+(b.RepeatMs>0?" AUTO":""), new Point(pt.X, cy), u, hot, pick);
            }
            dc.Pop();
        }

        static void Marker(DrawingContext dc, Point p, bool hot)
        {
            dc.DrawEllipse(Halo, null, p, 4.5, 4.5);
            dc.DrawEllipse(hot ? MintB : Dot, null, p, 2.5, 2.5);
        }

        // 반투명 어두운 키캡 + 얇은 흰 테두리. hot: 눌림(밝은 민트), sel: 편집 중 선택(민트 테두리)
        void Cap(DrawingContext dc, string text, Point c, double u, bool hot, bool sel)
        {
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, u * 0.45, hot ? TextHot : TextOff, 1.0);
            double w = Math.Round(Math.Max(u, ft.Width + u * 0.55)), h = Math.Round(u);
            double x = Math.Round(Math.Clamp(c.X - w / 2, 0, Math.Max(0, Cw - w))), y = Math.Round(Math.Clamp(c.Y - h / 2, 0, Math.Max(0, Ch - h)));
            var pen = hot ? EdgeHot : sel ? EdgeSel : Edge;
            double i = pen.Thickness / 2;
            dc.DrawRoundedRectangle(hot ? CapHot : sel ? CapSel : CapBg, pen, new Rect(x + i, y + i, w - 2 * i, h - 2 * i), u * 0.2, u * 0.2);
            dc.DrawText(ft, new Point(x + (w - ft.Width) / 2, y + (h - ft.Height) / 2));
        }

        static string Label(Key k)
        {
            if (k >= Key.NumPad0 && k <= Key.NumPad9) return "N" + (k - Key.NumPad0);
            return k switch
            {
                Key.LeftShift or Key.RightShift => "Shift", Key.LeftCtrl or Key.RightCtrl => "Ctrl", Key.Back => "Bksp",
                Key.Prior => "PgUp", Key.Next => "PgDn", Key.CapsLock => "Caps", Key.Oem1 => ";", Key.Oem2 => "/", Key.Oem5 => "\\",
                Key.Oem6 => "]", Key.OemOpenBrackets => "[", Key.OemQuotes => "'",
                _ => KeyMapStore.Name(k),   // Space, Enter, 숫자, 문자 등
            };
        }
    }
}
