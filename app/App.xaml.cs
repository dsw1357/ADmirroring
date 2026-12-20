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
    static async Task Test(string[] args){
        if(args[0]=="--layout"){
            var w=new MainWindow{Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual,ShowActivated=false,ShowInTaskbar=false};
            w.IsolateTest();w.LayoutPreview=true;w.Show();await Task.Delay(1300);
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
        if(test.Length!=2||test[0].Model!="Galaxy Z Fold7"||test[1].State!="unauthorized")throw new Exception("ADB parsing");
        var t=Host.ParseThermal("Thermal Status: 3\nTemperature{mValue=41.2, mType=3, mName=SKIN, mStatus=2}");
        if(t.level!=3||!t.label.Contains("41.2"))throw new Exception("Thermal");
        GpuHeadroom.Check();Console.WriteLine("PASS GPU headroom (pure)"); AdaptivePolicy.Check(); if(Host.ParseBusy("92 100")!=92||Host.ParseBusy("101 100")!=-1||Host.ParseMaxFreq("1200000000 222000000")!=1200000000||Host.ParseMaxFreq("denied")!=0)throw new Exception("GPU sensor parser"); Console.WriteLine("PASS adaptive policy and sensor parsers");
        if(args.Length>=2&&args[1]=="--config"){
            var cfg=new Settings(); Console.WriteLine(Host.ImportQt(args[2],cfg));Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(cfg));return;
        }
        var a=new int[12];Native.flow_stats(a,12);
        if(args.Length<2){Console.WriteLine("OK");return;}
        if(args[1]=="--keys"){await Player.CheckInputs(args[2]);return;}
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
