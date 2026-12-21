#if CHECKS
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
namespace Admirroring;
public partial class MainWindow {
    internal bool LayoutPreview; internal void IsolateTest(bool preview=false){host.Offscreen=true;settings.ScreenOff=false;settings.AutoLatency=preview;settings.LatestFrame=false;settings.Software=false;settings.Topmost=false;settings.GpuHeadroomOn=false;}
    internal async Task CheckUi(){
        IsolateTest();
        Show();
        try {
            for(int i=0;i<60&&!ActionButton.IsEnabled;i++)await Task.Delay(100);
            if(!ActionButton.IsEnabled||DeviceBox.SelectedItem is not Device dev||!dev.Model.Contains("Fold7"))throw new Exception("device");
            foreach(int n in new int[]{2,0,1}){
                PresetList.SelectedIndex=n;
                if(settings.Size!=new int[]{1280,1920,0}[n])throw new Exception("preset");
            }
            if(SizeBox.Text!="1920"||FpsBox.Text!="60"||MbpsBox.Text!="10")throw new Exception("advanced");
            // GPU 여유 확보 모드 토글만 검사한다(폰 접근 없음, 패키지 입력 없음).
            GpuHeadroomBox.IsChecked=true;
            GpuHeadroomBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if(GpuHeadroomBox.IsChecked!=true||!settings.GpuHeadroomOn)throw new Exception("gpu ui on");
            GpuHeadroomBox.IsChecked=false;
            GpuHeadroomBox.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if(settings.GpuHeadroomOn)throw new Exception("gpu ui off");
            ActionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await Task.Delay(3100);
            if(!host.Running||!StatusText.Text.Contains("D3D11VA"))throw new Exception("UI start "+StatusText.Text+" "+FooterText.Text);
            Console.WriteLine(StatusText.Text+" / "+InputValue.Text+" / "+DecodeValue.Text+" / "+HeatValue.Text);
            var im=new System.Windows.Media.Imaging.RenderTargetBitmap((int)((FrameworkElement)Content).ActualWidth,(int)((FrameworkElement)Content).ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
            im.Render((FrameworkElement)Content);
            var enc=new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(im));
            using (var f=System.IO.File.Create("metrics.png")) enc.Save(f);
            ActionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            for(int i=0;i<100 && host.Running;i++)await Task.Delay(100);
            if(host.Running)throw new Exception("UI stop");
            Console.WriteLine("PASS WPF presets, start, hardware stream, status, stop");
        } finally {await host.StopAsync();Close();}
    }
}
public sealed partial class Player {
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h,int msg,IntPtr wp,IntPtr lp);
    List<(int action,int id,int x,int y)>? touchLog;
    struct CkRect{public int L,T,R,B;}
    delegate bool CkEnum(IntPtr h,IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetWindowRect")] static extern bool CkGetRect(IntPtr h,out CkRect r);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="IsWindowVisible")] static extern bool CkVisible(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="GetWindowLongW")] static extern int CkStyle(IntPtr h,int i);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="EnumThreadWindows")] static extern bool CkEnumThread(uint t,CkEnum f,IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll",EntryPoint="EnumChildWindows")] static extern bool CkEnumChild(IntPtr p,CkEnum f,IntPtr l);
    [System.Runtime.InteropServices.DllImport("kernel32.dll",EntryPoint="GetCurrentThreadId")] static extern uint CkTid();
    async Task CkSettle(){
        UpdateLayout();
        await Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.Render);
        await Task.Delay(120);
        UpdateLayout();_ovEl?.UpdateLayout();
    }
    // overlay hwnd = visible window other than the player/surface that is click-through (WS_EX_TRANSPARENT or HTTRANSPARENT); geometry only, no screen content
    IntPtr CkFindOverlay(IntPtr main){
        IntPtr found=IntPtr.Zero,surf=SurfaceHandle;
        CkEnum f=(h,_)=>{
            if(found!=IntPtr.Zero||h==main||h==surf||!CkVisible(h)||!CkGetRect(h,out var r)||r.R<=r.L||r.B<=r.T)return true;
            var hit=SendMessageW(h,0x84,IntPtr.Zero,(IntPtr)((((r.T+r.B)/2)<<16)|(((r.L+r.R)/2)&0xFFFF)));
            if((CkStyle(h,-20)&0x20)!=0||(int)(long)hit==-1)found=h;
            return true;
        };
        CkEnumThread(CkTid(),f,IntPtr.Zero);
        if(found==IntPtr.Zero)CkEnumChild(main,f,IntPtr.Zero);
        return found;
    }
    void CkBounds(string tag){
        var main=new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var el=_ovEl;
        if(!_ovShown||el==null||el.RenderSize.Width<1||el.RenderSize.Height<1)throw new Exception(tag+" element");
        var h=CkFindOverlay(main);
        if(h==IntPtr.Zero||!CkGetRect(h,out var o)||!CkGetRect(main,out var m))throw new Exception(tag+" hwnd");
        var dpi=System.Windows.Media.VisualTreeHelper.GetDpi(this);
        if(o.R-o.L<1||o.B-o.T<1)throw new Exception(tag+" hwnd size");
        if(el.RenderSize.Width*dpi.DpiScaleX>o.R-o.L+2||el.RenderSize.Height*dpi.DpiScaleY>o.B-o.T+2)throw new Exception(tag+" element exceeds hwnd");
        if(o.L<m.L-2||o.T<m.T-2||o.R>m.R+2||o.B>m.B+2)throw new Exception(tag+" bounds");
    }
    void CkSaveOverlay(){
        var el=_ovEl;var sz=el.RenderSize;
        int w=(int)Math.Ceiling(sz.Width),h=(int)Math.Ceiling(sz.Height);
        var rect=new Rect(0,0,sz.Width,sz.Height);
        var brush=new System.Windows.Media.VisualBrush(el){ViewboxUnits=System.Windows.Media.BrushMappingMode.Absolute,Viewbox=rect,Stretch=System.Windows.Media.Stretch.Fill};
        var raw=new System.Windows.Media.Imaging.RenderTargetBitmap(w,h,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        var dv=new System.Windows.Media.DrawingVisual();
        using(var dc=dv.RenderOpen())dc.DrawRectangle(brush,null,rect);
        raw.Render(dv);
        var px=new byte[w*h*4];raw.CopyPixels(px,w*4,0);
        int lit=0;for(int i=0;i<px.Length;i+=4)if((px[i]|px[i+1]|px[i+2])!=0)lit++;
        if(lit<40)throw new Exception("overlay blank "+lit);
        var shot=new System.Windows.Media.Imaging.RenderTargetBitmap(w,h,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        var bg=new System.Windows.Media.DrawingVisual();
        using(var dc=bg.RenderOpen()){
            dc.DrawRectangle(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2B,0x2D,0x31)),null,rect);
            dc.DrawRectangle(brush,null,rect);
        }
        shot.Render(bg);
        var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(shot));
        using(var file=System.IO.File.Create("overlay.png"))png.Save(file);
    }
    // called while W+D+E are held; must not change input/event counts or bindings
    async Task CheckOverlay(List<(int action,int id,int x,int y)> events){
        int count=events.Count,total=_map.Total();bool stick=_map.Stick!=null,was=_showKeys;var map=_map;
        _showKeys=true;RefreshOverlay();await CkSettle();
        CkBounds("overlay");CkSaveOverlay();
        _showKeys=false;RefreshOverlay();await CkSettle();
        if(_ovShown)throw new Exception("overlay hide");
        if(_map!=map||_map.Total()!=total||(_map.Stick!=null)!=stick)throw new Exception("hide changed bindings");
        _showKeys=true;RefreshOverlay();await CkSettle();
        if(!_ovShown||_map!=map||_map.Total()!=total||(_map.Stick!=null)!=stick)throw new Exception("overlay show");
        CkBounds("overlay reshow");
        double w0=ActualWidth,h0=ActualHeight;
        foreach(var (dw,dh) in new[]{(240.0,140.0),(-120.0,-70.0)}){
            Width=w0+dw;Height=h0+dh;await CkSettle();
            RefreshOverlay();await CkSettle();
            CkBounds("overlay resize");
        }
        Width=w0;Height=h0;await CkSettle();RefreshOverlay();await CkSettle();
        CkBounds("overlay restore");CkSaveOverlay();
        _showKeys=was;
        if(events.Count!=count)throw new Exception("overlay input leak");
        Console.WriteLine("PASS overlay click-through hwnd, bounds, resize, hide/show keeps bindings");
    }
    public static async Task CheckInputs(string importFile){
        if(Host.DownshiftTarget(false,8,99999,20000,2520)!=0||Host.DownshiftTarget(true,2,99999,20000,1920)!=0||Host.DownshiftTarget(true,3,20000,20000,2520)!=1920||Host.DownshiftTarget(true,3,20000,20000,1920)!=1680||Host.DownshiftTarget(true,3,20000,20000,1680)!=1280||Host.DownshiftTarget(true,3,20000,20000,1280)!=0)throw new Exception("thermal");
        if(Host.LagTarget(2520,350,4)!=1680||Host.LagTarget(2520,120,3)!=1920||Host.LagTarget(2520,45,6)!=0||Host.LagTarget(1280,450,6)!=0||Host.LagTarget(2520,130,1)!=0)throw new Exception("lag");
        if(!string.Equals(System.IO.Path.GetFullPath(PresetsPath).TrimEnd('\\','/'),System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory,"Presets")).TrimEnd('\\','/'),StringComparison.OrdinalIgnoreCase))throw new Exception("presets path "+PresetsPath);
        var p=new Player(new Settings{Mapping=true}){Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false,ShowInTaskbar=false};
        p.Show();await Task.Delay(180);p.UpdateFrame(1920,824,"TEST");
        var events=new List<(int action,int id,int x,int y)>();p.touchLog=events;
        p._map=new KeyMapData();
        p._map.SetClick(Key.E,.9,.8);p._map.SetStick(.2,.65);
        if(!p.MappedDown(Key.W,false)||!p.MappedDown(Key.D,false)||!p.MappedDown(Key.E,false))throw new Exception("map");
        if(events.Count!=4||events[0].action!=0||events[1].action!=2||events[2].action!=2||events[3].action!=0||events[3].id==events[0].id||events[2].x<=events[0].x||events[2].y>=events[0].y)throw new Exception("combination");
        await p.CheckOverlay(events);
        p.ReleaseInputs();if(events.Count!=6||events[4].action!=1||events[5].action!=1)throw new Exception("release");
        p._surface.ClientSize(out int w,out int h);
        if(!p.ToNorm(w/2,h/2,false,out var x,out var y)||Math.Abs(x-.5)>.002||Math.Abs(y-.5)>.002)throw new Exception("letterbox");
        foreach(var msg in new[]{0x201,0x200,0x202})SendMessageW(p.SurfaceHandle,msg,IntPtr.Zero,(IntPtr)((h/2<<16)+(w/2)+(msg==0x200?10:0)));
        if(events.Count!=9||events[6].action!=0||events[7].action!=2||events[8].action!=1)throw new Exception("mouse");
        p._editor.Visibility=Visibility.Visible;
        p.OnMouse(0x201,w/2,h/2);p.OnMouse(0x202,w/2,h/2);
        if(events.Count!=9)throw new Exception("editor leakage");
        // New input tests: real Player dispatch, fake native touch sink. No Android traffic.
        p._editor.Visibility=Visibility.Collapsed;
        p._map.SetClick(Key.Q,.85,.45);p._map.Find(Key.Q)!.RepeatMs=1;
        int n=events.Count;
        if(!p.MappedDown(Key.Q,false)||events.Count!=n+2||events[n].action!=0||events[n+1].action!=1)throw new Exception("auto toggle start");
        p.MappedDown(Key.Q,true);if(events.Count!=n+2)throw new Exception("auto key repeat toggled");
        long tick=p._auto[Key.Q].Due;p.MacroStep(tick);p.MacroStep(tick);
        if(events.Count!=n+4)throw new Exception("auto 1ms no catch-up");
        p.MappedDown(Key.Q,false);p.MacroStep(tick+1000);
        if(events.Count!=n+4||p._auto.Count!=0||p._used!=0)throw new Exception("auto toggle stop");
        p._map.Camera=new CameraBinding{X=.65,Y=.45,Radius=.12,SwipeMs=96};
        n=events.Count;
        p.MappedDown(Key.D,false);p.MappedDown(Key.Right,false);
        int cameraId=p._cameraId;
        if(cameraId<0||cameraId==p._stickId||events.Count!=n+3)throw new Exception("camera distinct pointer");
        p._cameraHeld.Remove(Key.Right); // quick key tap; still complete first swipe
        p.MacroStep(p._cameraStart+48);p.MacroStep(p._cameraStart+96);
        if(events.Count!=n+6||events[n+3].action!=2||events[n+3].x>=events[n+2].x||
            events[n+5].action!=1||p._cameraId!=-1)throw new Exception("camera inverted swipe");
        p.ReleaseInputs();if(p._used!=0||p._auto.Count!=0||p._cameraHeld.Count!=0)throw new Exception("macro cleanup");
        var portrait=CameraTarget(new CameraBinding{X=.5,Y=.5,Radius=.1},1,0,1080,2400);
        var landscape=CameraTarget(new CameraBinding{X=.5,Y=.5,Radius=.1},1,0,2400,1080);
        if(Math.Abs((.5-portrait.X)*1080-240)>.1||Math.Abs((.5-landscape.X)*2400-108)>.1)throw new Exception("camera aspect ratio");
        p.UpdateFrame(1080,2400,"PORTRAIT");p.MappedDown(Key.Q,false);p.UpdateFrame(720,1600,"RESIZED");
        if(p._auto.Count!=0||p._used!=0)throw new Exception("resize clears auto");
        p.UpdateFrame(1920,824,"TEST");
        p._editor.Visibility=Visibility.Visible;
        var macroBytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(p._map,ProfileJson);
        var roundTrip=ParseProfile(macroBytes);
        if(roundTrip.Camera?.Right!="Right"||roundTrip.Find(Key.Q)?.RepeatMs!=1||roundTrip.Stick==null)throw new Exception("v2 profile roundtrip");
        var oldProfile=ParseProfile(System.Text.Encoding.UTF8.GetBytes("{\"version\":1,\"clicks\":[{\"key\":\"E\",\"x\":0.5,\"y\":0.5}]}"));
        if(oldProfile.Find(Key.E)?.RepeatMs!=0)throw new Exception("v1 migration");
        var conflict=new CameraBinding{Up="W"};if(!p._map.CameraConflicts(conflict))throw new Exception("camera/WASD conflict");
        foreach(string invalid in new[]{"{\"version\":2,\"clicks\":[{\"key\":\"E\",\"x\":0.5,\"y\":0.5,\"repeatMs\":-1}]}","{\"version\":2,\"clicks\":[{\"key\":\"E\",\"x\":0.5,\"y\":0.5,\"repeatMs\":60001}]}"})
        {try{ParseProfile(System.Text.Encoding.UTF8.GetBytes(invalid));throw new Exception("invalid macro profile accepted");}catch(System.IO.InvalidDataException){}}

        Console.WriteLine("PASS 1ms toggle, repeat suppression, pointer cleanup, independent inverted camera, portrait/landscape, v1/v2 profiles");
        // Ordered macro timing, real Player dispatch path, isolated preset storage.
        p._editor.Visibility=Visibility.Collapsed;
        var seq=new TouchPreset{Name="1234",Trigger="F8"};
        for(int j=0;j<4;j++){
            double pos=.15+j*.2;
            seq.Steps.Add(new(){Action=SequenceAction.Down,Pointer=0,DelayMs=j==0?0:17,X=pos,Y=.6});
            seq.Steps.Add(new(){Action=SequenceAction.Up,Pointer=0,DelayMs=1,X=pos,Y=.6});
        }
        if(seq.Validate()!=null)throw new Exception("valid sequence");
        var badSeq=seq.Copy();badSeq.Steps[0].Action=SequenceAction.Up;if(badSeq.Validate()==null)throw new Exception("unmatched up");
        badSeq=seq.Copy();badSeq.Steps[1].DelayMs=-1;if(badSeq.Validate()==null)throw new Exception("negative delay");
        badSeq=seq.Copy();badSeq.Steps.RemoveAt(badSeq.Steps.Count-1);if(badSeq.Validate()==null)throw new Exception("unreleased pointer");
        if(!SequenceStore.PathName.StartsWith(System.IO.Path.Combine(AppContext.BaseDirectory,"test-state"),StringComparison.OrdinalIgnoreCase))throw new Exception("UNSAFE test storage");
        if(!SequenceStore.Save(new List<TouchPreset>{seq},out var serr))throw new Exception("preset save "+serr);
        var seqLoaded=SequenceStore.Load(out serr);if(serr!=null||seqLoaded.Count!=1||seqLoaded[0].Steps[1].DelayMs!=1||seqLoaded[0].Trigger!="F8")throw new Exception("preset roundtrip");
        p._presets=seqLoaded;n=events.Count;
        if(!p.SequenceKeyDown(Key.F8,false)||!p.SequenceKeyDown(Key.F8,true)||p._play==null)throw new Exception("trigger");
        for(int j=0;j<seq.Steps.Count;j++){
            long due=p._playDue;p.SequenceTick(due-1);if(events.Count!=n+j)throw new Exception("macro early");
            p.SequenceTick(due);if(events.Count!=n+j+1)throw new Exception("macro step");
            if(events[^1].action!=(int)seq.Steps[j].Action)throw new Exception("macro action");
        }
        p.SequenceTick(p._drainStart+1);
        if(p._play!=null||p._used!=0||events.Count!=n+8)throw new Exception("macro completion");
        p._sequenceTriggerKeys.Remove(Key.F8);p.StartPlayback(seq);p.SequenceTick(p._playDue);
        if(p._playHeld.Count!=1)throw new Exception("macro hold");
        n=events.Count;p.ReleaseInputs();if(p._play!=null||p._used!=0||events.Count!=n+1||events[^1].action!=1)throw new Exception("macro release cancel");
        // Repeat until the user touches or explicitly cancels from the toolbar.
        var loop=seq.Copy();loop.Name="loop";loop.Trigger="F9";loop.RepeatWhenIdle=true;loop.RepeatGapMs=11;
        if(loop.Validate()!=null||!SequenceStore.Parse(SequenceStore.Encode(new List<TouchPreset>{loop}))[0].RepeatWhenIdle)throw new Exception("loop preset");
        var legacy=SequenceStore.Parse(System.Text.Encoding.UTF8.GetBytes("[{\"name\":\"old\",\"trigger\":\"\",\"steps\":[{\"action\":0,\"pointer\":0,\"delayMs\":0,\"x\":0.5,\"y\":0.5},{\"action\":1,\"pointer\":0,\"delayMs\":1,\"x\":0.5,\"y\":0.5}]}]"));
        if(legacy[0].RepeatWhenIdle||legacy[0].RepeatGapMs!=250)throw new Exception("legacy loop defaults");
        p._presets.Add(loop);n=events.Count;p.StartPlayback(loop);
        if(p._sequenceButton!.Content?.ToString()!="매크로 취소")throw new Exception("active toolbar label");
        for(int j=0;j<loop.Steps.Count;j++)p.SequenceTick(p._playDue);
        p.SequenceTick(p._drainStart+1);
        if(p._loopPreset==null||p._play!=null||events.Count!=n+8||p._sequenceButton.Content?.ToString()!="매크로 취소")throw new Exception("repeat first cycle");
        long next=p._loopNextAt;p.SequenceTick(next-1);if(events.Count!=n+8)throw new Exception("repeat gap");
        p.SequenceTick(next);if(events.Count!=n+9||p._playHeld.Count!=1||p._playIndex!=1)throw new Exception("repeat second cycle");
        p.ManualActivity();if(p.SequenceActive||p._used!=0||events.Count!=n+10||events[^1].action!=1)throw new Exception("manual touch cancels entire loop");
        p.SequenceTick(next+100000);if(events.Count!=n+10||p.SequenceActive)throw new Exception("must not resume after touch");
        if(p._sequenceButton.Content?.ToString()!="터치 매크로")throw new Exception("restore button");
        p.StartPlayback(loop);p.SequenceTick(p._playDue);n=events.Count;
        p._sequenceButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        if(p.SequenceActive||p._used!=0||events.Count!=n+1||events[^1].action!=1)throw new Exception("toolbar cancel");
        p.StartPlayback(loop);for(int j=0;j<loop.Steps.Count;j++)p.SequenceTick(p._playDue);p.SequenceTick(p._drainStart+1);
        p.SequenceKeyDown(Key.F9,false);if(p.SequenceActive)throw new Exception("trigger cancels between cycles");p._sequenceTriggerKeys.Remove(Key.F9);
        p.StartPlayback(loop);p.SequenceTick(p._playDue);p.ReleaseInputs();if(p.SequenceActive||p._used!=0)throw new Exception("release stops loop");
        Console.WriteLine("PASS idle repeat gap, manual input cancellation, no automatic resume, toolbar cancellation, legacy presets");
        var overlap=new TouchPreset{Name="overlap",Steps=new List<SequenceStep>{
            new(){Action=SequenceAction.Down,Pointer=0,X=.2,Y=.5},
            new(){Action=SequenceAction.Down,Pointer=1,DelayMs=1,X=.8,Y=.5},
            new(){Action=SequenceAction.Up,Pointer=1,DelayMs=1,X=.8,Y=.5},
            new(){Action=SequenceAction.Up,Pointer=0,DelayMs=1,X=.2,Y=.5}
        }};
        if(overlap.Validate()!=null)throw new Exception("overlap validate");
        n=events.Count;p.StartPlayback(overlap);p.SequenceTick(p._playDue);p.SequenceTick(p._playDue);
        if(events.Count!=n+2||events[n].id==events[n+1].id)throw new Exception("multi pointer");
        p.ReleaseInputs();if(p._used!=0||events.Count!=n+4)throw new Exception("multi release");
        // Record existing mapped clicks without sending any real touch, plus normalized mouse stroke.
        p.ToggleSequenceEditor();p._draft.Clear();p.StartRecording();n=events.Count;
        p.RecordMappedKey(Key.E,true);p.RecordMappedKey(Key.E,false);
        p._surface.ClientSize(out int rw,out int rh);
        p.SequenceMouse(0x201,rw/2,rh/2);p.SequenceMouse(0x202,rw/2,rh/2);
        p.EndRecording();
        if(events.Count!=n||p._draft.Count!=4||p._draft[0].Action!=SequenceAction.Down||p._draft[1].Action!=SequenceAction.Up||p._draft[2].Pointer!=0)throw new Exception("recording");
        p._draft.Clear();p.StartRecording();p.RecordMappedKey(Key.E,true);p.EndRecording();
        if(p._draft.Count!=2||p._draft[^1].Action!=SequenceAction.Up||events.Count!=n)throw new Exception("record stop releases held touch");
        p._draft.Clear();foreach(var step in seq.Steps)p._draft.Add(step.Copy());
        p._presetName.Text=seq.Name;p._presetKey.Text=seq.Trigger;p._idleRepeat.IsChecked=true;p._repeatGap.Text="250";
        if(p.BuildDraft(true) is not {RepeatWhenIdle:true,RepeatGapMs:250} draft||draft.Steps.Count!=8)throw new Exception("editor draft");
        p.UpdateLayout();await Task.Delay(150);
        var seqImage=new System.Windows.Media.Imaging.RenderTargetBitmap((int)p._sequenceEditor.ActualWidth,(int)p._sequenceEditor.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        var seqVisual=new System.Windows.Media.DrawingVisual();using(var draw=seqVisual.RenderOpen())draw.DrawRectangle(new System.Windows.Media.VisualBrush(p._sequenceEditor),null,new Rect(0,0,p._sequenceEditor.ActualWidth,p._sequenceEditor.ActualHeight));
        seqImage.Render(seqVisual);var seqPng=new System.Windows.Media.Imaging.PngBitmapEncoder();seqPng.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(seqImage));using(var f=System.IO.File.Create("sequence-editor.png"))seqPng.Save(f);
        var toolrow=((System.Windows.Controls.StackPanel)p._toolbar).Children[0] as System.Windows.Controls.WrapPanel;
        var labels=toolrow!.Children.OfType<System.Windows.Controls.Button>().Select(b=>b.Content?.ToString()).ToList();
        if(AndroidRecent!=187||labels.IndexOf("최근 앱")!=labels.IndexOf("홈")+1||labels.IndexOf("터치 매크로")!=labels.IndexOf("키 편집")+1)throw new Exception("toolbar order");
        p.CloseSequenceEditor();p._editor.Visibility=Visibility.Visible;
        Console.WriteLine("PASS sequenced 1234 timing, multi-pointer safety, recording, presets, recents button order");
        var imp=KeyMapStore.ImportQtScrcpy(importFile);
        var merged=KeyMapStore.Merge(new KeyMapData(),imp,out int added,out int skipped);
        if(imp.Error!=null||added<2||merged.Stick==null)throw new Exception("import");
        var dup=KeyMapStore.Merge(merged,imp,out int twice,out int skip2);
        if(twice>0||skip2<2)throw new Exception("duplicate");
        var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(merged,ProfileJson);
        var profile=ParseProfile(bytes);
        if(profile.Total()!=merged.Total())throw new Exception("profile");
        foreach(string bad in new[]{"{}","{\"version\":1,\"clicks\":[]}","{\"version\":1,\"clicks\":[{\"key\":\"E\",\"x\":2,\"y\":1}]}","{\"version\":1,\"version\":1,\"clicks\":[]}"}){
            try{ParseProfile(System.Text.Encoding.UTF8.GetBytes(bad));throw new Exception("accepted invalid profile");}
            catch(System.IO.InvalidDataException){}
        }
        p.RefreshList();p.UpdateLayout();await Task.Delay(150);
        var frame=new System.Windows.Media.Imaging.RenderTargetBitmap((int)p._editor.ActualWidth,(int)p._editor.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);
        var sample=new System.Windows.Media.DrawingVisual();
        using(var draw=sample.RenderOpen()) draw.DrawRectangle(new System.Windows.Media.VisualBrush(p._editor),null,new Rect(0,0,p._editor.ActualWidth,p._editor.ActualHeight));
        frame.Render(sample);
        var png=new System.Windows.Media.Imaging.PngBitmapEncoder();png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(frame));
        using(var file=System.IO.File.Create("editor.png"))png.Save(file);
        Console.WriteLine($"PASS native profile and invalid file checks. PASS WASD+E, drag, up, normalized coordinates, editor blocking. Import={added}, unsupported={imp.Unsupported}, duplicates={skip2}");
        p.Close();
    }
}
#endif
