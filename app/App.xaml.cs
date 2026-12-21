using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;

namespace Admirroring;
public partial class App : Application {
    Mutex? mutex;
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr hwnd,int attr,ref int on,int size);
#if CHECKS
    protected override async void OnStartup(StartupEventArgs e){
#else
    protected override void OnStartup(StartupEventArgs e){
#endif
        base.OnStartup(e);
        EventManager.RegisterClassHandler(typeof(Window),Window.LoadedEvent,new RoutedEventHandler((s,_)=>{
            if(s is Window w){int on=1; DwmSetWindowAttribute(new WindowInteropHelper(w).Handle,20,ref on,4);}
        }));
        #if CHECKS
        if(e.Args.FirstOrDefault()=="--check"||e.Args.FirstOrDefault()=="--layout"){
            ShutdownMode=ShutdownMode.OnExplicitShutdown;
            try{await Test(e.Args);Shutdown(0);}catch(Exception ex){Console.Error.WriteLine(ex);Shutdown(1);}
            return;
        }
        #endif
        mutex=new Mutex(true,@"Local\AdmirroringMirror01",out var first);
        if(!first){MessageBox.Show("admirroring가 이미 실행 중입니다. 작업 표시줄에서 admirroring를 선택하세요.","admirroring");Shutdown();return;}
        MainWindow=new MainWindow();MainWindow.Show();
    }
    #if CHECKS
    sealed class RejectDependencyDownload : System.Net.Http.HttpMessageHandler {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken ct){
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new System.Net.Http.ByteArrayContent(new byte[8188601])});
        }
    }
    sealed class FixtureFfmpegDownload(string archive, bool corrupt = false) : System.Net.Http.HttpMessageHandler {
        internal int Requests;
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,CancellationToken ct) {
            if(request.RequestUri?.AbsoluteUri!="https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-win-x64-lgpl-shared.zip")
                throw new InvalidOperationException("unexpected dependency endpoint");
            Requests++;
            var result=new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK);
            if(corrupt) result.Content=new System.Net.Http.ByteArrayContent(new byte[checked((int)new FileInfo(archive).Length)]);
            else result.Content=new System.Net.Http.StreamContent(File.OpenRead(archive));
            return Task.FromResult(result);
        }
    }
    static async Task Test(string[] args){
        if(args[0]=="--layout"){
            var w=new MainWindow{Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false,ShowInTaskbar=false};
            w.IsolateTest(true);w.LayoutPreview=true;w.Show();await Task.Delay(1300);
            if(args.Length>1&&args[1]=="wifi"){
                var d=new WifiDialog(w,"",true){Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false};
                d.Show();await Task.Delay(400);d.UpdateLayout();var elem=(FrameworkElement)d.Content;var bmp=new RenderTargetBitmap((int)elem.ActualWidth,(int)elem.ActualHeight,96,96,PixelFormats.Pbgra32);bmp.Render(elem);var e2=new PngBitmapEncoder();e2.Frames.Add(BitmapFrame.Create(bmp));using(var f2=File.Create("layout-wifi.png"))e2.Save(f2);d.Close();w.Close();return;
            }
            if(args.Length>1){w.Width=740;w.Height=560;await Task.Delay(350);}
            if(args.Length>1 && args[1]=="advanced"){
                w.AdvancedToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));await Task.Delay(250);
            }
            w.UpdateLayout();
            var im=new RenderTargetBitmap((int)((FrameworkElement)w.Content).ActualWidth,(int)((FrameworkElement)w.Content).ActualHeight,96,96,PixelFormats.Pbgra32);
            im.Render((FrameworkElement)w.Content);var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(im));using var f=File.Create("layout"+(args.Length>1?"-"+args[1]:"")+".png");enc.Save(f);w.Close();
            return;
        }
        var test=Host.ParseDevices("List of devices attached\nA device product:q model:SM_F966N transport_id:2\nB unauthorized\n");
        if(test.Length!=2||test[0].Model!="Galaxy Z Fold7 (USB)"||test[1].State!="unauthorized")throw new Exception("ADB parsing");
        var t=Host.ParseThermal("Thermal Status: 3\nTemperature{mValue=41.2, mType=3, mName=SKIN, mStatus=2}");
        if(t.level!=3||!t.label.Contains("41.2"))throw new Exception("Thermal");
        WifiPolicy.Check();Console.WriteLine("PASS Wi-Fi endpoint validation, mDNS, congestion policy");GpuHeadroom.Check();Console.WriteLine("PASS GPU headroom (pure)"); AdaptivePolicy.Check(); if(Host.ParseBusy("92 100")!=92||Host.ParseBusy("101 100")!=-1||Host.ParseMaxFreq("1200000000 222000000")!=1200000000||Host.ParseMaxFreq("denied")!=0)throw new Exception("GPU sensor parser"); Console.WriteLine("PASS adaptive policy and sensor parsers");
        if(args.Length>=2&&args[1]=="--mock-host"){
            var root=AppContext.BaseDirectory;
            if(!File.Exists(Path.Combine(root,".mock-host-test"))||!File.Exists("fixture.h264"))throw new Exception("isolated mock fixture required");
            var host=new Host{Offscreen=true};
            await host.StartAsync(new Device("MOCK","Mock loopback","device"),new Settings{ScreenOff=false,Size=0,Fps=60,Mbps=16,AutoLatency=true,GpuHeadroomOn=false,LatestFrame=false,Mapping=false,PcAudio=false});
            try{
                var mockStats=new int[12]; bool reduced=false;
                for(int i=0;i<130;i++){
                    await Task.Delay(100);Native.flow_stats(mockStats,12);
                    if(mockStats[0]<0)throw new Exception("mock host failed: "+mockStats[8]);
                    if(Native.flow_diag(5)>0&&Native.flow_diag(8)==1&&Native.flow_diag(7)<16)reduced=true;
                }
                if(!reduced||!host.Running||mockStats[4]<300)throw new Exception("mock host did not complete bitrate adaptation");
                Console.WriteLine("PASS WPF Host adaptive session, confirmed bitrate="+Native.flow_diag(7)+", frames="+mockStats[4]);
            }finally{await host.StopAsync();}
            return;
        }
        if(args.Length>=2&&args[1]=="--config"){
            var cfg=new Settings(); Console.WriteLine(Host.ImportQt(args[2],cfg));Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(cfg));return;
        }
        if(args.Length==4 && args[1]=="--deps-recovery"){
            string root=Path.GetFullPath(args[2]), archive=Path.GetFullPath(args[3]);
            if(!File.Exists(Path.Combine(root,".dependency-test"))||Dependencies.Needs(root,Dependencies.AdbFiles)||!Dependencies.Needs(root,Dependencies.FfmpegFiles))
                throw new Exception("isolated recovery fixture with ADB and missing FFmpeg required");
            using var badHandler=new FixtureFfmpegDownload(archive,true);
            using var badTransport=new System.Net.Http.HttpClient(badHandler);
            bool rejected=false;
            try{await Dependencies.InstallAsync(root,null,CancellationToken.None,badTransport);}catch(IOException ex){rejected=ex.Message.Contains("SHA-256");}
            if(!rejected||badHandler.Requests!=1||!Dependencies.Needs(root,Dependencies.FfmpegFiles))
                throw new Exception("bad FFmpeg archive must be rejected");
            using var handler=new FixtureFfmpegDownload(archive);
            using var transport=new System.Net.Http.HttpClient(handler);
            await Dependencies.InstallAsync(root,null,CancellationToken.None,transport);
            await Dependencies.InstallAsync(root,null,CancellationToken.None,transport);
            if(handler.Requests!=1||Dependencies.Needs(root,Dependencies.FfmpegFiles))
                throw new Exception("recovery must install and subsequent run must not download");
            Console.WriteLine("PASS FFmpeg recovery URL, archive integrity rejection, exact DLL installation and zero network on retry");return;
        }
        if(args.Length>=3 && args[1]=="--deps"){
            string root=Path.GetFullPath(args[2]);
            if(!File.Exists(Path.Combine(root,".dependency-test")))throw new Exception("explicit isolated fixture required");
            var progress=new Progress<string>(s=>Console.WriteLine(s));
            await Dependencies.InstallAsync(root,progress,CancellationToken.None);
            await Dependencies.InstallAsync(root,progress,CancellationToken.None);
            if(Dependencies.Needs(root,Dependencies.AdbFiles)||Dependencies.Needs(root,Dependencies.FfmpegFiles))throw new Exception("dependency check");
            using var rejection=new System.Net.Http.HttpClient(new RejectDependencyDownload());
            await Dependencies.InstallAsync(root,progress,CancellationToken.None,rejection);
            var bad=Path.Combine(root,"corrupt-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(bad,"runtime"));
            foreach(var f in Dependencies.LocalFiles)File.Copy(Path.Combine(root,f),Path.Combine(bad,f));
            bool rejected=false;
            try{await Dependencies.InstallAsync(bad,null,CancellationToken.None,rejection);}catch(IOException ex){rejected=ex.Message.Contains("SHA-256");}
            if(!rejected||!Dependencies.Needs(bad,Dependencies.AdbFiles)||!Dependencies.Needs(bad,Dependencies.FfmpegFiles))throw new Exception("corruption must not install");
            Console.WriteLine("PASS first-run install, zero network on retry, corrupted archive rejection");return;
        }
        Console.WriteLine($"PASS migration: {SettingsMigrationChecks.Run()}");
        var a=new int[12];Native.flow_stats(a,12);
        if(args.Length<2){Console.WriteLine("OK");return;}
        if(args[1]=="--keys"){await Player.CheckInputs(args[2]);await Player.CheckTransition();Console.WriteLine("PASS video transition: touch, WASD, keys, mouse, focus loss, macro cancellation");return;}
        if(args[1]=="--wifi-host"&&args.Length==3){
            var endpoint=args[2];
            var wirelessSerial=await WifiConnection.Connect(endpoint);
            var wirelessDevice=(await Host.Discover()).Single(d=>d.State=="device"&&d.Serial==wirelessSerial&&d.IsWireless&&d.Model.Contains("Fold7"));
            var host=new Host{Offscreen=true};
            try{
                await host.StartAsync(wirelessDevice,new Settings{ScreenOff=false,Size=1920,Fps=60,Mbps=10,AutoLatency=true,PcAudio=false,GpuHeadroomOn=false});
                var sw=Stopwatch.StartNew();int frames=0,maxLink=0,received=0;bool ready=false;
                for(int i=0;i<30;i++){await Task.Delay(500);Native.flow_stats(a,12);if(a[0]==2&&a[4]>0){ready=true;frames=a[4];received=a[3];maxLink=Math.Max(maxLink,Native.flow_diag(2));Console.WriteLine($"WIRELESS stream {a[1]}x{a[2]} inputFrames={a[3]} outputFrames={a[4]} relativeLink={Native.flow_diag(2)}ms");}if(ready&&sw.ElapsedMilliseconds>8000&&frames>20)break;if(!host.Running)break;}
                if(!ready||frames<20||received<20)throw new Exception("wireless stream could not be verified");
                Console.WriteLine($"PASS Wi-Fi actual stream: {frames} presented frames, {received} received, maximum observed relative transport {maxLink}ms (not end-to-end)");
            }finally{await host.StopAsync();}
            return;
        }
        var ds=await Host.Discover();
        var device=ds.Single(x=>x.State=="device"&&x.Model.Contains("Fold7"));
        if(args[1]=="--ui"){
            var w=new MainWindow{Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false,ShowInTaskbar=false};
            await w.CheckUi();
            return;
        }
        if(args[1]=="--host"){
            var host=new Host{Offscreen=true};
            string status="";host.Updated+=(state,input,output,decode,heat,warn)=>status=$"{state} {input} {output} {decode} {heat}";
            try{
                await host.StartAsync(device,new Settings{ScreenOff=false,Size=1920});
                await Task.Delay(3000);Console.WriteLine(status);
                if(!host.Running)throw new Exception("start failed");
                host.TestWindow!.Width=980;await Task.Delay(1500);
                Native.flow_stats(a,12);Console.WriteLine("Native "+string.Join(" ",a));
                if(a[4]<1||a[6]!=1)throw new Exception("D3D11VA");
                host.TestWindow.Close();for(int i=0;i<120 && host.Running;i++)await Task.Delay(75);
                if(host.Running)throw new Exception("stop");
                Console.WriteLine(status);
                await host.StartAsync(device,new Settings{ScreenOff=false,Size=1280});
                await Task.Delay(2800);Native.flow_stats(a,12);
                Console.WriteLine(status);Console.WriteLine("Restart "+string.Join(" ",a));
                if(a[4]<1||a[6]!=1)throw new Exception("restart");
            } finally{await host.StopAsync();}
            return;
        }
        var opt=new Settings{ScreenOff=false,Size=int.Parse(args[1]),Fps=60,Software=args.Length>2&&args[2]=="cpu",Mapping=false};
        var player=new Player(opt){Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false,ShowInTaskbar=false};
        player.Show();
        try{
            await Task.Delay(400);
            if(player.SurfaceHandle==IntPtr.Zero)throw new Exception("HWND");
            var rt=Path.Combine(AppContext.BaseDirectory,"runtime");
            int rc=Native.flow_start(Path.Combine(rt,"adb.exe"),Path.Combine(rt,"scrcpy-server"),device.Serial,player.SurfaceHandle,opt.Size,opt.Fps,10,opt.Software?1:0,0,0);
            if(rc!=0)throw new Exception("start "+rc);
            var sw=Stopwatch.StartNew();
            int active=0;
            for(int i=0;i<40;i++){
                await Task.Delay(500);
                Native.flow_stats(a,a.Length);
                Console.WriteLine(sw.ElapsedMilliseconds+" "+string.Join(" ",a));
                if(a[0]<0)break;
                if(active==5){player.Width=1024;player.Height=650;}
                if(active==9){player.Width=1280;player.Height=760;}
                if(a[0]==2){player.UpdateFrame(a[1],a[2],"진단");if(++active>=18)break;}
            }
            if(a[4]==0||a[0]!=2)throw new Exception("No frames presented");
        }finally{await Task.Run(Native.flow_stop);player.Close();}
    }
#endif
}
