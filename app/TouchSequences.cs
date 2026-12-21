using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace Admirroring;

internal enum SequenceAction { Down=0, Up=1, Move=2 }
internal sealed class SequenceStep
{
    public SequenceAction Action {get;set;}
    public int Pointer {get;set;}
    public int DelayMs {get;set;} // wait since preceding step
    public double X {get;set;}=.5;
    public double Y {get;set;}=.5;
    public SequenceStep Copy()=>new(){Action=Action,Pointer=Pointer,DelayMs=DelayMs,X=X,Y=Y};
}
internal sealed class TouchPreset
{
    public string Name {get;set;}="";
    public string Trigger {get;set;}="";
    public bool RepeatWhenIdle {get;set;}
    public int RepeatGapMs {get;set;}=250;
    public List<SequenceStep> Steps {get;set;}=new();
    public TouchPreset Copy()=>new(){Name=Name,Trigger=Trigger,RepeatWhenIdle=RepeatWhenIdle,RepeatGapMs=RepeatGapMs,Steps=Steps.Select(x=>x.Copy()).ToList()};
    public string? Validate(){
        if(string.IsNullOrWhiteSpace(Name)||Name.Length>80)return "프리셋 이름은 1~80자입니다.";
        if(Trigger==null||Trigger.Length>0&&(!KeyMapStore.TryParseKey(Trigger,out var k)||KeyMapStore.Reserved(k)))return "사용 가능한 트리거 키를 지정하세요.";
        if(RepeatGapMs<1||RepeatGapMs>60000)return "반복 간격은 1~60000ms입니다.";
        if(Steps==null||Steps.Count==0||Steps.Count>4096)return "터치 단계는 1~4096개여야 합니다.";
        var held=new HashSet<int>();long sum=0;
        for(int i=0;i<Steps.Count;i++){
            var s=Steps[i];
            if(s==null||!Enum.IsDefined(s.Action)||s.Pointer<0||s.Pointer>=10||s.DelayMs<0||s.DelayMs>60000||!KeyMapData.InRange(s.X)||!KeyMapData.InRange(s.Y))return $"{i+1}번: 동작·포인터·간격·좌표 범위를 확인하세요.";
            sum+=s.DelayMs;if(sum>600000)return "한 매크로는 최대 10분입니다.";
            if(s.Action==SequenceAction.Down){if(!held.Add(s.Pointer))return $"{i+1}번: 이미 눌린 포인터입니다.";}
            else if(s.Action==SequenceAction.Up){if(!held.Remove(s.Pointer))return $"{i+1}번: 누르기 없이 떼기를 할 수 없습니다.";}
            else if(!held.Contains(s.Pointer))return $"{i+1}번: 누르기 없이 이동할 수 없습니다.";
        }
        return held.Count>0?"마지막에 모든 포인터를 떼어야 합니다.":null;
    }
}
internal static class SequenceStore
{
    internal const int MaxPresets=64,MaxBytes=4*1024*1024;
    internal static string PathName=>Path.Combine(AppStorage.LocalData,"Admirroring","touch-macros.json");
    static readonly JsonSerializerOptions Options=new(){WriteIndented=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true,MaxDepth=12};
    internal static List<TouchPreset> Parse(byte[] bytes){
        if(bytes.Length>MaxBytes)throw new InvalidDataException("매크로 파일이 너무 큽니다.");
        var items=JsonSerializer.Deserialize<List<TouchPreset>>(bytes,Options)??throw new InvalidDataException("매크로 목록이 없습니다.");
        if(items.Count>MaxPresets)throw new InvalidDataException("매크로 프리셋이 너무 많습니다.");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var keys=new HashSet<Key>();
        foreach(var p in items){
            if(p==null)throw new InvalidDataException("빈 프리셋입니다.");
            if(p.Validate() is string e)throw new InvalidDataException(e);
            if(!names.Add(p.Name))throw new InvalidDataException("중복 프리셋 이름입니다.");
            if(p.Trigger.Length>0&&KeyMapStore.TryParseKey(p.Trigger,out var k)&&!keys.Add(k))throw new InvalidDataException("중복 트리거 키입니다.");
        }
        return items;
    }
    internal static List<TouchPreset> Load(out string? error){
        error=null;
        try{if(!File.Exists(PathName))return new();if(new FileInfo(PathName).Length>MaxBytes)throw new InvalidDataException("파일 크기 초과");return Parse(File.ReadAllBytes(PathName));}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){error="매크로 파일을 읽지 못했습니다. 원본은 변경하지 않았습니다. "+e.Message;return new();}
    }
    internal static bool Save(List<TouchPreset> items,out string? error){
        error=null;
        try{
            byte[] data=JsonSerializer.SerializeToUtf8Bytes(items,Options);Parse(data);
            Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
            string temp=PathName+".tmp";File.WriteAllBytes(temp,data);File.Move(temp,PathName,true);return true;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){error=e.Message;return false;}
    }
    internal static byte[] Encode(List<TouchPreset> items)=>JsonSerializer.SerializeToUtf8Bytes(items,Options);
}

public sealed partial class Player
{
    readonly Border _sequenceEditor=new(){Visibility=Visibility.Collapsed};
    bool SequenceEditing=>_sequenceEditor.Visibility==Visibility.Visible;
    readonly TextBox _presetName=new(),_presetKey=new(),_manualDelay=new(){Text="100"},_manualPointer=new(){Text="0"};
    readonly CheckBox _idleRepeat=new(){Content="추가 터치가 없으면 계속 반복",IsChecked=false};
    readonly TextBox _repeatGap=new(){Text="250",Width=65};
    Button? _sequenceButton;
    readonly TextBlock _sequenceNote=new(){TextWrapping=TextWrapping.Wrap};
    readonly ComboBox _presetBox=new();
    readonly DataGrid _stepGrid=new();
    readonly ObservableCollection<SequenceStep> _draft=new();
    List<TouchPreset> _presets=new();
    bool _sequenceStoreBlocked;
    string? _loadedPreset;
    bool _recording,_recordLiveEnabled;
    readonly CheckBox _recordLive=new(){Content="녹화 중 실제 게임에도 터치 전달",IsChecked=false};
    Button _recordButton=null!;
    readonly Stopwatch _recordWatch=new(),_sequenceClock=Stopwatch.StartNew();
    long _recordLast;
    readonly Dictionary<int,(double X,double Y)> _recordHeld=new();
    readonly Dictionary<int,int> _recordIds=new();
    readonly Dictionary<Key,int> _recordKeys=new();
    int _manualAction=-1;
    long _lastMove;
    TouchPreset? _play,_loopPreset;
    long _loopNextAt;
    bool SequenceActive=>_play!=null||_loopPreset!=null;
    bool ManualBusy=>_held.Count>0||_wasd.Count>0||_android.Count>0||_cameraHeld.Count>0||_cameraId>=0||_mouseId>=0||_auto.Count>0;
    void ManualActivity(){if(SequenceActive)CancelPlayback("추가 조작 감지 · 매크로 취소");}
    void UpdateSequenceButton(){if(_sequenceButton!=null){_sequenceButton.Content=SequenceActive?"매크로 취소":"터치 매크로";_sequenceButton.ToolTip=SequenceActive?"실행 중인 매크로 및 반복을 즉시 취소합니다.":"터치 녹화, 시간 편집, 프리셋";}}
    int _playIndex;
    long _playDue,_drainStart;
    int SequenceIdleMask=>_playIds.Where(e=>!_playHeld.Contains(e.Key)).Aggregate(0,(m,e)=>m|(1<<e.Value));
    readonly Dictionary<int,int> _playIds=new();
    readonly HashSet<int> _playHeld=new();
    readonly Dictionary<int,(double X,double Y)> _playAt=new();
    readonly HashSet<Key> _sequenceTriggerKeys=new();
    DispatcherTimer? _sequenceTimer;
    static readonly SequenceAction[] Actions=Enum.GetValues<SequenceAction>();

    void InitSequences(){
        _presets=SequenceStore.Load(out var warning);_sequenceStoreBlocked=warning!=null;
        _sequenceTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(1)};
        _sequenceTimer.Tick+=(_,_)=>SequenceTick(_sequenceClock.ElapsedMilliseconds);
        _sequenceEditor.Background=Raised;_sequenceEditor.Width=430;
        var panel=new StackPanel{Margin=new Thickness(12)};
        panel.Children.Add(new TextBlock{Text="터치 매크로",FontSize=17,FontWeight=FontWeights.SemiBold});
        panel.Children.Add(new TextBlock{Text="프리셋을 저장한 뒤 트리거 키 또는 실행으로 사용하세요. 간격은 직전 단계 이후 대기 시간(ms)입니다. 실제 입력 속도는 기기·Windows 타이머의 영향을 받습니다.",TextWrapping=TextWrapping.Wrap,Foreground=Dim,Margin=new Thickness(0,6,0,6)});
        _presetBox.Margin=new Thickness(0,0,0,6);panel.Children.Add(_presetBox);
        var presets=new WrapPanel();
        presets.Children.Add(Btn("신규","빈 프리셋 만들기",NewPreset));
        presets.Children.Add(Btn("불러오기","선택 프리셋 편집",LoadSelected));
        presets.Children.Add(Btn("저장","현재 이름으로 프리셋 저장",SavePreset,true));
        presets.Children.Add(Btn("삭제","선택한 저장 프리셋 삭제",DeletePreset));
        presets.Children.Add(Btn("실행","현재 편집 내용을 적용하지 않고 미러링으로 돌아가 실행",RunDraft));
        panel.Children.Add(presets);
        panel.Children.Add(new TextBlock{Text="이름 / 트리거 키 (선택, 예: F8)",Foreground=Dim});
        var fields=new Grid{Margin=new Thickness(0,4,0,8)};
        fields.ColumnDefinitions.Add(new ColumnDefinition());fields.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(100)});
        _presetKey.Margin=new Thickness(8,0,0,0);Grid.SetColumn(_presetKey,1);
        fields.Children.Add(_presetName);fields.Children.Add(_presetKey);panel.Children.Add(fields);
        panel.Children.Add(_idleRepeat);
        var repeatRow=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,4,0,6)};
        repeatRow.Children.Add(new TextBlock{Text="반복 간격(ms) ",VerticalAlignment=VerticalAlignment.Center});repeatRow.Children.Add(_repeatGap);
        repeatRow.Children.Add(new TextBlock{Text="   추가 입력 시 취소",Foreground=Dim,VerticalAlignment=VerticalAlignment.Center});
        panel.Children.Add(repeatRow);
        panel.Children.Add(_recordLive);
        var rec=new WrapPanel{Margin=new Thickness(0,6,0,0)};
        _recordButton=Btn("녹화 시작","현재 영상 또는 클릭 매핑 키의 터치 타이밍을 녹화",()=>{if(_recording)EndRecording();else StartRecording();},true);
        rec.Children.Add(_recordButton);rec.Children.Add(Btn("닫기","편집 메뉴 닫기",CloseSequenceEditor));panel.Children.Add(rec);
        _stepGrid.AutoGenerateColumns=false;_stepGrid.CanUserAddRows=false;_stepGrid.CanUserDeleteRows=false;
        _stepGrid.SelectionMode=DataGridSelectionMode.Single;_stepGrid.SelectionUnit=DataGridSelectionUnit.FullRow;
        _stepGrid.Height=205;_stepGrid.ItemsSource=_draft;_stepGrid.RowBackground=Rgb("#222935");_stepGrid.AlternatingRowBackground=Rgb("#1A2029");_stepGrid.Background=Bg;_stepGrid.Foreground=Fg;
        _stepGrid.HeadersVisibility=DataGridHeadersVisibility.Column;
        var headerStyle=new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
        headerStyle.Setters.Add(new Setter(Control.BackgroundProperty,Rgb("#303747")));
        headerStyle.Setters.Add(new Setter(Control.ForegroundProperty,Fg));
        headerStyle.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(4,3,4,3)));
        _stepGrid.ColumnHeaderStyle=headerStyle;
        _stepGrid.Columns.Add(new DataGridComboBoxColumn{Header="동작",ItemsSource=Actions,SelectedItemBinding=new Binding(nameof(SequenceStep.Action)){Mode=BindingMode.TwoWay},Width=new DataGridLength(70)});
        void Col(string title,string prop,double width,string? fmt=null){var b=new Binding(prop){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged,ValidatesOnExceptions=true,NotifyOnValidationError=true};if(fmt!=null)b.StringFormat=fmt;_stepGrid.Columns.Add(new DataGridTextColumn{Header=title,Binding=b,Width=new DataGridLength(width)});}
        Col("손가락",nameof(SequenceStep.Pointer),54);Col("대기 ms",nameof(SequenceStep.DelayMs),70);Col("X",nameof(SequenceStep.X),88,"0.0000");Col("Y",nameof(SequenceStep.Y),88,"0.0000");
        panel.Children.Add(_stepGrid);
        var edit=new WrapPanel{Margin=new Thickness(0,8,0,2)};
        edit.Children.Add(Btn("누르기 +","영상에서 누를 위치 클릭",()=>ArmManual(0)));
        edit.Children.Add(Btn("떼기 +","영상에서 뗄 위치 클릭",()=>ArmManual(1)));
        edit.Children.Add(Btn("이동 +","영상에서 이동 끝 위치 클릭",()=>ArmManual(2)));
        edit.Children.Add(Btn("클릭 +","누르기와 50ms 후 떼기 추가",()=>ArmManual(3)));
        edit.Children.Add(Btn("위로","선택 단계 이동",()=>MoveStep(-1)));edit.Children.Add(Btn("아래로","선택 단계 이동",()=>MoveStep(1)));
        edit.Children.Add(Btn("단계 삭제","선택 단계 삭제",()=>{if(!_recording&&_stepGrid.SelectedIndex>=0)_draft.RemoveAt(_stepGrid.SelectedIndex);}));
        panel.Children.Add(edit);
        var manual=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,4,0,6)};
        manual.Children.Add(new TextBlock{Text="추가 대기(ms) ",VerticalAlignment=VerticalAlignment.Center});
        _manualDelay.Width=65;manual.Children.Add(_manualDelay);
        manual.Children.Add(new TextBlock{Text="  포인터 ",VerticalAlignment=VerticalAlignment.Center});_manualPointer.Width=45;manual.Children.Add(_manualPointer);
        panel.Children.Add(manual);

        _sequenceNote.Foreground=Mint;_sequenceNote.Margin=new Thickness(0,6,0,0);panel.Children.Add(_sequenceNote);
        _sequenceEditor.Child=new ScrollViewer{VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=panel};
        RefreshPresets();if(warning!=null)SeqNotice(warning);else SeqNotice("새 프리셋을 만들거나 녹화하세요.");
    }
    void SeqNotice(string t){_sequenceNote.Text=t;_footText.Text=t;}
    void RefreshPresets(string? select=null){
        _presetBox.ItemsSource=null;_presetBox.ItemsSource=_presets.Select(x=>x.Name).ToArray();
        if(select!=null)_presetBox.SelectedItem=select;else if(_presets.Count>0)_presetBox.SelectedIndex=0;
    }
    void ToggleSequenceEditor(){
        if(SequenceActive){CancelPlayback("매크로 취소");return;}
        if(SequenceEditing){CloseSequenceEditor();return;}
        if(_vw<=0||_vh<=0){Notify("영상이 시작된 이후 매크로를 편집할 수 있습니다.");return;}
        if(_editor.Visibility==Visibility.Visible)CloseEditor();
        ReleaseInputs();_sequenceEditor.Visibility=Visibility.Visible;FocusStage();
    }
    void CloseSequenceEditor(){if(_recording)EndRecording();_manualAction=-1;_sequenceEditor.Visibility=Visibility.Collapsed;FocusStage();}
    bool GridCommit()=>_stepGrid.CommitEdit(DataGridEditingUnit.Cell,true)&&_stepGrid.CommitEdit(DataGridEditingUnit.Row,true);
    bool HasDraft()=>_draft.Count>0||!string.IsNullOrWhiteSpace(_presetName.Text);
    bool ConfirmDraft()=>!HasDraft()||MessageBox.Show(this,"현재 편집 중인 내용을 바꿀까요? 저장한 프리셋은 유지됩니다.","터치 매크로",MessageBoxButton.YesNo,MessageBoxImage.Question)==MessageBoxResult.Yes;
    void NewPreset(){if(_recording||!ConfirmDraft())return;_draft.Clear();_presetName.Text="";_presetKey.Text="";_idleRepeat.IsChecked=false;_repeatGap.Text="250";_loadedPreset=null;_manualAction=-1;SeqNotice("신규 프리셋입니다.");}
    void LoadSelected(){
        if(_recording||_presetBox.SelectedItem is not string name||!ConfirmDraft())return;
        var p=_presets.FirstOrDefault(x=>x.Name==name);if(p==null)return;
        _draft.Clear();foreach(var s in p.Steps)_draft.Add(s.Copy());_presetName.Text=p.Name;_presetKey.Text=p.Trigger;_idleRepeat.IsChecked=p.RepeatWhenIdle;_repeatGap.Text=p.RepeatGapMs.ToString(CultureInfo.InvariantCulture);_loadedPreset=p.Name;_manualAction=-1;SeqNotice("프리셋을 불러왔습니다.");
    }
    bool Conflict(Key k)=>_map.Find(k)!=null||_map.Stick!=null&&KeyMapData.IsWasd(k)||_map.Camera?.Uses(k)==true;
    TouchPreset? BuildDraft(bool needName){
        if(_recording||!GridCommit()){SeqNotice("녹화 또는 셀 편집을 먼저 마치세요.");return null;}
        string name=_presetName.Text.Trim();string key=_presetKey.Text.Trim();
        if(!needName&&name=="")name="임시 실행";
        if(key.Length>0){
            if(!Enum.TryParse<Key>(key,true,out var k)||!Enum.IsDefined(k)||KeyMapStore.Reserved(k)||Conflict(k)){SeqNotice("트리거 키가 유효하지 않거나 기존 키 매핑과 겹칩니다.");return null;}
            key=k.ToString();
        }
        bool repeat=_idleRepeat.IsChecked==true;
        int gap=250;
        if(repeat&&(!int.TryParse(_repeatGap.Text,out gap)||gap<1||gap>60000)){SeqNotice("반복 간격을 1~60000ms의 정수로 입력하세요.");return null;}
        var p=new TouchPreset{Name=name,Trigger=key,RepeatWhenIdle=repeat,RepeatGapMs=gap,Steps=_draft.Select(x=>x.Copy()).ToList()};
        if(p.Validate() is string e){SeqNotice(e);return null;}return p;
    }
    void SavePreset(){
        if(_sequenceStoreBlocked){SeqNotice("기존 매크로 파일 오류: 원본 파일 보호를 위해 저장하지 않습니다.");return;}
        var p=BuildDraft(true);if(p==null)return;
        var old=_presets.FirstOrDefault(x=>x.Name.Equals(p.Name,StringComparison.OrdinalIgnoreCase));
        if(old!=null&&!old.Name.Equals(_loadedPreset,StringComparison.OrdinalIgnoreCase)&&MessageBox.Show(this,"동일 이름의 프리셋을 덮어쓸까요?","터치 매크로",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        var next=_presets.Where(x=>x!=old).Select(x=>x.Copy()).ToList();next.Add(p);
        if(next.Count>SequenceStore.MaxPresets){SeqNotice("프리셋 한도 64개입니다.");return;}
        if(!SequenceStore.Save(next,out var err)){SeqNotice("저장 실패: "+err);return;}
        _presets=next;_loadedPreset=p.Name;_presetName.Text=p.Name;_presetKey.Text=p.Trigger;RefreshPresets(p.Name);SeqNotice($"프리셋 저장: {p.Name}, {p.Steps.Count}단계");
    }
    void DeletePreset(){
        if(_recording||_sequenceStoreBlocked||_presetBox.SelectedItem is not string name)return;
        if(MessageBox.Show(this,$"저장한 '{name}' 매크로를 삭제할까요?","터치 매크로",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        var next=_presets.Where(x=>x.Name!=name).ToList();if(!SequenceStore.Save(next,out var e)){SeqNotice("삭제 실패: "+e);return;}
        _presets=next;if(_loadedPreset==name)_loadedPreset=null;RefreshPresets();SeqNotice("저장 프리셋을 삭제했습니다. 편집 중 내용은 유지됩니다.");
    }
    void RunDraft(){var p=BuildDraft(false);if(p==null)return;if(!_opt.Mapping){SeqNotice("키 매핑을 먼저 켜세요.");return;}CloseSequenceEditor();StartPlayback(p);}
    void MoveStep(int by){if(_recording||!GridCommit())return;int i=_stepGrid.SelectedIndex,j=i+by;if(i>=0&&j>=0&&j<_draft.Count){_draft.Move(i,j);_stepGrid.SelectedIndex=j;}}
    void ArmManual(int a){if(_recording)return;_manualAction=a;SeqNotice("영상에서 추가할 터치 위치를 클릭하세요.");FocusStage();}
    void PlaceManual(double x,double y){
        int a=_manualAction;if(a<0)return;
        if(!int.TryParse(_manualDelay.Text,out var ms)||ms<0||ms>60000||!int.TryParse(_manualPointer.Text,out var lane)||lane<0||lane>=10){SeqNotice("대기 0~60000ms, 포인터 0~9를 설정하세요.");return;}
        if(_draft.Count+(a==3?2:1)>4096){SeqNotice("단계 한도 4096개입니다.");return;}
        _draft.Add(new(){Action=a==3?SequenceAction.Down:(SequenceAction)a,Pointer=lane,DelayMs=ms,X=x,Y=y});
        if(a==3)_draft.Add(new(){Action=SequenceAction.Up,Pointer=lane,DelayMs=50,X=x,Y=y});
        _manualAction=-1;_stepGrid.SelectedIndex=_draft.Count-1;_stepGrid.ScrollIntoView(_draft[^1]);SeqNotice($"{_draft.Count}단계. 표에서 시간과 좌표를 수정할 수 있습니다.");
    }

    void StartRecording(){
        if(_draft.Count>0&&MessageBox.Show(this,"현재 편집 목록을 비우고 새 녹화를 시작할까요? 저장된 프리셋은 유지됩니다.","터치 매크로",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
        _draft.Clear();_recordHeld.Clear();_recordIds.Clear();_recordKeys.Clear();_manualAction=-1;
        _recording=true;_recordLiveEnabled=_recordLive.IsChecked==true;_recordLast=_lastMove=0;_recordWatch.Restart();
        _recordButton.Content="녹화 종료";SeqNotice(_recordLiveEnabled?"녹화 중: 실제 게임에도 터치 전달":"녹화 중: 영상 클릭/드래그 또는 기존 클릭 키. 기기에는 보내지 않습니다.");FocusStage();
    }
    void RecordStep(SequenceAction a,int lane,double x,double y){
        if(!_recording)return;
        // Reserve final up slots, even near recording limit.
        int reserve=_recordHeld.Count+(a==SequenceAction.Down?1:a==SequenceAction.Up?-1:0);
        if(_draft.Count+1+Math.Max(0,reserve)>4096){EndRecording();SeqNotice("4096단계 한도: 녹화를 안전하게 종료했습니다.");return;}
        long now=_recordWatch.ElapsedMilliseconds;long delay=_draft.Count==0?0:Math.Max(0,now-_recordLast);
        if(delay>60000||now>600000){EndRecording();SeqNotice("녹화 시간 한도에 도달해 종료했습니다.");return;}
        _recordLast=now;
        var s=new SequenceStep{Action=a,Pointer=lane,DelayMs=(int)delay,X=x,Y=y};_draft.Add(s);
        if(a==SequenceAction.Down){_recordHeld[lane]=(x,y);if(_recordLiveEnabled){int id=Acquire();if(id>=0&&Touch(0,id,x,y))_recordIds[lane]=id;else if(id>=0)Free(id);}}
        else if(a==SequenceAction.Move){_recordHeld[lane]=(x,y);if(_recordIds.TryGetValue(lane,out int id))Touch(2,id,x,y);}
        else{_recordHeld.Remove(lane);if(_recordIds.Remove(lane,out int id)){Touch(1,id,x,y);Free(id);}}
        if(a!=SequenceAction.Move){_stepGrid.SelectedIndex=_draft.Count-1;_stepGrid.ScrollIntoView(s);}
        _sequenceNote.Text=$"녹화 중 · {_draft.Count}단계";
    }
    void RecordMappedKey(Key k,bool down){
        if(down){
            if(_recordKeys.ContainsKey(k)||_map.Find(k) is not { } b)return;
            int lane=Enumerable.Range(1,9).FirstOrDefault(x=>!_recordHeld.ContainsKey(x));
            if(lane==0)return;_recordKeys[k]=lane;RecordStep(SequenceAction.Down,lane,b.X,b.Y);
        }else if(_recordKeys.Remove(k,out int lane)&&_recordHeld.TryGetValue(lane,out var p))RecordStep(SequenceAction.Up,lane,p.X,p.Y);
    }
    bool SequenceMouse(int msg,int px,int py){
        if(!_recording){
            if((msg==0x201||msg==0x203)&&_manualAction>=0&&ToNorm(px,py,false,out var x,out var y))PlaceManual(x,y);
            if(msg==0x204){_manualAction=-1;SeqNotice("선택을 취소했습니다.");}
            return true;
        }
        switch(msg){
            case 0x201:case 0x203:
                FocusStage();if(!_recordHeld.ContainsKey(0)&&ToNorm(px,py,false,out var x,out var y)){RecordStep(SequenceAction.Down,0,x,y);if(_recording)_surface.Capture(true);}break;
            case 0x200:
                if(_recordHeld.ContainsKey(0)&&_recordWatch.ElapsedMilliseconds-_lastMove>=8&&ToNorm(px,py,true,out var mx,out var my)){
                    _lastMove=_recordWatch.ElapsedMilliseconds;RecordStep(SequenceAction.Move,0,mx,my);
                }break;
            case 0x202:case 0x215:
                if(_recordHeld.TryGetValue(0,out var at)){if(msg==0x202&&ToNorm(px,py,true,out var ux,out var uy))at=(ux,uy);RecordStep(SequenceAction.Up,0,at.X,at.Y);_surface.Capture(false);}break;
            case 0x204:EndRecording();break;
        }
        return true;
    }
    void EndRecording(){
        if(!_recording)return;_recording=false;_recordWatch.Stop();
        int finalDelay=(int)Math.Clamp(_recordWatch.ElapsedMilliseconds-_recordLast,0,Math.Min(60000,Math.Max(0,600000-_draft.Sum(s=>(long)s.DelayMs))));
        foreach(var e in _recordHeld.ToArray()){
            // A final explicit up completes each held lane even when interrupted.
            if(_draft.Count<4096)_draft.Add(new(){Action=SequenceAction.Up,Pointer=e.Key,DelayMs=finalDelay,X=e.Value.X,Y=e.Value.Y});
            finalDelay=0;
            if(_recordIds.Remove(e.Key,out int id)){Touch(1,id,e.Value.X,e.Value.Y);Free(id);}
        }
        _recordHeld.Clear();_recordIds.Clear();_recordKeys.Clear();_surface.Capture(false);
        _recordButton.Content="녹화 시작";SeqNotice($"녹화 종료 · {_draft.Count}단계. 시간/좌표를 편집하고 프리셋으로 저장하세요.");
    }

    bool SequenceKeyDown(Key k,bool repeat){
        if(_sequenceTriggerKeys.Contains(k))return true;
        if(Conflict(k))return false;
        var p=_presets.FirstOrDefault(x=>x.Trigger==k.ToString());
        if(p==null)return false;
        if(!repeat){_sequenceTriggerKeys.Add(k);if(_play?.Name==p.Name||_loopPreset?.Name==p.Name)CancelPlayback("매크로 정지");else StartPlayback(p);}
        return true;
    }
    void StartPlayback(TouchPreset p){
        CancelPlayback(null);
        if(_transition){_footText.Text="영상 설정 변경 중에는 매크로를 시작할 수 없습니다.";return;}
        if(Editing||!_opt.Mapping||_vw<=0||_vh<=0||p.Validate()!=null)return;
        if(ManualBusy){_footText.Text="직접 입력을 먼저 떼고 매크로를 실행하세요.";return;}
        long now=_sequenceClock.ElapsedMilliseconds;
        if(p.RepeatWhenIdle){
            _loopPreset=p.Copy();_loopNextAt=now;_sequenceTimer?.Start();
            _footText.Text=$"반복 매크로 대기: {p.Name} · Esc/트리거 정지";
            BeginCycle(_loopPreset,now);
        }else BeginCycle(p,now);
    }
    void BeginCycle(TouchPreset p,long now){
        _play=p.Copy();_playIndex=0;_drainStart=0;_playDue=now+_play.Steps[0].DelayMs;_sequenceTimer?.Start();
        UpdateSequenceButton();_footText.Text=$"{(p.RepeatWhenIdle?"반복 매크로":"매크로")} 실행: {p.Name} · 상단 매크로 취소 / Esc";
    }
    bool SendSequence(SequenceStep s,int id){
        int x=Math.Clamp((int)Math.Round(s.X*(_vw-1)),0,_vw-1),y=Math.Clamp((int)Math.Round(s.Y*(_vh-1)),0,_vh-1);
#if CHECKS
        if(touchLog!=null){touchLog.Add(((int)s.Action,id,x,y));return true;}
#endif
        return Native.flow_macro_touch((int)s.Action,id,x,y,_vw,_vh)==0;
    }
    void SequenceTick(long now){
        if(!SequenceActive)return;
        if(Editing||!_opt.Mapping||_vw<=0||_vh<=0){CancelPlayback("매크로 안전 정지");return;}
        if(ManualBusy){CancelPlayback("추가 조작 감지 · 매크로 취소");return;}
        if(_loopPreset is { } loop && _play==null){
            if(now<_loopNextAt)return;
            BeginCycle(loop,now);
        }
        if(_play==null)return;
        if(_playIndex>=_play.Steps.Count){
#if CHECKS
            if(touchLog!=null){FinishPlayback(now);return;}
#endif
            if(_playIds.Values.All(id=>Native.flow_macro_pending(id)==0)){FinishPlayback(now);return;}
            if(now-_drainStart>2000)CancelPlayback("입력 큐 전송 지연으로 매크로를 안전하게 정지했습니다.");
            return;
        }
        if(now<_playDue)return; // no catch-up burst; preserve every step's minimum requested delay
        var p=_play;var s=p.Steps[_playIndex];
        if(!_playIds.TryGetValue(s.Pointer,out int id)){
            id=Acquire();if(id<0){CancelPlayback("사용 가능한 터치 포인터가 없습니다.");return;}_playIds[s.Pointer]=id;
        }
        if(!SendSequence(s,id)){CancelPlayback("입력 큐가 바쁩니다. 매크로를 안전하게 정지했습니다.");return;}
        _playAt[s.Pointer]=(s.X,s.Y);
        if(s.Action==SequenceAction.Down)_playHeld.Add(s.Pointer);else if(s.Action==SequenceAction.Up)_playHeld.Remove(s.Pointer);
        if(++_playIndex>=p.Steps.Count){_drainStart=now;return;}
        _playDue=now+p.Steps[_playIndex].DelayMs;
    }
    void FinishPlayback(long now){
        foreach(var id in _playIds.Values)Free(id);
        _playIds.Clear();_playAt.Clear();_playHeld.Clear();_play=null;
        if(_loopPreset is { } loop){_loopNextAt=now+loop.RepeatGapMs;_footText.Text=$"반복 매크로 다음 회차 대기 · {loop.RepeatGapMs}ms";}
        else{_sequenceTimer?.Stop();_footText.Text="매크로 실행 완료";}UpdateSequenceButton();
    }
    void CancelPlayback(string? text){
        bool active=SequenceActive;
        _loopPreset=null;_loopNextAt=0;
        CancelCycle(null);_sequenceTimer?.Stop();UpdateSequenceButton();
        if(active&&text!=null)_footText.Text=text;
    }
    void CancelCycle(string? text){
        if(_play==null)return;
        foreach(var e in _playIds){
#if CHECKS
            if(touchLog!=null){if(_playHeld.Contains(e.Key)&&_playAt.TryGetValue(e.Key,out var pt))Touch(1,e.Value,pt.X,pt.Y);}
            else
#endif
            Native.flow_macro_cancel(e.Value);
            Free(e.Value);
        }
        _playIds.Clear();_playHeld.Clear();_playAt.Clear();_play=null;if(_loopPreset==null)_sequenceTimer?.Stop();
        if(text!=null)_footText.Text=text;
    }
    void StopSequences(){if(_recording)EndRecording();CancelPlayback("매크로 안전 정지");_sequenceTriggerKeys.Clear();_sequenceTimer?.Stop();}
}
