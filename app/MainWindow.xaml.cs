using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Admirroring;

public partial class MainWindow : Window
{
    private enum Field { Size, Fps, Mbps }

    private const string Dash = "—";

    private readonly Settings settings;
    private readonly Host host = new();
    private readonly DispatcherTimer poll;
    private readonly Style? primaryStyle;

    // XAML 의 x:Name 은 검사 호환을 위해 GuardDelayBox 로 유지된 통합 '저지연 자동 조절' 체크박스다.
    private CheckBox AutoLatencyBox => GuardDelayBox;

    private Device[] devices = Array.Empty<Device>();
    private Device? activeDevice;
    private Task? pendingStart;
    private Task? pendingStop;

    private bool loading;
    private bool discovering; private string? dependencyProgress; private System.Threading.CancellationTokenSource? dependencySetup;
    private bool starting;
    private bool stopping;
    private bool importing;
    private bool closing;
    private bool allowClose;
    private bool lastRunning;
    private bool heatWarn;

    private string lastStatus = "";
    private string notice = "";
    private string? deviceError;

    public MainWindow()
    {
        InitializeComponent();

        try { settings = Settings.Load(); }
        catch { settings = new Settings(); }

        primaryStyle = ActionButton.Style;

        SizeBox.ItemsSource = new[] { 0, 640, 720, 1080, 1280, 1680, 1920, 2240 };
        FpsBox.ItemsSource = new[] { 0, 30, 45, 60, 90, 120 };
        MbpsBox.ItemsSource = Enumerable.Range(1, 50).ToArray();

        host.Updated += OnHostUpdated;

        poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        poll.Tick += (_, _) => { if (host.Running != lastRunning) UpdateState(); };

        Loaded += OnLoaded;
    }

    // ---------- 수명 주기 ----------

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        LoadFromSettings();
        UpdateState();
        poll.Start();
        await RefreshDevicesAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!allowClose && (host.Running || starting || stopping))
        {
            e.Cancel = true;
            if (!closing)
            {
                closing = true;
                UpdateState();
                _ = ShutdownAsync();
            }
            return;
        }

        dependencySetup?.Cancel(); poll.Stop();
        host.Updated -= OnHostUpdated;
        Persist();
        base.OnClosing(e);
    }

    private async Task ShutdownAsync()
    {
        try
        {
            if (pendingStart is { } start)
            {
                try { await start; } catch { /* 시작 실패는 종료 흐름에서 무시 */ }
            }
            if (pendingStop is { } stop)
                await stop;
            else if (host.Running)
                await host.StopAsync();
        }
        catch
        {
            // 종료 중 오류는 표시할 곳이 없으므로 창을 닫는 것을 우선한다.
        }
        allowClose = true;
        Close();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F5 && RefreshButton.IsEnabled)
        {
            e.Handled = true;
            _ = RefreshDevicesAsync();
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && ActionButton.IsEnabled)
        {
            e.Handled = true;
            _ = ToggleAsync();
        }
        base.OnPreviewKeyDown(e);
    }

    // ---------- 설정 <-> 화면 ----------

    private void LoadFromSettings()
    {
        loading = true;
        MappingBox.IsChecked = settings.Mapping;
        SoftwareBox.IsChecked = settings.Software;
        ScreenOffBox.IsChecked = settings.ScreenOff;
        TopmostBox.IsChecked = settings.Topmost;
        StatsBox.IsChecked = settings.ShowStats;
        PcAudioBox.IsChecked = settings.PcAudio;
        AutoLatencyBox.IsChecked = settings.AutoLatency;
        LatestFrameBox.IsChecked = settings.LatestFrame;
        ShowKeysBox.IsChecked = settings.ShowKeys;
        GpuHeadroomBox.IsChecked = settings.GpuHeadroomOn;
        SizeBox.Text = settings.Size.ToString(CultureInfo.InvariantCulture);
        FpsBox.Text = settings.Fps.ToString(CultureInfo.InvariantCulture);
        MbpsBox.Text = settings.Mbps.ToString(CultureInfo.InvariantCulture);
        loading = false;
        SyncPreset();
    }

    private void Persist()
    {
#if CHECKS
        if(host.Offscreen) return;
#endif
        try { settings.Save(); }
        catch (Exception ex) { notice = "설정을 저장하지 못했어요: " + ex.Message; }
    }

    private void Option_Click(object sender, RoutedEventArgs e)
    {
        if (loading) return;
        bool mappingOn = MappingBox.IsChecked == true;
        // 키 매핑을 새로 켜면 키 위치 표시도 기본으로 켠다.
        if (ReferenceEquals(sender, MappingBox) && mappingOn && !settings.Mapping)
            ShowKeysBox.IsChecked = true;
        settings.Mapping = mappingOn;
        settings.ShowKeys = ShowKeysBox.IsChecked == true;
        settings.PcAudio = PcAudioBox.IsChecked == true;
        settings.AutoLatency = AutoLatencyBox.IsChecked == true;
        settings.LatestFrame = LatestFrameBox.IsChecked == true;
        settings.Software = SoftwareBox.IsChecked == true;
        settings.ScreenOff = ScreenOffBox.IsChecked == true;
        settings.Topmost = TopmostBox.IsChecked == true;
        settings.ShowStats = StatsBox.IsChecked == true;
        CommitGpu();
        Persist();
        UpdateState();
    }

    // GPU 여유 확보 모드: 켜기/끄기만 저장한다(대상 게임은 실행 중 전면 앱에서 자동 감지).
    private void CommitGpu() => settings.GpuHeadroomOn = GpuHeadroomBox.IsChecked == true;

    private ComboBox BoxOf(Field field) => field switch
    {
        Field.Size => SizeBox,
        Field.Fps => FpsBox,
        _ => MbpsBox,
    };

    private Field FieldOf(ComboBox box) =>
        ReferenceEquals(box, SizeBox) ? Field.Size : ReferenceEquals(box, FpsBox) ? Field.Fps : Field.Mbps;

    private int CurrentValue(Field field) => field switch
    {
        Field.Size => settings.Size,
        Field.Fps => settings.Fps,
        _ => settings.Mbps,
    };

    private void ShowValue(Field field, int value)
    {
        loading = true;
        BoxOf(field).Text = value.ToString(CultureInfo.InvariantCulture);
        loading = false;
    }

    private bool TryCommit(Field field, string? text)
    {
        bool ok = int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value);
        string message = "";
        switch (field)
        {
            case Field.Size:
                ok = ok && (value == 0 || (value >= 240 && value <= 4320));
                message = "영상 크기는 0(원본) 또는 240~4320 사이 숫자로 입력해 주세요.";
                break;
            case Field.Fps:
                ok = ok && value <= 240;
                message = "프레임은 0~240 사이 숫자로 입력해 주세요.";
                break;
            default:
                ok = ok && value >= 1 && value <= 50;
                message = "전송량은 1~50 사이 숫자로 입력해 주세요.";
                break;
        }

        if (!ok)
        {
            ShowValue(field, CurrentValue(field));
            SetFieldNote(message);
            return false;
        }

        switch (field)
        {
            case Field.Size: settings.Size = value; break;
            case Field.Fps: settings.Fps = value; break;
            default: settings.Mbps = value; break;
        }
        ShowValue(field, value);
        SetFieldNote("");
        Persist();
        SyncPreset();
        UpdateState();
        return true;
    }

    private void SetFieldNote(string text)
    {
        FieldNote.Text = text;
        FieldNote.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnComboSelection(Field field, SelectionChangedEventArgs e)
    {
        if (loading) return;
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is int value)
            TryCommit(field, value.ToString(CultureInfo.InvariantCulture));
    }

    private void Size_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnComboSelection(Field.Size, e);
    private void Fps_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnComboSelection(Field.Fps, e);
    private void Mbps_SelectionChanged(object sender, SelectionChangedEventArgs e) => OnComboSelection(Field.Mbps, e);

    private void Combo_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (loading || sender is not ComboBox box || !box.IsEnabled || box.IsKeyboardFocusWithin) return;
        TryCommit(FieldOf(box), box.Text);
    }

    private void Combo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ComboBox box && !loading)
            TryCommit(FieldOf(box), box.Text);
    }

    private bool CommitAllFields()
    {
        bool ok = true;
        foreach (var field in new[] { Field.Size, Field.Fps, Field.Mbps })
            ok &= TryCommit(field, BoxOf(field).Text);
        CommitGpu();
        return ok;
    }

    // ---------- 프리셋 ----------

    private static (int Size, int Fps, int Mbps) ParsePreset(ListBoxItem item)
    {
        var p = ((string)item.Tag).Split(',');
        return (int.Parse(p[0], CultureInfo.InvariantCulture),
                int.Parse(p[1], CultureInfo.InvariantCulture),
                int.Parse(p[2], CultureInfo.InvariantCulture));
    }

    private void SyncPreset()
    {
        ListBoxItem? match = PresetList.Items.OfType<ListBoxItem>().FirstOrDefault(i =>
        {
            var p = ParsePreset(i);
            return p.Size == settings.Size && p.Fps == settings.Fps && p.Mbps == settings.Mbps;
        });
        bool previous = loading;
        loading = true;
        PresetList.SelectedItem = match;
        loading = previous;
    }

    private void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || PresetList.SelectedItem is not ListBoxItem item) return;
        var p = ParsePreset(item);
        settings.Size = p.Size;
        settings.Fps = p.Fps;
        settings.Mbps = p.Mbps;
        ShowValue(Field.Size, p.Size);
        ShowValue(Field.Fps, p.Fps);
        ShowValue(Field.Mbps, p.Mbps);
        SetFieldNote("");
        Persist();
        UpdateState();
    }

    private void Preset_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 목록이 마우스 휠을 가로채 본문 스크롤이 멈추지 않게 넘겨 준다.
        BodyScroll.ScrollToVerticalOffset(BodyScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private static string Describe(Settings s) =>
        $"{(s.Size == 0 ? "원본 크기" : s.Size.ToString(CultureInfo.InvariantCulture) + "px")} · " +
        $"{(s.Fps == 0 ? "프레임 제한 없음" : s.Fps.ToString(CultureInfo.InvariantCulture) + "fps")} · " +
        $"{s.Mbps}Mbps";

    // ---------- 기기 ----------

    private void About_Click(object sender,RoutedEventArgs e) =>
        MessageBox.Show(this,"admirroring 0.2.1\nApache-2.0 · Windows USB / Wi-Fi Android mirroring\n이 앱은 Genymobile scrcpy 3.3.3의 수정된 서버를 사용합니다.\nThis software dynamically uses FFmpeg libraries from the FFmpeg project under LGPL-3.0-or-later (configured with --enable-version3). FFmpeg shared libraries are bundled; corresponding source is available from the v0.2.1 release. Android Platform-Tools are downloaded and verified on first use. See LICENSE, THIRD_PARTY_NOTICES.md and licenses/.", "About admirroring", MessageBoxButton.OK, MessageBoxImage.Information);

    private async Task RefreshDevicesAsync(string? preferredSerial = null)
    {
        if (discovering || host.Running || starting || stopping || closing) return;
#if CHECKS
        if(LayoutPreview){devices=new[]{new Device("example-device","Android (example)","device")};DeviceBox.ItemsSource=devices;DeviceBox.SelectedIndex=0;UpdateState();return;}
#endif
        var root=AppContext.BaseDirectory;
        if(Dependencies.Needs(root,Dependencies.LocalFiles)){
            devices=Array.Empty<Device>();DeviceBox.ItemsSource=devices;
            deviceError="앱 자체 필수 파일이 빠졌습니다. GitHub ZIP 전체를 다시 압축 해제하세요.";UpdateState();return;
        }
        string? previous = preferredSerial ?? (DeviceBox.SelectedItem as Device)?.Serial;
        discovering = true;
        deviceError = null;
        notice = "";
        UpdateState();

        if(Dependencies.Needs(root,Dependencies.AdbFiles)||Dependencies.Needs(root,Dependencies.FfmpegFiles)){
            try{
                if(Dependencies.Needs(root,Dependencies.AdbFiles)&&!ConfirmPlatformTools()){
                    deviceError="설치가 취소되었습니다. 새로 고침으로 다시 시작할 수 있어요.";return;
                }
                using var cts=new System.Threading.CancellationTokenSource();
                dependencySetup=cts;
                dependencyProgress="필수 구성요소 준비 중…";UpdateState();
                await Task.Run(()=>Dependencies.InstallAsync(root,new Progress<string>(msg=>Dispatcher.InvokeAsync(()=>{if(!closing&&dependencySetup==cts){dependencyProgress=msg;UpdateState();}})),cts.Token));
            }catch(Exception ex){
                deviceError="필수 구성요소 설치에 실패했습니다. 인터넷 연결과 압축 해제 폴더 권한을 확인하고 새로 고침을 눌러 주세요. "+ex.Message;return;
            }finally{
                dependencySetup=null;dependencyProgress=null;discovering=false;if(!closing)UpdateState();
            }
            if(closing||!IsLoaded)return;
            discovering=true;UpdateState();
        }

        Device[] found;
        try
        {
            found = await Host.Discover() ?? Array.Empty<Device>();
        }
        catch (Exception ex)
        {
            found = Array.Empty<Device>();
            deviceError = ex.Message;
        }

        discovering = false;
        devices = found;
        DeviceBox.ItemsSource = found;
        DeviceBox.SelectedItem =
            found.FirstOrDefault(d => d.Serial == previous && d.State == "device")
            ?? found.FirstOrDefault(d => d.State == "device")
            ?? found.FirstOrDefault(d => d.Serial == previous)
            ?? found.FirstOrDefault();
        UpdateState();
    }

    private bool ConfirmPlatformTools()
    {
        var dlg=new Window{Title="최초 실행: Android 구성요소",Owner=this,WindowStartupLocation=WindowStartupLocation.CenterOwner,SizeToContent=SizeToContent.Height,Width=520,ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false,Background=new SolidColorBrush(Color.FromRgb(25,29,38)),Foreground=Brushes.White};
        var panel=new StackPanel{Margin=new Thickness(24)};
        var instructions=new TextBlock{Text="첫 실행에 필요한 ADB를 공식 Google 배포처에서 내려받아 SHA-256을 검증하고 앱 폴더에 설치합니다. FFmpeg 공유 라이브러리는 배포 ZIP에 포함됩니다. Android SDK 라이선스 약관을 읽고 동의해야 ADB 다운로드를 시작할 수 있습니다. 별도 관리자 권한이나 PowerShell 설정은 필요하지 않습니다.",TextWrapping=TextWrapping.Wrap,FontSize=14,Margin=new Thickness(0,0,0,12)};
        var link=new TextBlock{Margin=new Thickness(0,0,0,16)};
        var h=new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Android SDK 다운로드 및 라이선스 약관 보기")){NavigateUri=new Uri(Dependencies.AndroidTerms),Foreground=Brushes.LightSkyBlue};
        h.RequestNavigate+=(_,e)=>{try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri){UseShellExecute=true});}catch{MessageBox.Show(dlg,Dependencies.AndroidTerms);}};
        link.Inlines.Add(h);var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        var cancel=new Button{Content="취소",IsCancel=true,Padding=new Thickness(16,7,16,7),Margin=new Thickness(0,0,8,0)};
        var agree=new Button{Content="약관에 동의하고 설치",Padding=new Thickness(16,7,16,7)};agree.Click+=(_,_)=>dlg.DialogResult=true;
        buttons.Children.Add(cancel);buttons.Children.Add(agree);panel.Children.Add(instructions);panel.Children.Add(link);panel.Children.Add(buttons);dlg.Content=panel;
        return dlg.ShowDialog()==true;
    }

    private async void Wifi_Click(object sender,RoutedEventArgs e)
    {
        if(discovering||host.Running||starting||stopping||closing)return;
        var dlg=new WifiDialog(this,settings.WifiLastEndpoint);
        dlg.ShowDialog();
        settings.WifiLastEndpoint=dlg.LastEndpoint;Persist();
        await RefreshDevicesAsync(dlg.ConnectedSerial);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshDevicesAsync();

    private void DeviceBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateState();

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        bool show = HelpPanel.Visibility != Visibility.Visible;
        HelpPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HelpButton.Content = show ? "USB 디버깅 도움말 닫기" : "USB 디버깅 도움말";
    }

    private void AdvancedToggle_Click(object sender, RoutedEventArgs e) => SetAdvancedOpen(AdvancedPanel.Visibility != Visibility.Visible);

    private void SetAdvancedOpen(bool open)
    {
        AdvancedPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) Dispatcher.BeginInvoke(new Action(()=> BodyScroll.ScrollToEnd()), DispatcherPriority.Loaded);
        AdvancedToggle.Content = open ? "고급 설정 접기" : "고급 설정 펼치기";
    }

    // ---------- 시작 / 중지 ----------

    private void Action_Click(object sender, RoutedEventArgs e) => _ = ToggleAsync();

    private async Task ToggleAsync()
    {
        if (starting || stopping || closing || importing) return;
        notice = "";

        if (host.Running)
        {
            stopping = true;
            UpdateState();
            try
            {
                pendingStop = host.StopAsync();
                await pendingStop;
            }
            catch (Exception ex)
            {
                notice = "중지하는 중 문제가 생겼어요: " + ex.Message;
            }
            finally
            {
                pendingStop = null;
                stopping = false;
            }
            UpdateState();
            return;
        }

        if (DeviceBox.SelectedItem is not Device device || device.State != "device") return;

        if (!CommitAllFields())
        {
            SetAdvancedOpen(true);
            notice = FieldNote.Text;
            UpdateState();
            return;
        }

        Persist();
        lastStatus = "";
        heatWarn = false;
        ResetMetrics();
        activeDevice = device;
        starting = true;
        UpdateState();

        try
        {
            pendingStart = host.StartAsync(device, settings);
            await pendingStart;
        }
        catch (Exception ex)
        {
            notice = "시작하지 못했어요: " + ex.Message;
        }
        finally
        {
            pendingStart = null;
            starting = false;
        }
        UpdateState();
    }

    private void EditKeys_Click(object sender, RoutedEventArgs e)
    {
        try { host.EditKeys(); }
        catch (Exception ex)
        {
            notice = "키 편집기를 열지 못했어요: " + ex.Message;
            UpdateState();
        }
    }

    // ---------- Qt 설정 가져오기 ----------

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "config.ini와 userdata.ini가 들어 있는 QtScrcpy 폴더를 선택하세요",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;

        string folder = dialog.FolderName;
        importing = true;
        UpdateState();
        try
        {
            string summary = await Task.Run(() => Host.ImportQt(folder, settings));
            LoadFromSettings();
            SetFieldNote("");
            Persist();
            ImportResult.Text = summary;
        }
        catch (Exception ex)
        {
            ImportResult.Text = "가져오지 못했어요: " + ex.Message;
        }
        finally
        {
            importing = false;
        }
        ImportResult.Visibility = string.IsNullOrWhiteSpace(ImportResult.Text) ? Visibility.Collapsed : Visibility.Visible;
        UpdateState();
    }

    // ---------- 실시간 상태 ----------

    private void ResetMetrics()
    {
        InputValue.Text = Dash;
        PresentValue.Text = Dash;
        DecodeValue.Text = Dash;
        HeatValue.Text = Dash;
        HeatValue.ClearValue(TextBlock.ForegroundProperty);
    }

    private static string OrDash(string? text) => string.IsNullOrWhiteSpace(text) ? Dash : text;

    private void OnHostUpdated(string status, string input, string present, string decode, string heat, bool thermalWarning)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => OnHostUpdated(status, input, present, decode, heat, thermalWarning));
            return;
        }

        bool live = host.Running || starting;
        lastStatus = status ?? "";
        heatWarn = live && thermalWarning;

        InputValue.Text = live ? OrDash(input) : Dash;
        PresentValue.Text = live ? OrDash(present) : Dash;
        DecodeValue.Text = live ? OrDash(decode) : Dash;
        HeatValue.Text = live ? OrDash(heat) : Dash;
        if (heatWarn) HeatValue.Foreground = (Brush)FindResource("AdmirroringAmber");
        else HeatValue.ClearValue(TextBlock.ForegroundProperty);

        UpdateState();
    }

    private void UpdateState()
    {
        bool running = host.Running;
        if (lastRunning && !running)
        {
            // 플레이어에서 바뀐 값을 메인 화면에 다시 맞춘다.
            MappingBox.IsChecked = settings.Mapping;
            ShowKeysBox.IsChecked = settings.ShowKeys;
        }
        lastRunning = running;
        if (!running && !starting) heatWarn = false;

        bool busy = starting || stopping || closing;
        bool locked = running || busy || importing;
        Device? device = DeviceBox.SelectedItem as Device;
        bool ready = device is { State: "device" };

        // 편집 가능 영역은 대기 상태에서만 열어 둔다.
        ControlOptions.IsEnabled = !locked;
        PlayOptions.IsEnabled = !locked;
        ImportPanel.IsEnabled = !locked;
        PresetList.IsEnabled = !locked;
        AdvancedPanel.IsEnabled = !locked;
        DeviceBox.IsEnabled = !locked && !discovering && devices.Length > 0;
        RefreshButton.IsEnabled = !locked && !discovering;
        WifiButton.IsEnabled = !locked && !discovering && !Dependencies.Needs(AppContext.BaseDirectory,Dependencies.AdbFiles);
        EditKeysButton.IsEnabled = running && !busy;
        EditKeysHint.Text = running
            ? "플레이어에서 키를 누르고 터치 위치를 찍으세요."
            : "미러링을 시작하면 편집할 수 있어요.";

        // 머리말 상태
        string chip;
        Brush dot;
        if (closing || stopping) { chip = "종료하는 중…"; dot = (Brush)FindResource("AdmirroringMuted"); }
        else if (starting) { chip = "연결하는 중…"; dot = (Brush)FindResource("AdmirroringMint"); }
        else if (running)
        {
            chip = heatWarn ? "미러링 중 · 발열 주의" : "미러링 중";
            dot = (Brush)FindResource(heatWarn ? "AdmirroringAmber" : "AdmirroringMint");
        }
        else { chip = ready ? "연결 준비 완료" : "기기 대기 중"; dot = (Brush)FindResource(ready ? "AdmirroringMint" : "AdmirroringMuted"); }
        StateChip.Text = chip;
        StateDot.Fill = dot;

        // 성능 패널
        if (running || starting)
            StatusText.Text = string.IsNullOrWhiteSpace(lastStatus) ? "연결하는 중…" : lastStatus;
        else
            StatusText.Text = string.IsNullOrWhiteSpace(lastStatus) ? ready ? "미러링 대기 중" : "연결 안 됨" : lastStatus;

        if (heatWarn)
        {
            HeatNote.Text = settings.AutoLatency
                ? "폰이 뜨거워 성능을 제한하고 있어요. 저지연 자동 조절이 연결을 유지한 채 영상 크기·FPS·전송량을 필요한 만큼 낮춰요."
                : "폰이 뜨거워 성능을 제한하고 있어요. 케이스를 벗기거나 화질을 낮추고, ‘저지연 자동 조절’을 켜 보세요.";
            HeatNote.Visibility = Visibility.Visible;
        }
        else
        {
            HeatNote.Visibility = Visibility.Collapsed;
        }

        PresetNote.Text = "현재 설정   " + Describe(settings);
        DeviceNote.Text = BuildDeviceNote(device);
        DeviceNote.Visibility = DeviceNote.Text.Length==0 ? Visibility.Collapsed : Visibility.Visible;

        // 하단 실행 영역
        string footer;
        if (notice.Length > 0) footer = notice;
        else if (closing) footer = "플레이어를 정리하고 종료하는 중입니다…";
        else if (running || starting) footer = $"{activeDevice}  ·  {(activeDevice?.IsWireless==true&&settings.AutoLatency?WifiPolicy.InitialMbps(settings.Mbps):settings.Mbps)} Mbps";
        else if (dependencyProgress is not null) footer = dependencyProgress;
        else if (discovering) footer = "연결된 기기를 찾는 중입니다…";
        else if (!ready) footer = "시작하려면 사용할 수 있는 기기를 먼저 선택해 주세요.";
        else footer = $"{device} · {Describe(settings)}"+(device?.IsWireless==true&&settings.AutoLatency?" · Wi-Fi 저지연 (선택값 이하, 최대 1280/60fps/6Mbps)":"");
        FooterText.Text = footer;

        if (closing)
        {
            SetAction("종료하는 중…", false, false);
        }
        else if (stopping)
        {
            SetAction("중지하는 중…", false, false);
        }
        else if (starting)
        {
            SetAction("연결하는 중…", true, false);
        }
        else if (running)
        {
            SetAction("중지", false, true);
        }
        else
        {
            SetAction("미러링 시작", true, ready && !discovering && !importing);
        }
        ActionButton.ToolTip = running
            ? "플레이어를 닫고 연결을 끝냅니다. (Ctrl+Enter)"
            : ActionButton.IsEnabled
                ? "선택한 기기로 게임 화면을 시작합니다. (Ctrl+Enter)"
                : footer;
    }

    private void SetAction(string text, bool primary, bool enabled)
    {
        ActionButton.Content = text;
        if (primary) ActionButton.Style = primaryStyle;
        else ActionButton.ClearValue(StyleProperty);
        ActionButton.IsEnabled = enabled;
    }

    private string BuildDeviceNote(Device? device)
    {
        if (dependencyProgress is not null) return dependencyProgress;
        if (discovering) return "연결된 기기를 찾는 중입니다…";
        if (deviceError is not null) return "기기를 찾지 못했어요. " + deviceError;
        if (devices.Length == 0)
            return "기기가 없어요. USB 디버깅을 확인하거나 Wi-Fi 연결 메뉴를 사용하세요.";
        if (device is null) return "사용할 기기를 선택해 주세요.";

        return device.State switch
        {
            "device" => device.IsWireless && settings.AutoLatency ? "Wi-Fi 저지연 프로필 적용 예정 · 선택한 값이 상한이며 USB 설정은 유지됩니다." : "",
            "unauthorized" => "폰 화면의 ‘USB 디버깅을 허용하시겠습니까?’ 창에서 ‘허용’을 누른 뒤 새로 고침해 주세요.",
            "offline" => "기기가 오프라인이에요. USB 케이블 또는 Wi-Fi 연결을 확인한 뒤 새로 고침해 주세요.",
            _ => $"기기 상태가 ‘{device.State}’이라 사용할 수 없어요. 케이블을 다시 꽂고 새로 고침해 주세요.",
        };
    }
}
