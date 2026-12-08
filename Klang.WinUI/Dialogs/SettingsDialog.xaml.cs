using System;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Klang_WinUI.Services;

namespace Klang_WinUI.Dialogs;

public sealed partial class SettingsDialog : ContentDialog
{
    public event Action<string>? BackdropChanged;
    public event Action<string>? ThemeChanged;
    public event Action<int>? LyricFontSizeChanged;
    /// <summary>曲库内容被设置页改变（重新扫描 / 清空）。</summary>
    public event Action? LibraryChanged;

    private bool _loading = true;
    private bool _clearArmed;

    private static AppState State => StateService.Instance.State;

    public SettingsDialog()
    {
        InitializeComponent();

        // 语言：跟随系统 + Languages 文件夹里的每一门
        LanguageComboBox.Items.Add(new ComboBoxItem { Content = L.T("跟随系统"), Tag = "auto" });
        foreach (var lang in L.Available())
            LanguageComboBox.Items.Add(new ComboBoxItem { Content = lang.Name, Tag = lang.Code });
        SelectByTag(LanguageComboBox, State.Language, "auto");

        SelectByTag(ThemeComboBox, State.Theme, "system");
        SelectByTag(BackdropComboBox, State.BackdropMaterial, "mica");
        SelectByTag(LatencyComboBox, State.WasapiLatencyMs.ToString(), "50");
        SelectByTag(AutoMixComboBox, State.AutoMix, "roam");
        SelectByTag(AutoMixLengthComboBox, State.AutoMixLength, "normal");
        // 输出设备列表
        DeviceComboBox.Items.Add(new ComboBoxItem { Content = L.T("系统默认"), Tag = "default" });
        foreach (var d in AudioEngineService.GetOutputDevices())
            DeviceComboBox.Items.Add(new ComboBoxItem { Content = d.Name, Tag = d.Id });
        SelectByTag(DeviceComboBox, State.SelectedDeviceId, "default");
        ReplayGainSwitch.IsOn = State.ReplayGainEnabled;
        ExclusiveSwitch.IsOn = State.WasapiExclusive;
        BypassSwitch.IsOn = State.BypassDsp;
        LyricZoomSwitch.IsOn = State.LyricZoomEmphasis;
        LyricBlurSwitch.IsOn = State.LyricDepthBlur;
        WaveformSwitch.IsOn = State.WaveformSeekBar;
        VinylDiscSwitch.IsOn = State.ShowVinylDisc;
        AmbientTodSwitch.IsOn = State.AmbientTimeOfDay;
        AmbientWeatherSwitch.IsOn = State.AmbientWeather;
        WeatherPanel.Visibility = State.AmbientWeather ? Visibility.Visible : Visibility.Collapsed;
        CityBox.Text = State.WeatherCity;
        UpdateWeatherStatus();
        WeatherService.Instance.Updated += OnWeatherUpdated;
        Closed += (s, e) => WeatherService.Instance.Updated -= OnWeatherUpdated;
        LyricWordMotionSwitch.IsOn = State.LyricWordMotion;
        SelectByTag(LyricFrameRateBox, State.LyricFrameRate.ToString(), "0");
        AutoMetaSwitch.IsOn = State.AutoFetchMetadata;
        DynamicCoverSwitch.IsOn = State.DynamicCover;
        SelectByTag(CloseActionBox, State.CloseAction, "ask");
        AutoCheckUpdateSwitch.IsOn = State.AutoCheckUpdate;
        SelectByTag(CacheLimitBox, State.NeteaseCacheLimitMb.ToString(), "2048");
        RefreshCacheInfo();

        // 睡眠定时：显示剩余时间
        var sleepEnd = AudioEngineService.Instance.SleepTimerEnd;
        if (sleepEnd.HasValue)
        {
            int remain = (int)Math.Ceiling((sleepEnd.Value - DateTime.UtcNow).TotalMinutes);
            SleepStatusText.Text = L.F("约 {0} 分钟后暂停播放", Math.Max(1, remain));
            SleepComboBox.SelectedIndex = -1;
        }
        else
        {
            SleepComboBox.SelectedIndex = 0;
        }

        LyricSizeSlider.Value = Math.Clamp(State.LyricFontSize, 14, 40);
        LyricSizeText.Text = ((int)LyricSizeSlider.Value).ToString();
        StatePathText.Text = L.T("配置文件：") + Path.Combine(
            StateService.ResolveDataDirectory(), "player_state.json");
        RebuildFolderList();
        AppVersionText.Text = L.F("版本 {0}（WinUI 3）", UpdateService.CurrentVersionText);

        for (int ms = HorizonSession.ZeroSpeedPauseStepMs; ms <= HorizonSession.MaxZeroSpeedPauseMs; ms += HorizonSession.ZeroSpeedPauseStepMs)
            HorizonZeroSpeedDelay.Items.Add(new ComboBoxItem { Content = L.F("{0:0.0} 秒", ms / 1000d), Tag = ms });
        for (int seconds = 1; seconds <= HorizonTrackAnnouncement.MaxSeconds; seconds++)
            HorizonDuration.Items.Add(new ComboBoxItem { Content = L.F("{0} 秒", seconds), Tag = seconds });
        HorizonDuration.Items.Add(new ComboBoxItem { Content = L.T("持续显示"), Tag = HorizonTrackAnnouncement.Continuous });
        LoadHorizonSettings();
        var statusTimer = DispatcherQueue.CreateTimer();
        statusTimer.Interval = TimeSpan.FromMilliseconds(400);
        statusTimer.Tick += (_, _) =>
        {
            if (PageHorizon.Visibility == Visibility.Visible) RefreshHorizon();
        };
        Opened += (_, _) => { RefreshHorizon(); statusTimer.Start(); };
        Closed += (_, _) => statusTimer.Stop();
        _loading = false;

        UpdateSaveFolderText();
        RefreshDataInfo();

        L.Apply(this);
        Loaded += (s, e) =>
        {
            L.Apply(this);   // 模板展开后（导航栏等）再翻译一遍
            FitToWindow();
            if (XamlRoot != null) XamlRoot.Changed += OnXamlRootChanged;
        };
        Closed += (s, e) => { if (XamlRoot != null) XamlRoot.Changed -= OnXamlRootChanged; };
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => FitToWindow();

    internal event Action? HorizonChanged;
    internal event Action? HorizonPreview;
    internal event Action? HorizonDemo;
    private void LoadHorizonSettings()
    {
        HorizonEnabled.IsOn = State.HorizonEnabled;
        HorizonPort.Text = State.HorizonPort.ToString();
        HorizonPauseAtZeroSpeed.IsChecked = State.HorizonPauseAtZeroSpeed;
        HorizonZeroSpeedDelay.SelectedIndex = HorizonSession.NormalizeZeroSpeedPause(State.HorizonZeroSpeedPauseMs)
            / HorizonSession.ZeroSpeedPauseStepMs - 1;
        HorizonPlay.IsChecked = State.HorizonAutoPlay;
        HorizonShow.IsChecked = State.HorizonOverlay;
        int duration = HorizonTrackAnnouncement.NormalizeDuration(State.HorizonOverlaySeconds);
        HorizonDuration.SelectedIndex = duration == HorizonTrackAnnouncement.Continuous
            ? HorizonTrackAnnouncement.MaxSeconds : duration - 1;
        HorizonPadPrevious.IsChecked = State.HorizonPreviousEnabled;
        HorizonPadNext.IsChecked = State.HorizonNextEnabled;
        HorizonDriving.Value = Math.Clamp(State.HorizonDrivingPercent, 0, 100);
        HorizonDrivingLevel.Text = (int)HorizonDriving.Value + "%";
        HorizonQuiet.Value = Math.Clamp(State.HorizonQuietPercent, 0, 100);
        HorizonLevel.Text = (int)HorizonQuiet.Value + "%";
    }

    private void ResetHorizonSettings_Click(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            State.ResetHorizonSettings();
            LoadHorizonSettings();
            PortError.Visibility = Visibility.Collapsed;
        }
        finally { _loading = false; }
        StateService.Instance.RequestSave();
        HorizonChanged?.Invoke();
        RefreshHorizon();
    }

    private void DemoHorizon(object sender, RoutedEventArgs args)
    {
        if (!AudioEngineService.Instance.IsPlaying)
        {
            PortError.Text = L.T("请先播放一首歌，再试听联动。");
            PortError.Visibility = Visibility.Visible;
            return;
        }
        PortError.Visibility = Visibility.Collapsed;
        HorizonDemo?.Invoke();
        RefreshHorizon();
    }
    internal Func<string>? HorizonStatus { get; set; }

    private void RefreshHorizon()
    {
        string text = HorizonStatus?.Invoke() ?? "";
        if (HorizonStatusText.Text != text) HorizonStatusText.Text = text;
    }

    private void ApplyHorizonPort(object sender, RoutedEventArgs args)
    {
        if (!int.TryParse(HorizonPort.Text, out int port) || !HorizonSession.ValidPort(port))
        {
            PortError.Text = L.T("请输入 1024 至 65535 的整数，并避开游戏占用的 5200 至 5300。");
            PortError.Visibility = Visibility.Visible;
            return;
        }
        PortError.Visibility = Visibility.Collapsed;
        State.HorizonPort = port;
        HorizonOptionChanged(sender, args);
    }

    private void PreviewHorizonCard(object sender, RoutedEventArgs args) => HorizonPreview?.Invoke();

    private void HorizonZeroSpeedDelayChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || HorizonZeroSpeedDelay.SelectedItem is not ComboBoxItem { Tag: int milliseconds }) return;
        State.HorizonZeroSpeedPauseMs = milliseconds;
        StateService.Instance.RequestSave();
    }

    private void HorizonDurationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || HorizonDuration.SelectedItem is not ComboBoxItem { Tag: int seconds }) return;
        State.HorizonOverlaySeconds = seconds;
        StateService.Instance.RequestSave();
    }

    private void HorizonVolumeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (_loading) return;
        State.HorizonDrivingPercent = (int)HorizonDriving.Value;
        HorizonDrivingLevel.Text = State.HorizonDrivingPercent + "%";
        State.HorizonQuietPercent = (int)HorizonQuiet.Value;
        HorizonLevel.Text = State.HorizonQuietPercent + "%";
        StateService.Instance.RequestSave();
    }

    private void HorizonOptionChanged(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        State.HorizonEnabled = HorizonEnabled.IsOn;
        State.HorizonPauseAtZeroSpeed = HorizonPauseAtZeroSpeed.IsChecked == true;
        State.HorizonAutoPlay = HorizonPlay.IsChecked == true;
        State.HorizonOverlay = HorizonShow.IsChecked == true;
        State.HorizonGamepadPrevious = HorizonPadPrevious.IsChecked == true;
        State.HorizonGamepadNext = HorizonPadNext.IsChecked == true;
        StateService.Instance.RequestSave();
        HorizonChanged?.Invoke();
        RefreshHorizon();
    }

    private void ExclusiveSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.WasapiExclusive = ExclusiveSwitch.IsOn;
        AudioEngineService.Instance.ExclusiveMode = ExclusiveSwitch.IsOn;
        StateService.Instance.RequestSave();
        AudioEngineService.Instance.ReopenOutput();
    }

    private void BypassSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.BypassDsp = BypassSwitch.IsOn;
        AudioEngineService.Instance.BypassDsp = BypassSwitch.IsOn;   // 立即生效
        StateService.Instance.RequestSave();
    }

    private void LyricZoomSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.LyricZoomEmphasis = LyricZoomSwitch.IsOn;
        StateService.Instance.RequestSave();
        Controls.LyricsStageControl.NotifyEmphasisChanged();
    }

    private void VinylDiscSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.ShowVinylDisc = VinylDiscSwitch.IsOn;
        StateService.Instance.RequestSave();
        Controls.VinylCoverCard.NotifyVinylDiscSettingChanged();
    }

    private void LyricFrameRateBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LyricFrameRateBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out int fps)) return;
        State.LyricFrameRate = fps;   // 歌词控件每帧读取，立即生效
        StateService.Instance.RequestSave();
    }

    private void CloseActionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CloseActionBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        State.CloseAction = tag;
        StateService.Instance.RequestSave();
        App.MainWindowInstance?.UpdateTrayIcon();   // 选“退出程序”时不再显示托盘图标
    }

    /// <summary>“动态封面”开关改动后触发（主窗口据此为当前歌曲加载或移除动态封面）。</summary>
    public static event Action? DynamicCoverSettingChanged;

    private void DynamicCoverSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.DynamicCover = DynamicCoverSwitch.IsOn;
        StateService.Instance.RequestSave();
        DynamicCoverSettingChanged?.Invoke();
    }

    #region 沉浸背景氛围

    private void AmbientTodSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.AmbientTimeOfDay = AmbientTodSwitch.IsOn;
        StateService.Instance.RequestSave();
    }

    private void AmbientWeatherSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.AmbientWeather = AmbientWeatherSwitch.IsOn;
        StateService.Instance.RequestSave();
        WeatherPanel.Visibility = AmbientWeatherSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        WeatherService.Instance.Apply();
        UpdateWeatherStatus();
    }

    private void CityBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; CitySearchBtn_Click(sender, e); }
    }

    private async void CitySearchBtn_Click(object sender, RoutedEventArgs e)
    {
        var name = CityBox.Text.Trim();
        if (name.Length == 0) return;
        CitySearchBtn.IsEnabled = false;
        WeatherStatusText.Text = L.T("正在查找…");
        try
        {
            var places = await WeatherService.SearchAsync(name);
            CityResults.ItemsSource = places;
            CityResults.Visibility = places.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (places.Count == 0) WeatherStatusText.Text = L.T("未找到这个城市，请换一种写法");
            else CityResults.SelectedIndex = 0;   // 触发保存；同名城市可在下拉里改选
        }
        catch (Exception ex)
        {
            WeatherStatusText.Text = L.T("查找失败：") + ex.Message;
        }
        finally
        {
            CitySearchBtn.IsEnabled = true;
        }
    }

    private void CityResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CityResults.SelectedItem is not WeatherService.Place place) return;
        State.WeatherCity = place.ToString();
        State.WeatherLat = Math.Round(place.Lat, 2);
        State.WeatherLon = Math.Round(place.Lon, 2);
        StateService.Instance.RequestSave();
        CityBox.Text = place.Name;
        WeatherService.Instance.Apply();
        UpdateWeatherStatus();
    }

    private void OnWeatherUpdated() => DispatcherQueue.SafeEnqueue(UpdateWeatherStatus);

    private void UpdateWeatherStatus()
    {
        if (string.IsNullOrEmpty(State.WeatherCity) || State.WeatherLat == null)
        {
            WeatherStatusText.Text = L.T("尚未设置城市");
            return;
        }
        var w = WeatherService.Instance.Latest;
        WeatherStatusText.Text = w == null
            ? L.F("{0} · 正在获取天气…", State.WeatherCity)
            : L.F("{0} · {1} · 云量 {2}% · 更新于 {3}", State.WeatherCity, WeatherService.Describe(w.Code), w.CloudCover, w.FetchedAt.ToString("HH:mm"));
    }

    #endregion

    private void WaveformSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.WaveformSeekBar = WaveformSwitch.IsOn;
        StateService.Instance.RequestSave();
        Controls.TransportBar.NotifyWaveformModeChanged();
    }

    private void LyricBlurSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.LyricDepthBlur = LyricBlurSwitch.IsOn;
        StateService.Instance.RequestSave();
        Controls.LyricsStageControl.NotifyEmphasisChanged();
    }

    private void LyricWordMotionSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.LyricWordMotion = LyricWordMotionSwitch.IsOn;
        StateService.Instance.RequestSave();
        Controls.LyricsStageControl.NotifyEmphasisChanged();
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(LanguageComboBox) is not string tag) return;
        L.SetLanguage(tag);          // 保存 + 通知各窗口重新翻译
        L.Apply(this);               // 设置对话框自己也立刻刷新
        // 语言下拉里“跟随系统”这一项是代码生成的，单独刷新
        if (LanguageComboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == "auto") is { } auto)
            auto.Content = L.T("跟随系统");
    }

    #region 分类切换

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is not string tag) return;
        PageGeneral.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        PageAppearance.Visibility = tag == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        PageLyrics.Visibility = tag == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
        PagePlayback.Visibility = tag == "playback" ? Visibility.Visible : Visibility.Collapsed;
        PageHorizon.Visibility = tag == "horizon" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "horizon") RefreshHorizon();
        PageLibrary.Visibility = tag == "library" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
        PageAi.Visibility = tag == "ai" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "library") { RefreshCacheInfo(); RefreshDataInfo(); }
        if (tag == "ai" && PageAi.Content == null)
        {
            var panel = new Controls.AiSettingsPanel();
            PageAi.Content = panel;
            Closed += (s, e) => panel.Detach();
        }
    }

    /// <summary>对话框默认 760×540；窗口小（小屏笔记本、高缩放）时按窗口缩小，免得被截掉。</summary>
    private void FitToWindow()
    {
        if (XamlRoot == null) return;
        var size = XamlRoot.Size;
        // 对话框自身的标题、按钮栏和边距大约占 横 100 / 竖 190
        SettingsNav.Width = Math.Clamp(size.Width - 100, 480, 760);
        SettingsNav.Height = Math.Clamp(size.Height - 190, 300, 540);
    }

    #endregion

    #region 关于 / 检查更新

    private UpdateInfo? _update;

    // ---- 彩蛋：3 秒内连点图标 5 次开关 ----
    public static event Action<bool>? EasterEggChanged;
    private int _logoTaps;
    private DateTime _logoFirstTap;

    private void AppLogo_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        var now = DateTime.UtcNow;
        if (_logoTaps == 0 || (now - _logoFirstTap).TotalSeconds > 3) { _logoTaps = 0; _logoFirstTap = now; }
        if (++_logoTaps < 5)
        {
            if (sender is FrameworkElement el) UiAnimations.Bounce(el, 0.9f, 1.08f, 220);
            return;
        }
        _logoTaps = 0;
        State.EasterEgg = !State.EasterEgg;
        StateService.Instance.RequestSave();
        AppVersionText.Text = State.EasterEgg ? L.T("发现彩蛋：看看封面上面 ♪") : L.T("彩蛋已关闭");
        if (sender is FrameworkElement fe) UiAnimations.Spin(fe);
        EasterEggChanged?.Invoke(State.EasterEgg);
    }

    private void AutoCheckUpdateSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.AutoCheckUpdate = AutoCheckUpdateSwitch.IsOn;
        StateService.Instance.RequestSave();
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        UpdateRing.Visibility = Visibility.Visible;
        UpdateRing.IsActive = true;
        UpdateResultPanel.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = L.T("正在检查…");
        try
        {
            _update = await UpdateService.CheckAsync();
            if (_update.Latest == null)
            {
                UpdateStatusText.Text = L.T("GitHub 上未找到 WinUI 版本的发布。");
            }
            else if (_update.HasUpdate)
            {
                UpdateStatusText.Text = L.F("发现新版本 {0}（当前 {1}）", _update.Latest.ToString(3), UpdateService.CurrentVersionText);
                UpdateTitleText.Text = string.IsNullOrWhiteSpace(_update.Name) ? _update.Tag : _update.Name;
                UpdateNotesText.Text = string.IsNullOrWhiteSpace(_update.Notes) ? L.T("（发布说明为空）") : _update.Notes.Trim();
                DownloadUpdateBtn.IsEnabled = UpdateService.IsTrustedUrl(_update.DownloadUrl);
                UpdateResultPanel.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = L.F("已是最新版本（{0}）", UpdateService.CurrentVersionText);
            }
        }
        catch (TaskCanceledException)
        {
            UpdateStatusText.Text = L.T("连接 GitHub 超时，请检查网络后重试。");
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = L.T("检查失败：") + ex.Message;
        }
        finally
        {
            UpdateRing.IsActive = false;
            UpdateRing.Visibility = Visibility.Collapsed;
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private static async void OpenTrusted(string? url)
    {
        if (!UpdateService.IsTrustedUrl(url)) return;
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url!)); } catch { }
    }

    private void DownloadUpdateBtn_Click(object sender, RoutedEventArgs e) => OpenTrusted(_update?.DownloadUrl);

    private void ReleasePageBtn_Click(object sender, RoutedEventArgs e) => OpenTrusted(_update?.PageUrl);

    private void OpenErrorLogBtn_Click(object sender, RoutedEventArgs e)
    {
        var path = App.ErrorLogPath;
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, L.T("暂无错误记录。") + Environment.NewLine);
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenDataFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetDirectoryName(App.ErrorLogPath)!;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch { }
    }

    #endregion

    private static void SelectByTag(ComboBox box, string tag, string fallback)
    {
        var items = box.Items.OfType<ComboBoxItem>().ToList();
        var match = items.FirstOrDefault(i => (string)i.Tag == tag) ?? items.First(i => (string)i.Tag == fallback);
        box.SelectedItem = match;
    }

    private static string? TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(ThemeComboBox) is not string tag) return;
        State.Theme = tag;
        StateService.Instance.RequestSave();
        ThemeChanged?.Invoke(tag);
    }

    private void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(BackdropComboBox) is not string tag) return;
        State.BackdropMaterial = tag;
        StateService.Instance.RequestSave();
        BackdropChanged?.Invoke(tag);
    }

    private void LyricSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (LyricSizeText == null) return;
        int size = (int)Math.Round(e.NewValue);
        LyricSizeText.Text = size.ToString();
        if (_loading) return;
        State.LyricFontSize = size;
        StateService.Instance.RequestSave();
        LyricFontSizeChanged?.Invoke(size);
    }

    private void LatencyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(LatencyComboBox) is not string tag || !int.TryParse(tag, out var ms)) return;
        State.WasapiLatencyMs = ms;
        AudioEngineService.Instance.LatencyMs = ms;
        StateService.Instance.RequestSave();
        AudioEngineService.Instance.ReopenOutput();
    }

    private void AutoMixLengthComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(AutoMixLengthComboBox) is not string len) return;
        State.AutoMixLength = len;
        StateService.Instance.RequestSave();
    }

    private void AutoMixComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(AutoMixComboBox) is not string mode) return;
        State.AutoMix = mode;
        StateService.Instance.RequestSave();
        if (mode != "off") RhythmAnalysisService.Instance.Enqueue(LibraryService.Instance.Tracks);
    }

    private void DeviceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(DeviceComboBox) is not string id) return;
        State.SelectedDeviceId = id;
        AudioEngineService.Instance.OutputDeviceId = id;
        StateService.Instance.RequestSave();
        AudioEngineService.Instance.ReopenOutput();
    }

    private void ReplayGainSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.ReplayGainEnabled = ReplayGainSwitch.IsOn;
        AudioEngineService.Instance.SetReplayGainEnabled(ReplayGainSwitch.IsOn);
        StateService.Instance.RequestSave();
    }

    private void SleepComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(SleepComboBox) is not string tag || !int.TryParse(tag, out var minutes)) return;
        AudioEngineService.Instance.SetSleepTimer(minutes);
        SleepStatusText.Text = minutes > 0 ? L.F("{0} 分钟后暂停播放", minutes) : L.T("到时自动暂停播放");
    }

    private void AutoMetaSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        State.AutoFetchMetadata = AutoMetaSwitch.IsOn;
        StateService.Instance.RequestSave();
        if (AutoMetaSwitch.IsOn) MetadataService.Instance.Enqueue(LibraryService.Instance.Tracks);
    }

    #region 云端缓存（所有来源合计）

    private static string FormatBytes(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.##} GB" :
        b >= 1L << 20 ? $"{b / (double)(1L << 20):0.#} MB" : $"{b / 1024.0:0} KB";

    private void RefreshCacheInfo()
    {
        int count = 0; long bytes = 0;
        foreach (var src in Services.Cloud.CloudSources.All)
        {
            var (c, b) = src.GetCacheInfo();
            count += c; bytes += b;
        }
        CacheInfoText.Text = L.F("已缓存 {0} 首，占用 {1}", count, FormatBytes(bytes));
    }

    private void CacheLimitBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || TagOf(CacheLimitBox) is not string tag || !int.TryParse(tag, out var mb)) return;
        State.NeteaseCacheLimitMb = mb;
        StateService.Instance.RequestSave();
    }

    private void ClearCacheBtn_Click(object sender, RoutedEventArgs e)
    {
        int n = 0; long bytes = 0;
        foreach (var src in Services.Cloud.CloudSources.All)
        {
            var (f, b) = src.ClearCache();
            n += f; bytes += b;
        }
        RefreshCacheInfo();
        CacheInfoText.Text += L.F("（已清理 {0} 个文件，释放 {1}）", n, FormatBytes(bytes));
    }

    #endregion

    #region 保存到曲库的位置

    private void UpdateSaveFolderText()
    {
        SaveFolderText.Text = Services.Cloud.CloudSaveService.SaveFolder;
        SaveFolderResetBtn.IsEnabled = !string.IsNullOrEmpty(State.CloudSaveFolder);
    }

    private void SaveFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = App.MainWindowInstance != null ? WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance) : IntPtr.Zero;
        string? folder = FolderPickerHelper.PickFolder(hwnd, L.T("选择保存云端歌曲的文件夹"));
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        State.CloudSaveFolder = folder;
        StateService.Instance.RequestSave();
        UpdateSaveFolderText();
    }

    private void SaveFolderResetBtn_Click(object sender, RoutedEventArgs e)
    {
        State.CloudSaveFolder = "";
        StateService.Instance.RequestSave();
        UpdateSaveFolderText();
    }

    #endregion

    #region 收听数据（听歌记录 / 漫游学习）

    // 设置本身是对话框，不能再弹确认框（WinUI 同时只能开一个 ContentDialog），所以用“再点一次确认”
    private bool _clearListenArmed, _resetRoamArmed;

    private void RefreshDataInfo()
    {
        int n = ListeningService.Instance.Count();
        ListenInfoText.Text = L.F("听歌报告用的数据，只保存在本机。目前 {0} 条记录。", n);
        ClearListenBtn.IsEnabled = n > 0;
        RoamInfoText.Text = L.F("漫游模式按你的收听习惯学到的口味（已学习 {0} 次）。重置后从头学起，曲库和播放次数不受影响。", RoamingService.Instance.Samples);
        ResetRoamBtn.IsEnabled = RoamingService.Instance.Samples > 0;
        _clearListenArmed = _resetRoamArmed = false;
        ClearListenBtn.Content = L.T("清空听歌记录");
        ResetRoamBtn.Content = L.T("重置");
    }

    private void ClearListenBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_clearListenArmed)
        {
            _clearListenArmed = true;
            ClearListenBtn.Content = L.T("再次点击以确认清空");
            ListenInfoText.Text = L.T("将删除全部听歌记录，听歌报告会从头开始统计，无法恢复。");
            return;
        }
        ListeningService.Instance.Clear();
        RefreshDataInfo();
        ListenInfoText.Text = L.T("听歌记录已清空");
    }

    private void ResetRoamBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_resetRoamArmed)
        {
            _resetRoamArmed = true;
            ResetRoamBtn.Content = L.T("再次点击以确认重置");
            RoamInfoText.Text = L.T("将清除漫游模式学到的全部口味，无法恢复。");
            return;
        }
        RoamingService.Instance.Reset();
        RefreshDataInfo();
        RoamInfoText.Text = L.T("漫游学习数据已重置");
    }

    #endregion

    #region 曲库管理

    private void RebuildFolderList()
    {
        FoldersPanel.Children.Clear();
        if (State.WatchedFolders.Count == 0)
        {
            FoldersPanel.Children.Add(new TextBlock
            {
                Text = L.T("（尚未添加文件夹）"),
                FontSize = 12,
                Opacity = 0.6
            });
            return;
        }

        foreach (var folder in State.WatchedFolders.ToList())
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var path = new TextBlock
            {
                Text = folder,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTipService.SetToolTip(path, folder);
            row.Children.Add(path);

            var remove = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 11 },
                Padding = new Thickness(6, 3, 6, 3)
            };
            ToolTipService.SetToolTip(remove, L.T("停止监视此文件夹（已导入的歌曲将保留）"));
            var captured = folder;
            remove.Click += (s, e) =>
            {
                LibraryService.Instance.RemoveWatchedFolder(captured);
                RebuildFolderList();
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            FoldersPanel.Children.Add(row);
        }
    }

    private async void RescanBtn_Click(object sender, RoutedEventArgs e)
    {
        RescanBtn.IsEnabled = false;
        LibraryStatusText.Text = L.T("正在扫描…");
        try
        {
            int added = await LibraryService.Instance.RescanWatchedFoldersAsync();
            LibraryStatusText.Text = added > 0 ? L.F("扫描完成，新增 {0} 首", added) : L.T("扫描完成，未发现新歌曲");
            if (added > 0) LibraryChanged?.Invoke();
        }
        catch (Exception ex)
        {
            LibraryStatusText.Text = L.T("扫描失败：") + ex.Message;
        }
        RescanBtn.IsEnabled = true;
    }

    private void ClearLibraryBtn_Click(object sender, RoutedEventArgs e)
    {
        // 二次确认，避免误触清空曲库
        if (!_clearArmed)
        {
            _clearArmed = true;
            ClearLibraryBtn.Content = L.T("再次点击以确认清空");
            LibraryStatusText.Text = L.T("将清空曲库和文件夹列表，不会删除磁盘上的音乐文件");
            return;
        }

        _clearArmed = false;
        ClearLibraryBtn.Content = L.T("清空曲库");
        LibraryService.Instance.ClearLibrary();
        RebuildFolderList();
        LibraryStatusText.Text = L.T("曲库已清空");
        LibraryChanged?.Invoke();
    }

    #endregion
}
