using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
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
        SourceInitialized += (_, _) => Native.TintCaption(this, 0x00FFFFFF);

        FileNameBox.Text = AppSettings.FileName;
        var assembly = typeof(SettingsWindow).Assembly;
        string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        AboutVersion.Text = $"RSP Supply Transcriber {version?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3)}";
        ZoomNameBox.Text = AppSettings.ZoomNameFallback;
        ShowZoomProfile();
        var zoomTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        zoomTimer.Tick += (_, _) => ShowZoomProfile();
        Loaded += (_, _) => zoomTimer.Start();
        Closed += (_, _) => zoomTimer.Stop();
        SpeechLanguagePicker.SelectedValue = AppSettings.SpeechLanguage;
        SaveAudioBox.IsChecked = AppSettings.SaveAudio;
        ShowFolder();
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
            : "Not connected. Sign in with ChatGPT in the RSP Supply extension (gear icon, Settings).";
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

    private void ZoomSignIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://app.zoom.us/wc/home") { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            ZoomSignInHint.Text = "Open app.zoom.us in the browser with the RSP Supply extension to sign in.";
        }
    }

    private void ShowZoomProfile()
    {
        string? profile = AppSettings.ZoomProfileName;
        ZoomNameStatus.Text = profile switch
        {
            { Length: > 0 } => $"Connected as {profile}",
            "" => "Zoom is connected. Your display name is still unavailable.",
            _ when AppSettings.LastZoomCallName is { Length: > 0 } last => $"Last linked Zoom call: {last}",
            _ => "Your name will appear after the extension shares your Zoom profile or starts a linked call.",
        };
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

    private void FileNameBox_TextChanged(object sender, TextChangedEventArgs e) =>
        FileNameHint.Visibility = FileNameBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyFolder()) return;

        AppSettings.FileName = FileNameBox.Text.Trim();
        AppSettings.ZoomNameFallback = ZoomNameBox.Text.Trim();
        AppSettings.SpeechLanguage = SpeechLanguagePicker.SelectedValue as string ?? AppSettings.DefaultSpeechLanguage;
        AppSettings.SaveAudio = SaveAudioBox.IsChecked == true;
        AppSettings.MicDeviceId = (MicPicker.SelectedItem as MicChoice)?.Id ?? "";
        DialogResult = true;
    }

    // ------------------------------------------------------------------ transcripts folder

    private string _folder = AppSettings.CustomOutputFolder;   // "" = the default folder
    private bool _recording;

    /// <summary>Set by the main window: the folder can't change while a transcript is being written.</summary>
    public bool Recording
    {
        get => _recording;
        set { _recording = value; ShowFolder(); }
    }

    private string ChosenFolder => _folder.Length > 0 ? _folder : AppSettings.DefaultOutputFolder;

    private void ShowFolder()
    {
        FolderBox.Text = ChosenFolder;
        FolderBox.ToolTip = ChosenFolder;
        DefaultFolderLink.Visibility = _folder.Length > 0 && !_recording ? Visibility.Visible : Visibility.Collapsed;
        ChangeFolderButton.IsEnabled = !_recording;
        ChangeFolderButton.ToolTip = _recording ? "Stop the transcript in progress first" : "Choose where transcripts are saved";
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where transcripts are saved",
            InitialDirectory = Directory.Exists(ChosenFolder) ? ChosenFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        };
        if (dlg.ShowDialog(this) != true) return;
        string picked = dlg.FolderName;
        _folder = string.Equals(picked.TrimEnd('\\'), AppSettings.DefaultOutputFolder, StringComparison.OrdinalIgnoreCase) ? "" : picked;
        ShowFolder();
    }

    private void DefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        _folder = "";
        ShowFolder();
    }

    /// <summary>Saves a changed folder, offering to move the existing transcripts. False: Save was cancelled.</summary>
    private bool ApplyFolder()
    {
        string from = AppSettings.OutputFolder, to = ChosenFolder;
        if (_recording || string.Equals(Path.GetFullPath(from).TrimEnd('\\'), Path.GetFullPath(to).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return true;
        try { Directory.CreateDirectory(to); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That folder can't be used: " + ex.Message, "Transcripts folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        int count = AppSettings.CountTranscripts(from);
        if (count > 0)
        {
            var answer = MessageBox.Show(this,
                $"Move your {count} existing transcript{(count == 1 ? "" : "s")} (and any audio) to the new folder?\n\n" +
                $"From: {from}\nTo: {to}\n\nNo: they stay where they are and won't show in the history.",
                "Transcripts folder", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.Yes)
            {
                var (_, skipped) = AppSettings.MoveTranscripts(from, to);
                if (skipped > 0)
                    MessageBox.Show(this, $"{skipped} file{(skipped == 1 ? "" : "s")} couldn't be moved (same name already there, or in use) and stayed in the old folder.",
                                    "Transcripts folder", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        AppSettings.CustomOutputFolder = _folder;
        return true;
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        QuitRequested = true;
        DialogResult = false;
    }
}
