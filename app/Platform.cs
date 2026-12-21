using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
namespace Admirroring;
// Windows known-folder resolution ignores LOCALAPPDATA overrides. Checks use a separate app-relative tree.
internal static class AppStorage {
    internal static string LocalData {
        get {
#if CHECKS
            return Path.Combine(AppContext.BaseDirectory,"test-state");
#else
            return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
#endif
        }
    }
}
public sealed class Settings {
    public int Size {get;set;}=1920;
    public int Fps {get;set;}=60;
    public int Mbps {get;set;}=10;
    public bool PcAudio {get;set;}=true;
    public bool ShowKeys {get;set;}=true;
    public bool Software {get;set;}
    public bool ScreenOff {get;set;}
    public bool Topmost {get;set;}
    public bool Mapping {get;set;}=true;
    public bool ShowStats {get;set;}=true;
    // 통합 저지연 자동 조절(영상 크기·FPS·전송량·GPU 열·네트워크/Wi-Fi). 선택한 값은 항상 상한이다.
    public bool AutoLatency {get;set;}=true;
    // 명시적 옵트인: USB 연결에서 전면 게임의 FPS·해상도 배율 변경을 허용. 마이그레이션/가져오기/기본값으로 절대 켜지지 않는다.
    public bool GpuHeadroomOn {get;set;}
    // 실험: SurfaceTexture 기반 최신 프레임 우선 모드(flow_options latest).
    public bool LatestFrame {get;set;}
    // 레거시(0.2.0 이전) 필드: 마이그레이션 입력 전용이며 읽기만 한다. 저장하지 않고(기본값=false) 앱 로직에서 참조하지 않는다.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool GuardDelay {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool Adaptive {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool WifiLowLatency {get;set;}
    public string WifiLastEndpoint {get;set;}="";
    public string GamePackage {get;set;}="";
    static string FilePath => Path.Combine(AppStorage.LocalData,"Admirroring","settings.json");
    public void Validate(){
        if(Size!=0 && (Size<240||Size>4320)) Size=1920;
        if(Fps<0||Fps>240) Fps=60;
        Mbps=Math.Clamp(Mbps,1,50);
        // 예전(0.3.0) 설정 파일의 GamePackage 는 더 이상 쓰지 않는다(호환용으로 읽기만 하고 비운다). GpuHeadroomOn 은 그대로 유지한다.
        GamePackage=""; if(!WifiConnection.TryEndpoint(WifiLastEndpoint,out var endpoint))WifiLastEndpoint="";else WifiLastEndpoint=endpoint;
    }
    public static Settings Load(){
        try {return FromJson(File.ReadAllText(FilePath));}
        catch(Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException){return new();}
    }
    // 저장된 JSON -> Settings. 저장된 AutoLatency 가 있으면 그 값이 모든 레거시 값보다 우선한다.
    // 없으면 예전 GuardDelay(기본 true)/Adaptive/GpuHeadroomOn/WifiLowLatency(기본 true) 중 하나라도 켜져 있을 때 true.
    // GpuHeadroomOn 은 저장된 값 그대로만 유지하며 마이그레이션이 새로 켜지 않는다.
    internal static Settings FromJson(string json){
        using var doc=JsonDocument.Parse(json);
        var root=doc.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)return new();
        var s=JsonSerializer.Deserialize<Settings>(json)??new();
        bool Flag(string name,bool fallback)=>root.TryGetProperty(name,out var v)&&(v.ValueKind==JsonValueKind.True||v.ValueKind==JsonValueKind.False)?v.GetBoolean():fallback;
        bool hasAuto=root.TryGetProperty("AutoLatency",out var a)&&(a.ValueKind==JsonValueKind.True||a.ValueKind==JsonValueKind.False);
        if(!hasAuto)s.AutoLatency=Flag("GuardDelay",true)||Flag("Adaptive",false)||Flag("WifiLowLatency",true)||s.GpuHeadroomOn;
        s.GuardDelay=false;s.Adaptive=false;s.WifiLowLatency=false;
        s.Validate(); return s;
    }
    internal string ToJson()=>JsonSerializer.Serialize(this,new JsonSerializerOptions{WriteIndented=true});
    public void Save(){
        Validate(); Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath+".new",ToJson());
        File.Move(FilePath+".new",FilePath,true);
    }
}
#if CHECKS
// 설정 마이그레이션 정적 회귀 검사(파일/ADB/기기 없이 실행). 실패하면 InvalidOperationException, 성공하면 검사 개수를 반환한다.
internal static class SettingsMigrationChecks {
    static int count;
    static void Ok(bool cond,string name){count++; if(!cond)throw new InvalidOperationException("Settings 마이그레이션 검사 실패: "+name);}
    internal static int Run(){
        count=0;
        var d=Settings.FromJson("{}");
        Ok(d.AutoLatency&&!d.GpuHeadroomOn&&!d.LatestFrame,"빈 파일 기본값(AutoLatency만 켜짐)");
        Ok(new Settings().AutoLatency&&!new Settings().GpuHeadroomOn&&!new Settings().LatestFrame,"새 설정 기본값");
        var n=Settings.FromJson("null");
        Ok(n.AutoLatency&&!n.GpuHeadroomOn,"null JSON 기본값");
        var allOff=Settings.FromJson("{\"GuardDelay\":false,\"Adaptive\":false,\"WifiLowLatency\":false,\"GpuHeadroomOn\":false}");
        Ok(!allOff.AutoLatency&&!allOff.GpuHeadroomOn,"레거시 전부 꺼짐 -> AutoLatency 꺼짐");
        var adaptive=Settings.FromJson("{\"GuardDelay\":false,\"Adaptive\":true,\"WifiLowLatency\":false}");
        Ok(adaptive.AutoLatency&&!adaptive.GpuHeadroomOn,"Adaptive만 켜짐 -> AutoLatency 켜짐, GpuHeadroomOn 새로 켜지 않음");
        var guard=Settings.FromJson("{\"GuardDelay\":true,\"Adaptive\":false,\"WifiLowLatency\":false}");
        Ok(guard.AutoLatency&&!guard.GpuHeadroomOn,"GuardDelay만 켜짐");
        var wifi=Settings.FromJson("{\"GuardDelay\":false,\"Adaptive\":false,\"WifiLowLatency\":true,\"GpuHeadroomOn\":false}");
        Ok(wifi.AutoLatency&&!wifi.GpuHeadroomOn,"WifiLowLatency만 켜짐");
        var gpu=Settings.FromJson("{\"GuardDelay\":false,\"Adaptive\":false,\"WifiLowLatency\":false,\"GpuHeadroomOn\":true}");
        Ok(gpu.AutoLatency&&gpu.GpuHeadroomOn,"GpuHeadroomOn만 켜짐 -> AutoLatency 켜짐, 기존 옵트인 유지");
        var off=Settings.FromJson("{\"GuardDelay\":true,\"Adaptive\":true,\"WifiLowLatency\":true,\"GpuHeadroomOn\":false,\"AutoLatency\":false}");
        Ok(!off.AutoLatency&&!off.GpuHeadroomOn,"저장된 AutoLatency=false 가 모든 레거시 값을 덮어씀");
        var on=Settings.FromJson("{\"GuardDelay\":false,\"Adaptive\":false,\"WifiLowLatency\":false,\"AutoLatency\":true}");
        Ok(on.AutoLatency,"저장된 AutoLatency=true 유지");
        var onlySize=Settings.FromJson("{\"Size\":1280}");
        Ok(onlySize.AutoLatency&&onlySize.Size==1280&&!onlySize.GpuHeadroomOn,"레거시 키가 없는 예전 파일(옛 기본값 true) -> AutoLatency 켜짐");
        string json=Settings.FromJson("{\"GuardDelay\":true,\"Adaptive\":true,\"WifiLowLatency\":true}").ToJson();
        Ok(json.Contains("\"AutoLatency\": true",StringComparison.Ordinal)&&!json.Contains("\"GuardDelay\"",StringComparison.Ordinal)&&!json.Contains("\"Adaptive\"",StringComparison.Ordinal)&&!json.Contains("\"WifiLowLatency\"",StringComparison.Ordinal),"저장 JSON에 AutoLatency만 쓰고 레거시 키는 쓰지 않음");
        var round=Settings.FromJson(new Settings{AutoLatency=false}.ToJson());
        Ok(!round.AutoLatency&&!round.GpuHeadroomOn&&!round.LatestFrame,"AutoLatency=false 저장/재로드 후에도 유지");
        var latest=Settings.FromJson("{\"LatestFrame\":true}");
        Ok(latest.LatestFrame&&latest.AutoLatency&&!latest.GpuHeadroomOn,"LatestFrame 명시 값만 유지");
        return count;
    }
}
#endif
// 지금 전면에 있는 게임 하나(자동 감지)에만 Android 게임별 FPS 목표(40)를 요청해 폰 GPU 여유를 만든다.
// 적용 전에 복구 기록(journal)을 먼저 남기고, 미러링이 끝나거나 다음 실행에서 원래 게임 모드로 되돌린다.
// 모르는 값(GPU 사용률, 게임 모드)은 "지원 안 함"으로 보고 폰에 아무것도 쓰지 않는다.
public static class Native {
    const CallingConvention C=CallingConvention.Cdecl;
    [DllImport("flow",CallingConvention=C)] public static extern int flow_start(
        [MarshalAs(UnmanagedType.LPUTF8Str)]string adb,[MarshalAs(UnmanagedType.LPUTF8Str)]string jar,
        [MarshalAs(UnmanagedType.LPUTF8Str)]string serial,IntPtr hwnd,int size,int fps,int mbps,int software,int screenoff,int audio);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_resize(int size);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_diag(int kind);
    // 0 큐에 넣음, 음수 실패. 모든 인자는 32비트 int.
    [DllImport("flow",CallingConvention=C)] public static extern int flow_config(int req,int size,int fps,int mbps,int flags);
    // flow_start 직전에 호출한다. latest=1 실험적 SurfaceTexture 최신 프레임, automatic=1 반응형 키프레임 복구.
    [DllImport("flow",CallingConvention=C)] public static extern void flow_options(int latest,int automatic);
    public static void ApplyOptions(Settings s)=>flow_options(s.LatestFrame?1:0,s.AutoLatency?1:0);
    // 0 큐에 넣음, -1 세션 비활성, -2 범위 오류(0..120만 허용), -3 큐 가득. 0 = 시작 시 max_fps 복원, 1..120 = 지정값.
    [DllImport("flow",CallingConvention=C)] public static extern int flow_capture_fps(int fps);
    [DllImport("flow",CallingConvention=C)] public static extern void flow_stop();
    [DllImport("flow",CallingConvention=C)] public static extern void flow_redraw();
    [DllImport("flow",CallingConvention=C)] public static extern int flow_stats([Out]int[] data,int len);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_touch(int action,int id,int x,int y,int width,int height);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_tap(int id,int x,int y,int width,int height);
    [DllImport("flow",CallingConvention=C)] public static extern void flow_cancel_taps(int id);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_macro_touch(int action,int id,int x,int y,int width,int height);
    [DllImport("flow",CallingConvention=C)] public static extern void flow_macro_cancel(int id);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_macro_pending(int id);
    [DllImport("flow",CallingConvention=C)] public static extern int flow_key(int action,int androidcode,int meta);
    [DllImport("flow",CallingConvention=C)] public static extern void flow_power(int on);
}
// flow_diag 인덱스(0..4 기존 값은 그대로). 13/14/17 은 프레임마다 갱신되며 긴급 대응 판단에 쓴다.
public static class FlowDiag {
    public const int LastAckId=5, FpsLimit=6, Mbps=7, Result=8, QueueDepth=9, OldestWaitMs=10, DelayP95Ms=11, IdrFlushRecoveries=12,
        Over70Ms=13, Over120Ms=14, Max30sMs=15, LastPacketAgeMs=16, Over250Ms=17, Mean30sMs=18;
}
public sealed record Device(string Serial,string Model,string State){
    public bool IsWireless => Serial.Contains(':')||Serial.Contains("_adb-tls-");
    public override string ToString() => Model.Replace('_',' ')+"   ·   "+(State switch{"device"=>"연결됨","unauthorized"=>"디버깅 허용 필요","offline"=>"연결 끊김",_=>"대기 중"});
}
public sealed partial class Host {
    static string Root => AppContext.BaseDirectory;
    static string Adb => Path.Combine(Root,"runtime","adb.exe");
    static string Jar => Path.Combine(Root,"runtime","scrcpy-server");
    static async Task<string> Run(params string[] args){
        var pinfo=new ProcessStartInfo(Adb){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8};
        foreach(var a in args)pinfo.ArgumentList.Add(a);
        using var p=Process.Start(pinfo)??throw new IOException("기기 연결 도구를 시작할 수 없습니다.");
        var o=p.StandardOutput.ReadToEndAsync(); var e=p.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(8000);
        try { await p.WaitForExitAsync(timeout.Token); }
        catch(OperationCanceledException){try{p.Kill();}catch{} throw new TimeoutException("기기 응답이 늦습니다. USB 또는 Wi-Fi 연결을 확인해 주세요.");}
        if(p.ExitCode!=0)throw new IOException("연결에 실패했습니다. USB/Wi-Fi 연결과 휴대폰의 디버깅 허용 여부를 확인하세요.");
        return await o;
    }
    public static async Task<Device[]> Discover() => ParseDevices(await Run("devices","-l"));
    internal static Device[] ParseDevices(string raw){
        var all=new List<Device>();
        foreach(var l in raw.Split('\n')){
            var m=Regex.Match(l,@"^([A-Za-z0-9_.:-]+)\s+(device|offline|unauthorized)\b"); if(!m.Success)continue;
            var model=Regex.Match(l,@"\bmodel:([^ \r\n]+)").Groups[1].Value;
            var serial=m.Groups[1].Value;
            if(model=="SM_F966N")model="Galaxy Z Fold7";
            if(model=="")model="Android";
            if(all.Any(x=>x.Model.StartsWith(model+" (",StringComparison.Ordinal)||x.Model==model))model+=" ("+(all.Count+1)+")";
            if(serial.Contains(':')||serial.Contains("_adb-tls-"))model+=" (Wi-Fi)";else model+=" (USB)";
            all.Add(new(serial,model,m.Groups[2].Value));
        } return all.ToArray();
    }
    public static string ImportQt(string configFolder,Settings target){
        var dict=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if(!File.Exists(Path.Combine(configFolder,"config.ini"))&&Directory.Exists(Path.Combine(configFolder,"config")))configFolder=Path.Combine(configFolder,"config");
        foreach(string name in new[]{"config.ini","userdata.ini"}){
            var path=Path.Combine(configFolder,name);
            if(!File.Exists(path))continue;
            if(new FileInfo(path).Length>1024*1024)throw new IOException("설정 파일 크기가 너무 큽니다.");
            bool common=false;
            foreach(var line in File.ReadLines(path)){
                var str=line.Trim(); if(str.StartsWith('[')){common=str.Equals("[common]",StringComparison.OrdinalIgnoreCase);continue;}
                if(!common||str.StartsWith('#')||str.StartsWith(';'))continue;
                var kv=str.Split('=',2); if(kv.Length==2)dict[kv[0].Trim()]=kv[1].Trim();
            }
        }
        if(!dict.ContainsKey("MaxFps")&&!dict.ContainsKey("BitRate")&&!dict.ContainsKey("MaxSizeIndex"))throw new IOException("QtScrcpy의 config.ini 또는 userdata.ini가 있는 폴더를 선택하세요.");
        if(int.TryParse(dict.GetValueOrDefault("MaxSizeIndex"),out int i)&&i>=0&&i<6)target.Size=new[]{640,720,1080,1280,1920,0}[i];
        if(int.TryParse(dict.GetValueOrDefault("MaxFps"),out int fps))target.Fps=fps;
        if(int.TryParse(dict.GetValueOrDefault("BitRate"),out int rate))target.Mbps=(int)Math.Round(rate/1e6);
        if(bool.TryParse(dict.GetValueOrDefault("AutoOffScreen"),out var off))target.ScreenOff=off;
        if(bool.TryParse(dict.GetValueOrDefault("WindowOnTop"),out var top))target.Topmost=top;
        if(bool.TryParse(dict.GetValueOrDefault("ShowFPS"),out var show))target.ShowStats=show;
        target.Validate();
        return "화면 크기, 프레임 제한, 전송량, 화면 끄기, 항상 위, 성능 표시 중 저장된 값을 적용했습니다. 원본 파일은 그대로입니다.";
    }
    internal static (int level,string label) ParseThermal(string s){
        var level=Regex.Match(s,@"Thermal Status:\s*(\d+)"); if(!level.Success)return (-1,"확인 불가");
        int n=int.Parse(level.Groups[1].Value);
        var skin=Regex.Matches(s,@"mValue=([\d.]+),[^\n]*mName=SKIN,");
        return (n,(n==0?"정상":$"제한 {n}단계")+(skin.Count==0?"":" · "+skin[^1].Groups[1].Value+"°C"));
    }
}
