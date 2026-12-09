using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace RSPAudioRecorder;

internal static class DesktopEntryPoint
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--diarize-pc", var source, var transcript, var capture, var speech])
            return PcSpeakerDiarization.Run(source, transcript, int.Parse(capture), int.Parse(speech));

        if (args.Length > 0 && args[0] == "--speech-worker")
        {
            int result = 1;
            var worker = new Thread(() => result = WindowsSpeechWorker.Run(args[1..]));
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join();
            return result;
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

/// <summary>
/// One background instance. Arguments:
///   (none)         show the window
///   --background   start hidden (Start with Windows)
///   --quit         close the running instance (also the earlier C++ recorder)
///   --call-start   show the window and start listening: a call started (RSP Supply extension).
///                  While running, calls arrive as the CallStart / CallEnd events (launcher).
/// A second launch signals the running instance to show itself and exits (a second
/// --background launch exits without showing anything).
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\RSPAudioRecorder.Instance";
    private const string ShowEventName = @"Local\RSPAudioRecorder.ShowEvent";
    private const string QuitEventName = @"Local\RSPAudioRecorder.QuitEvent";
    // Set by the native messaging host (launcher) when the RSP Supply extension reports a call.
    private const string CallStartEventName = @"Local\RSPAudioRecorder.CallStartEvent";
    private const string CallEndEventName = @"Local\RSPAudioRecorder.CallEndEvent";
    // New agent / customer names for the latest call transcript (launcher wrote call-info.json).
    private const string CallInfoEventName = @"Local\RSPAudioRecorder.CallInfoEvent";

    private Mutex? _mutex;
    private EventWaitHandle? _show, _quit, _callStart, _callEnd, _callInfo;
    private MainWindow? _main;
    private System.Threading.Timer? _hostRefresh;

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    protected override void OnStartup(StartupEventArgs e)
    {
        bool background = e.Args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
        bool quit = e.Args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));
        bool callStart = e.Args.Any(a => a.Equals("--call-start", StringComparison.OrdinalIgnoreCase));
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            if (quit) QuitRunningInstance();
            else if (background) { }   // already running (sign-in starts it twice: Run entry + task): stay hidden
            else if (callStart)
            {
                AllowSetForegroundWindow(-1);
                try { using var ev = EventWaitHandle.OpenExisting(CallStartEventName); ev.Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
            }
            else
            {
                AllowSetForegroundWindow(-1);
                try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
                catch (WaitHandleCannotBeOpenedException) { }
            }
            Shutdown();
            return;
        }
        if (quit) { Shutdown(); return; }

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "RSP Supply Transcriber", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        SessionEnding += (_, _) => _main?.SaveAndStop();

        base.OnStartup(e);
        AppSettings.MigrateOldFolder();   // Music\Audio Recorder -> Music\RSP Supply Transcriber
        AppSettings.InitStartup();
        // The RSP Supply extension may be installed after the Transcriber started: allow it within minutes.
        _hostRefresh = new System.Threading.Timer(_ => AppSettings.RegisterNativeHost(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        _main = new MainWindow();
        _main.InitializeBackground();
        // Requests from the RSP Supply extension (follow-up email) through the launcher.
        var main = _main;
        ApiServer.FindCallSession = main.FindCallSessionAsync;
        ApiServer.ShowWindow = () => main.Dispatcher.BeginInvoke(main.ShowFront);
        ApiServer.Start();
        if (!background) _main.ShowFront();
        if (callStart) _main.CallStarted();

        _show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        _callStart = new EventWaitHandle(false, EventResetMode.AutoReset, CallStartEventName);
        _callEnd = new EventWaitHandle(false, EventResetMode.AutoReset, CallEndEventName);
        _callInfo = new EventWaitHandle(false, EventResetMode.AutoReset, CallInfoEventName);
        var listener = new Thread(() =>
        {
            var handles = new WaitHandle[] { _show, _quit, _callStart, _callEnd, _callInfo };
            while (true)
            {
                int i = WaitHandle.WaitAny(handles);
                Dispatcher.BeginInvoke(() =>
                {
                    if (i == 0) _main.ShowFront();
                    else if (i == 1) _main.QuitApp();
                    else if (i == 2) _main.CallStarted();
                    else if (i == 3) _main.CallEnded();
                    else _main.ApplyCallInfo();
                });
                if (i == 1) return;
            }
        }) { IsBackground = true, Name = "instance-signal" };
        listener.Start();
    }

    /// <summary>Asks the running instance to quit and waits for it (used by the build script).</summary>
    private static void QuitRunningInstance()
    {
        var me = Process.GetCurrentProcess();
        var others = Process.GetProcessesByName(me.ProcessName).Where(p => p.Id != me.Id).ToList();
        try
        {
            using var ev = EventWaitHandle.OpenExisting(QuitEventName);
            ev.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // The earlier C++ recorder: it listens for a registered window message.
            var hwnd = FindWindowW("RSPAudioRecorderWindow", null);
            if (hwnd != IntPtr.Zero) PostMessageW(hwnd, RegisterWindowMessageW("RSPAudioRecorder.Quit"), IntPtr.Zero, IntPtr.Zero);
        }
        foreach (var p in others)
        {
            try { p.WaitForExit(10000); } catch { }
            p.Dispose();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _show?.Dispose();
        _quit?.Dispose();
        _callStart?.Dispose();
        _callEnd?.Dispose();
        _callInfo?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
