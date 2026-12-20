using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Admirroring;

internal sealed record WifiService(string Serial,string Endpoint) {
    public override string ToString()=>Endpoint+"  ·  "+Serial;
}
internal static class WifiConnection {
    // Restrict initial wireless discovery and manual endpoints to local/private IPv4.
    internal static bool TryEndpoint(string? input,out string endpoint){
        endpoint="";
        var parts=(input??"").Trim().Split(':');
        if(parts.Length!=2||!int.TryParse(parts[1],NumberStyles.None,CultureInfo.InvariantCulture,out int port)||port<1||port>65535)return false;
        var octets=parts[0].Split('.');
        if(octets.Length!=4)return false;
        var ip=new byte[4];
        for(int i=0;i<4;i++)if(!byte.TryParse(octets[i],NumberStyles.None,CultureInfo.InvariantCulture,out ip[i]))return false;
        if(!(ip[0]==10||ip[0]==172&&ip[1]>=16&&ip[1]<=31||ip[0]==192&&ip[1]==168||ip[0]==169&&ip[1]==254))return false;
        if(ip[3]==0||ip[3]==255)return false;
        endpoint=string.Join(".",ip)+":"+port.ToString(CultureInfo.InvariantCulture);return true;
    }
    internal static bool IsCode(string? code)=>code!=null&&Regex.IsMatch(code,@"\A[0-9]{6}\z");
    internal static WifiService[] ParseServices(string raw){
        var result=new List<WifiService>();
        foreach(var line in raw.Split('\n')){
            var m=Regex.Match(line.Trim(),@"^([A-Za-z0-9_.-]+)\s+(_adb-tls-connect\._tcp\.?)\s+(\S+)");
            if(!m.Success||!TryEndpoint(m.Groups[3].Value,out var ep))continue;
            string serial=m.Groups[1].Value.TrimEnd('.')+"._adb-tls-connect._tcp";
            if(!result.Any(x=>x.Endpoint==ep))result.Add(new(serial,ep));
        }
        return result.ToArray();
    }
    static string Adb=>Path.Combine(AppContext.BaseDirectory,"runtime","adb.exe");
    private static async Task<(int Exit,string Output)> Call(string[] args,string? stdin=null,int timeout=12000){
        if(!File.Exists(Adb))throw new IOException("ADB가 설치되지 않았습니다. 먼저 새로 고침을 눌러 주세요.");
        var info=new ProcessStartInfo(Adb){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=stdin!=null};
        foreach(var a in args)info.ArgumentList.Add(a);
        using var proc=Process.Start(info)??throw new IOException("ADB를 실행하지 못했습니다.");
        var output=proc.StandardOutput.ReadToEndAsync();var error=proc.StandardError.ReadToEndAsync();
        if(stdin!=null){try{await proc.StandardInput.WriteLineAsync(stdin);proc.StandardInput.Close();}catch(IOException){}}
        using var cts=new CancellationTokenSource(timeout);
        try{await proc.WaitForExitAsync(cts.Token);}catch(OperationCanceledException){try{proc.Kill();}catch{}throw new TimeoutException("ADB 응답 시간이 초과됐습니다. 휴대폰의 무선 디버깅과 Wi-Fi 연결을 확인하세요.");}
        return(proc.ExitCode,(await output)+"\n"+(await error));
    }
    internal static async Task<WifiService[]> Discover(){
        try{var r=await Call(new[]{"mdns","services"},timeout:4000);return r.Exit==0?ParseServices(r.Output):Array.Empty<WifiService>();}
        catch(TimeoutException){return Array.Empty<WifiService>();}
    }
    internal static async Task Pair(string address,string code){
        if(!TryEndpoint(address,out string endpoint)||!IsCode(code))throw new ArgumentException("페어링용 IP:포트와 6자리 코드를 확인하세요.");
        // Supply the short-lived pairing code on stdin only; never put it in process arguments or settings.
        var r=await Call(new[]{"pair",endpoint},code,20000);
        if(r.Exit!=0||!r.Output.Contains("Successfully paired",StringComparison.OrdinalIgnoreCase))throw new IOException("페어링에 실패했습니다. 휴대폰의 페어링 코드와 페어링용 포트를 새로 확인하세요.");
    }
    internal static async Task<string> Connect(string address, WifiService? service=null){
        if(!TryEndpoint(address,out var endpoint))throw new ArgumentException("사설 IPv4:포트를 입력하세요. 휴대폰 무선 디버깅 기본 화면의 연결용 포트입니다.");
        var r=await Call(new[]{"connect",endpoint});
        if(r.Exit!=0||!(r.Output.Contains("connected to ",StringComparison.OrdinalIgnoreCase)||r.Output.Contains("already connected",StringComparison.OrdinalIgnoreCase))
            ||r.Output.Contains("failed",StringComparison.OrdinalIgnoreCase)||r.Output.Contains("cannot",StringComparison.OrdinalIgnoreCase))
            throw new IOException("연결하지 못했습니다. 페어링과 연결용 포트를 확인하세요.");
        var devices=await Host.Discover();var found=devices.FirstOrDefault(d=>d.State=="device"&&d.Serial==endpoint);
        if(found==null){service=service!=null&&endpoint==service.Endpoint?service:(await Discover()).FirstOrDefault(x=>x.Endpoint==endpoint);if(service!=null)found=devices.FirstOrDefault(d=>d.State=="device"&&d.Serial.TrimEnd('.')==service.Serial);}
        if(found==null)throw new IOException("ADB 기기 인증을 확인하지 못했습니다. 기기를 새로 고침하세요.");
        return found.Serial;
    }
    internal static async Task Disconnect(string address){
        if(!TryEndpoint(address,out var endpoint))throw new ArgumentException("연결된 기기의 IP:포트를 입력하세요.");
        var r=await Call(new[]{"disconnect",endpoint});
        if(r.Exit!=0||r.Output.Contains("error",StringComparison.OrdinalIgnoreCase))throw new IOException("연결 해제에 실패했습니다.");
    }
}
internal sealed class WifiPolicy {
    private int high,mid,tier;
    private long next,lastChange=-100000,goodSince=-1;
    internal int Tier=>tier;
    // Relative link delay, not ICMP, absolute network or touch latency. Never react to stale frames.
    internal int Observe(long now,int linkMs,bool fresh){
        if(now<next)return tier;
        if(now-next>4000){high=mid=0;goodSince=-1;}
        next=now+1000;
        if(!fresh||linkMs<0){high=mid=0;goodSince=-1;return tier;}
        high=linkMs>=120?high+1:0;mid=linkMs>=60?mid+1:0;
        int target=high>=2?2:mid>=3?1:0;
        if(target>tier && now-lastChange>=5000){tier=target;lastChange=now;goodSince=-1;}
        if(linkMs>=25){goodSince=-1;return tier;}
        if(goodSince<0)goodSince=now;
        if(tier>0&&now-goodSince>=30000){tier--;lastChange=now;goodSince=now;}
        return tier;
    }
    internal static int Size(int size,int level)=>level<=0?size:Math.Min(size,level==1?1080:720);
    internal static int Fps(int fps,int level)=>level<=0?fps:Math.Min(fps,level==1?40:30);
    internal static int InitialSize(int size)=>size<=0?1280:Math.Min(size,1280);
    internal static int InitialFps(int fps)=>fps<=0?60:Math.Min(fps,60);
    internal static int InitialMbps(int mbps)=>Math.Min(mbps,6);
#if CHECKS
    internal static void Check(){
        void T(bool ok,string name){if(!ok)throw new Exception("Wi-Fi: "+name);}
        T(Try("192.168.31.254:12345")&&!Try("8.8.8.8:5555")&&!Try("192.168.1.2:0")&&!Try("192.168.1.2:65536")&&!Try("192.168.1.2:5555;")&&!Try("127.0.0.1:5555"),"endpoint validation");
        T(WifiConnection.IsCode("012345")&&!WifiConnection.IsCode("1234567"),"pair code format");
        var svc=WifiConnection.ParseServices("List of discovered mdns services\nadb-test _adb-tls-pairing._tcp 192.168.1.2:1234\nadb-test _adb-tls-connect._tcp 192.168.1.2:2345\nadb-test _adb-tls-connect._tcp 8.8.8.8:2345");
        T(svc.Length==1&&svc[0].Endpoint=="192.168.1.2:2345"&&svc[0].Serial=="adb-test._adb-tls-connect._tcp","mdns connect-only");
        var p=new WifiPolicy();T(p.Observe(0,70,true)==0&&p.Observe(1000,80,true)==0&&p.Observe(2000,90,true)==1,"persistent congestion");
        T(p.Observe(3000,200,true)==1&&p.Observe(4000,180,true)==1&&p.Observe(7000,200,true)==2,"critical hold");
        T(p.Observe(8000,0,false)==2,"stale no recovery");
        for(int i=9;i<40;i++)p.Observe(i*1000,10,true);T(p.Tier==1,"30s recovery");
        T(InitialSize(0)==1280&&InitialSize(720)==720&&InitialFps(90)==60&&InitialMbps(10)==6&&Size(1280,2)==720&&Fps(60,2)==30,"profile caps");
    }
    static bool Try(string s)=>WifiConnection.TryEndpoint(s,out _);
#endif
}
