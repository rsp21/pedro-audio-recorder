using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace RSPAudioRecorder;

public partial class SettingsWindow : Window
{
    public bool QuitRequested { get; private set; }

    public SettingsWindow()
    {
        InitializeComponent();
        // Fit the initial window to the screen. The body scrolls when the window is resized.
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24));
        // Owned by the main window, so it stays out of the taskbar and Alt+Tab.
        SourceInitialized += (_, _) =>
        {
            Native.RemoveMinimizeAndMaximize(this);
            Native.TintCaption(this, 0x00FFFFFF);
        };

        var assembly = typeof(SettingsWindow).Assembly;
        string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionText.Text = version?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3);
        ZoomNameBox.Text = AppSettings.ZoomNameFallback;
        ShowZoomProfile();
        var zoomTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        zoomTimer.Tick += (_, _) => ShowZoomProfile();
        Loaded += (_, _) => zoomTimer.Start();
        Closed += (_, _) => zoomTimer.Stop();
        SpeechLanguagePicker.SelectedValue = AppSettings.SpeechLanguage;
        SaveAudioBox.IsChecked = AppSettings.SaveAudio;
        DiarizePcAudioBox.IsEnabled = PcSpeakerDiarization.ModelsAvailable;
        DiarizePcAudioBox.IsChecked = DiarizePcAudioBox.IsEnabled && AppSettings.DiarizePcAudio;
        if (!DiarizePcAudioBox.IsEnabled)
            DiarizationHint.Text = "The installer includes the models required for speaker separation.";
        LoadMics(AppSettings.MicDeviceId);
        // Devices come and go (AirPods, USB headsets): re-read the list each time it is opened.
        MicPicker.DropDownOpened += (_, _) => LoadMics(SelectedMicId);

        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Render, (_, _) => UpdateMeters(), Dispatcher);
        Closed += (_, _) => { _meterTimer.Stop(); _probe.Dispose(); };

        Action refresh = () => Dispatcher.BeginInvoke(ShowAccounts);
        ChatGptAccount.Instance.Changed += refresh;
        Closed += (_, _) => ChatGptAccount.Instance.Changed -= refresh;
        ShowAccounts();
    }

    // ------------------------------------------------------------------ ChatGPT
    // Connected and disconnected in the RSP Supply extension's Settings (ApiServer); shown here.

    private bool _loadingModels;

    private void ShowAccounts()
    {
        var chat = ChatGptAccount.Instance;
        ChatGptStatus.Text = chat.SignedIn
            ? $"Connected as {(chat.Email.Length > 0 ? chat.Email : "your ChatGPT account")}"
            : "Not connected.";
        ShowConnection(chat.SignedIn, ChatGptHeading, ChatGptStatus, ChatGptConnectButton);
        _loadingModels = true;
        ModelPicker.ItemsSource = chat.Models;
        ModelPicker.SelectedItem = chat.Model;
        ModelPicker.Visibility = chat.SignedIn && chat.Models.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _loadingModels = false;
    }

    private void ModelPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingModels || ModelPicker.SelectedItem is not string model) return;
        if (model != ChatGptAccount.Instance.Model) ChatGptAccount.Instance.Model = model;
    }

    private void ConnectInExtension_Click(object sender, RoutedEventArgs e)
    {
        if (!AppSettings.OpenExtensionAccounts(zoom: sender == ZoomConnectButton))
            MessageBox.Show(this, "Open the RSP Supply browser extension and choose Settings to connect.",
                "Connect account", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowZoomProfile()
    {
        string? profile = AppSettings.ZoomProfileName;
        string name = profile ?? AppSettings.LastZoomCallName;
        bool hasZoomIdentity = profile != null || name.Length > 0;
        ZoomNameStatus.Text = name.Length > 0 ? name : hasZoomIdentity
            ? "Display name unavailable."
            : "Not connected.";
        ShowConnection(profile != null, ZoomHeading, ZoomNameStatus, ZoomConnectButton);
        ZoomNameFallbackPanel.Visibility = hasZoomIdentity ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowConnection(bool connected, TextBlock heading, TextBlock status, Button connect)
    {
        heading.Foreground = (Brush)FindResource(connected ? "ConnectedAccount" : "Text");
        status.Foreground = (Brush)FindResource(connected ? "ConnectedAccount" : "Muted");
        connect.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record MicChoice(string Id, string Label)
    {
        public override string ToString() => Label;   // what the dropdown shows
    }

    private string SelectedMicId => (MicPicker.SelectedItem as MicChoice)?.Id ?? "";

    // ------------------------------------------------------------------ audio test

    private readonly LevelProbe _probe = new();
    private readonly DispatcherTimer _meterTimer;
    private DateTime _testUntil;
    private bool _micTest;
    private double _micShown, _pcShown;

    private void TestMic_Click(object sender, RoutedEventArgs e)
    {
        if (_micTest) { StopTest(); return; }
        if (!StartProbe(TimeSpan.FromSeconds(20))) return;
        _micTest = true;
        TestMicButton.Content = "Stop test";
        TestHint.Text = "Speak now: the blue bar should move. Stops by itself after 20 seconds.";
    }

    private void TestSound_Click(object sender, RoutedEventArgs e)
    {
        if (!_probe.Running && !StartProbe(TimeSpan.FromSeconds(5))) return;
        if (!_micTest) _testUntil = DateTime.Now.AddSeconds(5);
        // Give the capture a moment to start before the chime plays.
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(400);
            try { LevelProbe.PlayTestSound(); }
            catch (Exception ex) { TestHint.Text = "The test sound could not play: " + ex.Message; return; }
            TestHint.Text = "You should hear a chime, and the purple bar should move.";
        });
    }

    private bool StartProbe(TimeSpan duration)
    {
        if (!_probe.Running || _probe.MicId != SelectedMicId)
        {
            var error = _probe.Start(SelectedMicId);
            if (error != null) { TestHint.Text = error; return false; }
        }
        _testUntil = DateTime.Now + duration;
        _meterTimer.Start();
        return true;
    }

    private void StopTest()
    {
        _probe.Stop();
        _meterTimer.Stop();
        _micTest = false;
        _micShown = _pcShown = 0;
        MicFill.Width = PcFill.Width = 0;
        TestMicButton.Content = "Test mic";
        TestHint.Text = "";
    }

    private void UpdateMeters()
    {
        if (DateTime.Now > _testUntil || !_probe.Running) { StopTest(); return; }
        var (pc, mic) = _probe.Levels;
        // Fast attack, slow release, like a VU meter.
        double m = LevelProbe.Meter(mic), p = LevelProbe.Meter(pc);
        _micShown = m > _micShown ? m : _micShown * 0.88 + m * 0.12;
        _pcShown = p > _pcShown ? p : _pcShown * 0.88 + p * 0.12;
        MicFill.Width = MicTrack.ActualWidth * _micShown;
        PcFill.Width = PcTrack.ActualWidth * _pcShown;
    }

    private void MicPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Testing follows the picked microphone.
        if (_loadingMics || MicPicker.SelectedItem == null) return;
        if (_probe.Running && _probe.MicId != SelectedMicId)
        {
            var error = _probe.Start(SelectedMicId);
            if (error != null) { TestHint.Text = error; StopTest(); }
        }
    }

    /// <summary>"Windows default (…)" first, then every recording device connected now.</summary>
    private void LoadMics(string saved)
    {
        var devices = Recorder.ListMics();
        var def = devices.FirstOrDefault(d => d.IsDefault);
        var choices = new List<MicChoice> { new("", def != null ? $"Windows default ({def.Name})" : "Windows default") };
        choices.AddRange(devices.Select(d => new MicChoice(d.Id, d.Name)));
        if (saved.Length > 0 && choices.All(c => c.Id != saved))
            choices.Add(new MicChoice(saved, "Saved device (not connected)"));
        _loadingMics = true;
        MicPicker.ItemsSource = choices;
        MicPicker.SelectedItem = choices.First(c => c.Id == saved || (saved.Length == 0 && c.Id == ""));
        _loadingMics = false;
    }

    private bool _loadingMics;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (ZoomNameFallbackPanel.Visibility == Visibility.Visible)
            AppSettings.ZoomNameFallback = ZoomNameBox.Text.Trim();
        AppSettings.SpeechLanguage = SpeechLanguagePicker.SelectedValue as string ?? AppSettings.DefaultSpeechLanguage;
        AppSettings.SaveAudio = SaveAudioBox.IsChecked == true;
        if (DiarizePcAudioBox.IsEnabled) AppSettings.DiarizePcAudio = DiarizePcAudioBox.IsChecked == true;
        AppSettings.MicDeviceId = (MicPicker.SelectedItem as MicChoice)?.Id ?? "";
        DialogResult = true;
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        QuitRequested = true;
        DialogResult = false;
    }
}
