using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;
namespace Admirroring;
public sealed partial class Host {
    public event Action<string,string,string,string,string,bool>? Updated;
    public bool Running=>player!=null;
    Player? player;
    Settings opt=new();
    string serial=""; bool wireless; int startSize,startFps,startMbps; WifiPolicy wifi=new();
    readonly DispatcherTimer clock=new(){Interval=TimeSpan.FromMilliseconds(100)};   // 제어는 프레임 카운터 기준 ~100ms, 화면 갱신은 250ms로 줄여서
    readonly Stopwatch watch=new();
    readonly int[] stats=new int[12];
    long stamp,thermalAt,noticeUntil,uiAt,streamAt;
    int beforeIn,beforeOut,generation,elapsed;
    int cost,longest,lastOut;
    string input="—",output="—",decode="—",heat="측정 중",notice="";
    int severity=-1;
    bool reading;
    Task? pendingStop,gpuTask;
    readonly GpuHeadroom gpu;
    long gpuAt;
    bool booting;
    // 통합 자동 지연 제어(AutoLatency). 모든 필드는 UI 스레드(디스패처)에서만 읽고 쓴다.
    LatencyPolicy? lat;                    // 지연/크기/FPS/비트레이트 단일 결정
    AdaptivePolicy? adaptive;              // 열/GPU 압력(선제 대응)
    Task? sampleTask;
    double gpuPct=-1,capRatio=-1;          // 마지막 GPU 사용률(%) / 클럭 상한 비율. -1 = 알 수 없음
    long sampleAt,sampleOkAt=-100000,thermalOkAt=-100000,observeAt,adaptHold,freqMax;
    int tier,baseLongest; long lastFrameAt,lastObservedSample,lastGameSample;
    // 진행 중인 flow_config(한 번에 하나). 큐에 들어감/기기 확인/실제 영상 변화를 구분한다.
    bool cfgBusy,cfgAcked,cfgVideo,cfgForce,restoreReq; LatencyDecision cfgDecision;
    int reqSeq,cfgId,cfgExpect,cfgResult,ackFps=-1,ackMbps=-1; long cfgAt; string cfgReason="";
    // 마지막 진단값(flow_diag 후반부). -1 = 알 수 없음
    int dPhone,dLink,dDepth,dAge,dP95,dIdr,d70,d120,d250,dMax,dMean,pktAge;
    const string KgslDir="/sys/class/kgsl/kgsl-3d0/";
#if CHECKS
    internal bool Offscreen;
    internal Player? TestWindow=>player;
#endif
    public Host(){gpu=new GpuHeadroom(GpuAdb);clock.Tick+=(_,_)=>Tick();}
    // 기존 Run(string[] args)을 그대로 쓴다. 테스트의 화면 밖 실행에서는 폰에 접근하지 않는다.
    Task<string> GpuAdb(string[] args){
#if CHECKS
        if(Offscreen)throw new InvalidOperationException("테스트에서는 폰에 접근하지 않습니다.");
#endif
        return Run(args);
    }
    bool GpuAllowed(){
#if CHECKS
        if(Offscreen)return false;
#endif
        return true;
    }
    async Task GpuGuard(Task t){try{await t;}catch{}}
    static int Diag(int k){try{return Native.flow_diag(k);}catch{return -1;}}
    static string Ms(int v)=>v<0?"—":v.ToString(CultureInfo.InvariantCulture);
    // GPU 읽기 전용 표본은 자동 지연 제어 또는 게임 옵트인 중 하나라도 켜져 있을 때만 가져온다.
    // 게임 FPS/크기 개입(GameManager 쓰기)은 GpuHeadroomOn(USB 옵트인)일 때만 하고, 복구 저널 호출은 그대로다.
    void GpuTick(Player w,long now,int delay,bool fresh){
        if(!GpuAllowed())return;
        if(opt.AutoLatency||opt.GpuHeadroomOn)GpuSample(now);
        if(!opt.GpuHeadroomOn||!opt.AutoLatency)return;
        // Wireless transport endpoints can change or be reused; keep telemetry/capture control, but do not write persistent GameManager state using a transient identity.
        if(wireless)return;
        if(now<gpuAt||gpuTask is {IsCompleted:false})return;
        gpuAt=now+2000;
        // gpubusy 는 읽을 때마다 초기화되므로 여기서 직접 읽지 않고 배경 표본(SharedGpu)을 넘긴다.
        bool newSample=sampleOkAt!=lastGameSample;lastGameSample=sampleOkAt;gpuTask=GpuGuard(gpu.TickAsync(serial,"",delay,fresh,w.Editing||w.Holding,newSample?SharedGpu(now):-1));
    }
    double SharedGpu(long now)=>now-sampleOkAt<=6000&&gpuPct>=0?gpuPct:-1;
    // 1초마다 배경에서 읽기 전용 표본을 가져온다(앞 작업이 끝났을 때만, 한 번에 하나). 쓰기 없음.
    void GpuSample(long now){
        if(now<sampleAt||sampleTask is {IsCompleted:false})return;
        sampleAt=now+1000;
        sampleTask=GpuGuard(SampleGpu(generation,serial));
    }
    async Task<string?> ReadKgsl(string s,string file){
        try{return await Run("-s",s,"shell","cat",KgslDir+file);}catch{return null;}
    }
    async Task SampleGpu(int gen,string s){
        double pct=ParseBusy(await ReadKgsl(s,"gpubusy"));
        if(gen!=generation)return;
        if(freqMax<=0){freqMax=ParseMaxFreq(await ReadKgsl(s,"devfreq/available_frequencies"));if(gen!=generation)return;}
        double ratio=-1;
        if(freqMax>0){
            long cur=ParseMaxFreq(await ReadKgsl(s,"devfreq/max_freq"));
            if(gen!=generation)return;
            if(cur>0)ratio=Math.Min(1.0,(double)cur/freqMax);
        }
        gpuPct=pct;capRatio=ratio;sampleOkAt=watch.ElapsedMilliseconds;
    }
    // "busy total" -> 사용률(%). 형식이 다르거나 total<=0, busy>total 이면 -1.
    internal static double ParseBusy(string? t){
        if(string.IsNullOrWhiteSpace(t))return -1;
        var p=t.Split(new[]{' ','\t','\r','\n'},StringSplitOptions.RemoveEmptyEntries);
        if(p.Length!=2||!long.TryParse(p[0],NumberStyles.None,CultureInfo.InvariantCulture,out var busy)
            ||!long.TryParse(p[1],NumberStyles.None,CultureInfo.InvariantCulture,out var total)||total<=0||busy>total)return -1;
        return busy*100.0/total;
    }
    // 공백으로 구분된 Hz 값들의 최댓값. 숫자가 아닌 토큰(Permission denied 등)이 있으면 0(알 수 없음).
    internal static long ParseMaxFreq(string? t){
        if(string.IsNullOrWhiteSpace(t))return 0;
        long max=0;
        foreach(var x in t.Split(new[]{' ','\t','\r','\n'},StringSplitOptions.RemoveEmptyEntries)){
            if(!long.TryParse(x,NumberStyles.None,CultureInfo.InvariantCulture,out var v)||v<=0)return 0;
            if(v>max)max=v;
        }
        return max;
    }
    // 진행 중인 작업을 기다린 뒤 기기에 남은 변경을 되돌린다. 되돌리지 못하면 Status에 대기 상태가 남는다.
    async Task<string> GpuRestore(string s){
        if(!GpuAllowed()||wireless)return "";
        try{if(gpuTask!=null)await gpuTask;}catch{}
        try{await gpu.StopAsync(s);}catch{}
        return gpu.Status;
    }
    void Clear(){
        watch.Restart(); stamp=beforeIn=beforeOut=elapsed=lastOut=0; cost=0; gpuAt=0; uiAt=0; streamAt=-1;
        input=output=decode="—"; thermalAt=0;
        notice="";noticeUntil=0; ShowRestore(false);
        adaptive=null;wifi=new WifiPolicy();tier=baseLongest=0;gpuPct=capRatio=-1;freqMax=0;lastFrameAt=-100000;lastObservedSample=lastGameSample=-100000;
        sampleAt=observeAt=adaptHold=0;sampleOkAt=thermalOkAt=-100000;
        cfgBusy=cfgAcked=cfgVideo=cfgForce=restoreReq=false;ackFps=ackMbps=-1;cfgReason="";
        dPhone=dLink=dDepth=dAge=dP95=dIdr=d70=d120=d250=dMax=dMean=pktAge=-1;
        lat=opt.AutoLatency?new LatencyPolicy(startSize,startFps,startMbps):null;
    }
    int StartEngine(IntPtr h){
        int audio=opt.PcAudio?1:0;
#if CHECKS
        if(Offscreen)audio=0;
#endif
        Native.flow_options(opt.LatestFrame?1:0,opt.AutoLatency?1:0);   // 반드시 flow_start 직전에
        return Native.flow_start(Adb,Jar,serial,h,startSize,startFps,startMbps,opt.Software?1:0,opt.ScreenOff?1:0,audio);
    }
    void ShowRestore(bool on){
        if(player!=null)player.RestoreButton.Visibility=on?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
    }
    public async Task StartAsync(Device device,Settings settings){
        if(Running||booting||pendingStop is {IsCompleted:false})return;
        if(device.State!="device")throw new IOException("휴대폰에서 USB 디버깅을 허용하세요.");
        if(!File.Exists(Adb)||!File.Exists(Jar))throw new FileNotFoundException("실행 파일과 runtime 폴더를 함께 두세요.");
        settings.Validate(); opt=settings; serial=device.Serial; wireless=device.IsWireless;
        // 자동 지연 제어를 켠 Wi-Fi는 기존 Wi-Fi 기본값(시작 상한)을 그대로 쓰고, 그 값이 이후 상한이 된다.
        bool wifiProfile=wireless&&opt.AutoLatency;
        startSize=wifiProfile?WifiPolicy.InitialSize(opt.Size):opt.Size; startFps=wifiProfile?WifiPolicy.InitialFps(opt.Fps):opt.Fps; startMbps=wifiProfile?WifiPolicy.InitialMbps(opt.Mbps):opt.Mbps;
        // 이전 비정상 종료로 남은 GPU 설정이 있으면 먼저 되돌린다(기능을 꺼 둔 경우도 포함).
        booting=true;
        try{await GpuRestore(device.Serial);}finally{booting=false;}
        if(Running||pendingStop is {IsCompleted:false})return;
        generation++; heat="측정 중";severity=-1;reading=false;
        var w=new Player(settings); player=w;
        w.RestoreButton.Visibility=System.Windows.Visibility.Collapsed;
        w.RestoreRequested+=()=>{if(w==player)Restore();};
#if CHECKS
        if(Offscreen){w.Left=-20000;w.Top=-20000;w.WindowStartupLocation=System.Windows.WindowStartupLocation.Manual;w.ShowActivated=false;w.ShowInTaskbar=false;}
#endif
        w.Closing+=(_,e)=>{if(player==w){e.Cancel=true; w.Dispatcher.BeginInvoke(new Action(async()=>await StopAsync()));}};
        try{
            w.Show(); await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            if(w!=player)return;
            if(w.SurfaceHandle==IntPtr.Zero||StartEngine(w.SurfaceHandle)!=0)throw new IOException("영상 엔진을 시작하지 못했습니다. 창을 닫고 다시 시도하세요.");
            Clear();clock.Start();Notify("휴대폰에 연결하는 중");
        }catch{player=null;w.Close();throw;}
    }
    void Notify(string info)=>Updated?.Invoke(info,input,output,decode,heat,severity>=3);
    public void EditKeys(){if(pendingStop is not {IsCompleted:false})player?.OpenEditor();}
    public Task StopAsync()=>Stop("미러링을 종료했습니다.");
    Task Stop(string message){
        if(pendingStop is { IsCompleted:false })return pendingStop;
        if(!Running)return Task.CompletedTask;
        return pendingStop=Finish(message);
    }
    async Task Finish(string message){
        clock.Stop();generation++; var w=player!;
        w.ReleaseInputs();
        cfgBusy=false;EndTransition(w);   // 진행 중이던 영상 전환이 있으면 먼저 끝낸다
        await Task.Run(Native.flow_stop);
        string g=await GpuRestore(serial);   // 창을 닫기 전에 원래 설정으로 복원하고 결과(대기 포함)를 알린다
        player=null;w.Close();
        input=output=decode=heat="—";severity=-1;Notify(g==""?message:message+"\n"+g);
    }
    async Task ReadHeat(int gen){
        reading=true;
        try{
            var data=ParseThermal(await Run("-s",serial,"shell","dumpsys","thermalservice"));
            if(gen!=generation)return;
            severity=data.level;heat=data.label;thermalOkAt=watch.ElapsedMilliseconds;
        }catch{if(gen==generation){severity=-1;heat="확인 불가";}}
        finally{if(gen==generation)reading=false;}
    }
    // 사용자가 직접 복원하면 모든 자동 단계를 초기화하고 20~30초 동안 긴급이 아닌 하향을 멈춘다. 영상 크기/FPS 변경은 Player 전환으로 처리한다.
    void Restore(){
        var p=lat;
        if(player==null||p==null||cfgBusy||!(p.Reduced||tier>0))return;
        long now=watch.ElapsedMilliseconds;
        adaptive=null;wifi=new WifiPolicy();tier=0;adaptHold=now+30000;
        p.Restore(now);restoreReq=true;
    }
    void EndTransition(Player w){if(cfgVideo){cfgVideo=false;w.EndVideoTransition();}}
    // 크기/FPS/비트레이트를 한 번에 요청한다(type20). 0 반환은 "큐에 넣음"일 뿐 적용 확인이 아니다.
    void SendConfig(Player w,long now,LatencyPolicy p,LatencyDecision d){
        int id=++reqSeq,rc;
        cfgExpect=!d.Force&&d.Size!=p.Size?p.ExpectedLongest(d.Size):-1;
        cfgReason=d.Reason??"";
        if(d.Video){w.BeginVideoTransition();cfgVideo=true;}   // 실제 크기/FPS 명령 직전, UI 스레드에서 동기 호출
        try{rc=Native.flow_config(id,d.Size,d.Fps,d.Mbps,d.Force?2:0);}catch{rc=-1;}
        if(rc!=0){FailConfig(w,now,p,"자동 지연 조정 명령을 보내지 못했습니다.");return;}
        cfgBusy=true;cfgAcked=false;cfgId=id;cfgAt=now;cfgForce=d.Force;cfgDecision=d;
    }
    // 기기 확인(flow_diag 5/8)과 영상 크기 일치를 기다린다. 오류/시간 초과면 안전하게 마지막 확인값을 유지한다.
    void PollConfig(Player w,long now,LatencyPolicy p){
        if(!cfgAcked&&Diag(5)==cfgId){cfgAcked=true;cfgResult=Diag(8);}
        if(cfgAcked){
            if(cfgResult==-2&&!cfgForce){var retry=cfgDecision;retry.Force=true;retry.Video=true;SendConfig(w,now,p,retry);return;}
            if(cfgResult!=1){FailConfig(w,now,p,"휴대폰이 자동 지연 조정을 거부했습니다. 잠시 후 다시 시도합니다.");return;}
            if(cfgExpect<0||Math.Abs(longest-cfgExpect)<=32){
                p.Ack(now);cfgBusy=false;EndTransition(w);ackFps=Diag(6);ackMbps=Diag(7);
                notice="자동 조정: "+cfgReason;noticeUntil=now+4000;
                ShowRestore(p.Reduced||tier>0);
                return;
            }
        }
        if(now-cfgAt>(cfgForce?8000:6000))
            FailConfig(w,now,p,cfgAcked?"화면 크기 변경이 확인되지 않았습니다.":"휴대폰이 자동 지연 조정에 응답하지 않습니다.");
    }
    void FailConfig(Player w,long now,LatencyPolicy p,string text){
        cfgBusy=false;EndTransition(w);p.Fail(now);
        notice=text;noticeUntil=now+6000;ShowRestore(p.Reduced||tier>0);
    }
    internal static string Error(int code) => code switch{
        1=>"휴대폰에 미러링 서버를 보내지 못했습니다. USB 디버깅을 허용하세요.",
        2 or 3=>"영상 통로를 열지 못했습니다. USB 또는 Wi-Fi 연결을 확인하세요.",
        4 or 5 or 6 or 7 or 13=>"휴대폰이 응답하지 않습니다. 잠금을 풀고 다른 미러링을 중지한 후 다시 시도하세요.",
        9 or 10=>"영상을 열 수 없습니다. 고급 설정에서 소프트웨어 디코딩을 선택하세요.",
        14=>"입력 연결이 끊겼습니다. USB 또는 Wi-Fi 연결을 확인하세요.",
        _=>$"영상 연결이 끊겼습니다. USB/Wi-Fi 연결을 확인하고 다시 시작하세요. (코드 {code})"
    };
    // 기존 시그니처 유지(Checks). 통합 제어에서는 사용하지 않는다.
    internal static int DownshiftTarget(bool enabled,int hot,long now,long after,int longest) =>
        !enabled||hot<3||now<after?0:longest>1920?1920:longest>1680?1680:longest>1280?1280:0;
    // consecutive: 70ms 이상이 연속된 표본 수. 120ms 이상 2회 또는 70ms 이상 4회면 낮춘다.
    internal static int LagTarget(int longest,int delayMs,int consecutive){
        if(!(delayMs>=120&&consecutive>=2||delayMs>=70&&consecutive>=4))return 0;
        int cap=delayMs>=250?1680:1920;
        return longest>cap?cap:longest>1680?1680:longest>1280?1280:0;
    }
    void ReadDiag(){
        dPhone=Diag(1);dLink=Diag(2);dDepth=Diag(9);dAge=Diag(10);dP95=Diag(11);dIdr=Diag(12);
        d70=Diag(13);d120=Diag(14);dMax=Diag(15);pktAge=Diag(16);d250=Diag(17);dMean=Diag(18);
    }
    // 열/GPU 압력(AdaptivePolicy). GPU 표본이 새로 오면 그때, 아니면 2초마다 열/지연만으로 관찰한다.
    void ObserveAdaptive(long now,bool live,int delay){
        if(now<adaptHold)return;
        bool newSample=sampleOkAt!=lastObservedSample;
        if(!newSample&&now<observeAt)return;
        observeAt=now+2000;lastObservedSample=sampleOkAt;
        double ratio=now-sampleOkAt<=6000?capRatio:-1;
        int th=severity>=0&&now-thermalOkAt<=15000?severity:-1;
        adaptive??=new AdaptivePolicy();
        int t=adaptive.Observe(now,newSample?SharedGpu(now):-1,th,ratio,live?delay:-1,live);
        if(t>=0)tier=t;
    }
    // 하나의 정책: 지연(긴급 포함)·열/GPU·Wi-Fi 단계·링크/폰 진단을 합쳐 한 번의 flow_config로 처리한다.
    void Control(Player w,long now,bool live,int delay){
        var p=lat;
        if(p==null)return;
        if(longest>0&&(baseLongest==0||!cfgBusy&&longest>baseLongest+16&&(startSize<=0||longest<=startSize+16))){baseLongest=longest;p.SetBaseline(longest);}
        ObserveAdaptive(now,live,delay);
        int wt=wireless?wifi.Observe(now,dLink,live):0;
        if(cfgBusy){PollConfig(w,now,p);return;}
        if(streamAt<0||now-streamAt<2000||baseLongest==0)return;   // 첫 프레임 직후의 시작 잡음만 잠깐 건너뜀
        bool packetOk=pktAge>=0&&pktAge<=1500;
        var s=new LatencyInput{
            Now=now,Fresh=live&&packetOk,Quiet=!w.Holding&&!w.Editing,AllowVideo=!w.Editing||restoreReq,
            Delay=delay,Mean=dMean,P95=dP95,Max=dMax,D70=Math.Max(0,d70),D120=Math.Max(0,d120),D250=Math.Max(0,d250),
            QueueDepth=Math.Max(0,dDepth),QueueAge=Math.Max(0,dAge),Link=Math.Max(0,dLink),Phone=Math.Max(0,dPhone),
            Tier=tier,WifiTier=wt,Heat=severity>=0&&now-thermalOkAt<=15000?severity:-1,Gpu=SharedGpu(now)
        };
        var d=p.Evaluate(s);
        if(d.Change)SendConfig(w,now,p,d);
        else if(restoreReq&&!p.Reduced&&tier==0)restoreReq=false;
    }
    // 평균/P95/최대·대기열·복구·열/GPU를 한 줄 상태로. FPS 값은 "요청/기기 확인"이며 실제 FPS는 출력 fps다.
    string AutoText(long now){
        var p=lat;
        if(p==null)return "";
        var s="자동 지연 제어 "+(cfgBusy?"조정 중":p.Reduced||tier>0?"화질 낮춤":"정상")
            +"  ·  "+(p.Size>0?p.Size+"px":"원본 크기")+" / "+(p.Fps>0?p.Fps+" fps":"최대 fps")+" / "+(p.Mbps>0?p.Mbps+" Mbps":"비트레이트 제한 없음");
        if(ackFps>=0)s+=$"  ·  기기 확인 FPS {(ackFps==0?"최대":ackFps.ToString(CultureInfo.InvariantCulture))}, {ackMbps} Mbps (실제 {output})";
        long rec=p.RecoverRemainingMs(now);
        if(rec>=0&&p.Reduced&&!cfgBusy)s+=$"  ·  복구까지 {(rec+999)/1000}초";
        bool okS=now-sampleOkAt<=6000;
        s+="  ·  "+(severity>=0&&now-thermalOkAt<=15000?$"열 {severity}":"열 —")
            +"  ·  "+(okS&&gpuPct>=0?$"GPU {gpuPct:0}%":"GPU —")
            +(okS&&capRatio>=0?$"  ·  클럭 {capRatio*100:0}%":"");
        if(tier>0)s+=$"  ·  열/GPU 완화 {tier}단계";
        if(wireless&&wifi.Tier>0)s+=$"  ·  Wi-Fi 완화 {wifi.Tier}단계";
        if(wireless&&opt.GpuHeadroomOn)s+="  ·  게임 FPS 조정은 USB 전용";
        if(now<adaptHold)s+="  ·  수동 복원 대기";
        return s;
    }
    void Tick(){
        if(player==null)return;
        var w=player;
        var a=stats; Native.flow_stats(a,a.Length);long now=watch.ElapsedMilliseconds;
        if(a[0]<0||a[0]==0&&now>3000){_=Stop(Error(a[8]));return;}
        if(!reading&&now>=thermalAt){thermalAt=now+2000;_=ReadHeat(generation);}   // 열은 약 2초마다, 앞 작업이 끝났을 때만
        if(a[0]!=2){if(now>22000)_=Stop("화면 연결 시간이 초과됐습니다. USB 디버깅 허용을 확인하세요.");return;}
        if(streamAt<0)streamAt=now;

        if(now-stamp>=1000){
            input=$"{(a[3]-beforeIn)*1000.0/(now-stamp):0} fps";
            output=$"{(a[4]-beforeOut)*1000.0/(now-stamp):0} fps";
            int frames=a[11]-elapsed;
            decode=frames>0?$"{unchecked((uint)(a[10]-cost))/(1000.0*frames):0.00} ms":"—";
            elapsed=a[11];cost=a[10];stamp=now;beforeIn=a[3];beforeOut=a[4];
        }
        longest=Math.Max(a[1],a[2]); w.SyncFrameDimensions(a[1],a[2]);
        bool fresh=a[4]!=lastOut;lastOut=a[4];if(fresh)lastFrameAt=now;   // 새 프레임이 없으면 지연값은 무시
        int delay=Math.Max(0,a[9]);
        bool live=now-lastFrameAt<=1500&&a[9]>=0;
        ReadDiag();
        GpuTick(w,now,delay,live);
        if(opt.AutoLatency)Control(w,now,live,delay);

        if(now<uiAt)return;
        uiAt=now+250;
        string mode=a[6] switch {1=>"D3D11VA",2=>"CPU",_=>"준비 중"};
        bool stale=input=="0 fps";
        string audio=Diag(0) switch {1=>"연결 대기",2=>"재생 중",-1=>"지원 안 함",-2=>"PC 소리 오류",-3=>"연결 끊김",_=>"꺼짐"};
        if(now>=noticeUntil)notice="";
        string detail=stale ? "새 프레임 대기 중" : $"표시 생략 {a[7]}장  ·  지연 +{delay} ms  ·  평균 {Ms(dMean)}  ·  P95 {Ms(dP95)}  ·  최대 {Ms(dMax)} ms";
        string last=notice!=""?notice:cfgBusy?"화질을 자동으로 조정하는 중":stale?$"소리 {audio}"
            :$"소리 {audio}  ·  폰 +{Math.Max(0,dPhone)}  ·  전송 +{Math.Max(0,dLink)} ms  ·  대기열 {Ms(dDepth)}개 / {Ms(dAge)} ms"+(dIdr>0?$"  ·  키프레임 복구 {dIdr}회":"");
        string gs=wireless?"":gpu.Status;   // 소리·발열 진단은 그대로 두고 GPU 상태만 덧붙인다
        string ad=AutoText(now);
        Notify($"{a[1]} × {a[2]}  ·  {mode}\n{detail}\n{last}"+(gs==""?"":"\n"+gs)+(ad==""?"":"\n"+ad));
        string status=$"{output}  ·  {mode}  ·  {(stale?"—":$"+{delay} ms")}  ·  P95 {Ms(dP95)} / 최대 {Ms(dMax)} ms  ·  큐 {Ms(dDepth)}개 {Ms(dAge)} ms  ·  {heat}"+(gs==""?"":"  ·  "+gs)+(ad==""?"":"  ·  "+ad);
        w.UpdateFrame(a[1],a[2],opt.ShowStats?status:severity>=3?heat:"");
    }
}
