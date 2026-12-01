using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace RSPAudioRecorder;

/// <summary>
/// The agent's Outlook mailbox through Microsoft Graph, for the follow-up email after a call.
/// App registration "RSP Supply Transcriber" in RSP Supply's Microsoft Entra ID: public client
/// ("Mobile and desktop" redirect http://localhost), no secret. Delegated permissions, asked for only
/// when needed:
///   Mail.ReadWrite  put the email in the agent's Drafts (the default)
///   Mail.Send       send it directly (only once the agent turns that on in Settings)
/// Authorization code + PKCE; the RSP Supply extension opens the sign-in page in the agent's browser
/// (ApiServer "account-signin"). Tokens stored encrypted (outlook.dat).
/// </summary>
public sealed class OutlookAccount
{
    public static OutlookAccount Instance { get; } = new();

    /// <summary>
    /// The NetSuite email relay (Email Capture plug-in "RSP Outlook Relay"): the email is addressed to
    /// <paramref name="Address"/> (shown as "Customer (customer@x)") with Reply-To "<paramref name="Marker"/>"
    /// &lt;customer@x&gt;. Sent from Outlook, it reaches NetSuite, which sends it to the customer, saves it on
    /// the customer record and captures the replies (like email sent from the record).
    /// </summary>
    public sealed record Relay(string Address, string Marker);

    // Entra ID app registration (RSP Supply tenant). Overridable in the registry for testing.
    private const string DefaultTenantId = "d386e200-d0de-4cfd-9064-8b4b33710aa6";
    private const string DefaultClientId = "1b71c216-1ba8-497c-94e5-efb2d0434d38";
    private static string TenantId => AppSettings.GetString("OutlookTenantId") is { Length: > 0 } t ? t : DefaultTenantId;
    private static string ClientId => AppSettings.GetString("OutlookClientId") is { Length: > 0 } c ? c : DefaultClientId;
    public static bool Configured => TenantId.Length > 0 && ClientId.Length > 0;

    public const string DraftScope = "Mail.ReadWrite";
    public const string SendScope = "Mail.Send";
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string StoreName = "outlook.dat";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private JsonObject _state;

    public event Action? Changed;

    private OutlookAccount()
    {
        _state = SecureStore.Read(StoreName) ?? new JsonObject();
    }

    private string S(string key) => (string?)_state[key] ?? "";
    private static string Authority => $"https://login.microsoftonline.com/{TenantId}/oauth2/v2.0";

    public bool SignedIn => S("refresh_token").Length > 0;
    public string Email => S("email");
    private HashSet<string> Granted => S("scopes").Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(s => s.Replace("https://graph.microsoft.com/", "", StringComparison.OrdinalIgnoreCase))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    public bool Has(string scope) => SignedIn && Granted.Contains(scope);

    private void Save()
    {
        try { SecureStore.Write(StoreName, _state); }
        catch (Exception ex) { MainWindow.Log($"outlook: could not save sign-in: {ex.GetType().Name}"); }
    }

    /// <summary>
    /// Signs in to Microsoft 365 and allows <paramref name="scope"/>. <paramref name="openUrl"/> gets the
    /// sign-in page (the extension opens it in a tab); without it the default browser opens it.
    /// </summary>
    public async Task SignInAsync(string scope, CancellationToken ct, Action<string>? openUrl = null)
    {
        if (!Configured) throw new AccountException("outlook", "Outlook isn't set up in this build of RSP Supply Transcriber.");
        await _lock.WaitAsync(ct);
        try
        {
            string verifier = OAuth.RandomUrlSafe(48);
            string state = OAuth.RandomUrlSafe(24);
            using var loopback = new OAuth.Loopback(0, ipv6: true);
            string redirect = $"http://localhost:{loopback.Port}/";
            // Keep what was already allowed, add what is needed now.
            var scopes = new HashSet<string>(Granted, StringComparer.OrdinalIgnoreCase) { scope };
            scopes.RemoveWhere(s => s is "openid" or "profile" or "email" or "offline_access");
            string scopeParam = "openid profile email offline_access " + string.Join(' ', scopes);
            var query = new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["response_type"] = "code",
                ["redirect_uri"] = redirect,
                ["response_mode"] = "query",
                ["scope"] = scopeParam,
                ["state"] = state,
                ["code_challenge"] = OAuth.Challenge(verifier),
                ["code_challenge_method"] = "S256",
                ["prompt"] = "select_account",
            };
            if (Email.Length > 0) query["login_hint"] = Email;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            (openUrl ?? OAuth.OpenBrowser)(Authority + "/authorize?" + OAuth.Query(query));
            MainWindow.Log($"outlook: sign-in started for {scope}");
            var cb = await loopback.WaitAsync("/", "Outlook is connected to RSP Supply. You can close this tab.", timeout.Token);
            if (cb.TryGetValue("error", out var error))
            {
                string description = cb.TryGetValue("error_description", out var d) ? d : "";
                MainWindow.Log($"outlook: sign-in returned {error} {description.Split('\n')[0]}");
                throw new AccountException("outlook", description.Contains("AADSTS65001") || description.Contains("admin")
                    ? "Your Microsoft 365 admin must approve RSP Supply Transcriber's mail permission first."
                    : error == "access_denied" ? "Outlook connection was cancelled." : $"Outlook sign-in failed ({error}).");
            }
            if (!cb.TryGetValue("state", out var gotState) || gotState != state || !cb.TryGetValue("code", out var code))
                throw new AccountException("outlook", "Outlook sign-in failed (the reply didn't match this sign-in). Try again.");

            var (status, body) = await OAuth.PostFormAsync(Authority + "/token", new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirect,
                ["code_verifier"] = verifier,
                ["scope"] = scopeParam,
            }, ct);
            if (status != 200 || body == null)
            {
                MainWindow.Log($"outlook: token exchange HTTP {status} {(string?)body?["error"]}");
                throw new AccountException("outlook", $"Outlook sign-in failed while finishing (HTTP {status}).");
            }
            var claims = OAuth.JwtPayload((string?)body["id_token"]);
            _state["email"] = (string?)claims?["preferred_username"] ?? (string?)claims?["email"] ?? Email;
            StoreTokens(body);
            Save();
            MainWindow.Log($"outlook: connected ({S("scopes")})");
        }
        finally { _lock.Release(); }
        Changed?.Invoke();
    }

    private void StoreTokens(JsonObject body)
    {
        _state["access_token"] = (string?)body["access_token"] ?? "";
        if ((string?)body["refresh_token"] is { Length: > 0 } refresh) _state["refresh_token"] = refresh;
        _state["expires_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + ((long?)body["expires_in"] ?? 3600);
        if ((string?)body["scope"] is { Length: > 0 } scope) _state["scopes"] = scope;
    }

    public void SignOut()
    {
        foreach (var key in new[] { "access_token", "refresh_token", "expires_at", "scopes" }) _state.Remove(key);
        Save();
        MainWindow.Log("outlook: disconnected");
        Changed?.Invoke();
    }

    private async Task<string> GetAccessTokenAsync(string scope, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!Has(scope)) throw new AccountException("outlook", "Connect Outlook first.", needsSignIn: true);
            if (S("access_token").Length > 0 && ((long?)_state["expires_at"] ?? 0) - 120 > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return S("access_token");
            var (status, body) = await OAuth.PostFormAsync(Authority + "/token", new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = S("refresh_token"),
                ["scope"] = "offline_access " + string.Join(' ', Granted.Where(s => s is not ("openid" or "profile" or "email" or "offline_access"))),
            }, ct);
            if (status == 200 && body != null && (string?)body["access_token"] is { Length: > 0 })
            {
                StoreTokens(body);
                Save();
                return S("access_token");
            }
            string error = (string?)body?["error"] ?? $"HTTP {status}";
            MainWindow.Log($"outlook: refresh failed: {error}");
            if (error is "invalid_grant" or "interaction_required")
            {
                foreach (var key in new[] { "access_token", "refresh_token", "expires_at" }) _state.Remove(key);
                Save();
                Changed?.Invoke();
                throw new AccountException("outlook", "Your Outlook connection expired. Connect Outlook again.", needsSignIn: true);
            }
            throw new AccountException("outlook", "Outlook is not reachable right now. Try again in a moment.");
        }
        finally { _lock.Release(); }
    }

    /// <summary>Saves the email in the agent's Drafts. Returns Outlook's link to it.</summary>
    public async Task<string> CreateDraftAsync(string to, string toName, string subject, string body, CancellationToken ct, Relay? relay = null)
    {
        var message = Message(to, toName, subject, body, relay);
        var result = await PostAsync("/me/messages", message, DraftScope, ct);
        MainWindow.Log("outlook: draft created");
        return (string?)result?["webLink"] ?? "";
    }

    /// <summary>Sends the email from the agent's mailbox (kept in Sent Items).</summary>
    public async Task SendAsync(string to, string toName, string subject, string body, CancellationToken ct, Relay? relay = null)
    {
        await PostAsync("/me/sendMail", new JsonObject { ["message"] = Message(to, toName, subject, body, relay), ["saveToSentItems"] = true }, SendScope, ct);
        MainWindow.Log("outlook: email sent");
    }

    private static JsonObject Message(string to, string toName, string subject, string body, Relay? relay = null)
    {
        var message = new JsonObject
        {
            ["subject"] = subject,
            ["body"] = new JsonObject { ["contentType"] = "Text", ["content"] = body },
        };
        if (relay != null && to.Length > 0)
        {
            // Via NetSuite: To the relay, named after the customer with the signed marker (Outlook on the web
            // keeps recipient names but can drop a draft's Reply-To); Reply-To the marker + customer as well.
            string shown = (toName.Length > 0 ? toName : to) + " (" + to + ") via NetSuite " + relay.Marker;
            message["toRecipients"] = new JsonArray(new JsonObject
            {
                ["emailAddress"] = new JsonObject { ["address"] = relay.Address, ["name"] = shown },
            });
            message["replyTo"] = new JsonArray(new JsonObject
            {
                ["emailAddress"] = new JsonObject { ["address"] = to, ["name"] = relay.Marker },
            });
        }
        else if (to.Length > 0)
            message["toRecipients"] = new JsonArray(new JsonObject
            {
                ["emailAddress"] = new JsonObject { ["address"] = to, ["name"] = toName.Length > 0 ? toName : to },
            });
        return message;
    }

    private async Task<JsonObject?> PostAsync(string path, JsonObject payload, string scope, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            string token = await GetAccessTokenAsync(scope, ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, Graph + path)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await OAuth.Http.SendAsync(req, ct);
            string text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode) return text.Length > 0 ? JsonNode.Parse(text) as JsonObject : null;
            string code = "";
            try { code = (string?)JsonNode.Parse(text)?["error"]?["code"] ?? ""; } catch { }
            MainWindow.Log($"outlook: {path} HTTP {(int)resp.StatusCode} {code}");
            if ((int)resp.StatusCode == 401 && attempt == 0)
            {
                _state["expires_at"] = 0;   // force a refresh and try once more
                continue;
            }
            throw new AccountException("outlook", (int)resp.StatusCode == 403
                ? "Outlook refused this (missing permission). Connect Outlook again in the RSP Supply extension's Settings."
                : $"Outlook couldn't save the email (HTTP {(int)resp.StatusCode}{(code.Length > 0 ? ", " + code : "")}).");
        }
    }
}
