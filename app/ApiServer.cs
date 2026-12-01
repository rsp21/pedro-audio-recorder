using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace RSPAudioRecorder;

/// <summary>
/// Requests from the RSP Supply browser extension (through the launcher, the native messaging host),
/// on a named pipe only this Windows user can open: one JSON line in, one JSON line out.
///   {"op":"account-status"}   ChatGPT / Outlook connection and the follow-up email mode
///   {"op":"account-signin", "account":"chatgpt"|"outlook"}
///       starts that sign-in and replies with the sign-in page ("url"); the extension opens it in a tab
///       and the redirect comes back to this app, which keeps the tokens. A new sign-in replaces one
///       still waiting.
///   {"op":"account-wait", "account"}     waits (up to 90 s) for that sign-in to finish
///   {"op":"account-signout", "account"}  signs out of ChatGPT (revokes) / disconnects Outlook
///   {"op":"email-mode", "sendDirect"}    follow-up emails: sent directly, or saved to Outlook Drafts
///   {"op":"email", "to", "toName", "customerName", "agent", "number", "callTime", "transcript",
///    "relayAddress", "relayMarker"}
///       writes the follow-up email for that call and saves it to Outlook Drafts (or sends it). With the
///       NetSuite relay (from the DOTA server, /8x8-emailRelayPrepare) it is addressed to NetSuite, which
///       sends it to the customer and saves it on the customer record (OutlookAccount.Relay).
///       Not connected yet: {"ok":false, "needsSignIn":true, "account"}; the extension signs in, retries.
/// Sign-in starts only from the extension: the agent connects ChatGPT and Outlook there.
/// The app does this (not the launcher) so it alone refreshes the rotating sign-in tokens.
/// </summary>
public static class ApiServer
{
    public static string PipeName => "RSPSupplyTranscriber.Api." + Environment.UserName;

    /// <summary>Set by the main window: the call transcript closest to a call time (UTC), else the latest call.</summary>
    public static Func<DateTime?, Task<Session?>>? FindCallSession;
    /// <summary>Set by the main window: shows it.</summary>
    public static Action? ShowWindow;

    public static void Start()
    {
        var thread = new Thread(() => Loop().GetAwaiter().GetResult()) { IsBackground = true, Name = "api-pipe" };
        thread.Start();
    }

    private static async Task Loop()
    {
        while (true)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 8, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                await pipe.WaitForConnectionAsync();
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => Serve(connected));
            }
            catch (Exception ex)
            {
                MainWindow.Log($"api: pipe error {ex.GetType().Name}: {ex.Message}");
                pipe?.Dispose();
                await Task.Delay(2000);
            }
        }
    }

    private static async Task Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            JsonObject reply;
            try
            {
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                string? line = await reader.ReadLineAsync();
                var request = line != null ? JsonNode.Parse(line) as JsonObject : null;
                reply = await Handle(request ?? new JsonObject());
            }
            catch (AccountException ex)
            {
                reply = new JsonObject { ["ok"] = false, ["error"] = ex.Message, ["account"] = ex.Account, ["needsSignIn"] = ex.NeedsSignIn };
            }
            catch (OperationCanceledException)
            {
                reply = new JsonObject { ["ok"] = false, ["error"] = "That took too long or was cancelled. Try again." };
            }
            catch (Exception ex)
            {
                MainWindow.Log($"api: request failed {ex.GetType().Name}: {ex.Message}");
                reply = new JsonObject { ["ok"] = false, ["error"] = "RSP Supply Transcriber couldn't finish this: " + ex.Message };
            }
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(reply.ToJsonString() + "\n");
                await pipe.WriteAsync(bytes);
                await pipe.FlushAsync();
                pipe.WaitForPipeDrain();
            }
            catch (IOException) { }
        }
    }

    private static string Str(JsonObject o, string key, int max = 200)
    {
        string v = ((string?)o[key] ?? "").Trim();
        return v.Length > max ? v[..max] : v;
    }

    private static async Task<JsonObject> Handle(JsonObject request)
    {
        switch (Str(request, "op"))
        {
            case "status":
            case "account-status":
                return Status();
            case "account-signin":
                return await SignIn(Str(request, "account"));
            case "account-wait":
                return await SignInWait(Str(request, "account"));
            case "account-signout":
                return await SignOut(Str(request, "account"));
            case "email-mode":
                AppSettings.EmailSendDirect = request["sendDirect"] is JsonValue v && v.TryGetValue<bool>(out bool direct) && direct;
                MainWindow.Log($"api: follow-up emails {(AppSettings.EmailSendDirect ? "sent directly" : "saved to Drafts")}");
                return Status();
            case "email":
                return await Email(request);
            case "transcript":
                return await CallTranscript(request);
            case "chatgpt-token":
                ChatGptAccount.Instance.UseExtensionToken(request);
                return new JsonObject { ["ok"] = true };
            default:
                return new JsonObject { ["ok"] = false, ["error"] = "unknown request" };
        }
    }

    // ------------------------------------------------------------------ accounts

    private static JsonObject Status()
    {
        var chat = ChatGptAccount.Instance;
        var outlook = OutlookAccount.Instance;
        return new JsonObject
        {
            ["ok"] = true,
            ["chatgpt"] = new JsonObject
            {
                ["signedIn"] = chat.SignedIn,
                ["email"] = chat.Email,
                ["name"] = chat.Name,
                ["plan"] = chat.Plan,
                ["model"] = chat.Model,
                ["signingIn"] = IsPending("chatgpt"),
            },
            ["outlook"] = new JsonObject
            {
                ["configured"] = OutlookAccount.Configured,
                ["signedIn"] = outlook.SignedIn,
                ["email"] = outlook.Email,
                ["drafts"] = outlook.Has(OutlookAccount.DraftScope),
                ["send"] = outlook.Has(OutlookAccount.SendScope),
                ["signingIn"] = IsPending("outlook"),
            },
            ["sendDirect"] = AppSettings.EmailSendDirect,
        };
    }

    private sealed class Pending
    {
        public readonly CancellationTokenSource Cts = new(TimeSpan.FromMinutes(10));
        public Task Task = Task.CompletedTask;
    }

    private static readonly Dictionary<string, Pending> _pending = new();
    private static readonly object _pendingLock = new();

    private static bool IsPending(string account)
    {
        lock (_pendingLock) return _pending.TryGetValue(account, out var p) && !p.Task.IsCompleted;
    }

    private static async Task<JsonObject> SignIn(string account)
    {
        if (account is not ("chatgpt" or "outlook")) return new JsonObject { ["ok"] = false, ["error"] = "unknown account" };
        if (account == "outlook" && !OutlookAccount.Configured)
            throw new AccountException("outlook", "Outlook isn't set up in this build of RSP Supply Transcriber.");

        // ChatGPT: the device page and the one-time code the agent enters there. Outlook: the sign-in page.
        var urlReady = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new Pending();
        lock (_pendingLock)
        {
            if (_pending.TryGetValue(account, out var old)) old.Cts.Cancel();   // the agent started over
            _pending[account] = pending;
        }
        // Outlook: the permission the current email mode needs (keeps what was allowed before).
        pending.Task = account == "chatgpt"
            ? ChatGptAccount.Instance.SignInAsync(pending.Cts.Token,
                (url, code) => urlReady.TrySetResult(new JsonObject { ["ok"] = true, ["url"] = url, ["userCode"] = code }))
            : OutlookAccount.Instance.SignInAsync(
                AppSettings.EmailSendDirect ? OutlookAccount.SendScope : OutlookAccount.DraftScope, pending.Cts.Token,
                url => urlReady.TrySetResult(new JsonObject { ["ok"] = true, ["url"] = url }));
        _ = pending.Task.ContinueWith(t =>
        {
            if (t.IsFaulted) MainWindow.Log($"api: {account} sign-in ended: {t.Exception?.InnerException?.GetType().Name}");
        }, TaskScheduler.Default);
        MainWindow.Log($"api: {account} sign-in requested by the extension");

        var first = await Task.WhenAny(urlReady.Task, pending.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        if (first == urlReady.Task) return urlReady.Task.Result;
        if (first == pending.Task) await pending.Task;   // failed before the page: throws the reason
        return new JsonObject { ["ok"] = false, ["error"] = "The sign-in didn't start. Try again." };
    }

    private static async Task<JsonObject> SignInWait(string account)
    {
        Pending? pending;
        lock (_pendingLock) _pending.TryGetValue(account, out pending);
        if (pending == null) return Status();
        var first = await Task.WhenAny(pending.Task, Task.Delay(TimeSpan.FromSeconds(90)));
        if (first != pending.Task)
            return new JsonObject { ["ok"] = false, ["pending"] = true, ["error"] = "Still waiting for the sign-in in the browser." };
        lock (_pendingLock) { if (_pending.TryGetValue(account, out var current) && current == pending) _pending.Remove(account); }
        await pending.Task;   // throws AccountException / OperationCanceledException when it failed
        return Status();
    }

    private static async Task<JsonObject> SignOut(string account)
    {
        lock (_pendingLock) { if (_pending.Remove(account, out var p)) p.Cts.Cancel(); }
        if (account == "chatgpt") await ChatGptAccount.Instance.SignOutAsync();
        else if (account == "outlook") OutlookAccount.Instance.SignOut();
        else return new JsonObject { ["ok"] = false, ["error"] = "unknown account" };
        MainWindow.Log($"api: {account} signed out from the extension");
        return Status();
    }

    // ------------------------------------------------------------------ call transcript

    /// <summary>
    /// Post Call's transcript: the finished call transcript that started within 10 minutes of the call
    /// time (UTC), as "Name: text" lines. Without a call time nothing is returned (no guessing).
    /// {"ok":true, "found":false} when there is none; Post Call then uses Zoom / Deepgram.
    /// </summary>
    private static async Task<JsonObject> CallTranscript(JsonObject request)
    {
        if (!DateTime.TryParse(Str(request, "callTime"), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var callTime))
            return new JsonObject { ["ok"] = true, ["found"] = false, ["reason"] = "no call time" };
        Session? session = FindCallSession != null ? await FindCallSession(callTime) : null;
        string text = session != null ? CallAssist.PlainTranscript(session) : "";
        MainWindow.Log($"api: transcript for Post Call: {(text.Length > 0 ? $"{text.Length} chars" : "none")}");
        if (text.Length == 0) return new JsonObject { ["ok"] = true, ["found"] = false };
        return new JsonObject
        {
            ["ok"] = true,
            ["found"] = true,
            ["text"] = text,
            ["started"] = session!.Started.ToUniversalTime().ToString("o"),
        };
    }

    // ------------------------------------------------------------------ follow-up email

    private static async Task<JsonObject> Email(JsonObject request)
    {
        // Both accounts first, so a sign-in never throws away a written email.
        CallAssist.EnsureEmailAccounts(Str(request, "to"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        DateTime? callTime = DateTime.TryParse(Str(request, "callTime"), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
        Session? session = FindCallSession != null ? await FindCallSession(callTime) : null;
        string transcript = session != null ? CallAssist.TranscriptText(session, includePending: false) : "";
        string fallback = ((string?)request["transcript"] ?? "").Trim();
        if (transcript.Length < 40 && fallback.Length > transcript.Length) transcript = fallback.Length > 30000 ? fallback[^30000..] : fallback;
        MainWindow.Log($"api: email for call {(session != null ? "transcript found" : "without a Transcriber transcript")}, {transcript.Length} chars");

        // The NetSuite relay: only NetSuite's own email capture domain and a well-formed marker.
        string relayAddress = Str(request, "relayAddress").ToLowerInvariant();
        string relayMarker = Str(request, "relayMarker");
        OutlookAccount.Relay? relay =
            System.Text.RegularExpressions.Regex.IsMatch(relayAddress, @"^[a-z0-9._-]+@\d+\.email\.netsuite\.com$")
            && System.Text.RegularExpressions.Regex.IsMatch(relayMarker, @"^(ref \d+-\d{5}-[0-9a-f]{12}|rsp-relay \d+ \d+ [0-9a-f]{24})$")
                ? new OutlookAccount.Relay(relayAddress, relayMarker) : null;

        var r = new CallAssist.EmailRequest(
            To: Str(request, "to"),
            ToName: Str(request, "toName").Length > 0 ? Str(request, "toName") : CallAssist.CleanCustomerName(Str(request, "customerName")),
            CustomerName: Str(request, "customerName"),
            AgentName: Str(request, "agent"),
            Transcript: transcript,
            Participants: CallAssist.ParticipantsFor(session, Str(request, "agent"), Str(request, "customerName"), Str(request, "number")),
            Relay: relay);
        var result = await CallAssist.FollowUpEmailAsync(r, cts.Token);
        MainWindow.Log($"api: email {result.Mode}{(relay != null ? " via NetSuite" : "")}");
        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = result.Mode,
            ["subject"] = result.Subject,
            ["webLink"] = result.WebLink,
            ["to"] = r.To,
            ["viaNetSuite"] = relay != null && r.To.Length > 0,
        };
    }
}
