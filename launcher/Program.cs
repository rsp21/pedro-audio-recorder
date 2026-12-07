using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Native messaging host for the RSP Supply browser extension (On Call card).
// The browser starts this program, sends one length-prefixed JSON message on stdin and reads one reply on
// stdout (https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging).
//   {"action":"open"}        start RSP Supply Transcriber, or bring its running window to the front
//   {"action":"call-start"}  a call started: show the window and start listening into a new transcript
//                            (starts the Transcriber first if it isn't running)
//   {"action":"call-end"}    the call ended: stop listening and save (window stays open)
//   {"action":"call-info","agent","customer","number","callTime"}  names for the call's transcript (agent =
//                            microphone, customer = PC audio); also accepted with call-start
//   {"action":"zoom-profile","agent":"..."}         signed-in Zoom display name from the extension
//   {"action":"email","to","toName","customerName","agent","number","callTime","transcript"}
//                            Post Call's "Send email": the Transcriber writes the follow-up email from the
//                            call's transcript on the agent's ChatGPT plan and saves it to Outlook Drafts
//                            (or sends it). Signs in first in the browser if needed; can take minutes.
//   {"action":"account-status"}                     ChatGPT / Outlook connection and the email mode
//   {"action":"account-signin","account":"chatgpt"|"outlook"}
//                            starts that sign-in; replies with the page the extension opens in a tab
//   {"action":"account-wait","account"}              waits for that sign-in to finish (after the redirect)
//   {"action":"account-signout","account"}           signs out / disconnects
//   {"action":"email-mode","sendDirect":true|false}  follow-up emails: sent directly, or Outlook Drafts
//                            (all go to the running Transcriber, which keeps the tokens, over its API pipe)
//   {"action":"ping"}        report that the Transcriber is installed
// Registered by the Transcriber itself on start (AppSettings.RegisterNativeHost). No browser prompt.

const string AppExeName = "RSP Supply Transcriber.exe";
// Actions the running Transcriber answers (ApiServer.cs) rather than this launcher.
var AppActions = new HashSet<string> { "email", "account-status", "account-signin", "account-wait", "account-signout", "email-mode", "transcript", "chatgpt-token" };

var stdin = Console.OpenStandardInput();
var stdout = Console.OpenStandardOutput();

var message = ReadMessage(stdin);
string action = "";
string agent = "", customer = "", number = "", callTime = "";
bool? showOnCall = null;   // call-start: the extension's "Show RSP Supply Transcriber when a call starts"
try
{
    using var doc = JsonDocument.Parse(message ?? "{}");
    string Field(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    if (doc.RootElement.TryGetProperty("show", out var showValue) && showValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
        showOnCall = showValue.GetBoolean();
    action = Field("action");
    agent = Clip(Field("agent"));
    customer = Clip(Field("customer"));
    number = Clip(Field("number"));
    callTime = Clip(Field("callTime"));
}
catch (JsonException) { }

string appPath = Path.Combine(AppContext.BaseDirectory, AppExeName);
object reply;
if (!File.Exists(appPath))
{
    reply = new { ok = false, error = "RSP Supply Transcriber was not found next to its launcher.", path = appPath };
}
else if (action == "ping")
{
    reply = new { ok = true, installed = true };
}
else if (action == "zoom-profile" && OperatingSystem.IsWindows())
{
    try
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\RSP\AudioRecorder");
        key.SetValue("ZoomProfileName", agent, Microsoft.Win32.RegistryValueKind.String);
        reply = new { ok = true };
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
    {
        reply = new { ok = false, error = "Could not save the Zoom display name." };
    }
}
else if (action == "open")
{
    try
    {
        // A second launch signals the running copy to show its window, then exits (App.OnStartup).
        Process.Start(new ProcessStartInfo(appPath) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
        reply = new { ok = true };
    }
    catch (Exception ex)
    {
        reply = new { ok = false, error = ex.Message };
    }
}
else if (action == "call-start")
{
    try
    {
        if (agent.Length > 0 || customer.Length > 0 || number.Length > 0) WriteCallInfo(agent, customer, number, callTime);
        // The app reads it when the call starts: show the window, or only listen in the background.
        if (showOnCall is bool show && OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\RSP\AudioRecorder");
            key.SetValue("ShowOnCall", show ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
        }
        if (SignalRunningApp(@"Local\RSPAudioRecorder.CallStartEvent", allowForeground: true))
        {
            reply = new { ok = true, listening = true };
        }
        else
        {
            Process.Start(new ProcessStartInfo(appPath, "--call-start") { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory });
            reply = new { ok = true, listening = true, started = true };
        }
    }
    catch (Exception ex)
    {
        reply = new { ok = false, error = ex.Message };
    }
}
else if (action == "call-end")
{
    // Not running: nothing is listening, so there is nothing to stop.
    reply = SignalRunningApp(@"Local\RSPAudioRecorder.CallEndEvent", allowForeground: false)
        ? new { ok = true, stopped = true }
        : new { ok = true, stopped = false };
}
else if (AppActions.Contains(action))
{
    var request = (message != null ? JsonNode.Parse(message) as JsonObject : null) ?? new JsonObject();
    request.Remove("action");
    request["op"] = action;
    reply = CallApp(request, appPath);
}
else if (action == "call-info")
{
    // Not running: nothing to name (the names come again with the next call-start).
    WriteCallInfo(agent, customer, number, callTime);
    reply = new { ok = true, applied = SignalRunningApp(@"Local\RSPAudioRecorder.CallInfoEvent", allowForeground: false) };
}
else
{
    reply = new { ok = false, error = "unknown action" };
}

string replyJson = JsonSerializer.Serialize(reply);
WriteMessage(stdout, replyJson);
// The email reply carries the customer's address and the subject: log only the outcome.
// Email and account replies carry addresses, subjects and sign-in pages: log only the outcome.
Log($"action={action} origin={(args.Length > 0 ? args[0] : "")} reply={(AppActions.Contains(action) ? (reply is JsonObject j ? $"ok={j["ok"]} mode={j["mode"]} error={j["error"]}" : "?") : replyJson)}");
return;

static string Clip(string value) => value.Length > 120 ? value[..120] : value;

// One request to the running Transcriber's API pipe (ApiServer.cs); starts it in the background first.
static JsonObject CallApp(JsonObject request, string appPath)
{
    string pipeName = "RSPSupplyTranscriber.Api." + Environment.UserName;
    NamedPipeClientStream? pipe = null;
    bool started = false;
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (pipe == null)
    {
        var candidate = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
        try { candidate.Connect(1500); pipe = candidate; break; }
        catch (TimeoutException) { candidate.Dispose(); }
        catch (IOException) { candidate.Dispose(); }
        if (!started)
        {
            try { Process.Start(new ProcessStartInfo(appPath, "--background") { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory }); }
            catch (Exception ex) { return new JsonObject { ["ok"] = false, ["error"] = "RSP Supply Transcriber could not start: " + ex.Message }; }
            started = true;
        }
        if (DateTime.UtcNow > deadline) return new JsonObject { ["ok"] = false, ["error"] = "RSP Supply Transcriber didn't answer. Start it and try again." };
        Thread.Sleep(500);
    }
    using (pipe)
    {
        var bytes = new UTF8Encoding(false).GetBytes(request.ToJsonString() + "\n");
        pipe.Write(bytes, 0, bytes.Length);
        pipe.Flush();
        using var reader = new StreamReader(pipe, new UTF8Encoding(false));
        string? line = reader.ReadLine();
        try { return (line != null ? JsonNode.Parse(line) as JsonObject : null) ?? new JsonObject { ["ok"] = false, ["error"] = "RSP Supply Transcriber gave no answer." }; }
        catch (JsonException) { return new JsonObject { ["ok"] = false, ["error"] = "RSP Supply Transcriber gave an unreadable answer." }; }
    }
}

// %LOCALAPPDATA%\RSP-Audio-Recorder\call-info.json, read by the app (MainWindow.ApplyCallInfo).
static void WriteCallInfo(string agent, string customer, string number, string callTime)
{
    try
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "call-info.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { agent, customer, number, callTime, writtenAt = DateTime.UtcNow.ToString("o") }));
        File.Move(path + ".tmp", path, overwrite: true);
    }
    catch { }
}

// Sets one of the running Transcriber's named events (App.xaml.cs). False when it isn't running.
static bool SignalRunningApp(string eventName, bool allowForeground)
{
    try
    {
        using var ev = System.Threading.EventWaitHandle.OpenExisting(eventName);
        if (allowForeground) AllowSetForegroundWindow(-1);   // let it bring its window to the front
        ev.Set();
        return true;
    }
    catch (System.Threading.WaitHandleCannotBeOpenedException) { return false; }
}

[System.Runtime.InteropServices.DllImport("user32.dll")]
static extern bool AllowSetForegroundWindow(int pid);

// %LOCALAPPDATA%\RSP-Audio-Recorder\launcher.log: one line per request (never fails the request).
static void Log(string line)
{
    try
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir, "launcher.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
    }
    catch { }
}

static string? ReadMessage(Stream input)
{
    var header = new byte[4];
    int read = 0;
    while (read < 4)
    {
        int n = input.Read(header, read, 4 - read);
        if (n == 0) return null;
        read += n;
    }
    int length = BitConverter.ToInt32(header, 0);
    if (length <= 0 || length > 64 * 1024) return null;
    var body = new byte[length];
    read = 0;
    while (read < length)
    {
        int n = input.Read(body, read, length - read);
        if (n == 0) break;
        read += n;
    }
    return Encoding.UTF8.GetString(body, 0, read);
}

static void WriteMessage(Stream output, string json)
{
    var bytes = Encoding.UTF8.GetBytes(json);
    output.Write(BitConverter.GetBytes(bytes.Length), 0, 4);
    output.Write(bytes, 0, bytes.Length);
    output.Flush();
}
