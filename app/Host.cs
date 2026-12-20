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
    readonly DispatcherTimer clock=new(){Interval=TimeSpan.FromMilliseconds(250)};
    readonly Stopwatch watch=new();
    long stamp,thermalAt,resizeAfter,guardAfter,verifyUntil,noticeUntil;
    int beforeIn,beforeOut,hot,generation,elapsed;
    int cost,longest,from,lastOut,high,mid;
    string input="—",output="—",decode="—",heat="측정 중",notice="";
    int severity=-1;
    bool reading,changing,verifying,restoring,reduced,autoOff;
    Task? pendingStop,gpuTask;
    readonly GpuHeadroom gpu;
    long gpuAt;
    bool booting;
    // 적응형 화질(GPU 토글이 켜진 경우에만 동작). 모든 필드는 UI 스레드(디스패처)에서만 읽고 쓴다.
    AdaptivePolicy? adaptive;
    Task? sampleTask;
    double gpuPct=-1,capRatio=-1;          // 마지막 GPU 사용률(%) / 클럭 상한 비율. -1 = 알 수 없음
    long sampleAt,sampleOkAt=-100000,thermalOkAt=-100000,observeAt,adaptiveAfter,adaptHold,freqMax;
    int tier,capReq,baseLongest,resizeExpected; long lastFrameAt,lastObservedSample,lastGameSample;                       // 현재 적응 단계 / 마지막으로 "요청한" 캡처 FPS(0 = 시작 시 최대)
    bool adaptOwned;                       // 마지막 크기 변경이 적응형이 한 것일 때만 적응형이 다시 올린다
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
    // 2초에 한 번만, 앞 작업이 끝났을 때만 호출한다. 입력 중(편집/누르는 중)이면 busy로 넘긴다.
    void GpuTick(Player w,long now,int delay,bool fresh){
        if(!opt.GpuHeadroomOn||!GpuAllowed())return;
        GpuSample(now);
        // Wireless transport endpoints can change or be reused; keep telemetry/capture control, but do not write persistent GameManager state using a transient identity.
        if(wireless)return;
        if(now<gpuAt||gpuTask is {IsCompleted:false})return;
        gpuAt=now+2000;
        // gpubusy 는 읽을 때마다 초기화되므로 여기서 직접 읽지 않고 배경 표본(SharedGpu)을 넘긴다.
        bool newSample=sampleOkAt!=lastGameSample;lastGameSample=sampleOkAt;gpuTask=GpuGuard(gpu.TickAsync(serial,"",delay,fresh,w.Editing||w.Holding,newSample?SharedGpu(now):-1));
    }
    bool GpuAdaptiveOn()=>opt.GpuHeadroomOn&&GpuAllowed();
    bool WifiAdaptiveOn()=>wireless&&opt.WifiLowLatency;
    bool AdaptiveOn()=>GpuAdaptiveOn()||WifiAdaptiveOn();
    double SharedGpu(long now)=>now-sampleOkAt<=6000&&gpuPct>=0?gpuPct:-1;
    // 2초마다 배경에서 읽기 전용 표본을 가져온다(앞 작업이 끝났을 때만, 한 번에 하나). 쓰기 없음.
    void GpuSample(long now){
        if(now<sampleAt||sampleTask is {IsCompleted:false})return;
        sampleAt=now+2000;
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
        watch.Restart(); stamp=beforeIn=beforeOut=elapsed=lastOut=high=mid=0; cost=0; gpuAt=0;
        input=output=decode="—"; hot=0; resizeAfter=20000; guardAfter=2000; thermalAt=0;
        changing=verifying=restoring=reduced=autoOff=false; notice=""; ShowRestore(false);
        adaptive=null;wifi=new WifiPolicy();tier=capReq=baseLongest=resizeExpected=0;adaptOwned=false;gpuPct=capRatio=-1;freqMax=0;lastFrameAt=-100000;lastObservedSample=lastGameSample=-100000;
        sampleAt=observeAt=adaptiveAfter=adaptHold=0;sampleOkAt=thermalOkAt=-100000;
    }
    int StartEngine(IntPtr h){
        int audio=opt.PcAudio?1:0;
#if CHECKS
        if(Offscreen)audio=0;
#endif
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
        startSize=WifiAdaptiveOn()?WifiPolicy.InitialSize(opt.Size):opt.Size; startFps=WifiAdaptiveOn()?WifiPolicy.InitialFps(opt.Fps):opt.Fps; startMbps=WifiAdaptiveOn()?WifiPolicy.InitialMbps(opt.Mbps):opt.Mbps;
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
        if(capReq!=0){try{Native.flow_capture_fps(0);}catch{}capReq=0;}   // 요청한 캡처 FPS 해제(시작 시 최대로)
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
            hot=severity>=3?hot+1:0;
        }catch{if(gen==generation){severity=-1;heat="확인 불가";hot=0;}}
        finally{if(gen==generation)reading=false;}
    }
    // 사용자가 직접 복원하면 적응 상태를 초기화하고 30초 동안 적응형 변경을 멈춘다(바로 다시 낮추지 않음).
    void Restore(){
        if(player==null||changing||!(reduced||capReq!=0))return;
        adaptive=null;wifi=new WifiPolicy();tier=0;adaptOwned=false;adaptHold=watch.ElapsedMilliseconds+30000;
        if(capReq!=0){int rc;try{rc=Native.flow_capture_fps(0);}catch{rc=-1;}if(rc==0)capReq=0;}
        if(reduced)_=Resize(generation,startSize,true);else ShowRestore(capReq!=0);
    }
    // 같은 세션 안에서 서버에 크기 변경만 요청한다. 연결은 끊지 않는다.
    async Task Resize(int gen,int size,bool back){
        changing=true;restoring=back;
        try{
            var w=player!;
            for(int i=0;i<34&&w.Holding&&gen==generation;i++)await Task.Delay(30);
            if(gen!=generation||player!=w||!back&&w.Editing){changing=false;return;}
            w.ReleaseInputs();
            long now=watch.ElapsedMilliseconds;
            if(Native.flow_resize(size)!=0){Fail("화면 크기 변경 명령을 보내지 못했습니다.",now);return;}
            from=longest;resizeExpected=size==0?baseLongest:Math.Min(baseLongest>0?baseLongest:size,size);verifyUntil=now+5000;verifying=true;Cooldown(now,back?15000:5000);
        }catch{if(gen==generation)Fail("화면 크기 변경 명령을 보내지 못했습니다.",watch.ElapsedMilliseconds);}
    }
    void Cooldown(long now,int ms){guardAfter=resizeAfter=now+ms;high=mid=0;}
    void Fail(string text,long now){
        changing=verifying=false;
        if(!restoring)autoOff=true;   // 실패 후 자동 재시도 반복 방지
        notice=text;noticeUntil=now+6000;Cooldown(now,5000);
    }
    void Verify(long now){
        if(longest!=from&&(!AdaptiveOn()||resizeExpected<=0||Math.Abs(longest-resizeExpected)<=32)){
            changing=verifying=false;reduced=!restoring;ShowRestore(reduced||capReq!=0);
            Cooldown(now,restoring?15000:5000);
        }else if(now>=verifyUntil)Fail("화면 크기 변경이 확인되지 않았습니다.",now);
    }
    internal static string Error(int code) => code switch{
        1=>"휴대폰에 미러링 서버를 보내지 못했습니다. USB 디버깅을 허용하세요.",
        2 or 3=>"영상 통로를 열지 못했습니다. USB 또는 Wi-Fi 연결을 확인하세요.",
        4 or 5 or 6 or 7 or 13=>"휴대폰이 응답하지 않습니다. 잠금을 풀고 다른 미러링을 중지한 후 다시 시도하세요.",
        9 or 10=>"영상을 열 수 없습니다. 고급 설정에서 소프트웨어 디코딩을 선택하세요.",
        14=>"입력 연결이 끊겼습니다. USB 또는 Wi-Fi 연결을 확인하세요.",
        _=>$"영상 연결이 끊겼습니다. USB/Wi-Fi 연결을 확인하고 다시 시작하세요. (코드 {code})"
    };
    internal static int DownshiftTarget(bool enabled,int hot,long now,long after,int longest) =>
        !enabled||hot<3||now<after?0:longest>1920?1920:longest>1680?1680:longest>1280?1280:0;
    // consecutive: 70ms 이상이 연속된 표본 수. 120ms 이상 2회 또는 70ms 이상 4회면 낮춘다.
    internal static int LagTarget(int longest,int delayMs,int consecutive){
        if(!(delayMs>=120&&consecutive>=2||delayMs>=70&&consecutive>=4))return 0;
        int cap=delayMs>=250?1680:1920;
        return longest>cap?cap:longest>1680?1680:longest>1280?1280:0;
    }
    // 적응형 단계 적용. GPU 토글이 꺼져 있으면(남은 캡처 FPS 요청 해제 외에는) 아무것도 하지 않는다.
    // 크기는 기존 Resize를 그대로 쓰고, 캡처 FPS는 단계가 바뀌어 요청값이 달라질 때만 한 번 보낸다.
    void AdaptiveStep(Player w,long now,bool free,bool fresh,int rawDelay){
        bool on=AdaptiveOn();
        if(!on&&capReq==0)return;
        if(on && now<adaptHold)return;
        if(GpuAdaptiveOn()){
            if(now>=observeAt){
                observeAt=now+2000;   // 1초에 한 번 관찰(GPU 표본은 2초마다 갱신)
                double ratio=now-sampleOkAt<=6000?capRatio:-1;
                int th=severity>=0&&now-thermalOkAt<=15000?severity:-1;
                adaptive??=new AdaptivePolicy();
                bool unique=sampleOkAt!=lastObservedSample;lastObservedSample=sampleOkAt;int t=adaptive.Observe(now,unique?SharedGpu(now):-1,th,ratio,rawDelay<0?-1:rawDelay,fresh);
                if(t>=0)tier=t;
            }
        }else tier=0;
        int wt=WifiAdaptiveOn()?wifi.Observe(now,Native.flow_diag(2),fresh):0;
        if(now<adaptiveAfter||changing||verifying||w.Editing||w.Holding)return;
        int f=AdaptivePolicy.FpsFor(startFps,tier);
        if(WifiAdaptiveOn())f=WifiPolicy.Fps(f,wt);
        int want=f>0&&(startFps==0||f<startFps)?f:0;   // 원래 FPS 이상이면 올리지 않고 시작 시 최대(0)로 둔다
        if(want!=capReq){
            int rc;try{rc=Native.flow_capture_fps(want);}catch{rc=-1;}
            if(rc==0){capReq=want;adaptiveAfter=now+3000;ShowRestore(reduced||capReq!=0);}   // 0 = 큐에 넣음(적용 확인 아님)
            else adaptiveAfter=now+5000;
            return;
        }
        if(!on||!free||now<resizeAfter)return;
        int sz=AdaptivePolicy.SizeFor(baseLongest>0?baseLongest:startSize,tier);
        if(sz<=0)return;
        if(startSize>0)sz=Math.Min(sz,startSize);
        if(WifiAdaptiveOn())sz=WifiPolicy.Size(sz,wt);   // 원래 화질보다 높이지 않는다
        if(sz<longest-16){adaptOwned=true;adaptiveAfter=now+3000;_=Resize(generation,sz,false);}
        else if(sz>longest+16&&adaptOwned&&reduced){
            bool back=tier==0&&wt==0;
            if(back)adaptOwned=false;
            adaptiveAfter=now+3000;_=Resize(generation,back?startSize:sz,back);
        }
    }
    // 열/GPU/적응 단계를 한 줄로. FPS는 "요청"값이며 폰에서 실제 적용된 FPS는 알 수 없다.
    string AdaptiveText(long now){
        if(!AdaptiveOn())return "";
        bool okS=now-sampleOkAt<=6000;
        var s=(severity>=0&&now-thermalOkAt<=15000?$"열 {severity}":"열 —")
            +"  ·  "+(okS&&gpuPct>=0?$"GPU {gpuPct:0}%":"GPU —")
            +(okS&&capRatio>=0?$"  ·  클럭 {capRatio*100:0}%":"")
            +$"  ·  적응 {tier}단계";
        if(capReq>0){
            int q=Native.flow_diag(3),sent=Native.flow_diag(4);
            s+=$"  ·  FPS {capReq} 요청"+(q>=0&&sent>=0?$" (큐 {q}/전송 {sent})":"");
        }
        if(WifiAdaptiveOn())s+="  ·  Wi-Fi 완화 "+wifi.Tier+"단계";
        if(wireless&&opt.GpuHeadroomOn)s+="  ·  Wi-Fi 캡처 제어만";
        if(now<adaptHold)s+="  ·  대기";
        return s;
    }
    void Tick(){
        if(player==null)return;
        var w=player;
        var a=new int[12]; Native.flow_stats(a,a.Length);long now=watch.ElapsedMilliseconds;
        if(a[0]<0||a[0]==0&&now>3000){_=Stop(Error(a[8]));return;}
        if(!reading&&now>=thermalAt){thermalAt=now+5000;_=ReadHeat(generation);}
        if(a[0]!=2){if(now>22000)_=Stop("화면 연결 시간이 초과됐습니다. USB 디버깅 허용을 확인하세요.");return;}

        if(now-stamp>=1000){
            input=$"{(a[3]-beforeIn)*1000.0/(now-stamp):0} fps";
            output=$"{(a[4]-beforeOut)*1000.0/(now-stamp):0} fps";
            int frames=a[11]-elapsed;
            decode=frames>0?$"{unchecked((uint)(a[10]-cost))/(1000.0*frames):0.00} ms":"—";
            elapsed=a[11];cost=a[10];stamp=now;beforeIn=a[3];beforeOut=a[4];
        }
        longest=Math.Max(a[1],a[2]); if(baseLongest==0&&longest>0)baseLongest=longest;
        bool fresh=a[4]!=lastOut;lastOut=a[4];if(fresh)lastFrameAt=now;   // 새 프레임이 없으면 지연값은 무시
        if(verifying)Verify(now);
        bool free=!changing&&!autoOff&&!w.Editing&&now>=guardAfter;
        int lag=0,delay=Math.Max(0,a[9]);
        GpuTick(w,now,delay,now-lastFrameAt<=1500&&a[9]>=0);
        if(!free||!opt.GuardDelay)high=mid=0;
        else if(fresh){
            high=delay>=120?high+1:0;mid=delay>=70?mid+1:0;
            lag=LagTarget(longest,high>=2?delay:Math.Min(delay,119),mid);
        }
        int next=free?DownshiftTarget(opt.Adaptive,hot,now,resizeAfter,longest):0;
        if(lag!=0&&(next==0||lag<next))next=lag;
        if(!AdaptiveOn()&&next!=0){adaptOwned=false;_=Resize(generation,next,false);}   // 기존 안전 로직이 우선, 적응형은 그 크기를 다시 올리지 않는다
        else AdaptiveStep(w,now,free,now-lastFrameAt<=1500&&a[9]>=0,a[9]);

        string mode=a[6] switch {1=>"D3D11VA",2=>"CPU",_=>"준비 중"};
        bool stale=input=="0 fps";
        string audio=Native.flow_diag(0) switch {1=>"연결 대기",2=>"재생 중",-1=>"지원 안 함",-2=>"PC 소리 오류",-3=>"연결 끊김",_=>"꺼짐"};
        if(now>=noticeUntil)notice="";
        string detail=stale ? "새 프레임 대기 중" : $"표시 생략 {a[7]}장  ·  상대 지연 +{delay} ms";
        string last=notice!=""?notice:changing?"화면 크기를 바꾸는 중":stale?$"소리 {audio}"
            :$"소리 {audio}  ·  폰 +{Math.Max(0,Native.flow_diag(1))}  ·  전송 +{Math.Max(0,Native.flow_diag(2))} ms";
        string gs=wireless?"":gpu.Status;   // 소리·발열 진단은 그대로 두고 GPU 상태만 덧붙인다
        string ad=AdaptiveText(now);
        Notify($"{a[1]} × {a[2]}  ·  {mode}\n{detail}\n{last}"+(gs==""?"":"\n"+gs)+(ad==""?"":"\n"+ad));
        string status=$"{output}  ·  {mode}  ·  {(stale?"—":$"+{delay} ms")}  ·  {heat}"+(gs==""?"":"  ·  "+gs)+(ad==""?"":"  ·  "+ad);
        w.UpdateFrame(a[1],a[2],opt.ShowStats?status:severity>=3?heat:"");
    }
}
