using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Admirroring;

public sealed partial class Player
{
    sealed class AutoState { public int Id, Interval; public double X,Y; public long Due; }
    readonly Dictionary<Key,AutoState> _auto=new();
    readonly HashSet<Key> _cameraHeld=new();
    readonly Stopwatch _macroClock=Stopwatch.StartNew();
    DispatcherTimer? _macroTimer;
    CameraBinding? _armCamera;
    int _cameraId=-1;
    long _cameraStart,_cameraNext;
    (double X,double Y) _camFrom,_camTo,_camAt;
    int AutoMask=>_auto.Values.Aggregate(0,(m,a)=>m|(1<<a.Id));

    void InitMacros(){
        _macroTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(1)};
        _macroTimer.Tick+=(_,_)=>MacroStep(_macroClock.ElapsedMilliseconds);
    }
    void MacroTimer(){
        if(_macroTimer==null)return;
        if(_auto.Count>0||_cameraId>=0||_cameraHeld.Count>0)_macroTimer.Start();else _macroTimer.Stop();
    }
    void StopMacros(){
        bool wasAuto=_auto.Count>0;
        foreach(var a in _auto.Values){CancelTaps(a.Id);Free(a.Id);}
        _auto.Clear();_cameraHeld.Clear();
        if(_cameraId>=0){Touch(1,_cameraId,_camAt.X,_camAt.Y);Free(_cameraId);_cameraId=-1;}
        _macroTimer?.Stop();
        if(wasAuto){_footText.Text=_note.Text="자동 클릭 정지";}
    }
    void CancelTaps(int id){
#if CHECKS
        if(touchLog!=null)return;
#endif
        Native.flow_cancel_taps(id);
    }
    bool Pulse(AutoState a){
        if(_vw<=0||_vh<=0)return false;
        int x=Math.Clamp((int)Math.Round(a.X*(_vw-1)),0,_vw-1),y=Math.Clamp((int)Math.Round(a.Y*(_vh-1)),0,_vh-1);
#if CHECKS
        if(touchLog!=null){touchLog.Add((0,a.Id,x,y));touchLog.Add((1,a.Id,x,y));return true;}
#endif
        return Native.flow_tap(a.Id,x,y,_vw,_vh)==0;
    }
    void ToggleAuto(Key k,ClickBinding b){
        if(_auto.Remove(k,out var a)){CancelTaps(a.Id);Free(a.Id);Notify($"{KeyMapStore.Name(k)} 자동 클릭 정지");MacroTimer();return;}
        int id=Acquire();if(id<0){Notify("터치 포인터가 모두 사용 중입니다.");return;}
        var st=new AutoState{Id=id,Interval=b.RepeatMs,X=b.X,Y=b.Y,Due=_macroClock.ElapsedMilliseconds+b.RepeatMs};
        _auto.Add(k,st);Pulse(st);Notify($"{KeyMapStore.Name(k)} 자동 클릭 {b.RepeatMs}ms · 다시 누르면 정지");MacroTimer();
    }
    void MacroStep(long now){
        if(Editing||!_opt.Mapping||_vw<=0||_vh<=0){StopMacros();return;}
        foreach(var a in _auto.Values)
            if(now>=a.Due){Pulse(a);a.Due=now+a.Interval;} // no catch-up, no queued bursts
        if(_cameraId>=0&&now>=_cameraNext&&_map.Camera is { } c){
            double progress=Math.Clamp((double)(now-_cameraStart)/c.SwipeMs,0,1);
            var pt=(_camFrom.X+(_camTo.X-_camFrom.X)*progress,_camFrom.Y+(_camTo.Y-_camFrom.Y)*progress);
            if(Touch(2,_cameraId,pt.Item1,pt.Item2))_camAt=pt;
            _cameraNext=now+16;
            if(progress>=1){Touch(1,_cameraId,_camAt.X,_camAt.Y);Free(_cameraId);_cameraId=-1;_cameraNext=now+16;RefreshOverlay();}
        }
        if(_cameraId<0&&_cameraHeld.Count>0&&now>=_cameraNext)BeginCameraStroke();
        MacroTimer();
    }
    internal static (double X,double Y) CameraTarget(CameraBinding c,int dx,int dy,int w,int h){
        double len=Math.Sqrt(dx*dx+dy*dy);if(len<=0||w<=0||h<=0)return(c.X,c.Y);
        double sign=c.Invert?-1:1;
        return(Math.Clamp(c.X+sign*dx/len*c.Radius*h/w,.005,.995),Math.Clamp(c.Y+sign*dy/len*c.Radius,.005,.995));
    }
    int CameraDirection(string positive,string negative) =>
        (KeyMapStore.TryParseKey(positive,out var p)&&_cameraHeld.Contains(p)?1:0)-(KeyMapStore.TryParseKey(negative,out var n)&&_cameraHeld.Contains(n)?1:0);
    void BeginCameraStroke(){
        if(_cameraId>=0||_map.Camera is not { } c||_vw<=0||_vh<=0)return;
        int dx=CameraDirection(c.Right,c.Left),dy=CameraDirection(c.Down,c.Up);
        if(dx==0&&dy==0){MacroTimer();return;}
        int id=Acquire();if(id<0){MacroTimer();return;}
        _camFrom=(c.X,c.Y);_camTo=CameraTarget(c,dx,dy,_vw,_vh);_camAt=_camFrom;
        if(!Touch(0,id,_camFrom.X,_camFrom.Y)){Free(id);return;}
        _cameraId=id;_cameraStart=_macroClock.ElapsedMilliseconds;_cameraNext=_cameraStart+16;MacroTimer();
    }

    // Editors operate on a draft and apply only after validation.
    Window MacroDialog(string title,StackPanel panel){
        var w=new Window{Title=title,Owner=this,SizeToContent=SizeToContent.WidthAndHeight,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,
            Background=Raised,Foreground=Fg,FontFamily=FontFamily,Content=panel,ShowInTaskbar=false};
        return w;
    }
    static TextBox Field(StackPanel p,string label,string value){
        p.Children.Add(new TextBlock{Text=label,Margin=new Thickness(0,6,0,4)});
        var tb=new TextBox{Text=value,MinWidth=240,Margin=new Thickness(0,0,0,4)};p.Children.Add(tb);return tb;
    }
    static void DialogButtons(Window w,StackPanel p,Func<bool> apply){
        var b=new Button{Content="적용",Margin=new Thickness(0,10,0,4),IsDefault=true};
        b.Click+=(_,_)=>{if(apply())w.DialogResult=true;};
        p.Children.Add(b);p.Children.Add(new Button{Content="취소",IsCancel=true});
    }
    void ConfigureAuto(){
        int i=_list.SelectedIndex-(_map.Stick!=null?1:0)-(_map.Camera!=null?1:0);
        if(i<0||i>=_map.Clicks.Count){Notify("목록에서 자동 클릭으로 바꿀 일반 클릭 키를 선택하세요.");return;}
        var c=_map.Clicks[i];var p=new StackPanel{Margin=new Thickness(14),Width=290};
        var enabled=new CheckBox{Content=$"{KeyMapStore.Name(c.Key)} 자동 클릭 (토글)",IsChecked=c.RepeatMs>0};
        p.Children.Add(enabled);
        var interval=Field(p,"반복 간격 (1~60000ms, 정수)",(c.RepeatMs>0?c.RepeatMs:100).ToString(CultureInfo.InvariantCulture));
        p.Children.Add(new TextBlock{Text="키를 누르면 시작하고 다시 누르면 정지합니다. 실제 속도는 기기·부하·Windows 타이머에 따라 느려질 수 있습니다.",TextWrapping=TextWrapping.Wrap,Foreground=Dim});
        var w=MacroDialog("오토클릭 설정",p);int next=0;
        DialogButtons(w,p,()=>{if(enabled.IsChecked!=true){next=0;return true;}if(int.TryParse(interval.Text,out next)&&next>=1&&next<=60000)return true;MessageBox.Show(w,"1~60000 사이의 정수(ms)를 입력하세요.");return false;});
        if(w.ShowDialog()==true){c.RepeatMs=next;RefreshList();if(Persist())Notify(next==0?"일반 클릭으로 변경했습니다.":$"{KeyMapStore.Name(c.Key)} 자동 클릭 {next}ms 설정 완료");}
    }
    void ConfigureCamera(){
        var old=_map.Camera??new CameraBinding();var p=new StackPanel{Margin=new Thickness(14),Width=300};
        var up=Field(p,"위 키",old.Up);var down=Field(p,"아래 키",old.Down);var left=Field(p,"왼쪽 키",old.Left);var right=Field(p,"오른쪽 키",old.Right);
        var rad=Field(p,"회전 반지름 (0.03~0.40, 영상 높이 비율)",old.Radius.ToString("0.00",CultureInfo.InvariantCulture));
        var ms=Field(p,"스와이프 지속 시간 (32~1000ms)",old.SwipeMs.ToString(CultureInfo.InvariantCulture));
        var inv=new CheckBox{Content="반대 방향으로 드래그 (권장)",IsChecked=old.Invert};p.Children.Add(inv);
        p.Children.Add(new TextBlock{Text="예: Up, Down, Left, Right, I, J, K, L. 길게 누르면 회전을 반복합니다. 기존 이동·클릭 키와 겹치지 않게 지정하세요.",TextWrapping=TextWrapping.Wrap,Foreground=Dim});
        var w=MacroDialog("카메라 스틱 설정",p);CameraBinding? next=null;
        DialogButtons(w,p,()=>{
            string Canon(string v)=>Enum.TryParse<Key>(v.Trim(),true,out var k)&&!KeyMapStore.Reserved(k)?k.ToString():"";
            if(!double.TryParse(rad.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out var r)||!int.TryParse(ms.Text,out var t)){MessageBox.Show(w,"반지름과 지속 시간을 확인하세요.");return false;}
            next=new CameraBinding{X=old.X,Y=old.Y,Up=Canon(up.Text),Down=Canon(down.Text),Left=Canon(left.Text),Right=Canon(right.Text),Radius=r,SwipeMs=t,Invert=inv.IsChecked==true};
            if(_map.CameraConflicts(next)){MessageBox.Show(w,"키 4개는 서로 다르고 기존 이동/클릭 키와 겹치지 않아야 합니다. 범위와 키 이름도 확인하세요.");return false;}return true;
        });
        if(w.ShowDialog()==true&&next!=null){_armKey=Key.None;_armStick=false;_armCamera=next;Notify("카메라 회전 중심으로 사용할 영상 위치를 클릭하세요. (Esc: 취소)");}
    }
}
