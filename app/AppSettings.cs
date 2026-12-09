using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace RSPAudioRecorder;

/// <summary>Settings in HKCU\Software\RSP\AudioRecorder (shared with the earlier recorder).</summary>
internal static class AppSettings
{
    private const string Key = @"Software\RSP\AudioRecorder";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "RSP Supply Transcriber", OldRunValue = "RSP Audio Recorder";
    public const ushort DefaultHotkey = (Native.HOTKEYF_CONTROL | Native.HOTKEYF_SHIFT) << 8 | 0x20; // Ctrl+Shift+Space

    /// <summary>Keep an audio recording (.wav) with each transcript. Off: transcript only.</summary>
    public static bool SaveAudio { get => Get("SaveAudio", 0) != 0; set => Set("SaveAudio", value ? 1 : 0); }
    public static bool DiarizePcAudio { get => Get("DiarizePcAudio", 0) != 0; set => Set("DiarizePcAudio", value ? 1 : 0); }
    /// <summary>History sidebar docked open in wide windows (Ctrl+B). Hidden by default: the transcript comes first.</summary>
    public static bool ShowHistory { get => Get("ShowHistory", 0) != 0; set => Set("ShowHistory", value ? 1 : 0); }
    public static bool OpenAfterSave { get => Get("OpenAfterSave", 1) != 0; set => Set("OpenAfterSave", value ? 1 : 0); }
    public static bool ShowTranscript { get => Get("ShowTranscript", 1) != 0; set => Set("ShowTranscript", value ? 1 : 0); }
    public const string DefaultSpeechLanguage = "en-US";

    public static string SpeechLanguage
    {
        get
        {
            var language = GetString("SpeechLanguage");
            return language is "es-MX" or "zh-CN" ? language : DefaultSpeechLanguage;
        }
        set => SetString("SpeechLanguage", value);
    }

    /// <summary>Recording device for "Include my microphone" (endpoint id). Empty: the Windows default.</summary>
    public static string MicDeviceId
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            return k?.GetValue("MicDeviceId") as string ?? "";
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            k.SetValue("MicDeviceId", value ?? "", RegistryValueKind.String);
        }
    }

    // ── Transcripts folder ─────────────────────────────────────────────────────────────
    // "RSP Supply Transcriber" in the signed-in user's Music folder.
    private const string FolderName = "RSP Supply Transcriber", OldFolderName = "Audio Recorder";

    private static string MusicFolder
    {
        get
        {
            var music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            return music.Length > 0 ? music : Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", "Music");
        }
    }

    public static string DefaultOutputFolder => Path.Combine(MusicFolder, FolderName);

    /// <summary>The folder picked by an older version, still scanned for existing transcripts.</summary>
    public static string LegacyOutputFolder => GetString("OutputFolder")?.Trim() ?? "";

    private static string? OutputOverride =>
        Environment.GetEnvironmentVariable("RSP_TRANSCRIPT_DIR") is { Length: > 0 } dir ? dir : null;

    public static string OutputFolder => OutputOverride ?? DefaultOutputFolder;
    public static string LegacyHistoryFolder => OutputOverride == null ? LegacyOutputFolder : "";

    /// <summary>
    /// The folder used to be Music\Audio Recorder. On start, with the default folder in use,
    /// its transcripts and recordings are moved to Music\RSP Supply Transcriber.
    /// </summary>
    public static void MigrateOldFolder()
    {
        try
        {
            if (OutputOverride != null || LegacyOutputFolder.Length > 0) return;
            string old = Path.Combine(MusicFolder, OldFolderName), now = DefaultOutputFolder;
            if (!Directory.Exists(old)) return;
            if (!Directory.Exists(now))
            {
                Directory.Move(old, now);   // same Music folder: a rename, everything comes along
                Log($"moved {old} -> {now}");
                return;
            }
            var (moved, skipped) = MoveTranscripts(old, now);
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
            Log($"moved {moved} files from {old} to {now} ({skipped} left: same name already there)");
        }
        catch (Exception ex) { Log("folder move failed: " + ex.Message); }
    }

    /// <summary>Moves transcripts (*.transcript.jsonl) and recordings (*.wav) between folders.
    /// A file whose name already exists in the destination is left where it is.</summary>
    public static (int moved, int skipped) MoveTranscripts(string from, string to)
    {
        int moved = 0, skipped = 0;
        if (!Directory.Exists(from) || string.Equals(Path.GetFullPath(from).TrimEnd('\\'), Path.GetFullPath(to).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            return (0, 0);
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*.transcript.jsonl")
            .Concat(Directory.EnumerateFiles(from, "*.wav"))
            .Concat(Directory.EnumerateFiles(from, "*.diarization.json")).ToList())
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (File.Exists(target)) { skipped++; continue; }
            try { File.Move(file, target); moved++; }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
        }
        return (moved, skipped);
    }

    /// <summary>Always starts with Windows (no opt-out: calls need it running); every start points the entry at this exe.</summary>
    public static void InitStartup()
    {
        StartWithWindows = true;
        if (Get("Initialized", 0) == 0) Set("Initialized", 1);
        RegisterOpenLink();
        RegisterNativeHost();
    }

    // ── Native messaging host for the RSP Supply browser extension ───────────────────────────
    // The extension's On Call card asks this host to open the Transcriber, with no browser prompt
    // (a link-click prompt can open off-screen from the toolbar popup in Brave). The browser only lets
    // extensions listed in allowed_origins use the host. An unpacked extension's ID depends on the folder
    // it was loaded from (\\172.17.0.56\... vs S:\...), so the ID is read from each browser profile:
    // every installed extension named "RSP Supply" is allowed.
    public const string NativeHostName = "com.rspsupply.transcriber";
    private const string LauncherExeName = "RSP Supply Transcriber Launcher.exe";
    private const string ExtensionName = "RSP Supply";
    private static readonly string[] NativeHostRegistryRoots =
    {
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
        @"Software\Google\Chrome\NativeMessagingHosts",
        @"Software\Microsoft\Edge\NativeMessagingHosts",
        @"Software\Chromium\NativeMessagingHosts",
    };
    private static readonly (string Root, string Exe)[] Browsers =
    {
        (@"BraveSoftware\Brave-Browser", "brave.exe"),
        (@"Google\Chrome", "chrome.exe"),
        (@"Microsoft\Edge", "msedge.exe"),
    };

    /// <summary>Writes the host manifest and its registry entries. Safe to call repeatedly (also on a timer).</summary>
    public static void RegisterNativeHost()
    {
        try
        {
            string launcher = Path.Combine(AppContext.BaseDirectory, LauncherExeName);
            if (!File.Exists(launcher)) return;
            var origins = FindExtensionInstalls().Select(install => $"chrome-extension://{install.Id}/").Distinct().OrderBy(o => o).ToArray();
            if (origins.Length == 0) return;   // nothing to allow yet; checked again later

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");
            Directory.CreateDirectory(dir);
            string manifestPath = Path.Combine(dir, NativeHostName + ".json");
            string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["name"] = NativeHostName,
                ["description"] = "Opens RSP Supply Transcriber from the RSP Supply browser extension",
                ["path"] = launcher,
                ["type"] = "stdio",
                ["allowed_origins"] = origins,
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            if (!File.Exists(manifestPath) || File.ReadAllText(manifestPath) != json) File.WriteAllText(manifestPath, json);

            foreach (var root in NativeHostRegistryRoots)
            {
                using var k = Registry.CurrentUser.CreateSubKey($@"{root}\{NativeHostName}");
                if (k.GetValue("") as string != manifestPath) k.SetValue("", manifestPath);
            }
        }
        catch { /* On Call can still be opened from the Start menu or the hotkey */ }
    }

    public static bool OpenExtensionAccounts(bool zoom)
    {
        string anchor = zoom ? "zoomRow" : "chatgptRow";
        foreach (var install in FindExtensionInstalls())
        {
            var start = new ProcessStartInfo { UseShellExecute = false };
            foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string candidate = Path.Combine(Environment.GetFolderPath(folder), install.Root, "Application", install.Exe);
                if (File.Exists(candidate)) { start.FileName = candidate; break; }
            }
            if (start.FileName.Length == 0) continue;
            start.ArgumentList.Add($"--profile-directory={install.Profile}");
            start.ArgumentList.Add($"chrome-extension://{install.Id}/src/settings/settings.html#{anchor}");
            try
            {
                using var browser = Process.Start(start);
                if (browser != null) return true;
            }
            catch (Win32Exception error) { Log($"Could not open browser extension settings: {error.Message}"); }
        }
        return false;
    }

    private static IEnumerable<(string Root, string Exe, string Profile, string Id)> FindExtensionInstalls()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (root, exe) in Browsers)
        {
            string userData = Path.Combine(local, root, "User Data");
            if (!Directory.Exists(userData)) continue;
            foreach (var profile in Directory.EnumerateDirectories(userData).OrderByDescending(Directory.GetLastWriteTimeUtc))
            {
                foreach (var prefsName in new[] { "Secure Preferences", "Preferences" })
                {
                    string prefs = Path.Combine(profile, prefsName);
                    if (!File.Exists(prefs)) continue;
                    List<string> ids = new();
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(prefs));
                        if (!doc.RootElement.TryGetProperty("extensions", out var ext) || !ext.TryGetProperty("settings", out var settings)) continue;
                        foreach (var entry in settings.EnumerateObject())
                        {
                            if (entry.Value.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                            string? name = null, path = null;
                            if (entry.Value.TryGetProperty("manifest", out var m) && m.TryGetProperty("name", out var n)) name = n.GetString();
                            if (entry.Value.TryGetProperty("path", out var p)) path = p.GetString();
                            bool named = string.Equals(name, ExtensionName, StringComparison.Ordinal);
                            bool rspFolder = path != null && path.TrimEnd('\\', '/').EndsWith(@"\rsp-supply", StringComparison.OrdinalIgnoreCase);
                            if ((named || rspFolder) && entry.Name.Length == 32 && entry.Name.All(c => c is >= 'a' and <= 'p'))
                                ids.Add(entry.Name);
                        }
                    }
                    catch { continue; }
                    foreach (var id in ids) yield return (root, exe, Path.GetFileName(profile), id);
                }
            }
        }
    }

    /// <summary>
    /// rsp-transcriber:// links open this app. The RSP Supply browser extension's On Call card opens
    /// rsp-transcriber://open; Windows starts this exe with the link as its argument, and a second
    /// launch just shows the running window (see App.OnStartup). Per user (HKCU), no admin needed;
    /// rewritten on every start so it always points at this exe.
    /// </summary>
    public const string OpenLinkScheme = "rsp-transcriber";

    private static void RegisterOpenLink()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{OpenLinkScheme}");
            k.SetValue("", "URL:RSP Supply Transcriber");
            k.SetValue("URL Protocol", "");
            using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{Environment.ProcessPath}\",0");
            using var cmd = k.CreateSubKey(@"shell\open\command");
            cmd.SetValue("", $"\"{Environment.ProcessPath}\" \"%1\"");
        }
        catch { /* the app works without the link */ }
    }

    public static bool StartWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) != null || k?.GetValue(OldRunValue) != null;
        }
        set
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                k.DeleteValue(OldRunValue, false);   // entry from before the rename
                if (value) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --background");
                else k.DeleteValue(RunValue, false);
            }
            // Windows can skip a Run entry at sign-in (it did on 2026-11-20 with no error), so a
            // scheduled task starts the app as well. Whichever comes second exits quietly.
            System.Threading.Tasks.Task.Run(() => SetLogonTask(value));
        }
    }

    private const string LogonTaskName = "RSP Supply Transcriber";

    /// <summary>
    /// Creates (or removes) a Task Scheduler task that starts the app hidden at sign-in, for this
    /// user only, without admin rights. Rewritten only when missing or pointing at another exe.
    /// </summary>
    private static void SetLogonTask(bool enabled)
    {
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (!enabled)
            {
                RunSchtasks($"/Delete /TN \"{LogonTaskName}\" /F", out _);
                return;
            }
            if (RunSchtasks($"/Query /TN \"{LogonTaskName}\" /XML", out var current) == 0 &&
                current.Contains(System.Security.SecurityElement.Escape(exe), StringComparison.OrdinalIgnoreCase))
                return;

            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
            string esc(string s) => System.Security.SecurityElement.Escape(s);
            string xml = $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <RegistrationInfo><Description>Starts RSP Supply Transcriber in the background so Ctrl+Shift+Space works right after sign-in.</Description></RegistrationInfo>
                  <Triggers>
                    <LogonTrigger><Enabled>true</Enabled><UserId>{esc(user)}</UserId><Delay>PT10S</Delay></LogonTrigger>
                  </Triggers>
                  <Principals>
                    <Principal id="Author"><UserId>{esc(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>
                  </Principals>
                  <Settings>
                    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                    <StartWhenAvailable>true</StartWhenAvailable>
                    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                    <Priority>4</Priority>
                    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
                  </Settings>
                  <Actions Context="Author">
                    <Exec><Command>{esc(exe)}</Command><Arguments>--background</Arguments><WorkingDirectory>{esc(AppContext.BaseDirectory.TrimEnd('\\'))}</WorkingDirectory></Exec>
                  </Actions>
                </Task>
                """;
            string file = Path.Combine(Path.GetTempPath(), "rsp-transcriber-logon-task.xml");
            File.WriteAllText(file, xml, System.Text.Encoding.Unicode);   // schtasks wants UTF-16
            int code = RunSchtasks($"/Create /TN \"{LogonTaskName}\" /XML \"{file}\" /F", out var output);
            try { File.Delete(file); } catch { }
            Log($"logon task {(code == 0 ? "registered" : "failed")} ({code}) {output.Trim()}");
        }
        catch (Exception ex) { Log("logon task error: " + ex.Message); }
    }

    private static int RunSchtasks(string args, out string output)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return p.HasExited ? p.ExitCode : -1;
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "app.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    /// <summary>Follow-up emails after a call: false = saved to the agent's Outlook Drafts (default), true = sent directly.</summary>
    public static bool EmailSendDirect { get => Get("EmailSendDirect", 0) != 0; set => Set("EmailSendDirect", value ? 1 : 0); }

    /// <summary>Show the window when a call starts (set by the extension with each call start; default on).</summary>
    public static bool ShowOnCall => Get("ShowOnCall", 1) != 0;

    /// <summary>The main window's last size (0 = never resized: it opens at its minimum width).</summary>
    public static int WindowWidth { get => Get("WindowWidth", 0); set { if (value != WindowWidth) Set("WindowWidth", value); } }
    public static int WindowHeight { get => Get("WindowHeight", 0); set { if (value != WindowHeight) Set("WindowHeight", value); } }

    /// <summary>The agent of this PC's latest call (from the extension), for recordings not started by a call.</summary>
    public static string LastAgentName
    {
        get => GetString("LastAgentName") ?? "";
        set { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("LastAgentName", value ?? "", RegistryValueKind.String); }
    }

    public static string ZoomNameFallback
    {
        get => GetString("ZoomNameFallback") ?? "";
        set { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("ZoomNameFallback", value, RegistryValueKind.String); }
    }

    // Null means the current extension has yet to send a profile. An empty name means
    // it has reported a signed-in Zoom account whose display name is still unavailable.
    public static string? ZoomProfileName => GetString("ZoomProfileName");

    public static string ZoomAgentName
    {
        get
        {
            string? profile = ZoomProfileName;
            string name = profile ?? LastZoomCallName;
            return name.Length > 0 || profile != null ? name : ZoomNameFallback.Trim();
        }
    }

    public static string LastZoomCallName
    {
        get
        {
            if (LastAgentName.Trim() is { Length: > 0 } name) return name;
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RSP-Audio-Recorder", "call-info.json");
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("agent", out var agent) && agent.ValueKind == JsonValueKind.String)
                    return agent.GetString()?.Trim() ?? "";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            return "";
        }
    }

    public static string? GetString(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(name) as string;
    }

    private static int Get(string name, int fallback)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue(name) is int v ? v : fallback;
    }

    private static void Set(string name, int value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void SetString(string name, string value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue(name, value ?? "", RegistryValueKind.String);
    }
}
