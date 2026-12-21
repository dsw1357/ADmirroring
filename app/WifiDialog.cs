using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Admirroring;
internal sealed class WifiDialog : Window {
    readonly TextBox pairAddress=new(){MinWidth=300};
    readonly PasswordBox code=new(){MaxLength=6,MinWidth=120};
    readonly TextBox connectAddress=new(){MinWidth=300};
    readonly ComboBox services=new(){MinHeight=30};
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Foreground=Brushes.LightSkyBlue,MinHeight=38};
    readonly StackPanel body=new(){Margin=new Thickness(22)};
    readonly Button pair=new(){Content="페어링",Padding=new Thickness(12,6,12,6)};
    readonly Button search=new(){Content="네트워크 기기 검색",Padding=new Thickness(12,6,12,6)};
    readonly Button connect=new(){Content="연결 / 재연결",Padding=new Thickness(12,6,12,6)};
    readonly Button disconnect=new(){Content="이 주소 연결 해제",Padding=new Thickness(12,6,12,6)};
    bool busy;
    internal string? ConnectedSerial{get;private set;}
    internal string LastEndpoint{get;private set;}
    // 호환용: 이 창에는 더 이상 Wi-Fi 저지연 체크박스가 없다. 받은 값을 그대로 돌려줄 뿐이며, Settings.AutoLatency 를 바꾸는 데 쓰면 안 된다.
    readonly bool legacyLowLatency;
    internal bool LowLatency=>legacyLowLatency;
    internal WifiDialog(Window owner,string last,bool lowLatency=true){
        legacyLowLatency=lowLatency;
        Owner=owner;Title="admirroring · Wi-Fi 연결";Width=530;SizeToContent=SizeToContent.Height;MaxHeight=760;ResizeMode=ResizeMode.NoResize;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        Background=new SolidColorBrush(Color.FromRgb(25,29,38));Foreground=Brushes.White;FontFamily=new FontFamily("Malgun Gothic");FontSize=13;
        body.Background=Background;code.Background=new SolidColorBrush(Color.FromRgb(20,24,32));code.Foreground=Brushes.White;code.CaretBrush=Brushes.White;code.BorderBrush=new SolidColorBrush(Color.FromRgb(68,81,99));
        System.Windows.Automation.AutomationProperties.SetName(pairAddress,"페어링 IP 주소 및 포트");System.Windows.Automation.AutomationProperties.SetName(code,"6자리 페어링 코드");System.Windows.Automation.AutomationProperties.SetName(connectAddress,"연결 IP 주소 및 포트");System.Windows.Automation.AutomationProperties.SetName(services,"검색된 Wi-Fi 기기");
        LastEndpoint=WifiConnection.TryEndpoint(last,out var ep)?ep:"";connectAddress.Text=LastEndpoint;
        AddText("Android 11+ · 동일한 신뢰할 수 있는 로컬 Wi-Fi/LAN",18,true);
        AddText("휴대폰 개발자 옵션에서 무선 디버깅을 켭니다. '페어링 코드로 기기 페어링' 화면의 IP:포트와 6자리 코드를 입력하세요. USB 케이블 없이 인증할 수 있습니다.");
        AddText("1. 최초 페어링",15,true);AddText("페어링용 IP:포트 (예: 192.168.1.20:37123)");body.Children.Add(pairAddress);
        AddText("6자리 코드 (저장하지 않음)");var row=new StackPanel{Orientation=Orientation.Horizontal};row.Children.Add(code);pair.Margin=new Thickness(8,0,0,0);row.Children.Add(pair);body.Children.Add(row);
        AddText("2. 미러링 연결",15,true);AddText("검색으로 기기를 선택하거나 무선 디버깅 기본 화면의 연결용 IP:포트를 입력하세요. 페어링 포트와 서로 다릅니다.");
        body.Children.Add(search);services.Margin=new Thickness(0,6,0,0);body.Children.Add(services);connectAddress.Margin=new Thickness(0,8,0,0);body.Children.Add(connectAddress);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(0,8,0,0)};actions.Children.Add(connect);disconnect.Margin=new Thickness(8,0,0,0);actions.Children.Add(disconnect);body.Children.Add(actions);
        AddText("Wi-Fi 저지연 설정은 메인 화면의 ‘저지연 자동 조절’에서 함께 관리돼요. 이 창에서 연결해도 USB 설정은 바뀌지 않습니다.");
        body.Children.Add(status);var close=new Button{Content="닫기",HorizontalAlignment=HorizontalAlignment.Right,Padding=new Thickness(18,6,18,6),IsCancel=true};body.Children.Add(close);
        Content=new ScrollViewer{Content=body,Background=Background,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        pair.Click+=async(_,_)=>await Busy(async()=>{string secret=code.Password;code.Clear();await WifiConnection.Pair(pairAddress.Text,secret);status.Text="페어링 성공. 연결용 주소를 검색하거나 입력하세요.";var found=await WifiConnection.Discover();services.ItemsSource=found;if(WifiConnection.TryEndpoint(pairAddress.Text,out var paired)){var match=found.FirstOrDefault(f=>f.Endpoint.Split(':')[0]==paired.Split(':')[0]);if(match!=null)services.SelectedItem=match;}});
        search.Click+=async(_,_)=>await Busy(async()=>{var found=await WifiConnection.Discover();services.ItemsSource=found;status.Text=found.Length>0?$"{found.Length}개 연결 서비스 검색됨. 사용할 기기를 선택하세요.":"mDNS 검색 결과 없음. 휴대폰의 연결용 IP:포트를 직접 입력하세요.";});
        services.SelectionChanged+=(_,_)=>{if(services.SelectedItem is WifiService s)connectAddress.Text=s.Endpoint;};
        connect.Click+=async(_,_)=>await Busy(async()=>{if(!WifiConnection.TryEndpoint(connectAddress.Text,out var endpoint))throw new ArgumentException("연결용 IP:포트를 확인하세요.");ConnectedSerial=await WifiConnection.Connect(endpoint,services.SelectedItem as WifiService);LastEndpoint=endpoint;status.Text="기기 인증 및 연결 확인 완료";});
        disconnect.Click+=async(_,_)=>await Busy(async()=>{await WifiConnection.Disconnect(connectAddress.Text);ConnectedSerial=null;status.Text="입력한 주소의 ADB 연결 해제를 요청했습니다.";});
        Closing+=(_,e)=>{if(busy)e.Cancel=true;else code.Clear();};
    }
    void AddText(string text,double size=13,bool bold=false)=>body.Children.Add(new TextBlock{Text=text,FontSize=size,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,bold?12:5,0,6)});
    async Task Busy(Func<Task> f){
        if(busy)return;busy=true;body.IsEnabled=false;status.Text="ADB 처리 중…";
        try{await f();}catch(Exception ex){status.Text=ex.Message;}finally{busy=false;body.IsEnabled=true;}
        if(ConnectedSerial!=null&&status.Text.StartsWith("기기 인증 및 연결 확인 완료",StringComparison.Ordinal))DialogResult=true;
    }
}
