using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RSPAudioRecorder;

/// <summary>
/// The agent's ChatGPT plan pays for the app's AI requests (no API key), through ChatGPT's Codex
/// sign-in with a device code, the same way Hermes Agent and the Codex CLI connect:
///   1. POST auth.openai.com/api/accounts/deviceauth/usercode  -> a one-time code (15 minutes)
///   2. the agent opens https://auth.openai.com/codex/device, signs in and enters the code
///   3. POST .../deviceauth/token is polled until it returns an authorization code + PKCE verifier
///   4. POST auth.openai.com/oauth/token exchanges it (redirect_uri .../deviceauth/callback)
/// Requests go to https://chatgpt.com/backend-api/codex/responses (Responses API, streamed,
/// store=false) with the account headers from the token, identified as RSP Supply Transcriber
/// (originator), as OpenAI asks of third-party apps. Usage counts against the agent's Codex limits.
/// The agent starts the sign-in from the RSP Supply browser extension (Settings, or Post Call's Send
/// email), which shows the code (ApiServer "account-signin"). Tokens are stored encrypted for the
/// Windows user (chatgpt.dat); only this app refreshes them (refresh tokens are single-use).
/// </summary>
public sealed class ChatGptAccount
{
    public static ChatGptAccount Instance { get; } = new();

    private const string Issuer = "https://auth.openai.com";
    private const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";   // ChatGPT Codex sign-in
    public const string DeviceUrl = Issuer + "/codex/device";
    private const string UserCodeUrl = Issuer + "/api/accounts/deviceauth/usercode";
    private const string PollUrl = Issuer + "/api/accounts/deviceauth/token";
    private const string TokenUrl = Issuer + "/oauth/token";
    private const string DeviceRedirect = Issuer + "/deviceauth/callback";
    private const string CodexBase = "https://chatgpt.com/backend-api/codex";
    private const string Originator = "rsp-supply-transcriber";
    private const string StoreName = "chatgpt.dat";

    public const string SignInHint =
        "Sign in with ChatGPT in the RSP Supply browser extension: click the extension, the gear (Settings), then Sign in with ChatGPT.";

    private static readonly string[] TerminalRefreshErrors =
        { "invalid_grant", "invalid_token", "refresh_token_expired", "refresh_token_invalidated", "refresh_token_reused" };

    private readonly SemaphoreSlim _lock = new(1, 1);
    private JsonObject _state;

    public event Action? Changed;

    private ChatGptAccount()
    {
        _state = SecureStore.Read(StoreName) ?? new JsonObject();
        // Sign-ins from the first version (the "Sign in with ChatGPT" app flow) don't work here.
        if (S("method") is not ("device" or "extension") && S("refresh_token").Length > 0) { _state = new JsonObject(); Save(); }
    }

    /// <summary>The sign-in belongs to the RSP Supply extension, which refreshes it and sends each new access token.</summary>
    public bool Borrowed => S("method") == "extension";

    /// <summary>
    /// The RSP Supply extension's ChatGPT sign-in (ApiServer "chatgpt-token"): only the access token and the
    /// account headers, never the refresh token, so the extension alone refreshes it (they are single-use).
    /// </summary>
    public void UseExtensionToken(JsonObject request)
    {
        string token = ((string?)request["accessToken"] ?? "").Trim();
        if (request["signOut"] is JsonValue so && so.TryGetValue<bool>(out bool signOut) && signOut)
        {
            if (Borrowed) { _ = SignOutAsync(); }
            return;
        }
        if (token.Length < 20 || token.Length > 20000) throw new AccountException("chatgpt", "The extension sent an invalid ChatGPT sign-in.");
        _lock.Wait();
        try
        {
            string model = S("model");
            var models = new JsonArray();
            foreach (var m in (request["models"] as JsonArray ?? new JsonArray()).Select(n => ((string?)n ?? "").Trim()).Where(m => m.Length > 0 && m.Length < 100).Distinct().Take(50))
                models.Add(m);
            var list = models.Select(n => (string?)n ?? "").ToList();
            string extensionModel = ((string?)request["model"] ?? "").Trim();
            _state = new JsonObject
            {
                ["method"] = "extension",
                ["access_token"] = token,
                ["expires_at"] = (long?)request["expiresAt"] ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600,
                ["account_id"] = ((string?)request["accountId"] ?? "").Trim(),
                ["residency"] = ((string?)request["residency"] ?? "").Trim(),
                ["plan"] = ((string?)request["plan"] ?? "").Trim(),
                ["email"] = ((string?)request["email"] ?? "").Trim(),
                ["name"] = ((string?)request["name"] ?? "").Trim(),
                ["models"] = models,
                // Keep the model picked in this app's Settings while the account still has it.
                ["model"] = list.Contains(model) ? model : list.Contains(extensionModel) ? extensionModel : list.FirstOrDefault() ?? "",
                ["saved_at"] = DateTimeOffset.UtcNow.ToString("o"),
            };
            Save();
        }
        finally { _lock.Release(); }
        MainWindow.Log($"chatgpt: using the extension's sign-in (plan {Plan})");
        Changed?.Invoke();
    }

    private string S(string key) => (string?)_state[key] ?? "";

    public bool SignedIn => S("refresh_token").Length > 0 || (Borrowed && S("access_token").Length > 0);
    public string Email => S("email");
    public string Name => S("name");
    /// <summary>ChatGPT plan of the signed-in account ("business", "plus", …).</summary>
    public string Plan => S("plan");

    /// <summary>The model used for AI requests (from the account's model list).</summary>
    public string Model
    {
        get => S("model");
        set { _state["model"] = value; Save(); Changed?.Invoke(); }
    }

    public IReadOnlyList<string> Models =>
        (_state["models"] as JsonArray)?.Select(n => (string?)n ?? "").Where(m => m.Length > 0).ToList() ?? new List<string>();

    private void Save()
    {
        try { SecureStore.Write(StoreName, _state); }
        catch (Exception ex) { MainWindow.Log($"chatgpt: could not save sign-in: {ex.GetType().Name}"); }
    }

    // ------------------------------------------------------------------ sign in / out

    /// <summary>
    /// Device-code sign-in. <paramref name="onCode"/> gets the page and the one-time code to show the
    /// agent (the extension shows them); then this waits (up to 15 minutes) for the agent to enter it.
    /// </summary>
    public async Task SignInAsync(CancellationToken ct, Action<string, string>? onCode = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var (status, codeBody) = await PostJsonAsync(UserCodeUrl, new JsonObject { ["client_id"] = ClientId }, ct);
            string deviceAuthId = (string?)codeBody?["device_auth_id"] ?? "";
            string userCode = (string?)codeBody?["user_code"] ?? (string?)codeBody?["usercode"] ?? "";
            if (status == 429) throw new AccountException("chatgpt", "ChatGPT is limiting sign-in attempts right now. Wait a minute and try again.");
            if (status != 200 || deviceAuthId.Length == 0 || userCode.Length == 0)
            {
                MainWindow.Log($"chatgpt: device code request HTTP {status}");
                throw new AccountException("chatgpt", $"ChatGPT sign-in couldn't start (HTTP {status}). Try again.");
            }
            int interval = int.TryParse(codeBody?["interval"]?.ToString(), out int i) ? Math.Clamp(i, 3, 30) : 5;
            MainWindow.Log("chatgpt: device sign-in started, waiting for the code to be entered");
            onCode?.Invoke(DeviceUrl, userCode);

            // Poll until the agent enters the code (403/404 mean "not yet").
            JsonObject? grant = null;
            var deadline = DateTime.UtcNow.AddMinutes(15);
            int blips = 0;
            while (grant == null)
            {
                if (DateTime.UtcNow > deadline) throw new AccountException("chatgpt", "The ChatGPT code expired (15 minutes). Sign in again.");
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                int pollStatus;
                JsonObject? pollBody;
                try { (pollStatus, pollBody) = await PostJsonAsync(PollUrl, new JsonObject { ["device_auth_id"] = deviceAuthId, ["user_code"] = userCode }, ct); }
                catch (HttpRequestException) { if (++blips >= 6) throw; continue; }
                blips = 0;
                if (pollStatus == 200) grant = pollBody;
                else if (pollStatus is not (403 or 404))
                {
                    MainWindow.Log($"chatgpt: device sign-in poll HTTP {pollStatus}");
                    throw new AccountException("chatgpt", $"ChatGPT sign-in failed (HTTP {pollStatus}). Try again.");
                }
            }

            string code = (string?)grant["authorization_code"] ?? "";
            string verifier = (string?)grant["code_verifier"] ?? "";
            if (code.Length == 0 || verifier.Length == 0)
                throw new AccountException("chatgpt", "ChatGPT sign-in failed (no authorization code).");
            var (tokenStatus, body) = await OAuth.PostFormAsync(TokenUrl, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = DeviceRedirect,
                ["client_id"] = ClientId,
                ["code_verifier"] = verifier,
            }, ct);
            if (tokenStatus != 200 || body == null || ((string?)body["access_token"] ?? "").Length == 0)
            {
                MainWindow.Log($"chatgpt: token exchange HTTP {tokenStatus} {body?["error"]?.ToJsonString()}");
                throw new AccountException("chatgpt", $"ChatGPT sign-in failed while finishing (HTTP {tokenStatus}). Try again.");
            }

            var claims = OAuth.JwtPayload((string?)body["id_token"]);
            _state = new JsonObject
            {
                ["method"] = "device",
                ["model"] = S("model"),
                ["email"] = (string?)claims?["email"] ?? "",
                ["name"] = (string?)claims?["name"] ?? "",
            };
            StoreTokens(body);
            Save();
            MainWindow.Log($"chatgpt: signed in (plan {Plan})");
        }
        finally { _lock.Release(); }

        await RefreshModelsAsync(ct).ConfigureAwait(true);
        Changed?.Invoke();
    }

    private void StoreTokens(JsonObject body)
    {
        string access = (string?)body["access_token"] ?? "";
        _state["access_token"] = access;
        if ((string?)body["refresh_token"] is { Length: > 0 } refresh) _state["refresh_token"] = refresh;
        if ((string?)body["id_token"] is { Length: > 0 } id) _state["id_token"] = id;
        var claims = OAuth.JwtPayload(access);
        long exp = (long?)claims?["exp"] ?? 0;
        long expiresIn = (long?)body["expires_in"] ?? 3600;
        _state["expires_at"] = exp > 0 ? exp : DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expiresIn;
        // Workspace headers the Codex backend needs (from the access token).
        var auth = claims?["https://api.openai.com/auth"] as JsonObject
                   ?? OAuth.JwtPayload((string?)_state["id_token"])?["https://api.openai.com/auth"] as JsonObject;
        if ((string?)auth?["chatgpt_account_id"] is { Length: > 0 } account) _state["account_id"] = account;
        if ((string?)auth?["chatgpt_plan_type"] is { Length: > 0 } plan) _state["plan"] = plan;
        string residency = (string?)auth?["chatgpt_data_residency"] ?? (string?)auth?["chatgpt_compute_residency"] ?? "";
        if (residency.Length > 0) _state["residency"] = residency;
        _state["saved_at"] = DateTimeOffset.UtcNow.ToString("o");
    }

    /// <summary>Signs out on this PC (the agent can also remove it in ChatGPT's settings).</summary>
    public async Task SignOutAsync()
    {
        await _lock.WaitAsync();
        try
        {
            string model = S("model");
            _state = new JsonObject { ["method"] = "device", ["model"] = model };
            Save();
            MainWindow.Log("chatgpt: signed out");
        }
        finally { _lock.Release(); }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ tokens

    /// <summary>A valid access token, refreshed when close to expiry. Throws AccountException when signed out.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct, bool forceRefresh = false)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!SignedIn) throw new AccountException("chatgpt", SignInHint, needsSignIn: true);
            long expiresAt = (long?)_state["expires_at"] ?? 0;
            if (Borrowed)
            {
                // The extension refreshes it (and sends the new one) well before it expires.
                if (!forceRefresh && expiresAt - 60 > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return S("access_token");
                throw new AccountException("chatgpt", "Your ChatGPT sign-in needs a refresh from the RSP Supply extension: open the browser with the extension (it refreshes on its own), or sign in again there.", needsSignIn: true);
            }
            if (!forceRefresh && S("access_token").Length > 0 && expiresAt - 300 > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return S("access_token");

            var (status, body) = await OAuth.PostFormAsync(TokenUrl, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = S("refresh_token"),
                ["client_id"] = ClientId,
            }, ct);
            if (status == 200 && body != null && (string?)body["access_token"] is { Length: > 0 })
            {
                StoreTokens(body);
                Save();
                return S("access_token");
            }
            string error = (body?["error"] as JsonObject)?["code"]?.ToString() ?? body?["error"]?.ToString() ?? $"HTTP {status}";
            MainWindow.Log($"chatgpt: refresh failed: {error}");
            if (TerminalRefreshErrors.Contains(error) || status == 401)
            {
                _state.Remove("refresh_token");
                _state.Remove("access_token");
                Save();
                Changed?.Invoke();
                throw new AccountException("chatgpt", "Your ChatGPT sign-in expired. " + SignInHint, needsSignIn: true);
            }
            throw new AccountException("chatgpt", status == 429
                ? "ChatGPT is busy right now. Try again in a minute."
                : "ChatGPT is not reachable right now. Try again in a moment.");
        }
        finally { _lock.Release(); }
    }

    private HttpRequestMessage CodexRequest(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, CodexBase + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("originator", Originator);
        req.Headers.TryAddWithoutValidation("User-Agent", $"RSPSupplyTranscriber/{typeof(ChatGptAccount).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"} (RSP Supply)");
        if (S("account_id").Length > 0) req.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", S("account_id"));
        if (S("residency").Length > 0) req.Headers.TryAddWithoutValidation("x-openai-internal-codex-residency", S("residency"));
        return req;
    }

    /// <summary>Reads the models this account may use, best first.</summary>
    public async Task RefreshModelsAsync(CancellationToken ct)
    {
        try
        {
            string token = await GetAccessTokenAsync(ct);
            var ranked = new List<(int Rank, string Slug)>();
            // The newest client version lists everything the account may use; 0.0.0 is the fallback.
            foreach (string version in new[] { "99.0.0", "0.0.0" })
            {
                using var req = CodexRequest(HttpMethod.Get, "/models?client_version=" + version, token);
                using var resp = await OAuth.Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) { MainWindow.Log($"chatgpt: model list HTTP {(int)resp.StatusCode}"); continue; }
                var items = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["models"] as JsonArray;
                foreach (var item in (items ?? new JsonArray()).OfType<JsonObject>())
                {
                    string slug = ((string?)item["slug"] ?? "").Trim();
                    string visibility = (item["visibility"]?.ToString() ?? "").ToLowerInvariant();
                    if (slug.Length == 0 || visibility is "hide" or "hidden") continue;
                    int rank = item["priority"] is JsonValue p && p.TryGetValue<int>(out int r) ? r : 10000;
                    ranked.Add((rank, slug));
                }
                if (ranked.Count > 0) break;
            }
            if (ranked.Count == 0) return;
            var models = new JsonArray();
            foreach (var slug in ranked.OrderBy(x => x.Rank).ThenBy(x => x.Slug).Select(x => x.Slug).Distinct()) models.Add(slug);
            _state["models"] = models;
            var list = Models;
            if (!list.Contains(Model)) _state["model"] = list[0];
            Save();
            MainWindow.Log($"chatgpt: {list.Count} models available, using {Model}");
        }
        catch (AccountException) { throw; }
        catch (Exception ex) { MainWindow.Log($"chatgpt: model list failed: {ex.GetType().Name}"); }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ AI requests

    /// <summary>
    /// Streams a Responses API answer on the agent's ChatGPT plan. onDelta gets each piece of text as
    /// it arrives. Returns the full text. Throws AccountException with a message for the agent on
    /// sign-in and usage-limit problems.
    /// </summary>
    public async Task<string> AskAsync(string instructions, string input, Action<string>? onDelta, CancellationToken ct, bool lowEffort = true)
    {
        if (Model.Length == 0) await RefreshModelsAsync(ct);
        if (Model.Length == 0) throw new AccountException("chatgpt", "No ChatGPT model is available for this account.");
        // ChatGPT is sometimes briefly overloaded: try again twice, the last time on the account's next model.
        string model = Model;
        string alternate = Models.FirstOrDefault(m => m != model) ?? model;
        var attempts = new (string Model, int DelayMs)[] { (model, 0), (model, 1500), (alternate, 2500) };
        string? lastCode = null;
        foreach (var (attemptModel, delayMs) in attempts)
        {
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            try { return await AskOnceAsync(attemptModel, instructions, input, onDelta, ct, lowEffort); }
            catch (BusyException busy)
            {
                lastCode = busy.Code;
                MainWindow.Log($"chatgpt: busy ({busy.Code}) on {attemptModel}, trying again");
            }
        }
        throw new AccountException("chatgpt", FriendlyError(503, lastCode ?? "server_is_overloaded", null));
    }

    /// <summary>ChatGPT was busy before any text arrived, so the request can simply be repeated.</summary>
    private sealed class BusyException(string? code) : Exception("ChatGPT is busy") { public string? Code { get; } = code; }

    private static readonly string[] BusyCodes =
        { "server_is_overloaded", "server_error", "internal_error", "overloaded", "service_unavailable", "slow_down", "rate_limit_exceeded" };

    private static bool IsBusy(int status, string? code) =>
        (code != null && BusyCodes.Contains(code))
        || status is 500 or 502 or 503 or 504 or 520 or 522 or 524 or 529
        || (status == 429 && code is not ("usage_limit_reached" or "usage_not_included"));

    private async Task<string> AskOnceAsync(string model, string instructions, string input, Action<string>? onDelta, CancellationToken ct, bool lowEffort)
    {
        bool retried = false, withEffort = lowEffort;
        while (true)
        {
            string token = await GetAccessTokenAsync(ct, forceRefresh: retried);
            var body = new JsonObject
            {
                ["model"] = model,
                ["instructions"] = instructions,
                ["input"] = new JsonArray(new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = input }),
                }),
                ["store"] = false,
                ["stream"] = true,
            };
            if (withEffort) body["reasoning"] = new JsonObject { ["effort"] = "low" };
            using var req = CodexRequest(HttpMethod.Post, "/responses", token);
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            HttpResponseMessage resp;
            try { resp = await OAuth.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (HttpRequestException ex) { MainWindow.Log($"chatgpt: connection failed {ex.HttpRequestError}"); throw new BusyException("connection"); }
            using var respScope = resp;
            if (!resp.IsSuccessStatusCode)
            {
                string text = await resp.Content.ReadAsStringAsync(ct);
                var (code, detail) = ParseError(text);
                MainWindow.Log($"chatgpt: responses HTTP {(int)resp.StatusCode} {code}");
                if (withEffort && (int)resp.StatusCode == 400 && (detail ?? "").Contains("reasoning", StringComparison.OrdinalIgnoreCase))
                {
                    withEffort = false;   // this model takes no reasoning setting
                    continue;
                }
                if ((int)resp.StatusCode == 401 && !retried) { retried = true; continue; }
                if (IsBusy((int)resp.StatusCode, code)) throw new BusyException(code ?? $"HTTP {(int)resp.StatusCode}");
                throw new AccountException("chatgpt", FriendlyError((int)resp.StatusCode, code, detail), needsSignIn: (int)resp.StatusCode == 401);
            }

            var full = new StringBuilder();
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            bool completed = false;
            string? line;
            while (true)
            {
                try { line = await reader.ReadLineAsync(ct); }
                catch (IOException) when (full.Length == 0) { throw new BusyException("connection"); }
                if (line == null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") continue;
                JsonObject? ev;
                try { ev = JsonNode.Parse(data) as JsonObject; } catch (JsonException) { continue; }
                switch ((string?)ev?["type"])
                {
                    case "response.output_text.delta":
                        string delta = (string?)ev!["delta"] ?? "";
                        full.Append(delta);
                        onDelta?.Invoke(delta);
                        break;
                    case "response.completed":
                    case "response.incomplete":   // cut short: keep what arrived
                        completed = true;
                        break;
                    case "response.failed":
                    case "error":
                    {
                        var err = ev!["response"]?["error"] ?? ev["error"] ?? ev;
                        string? code = err?["code"]?.ToString() ?? err?["type"]?.ToString();
                        MainWindow.Log($"chatgpt: response failed {code}");
                        // Busy before any text: the caller asks again. Mid-answer: report it.
                        if (full.Length == 0 && IsBusy(0, code)) throw new BusyException(code);
                        throw new AccountException("chatgpt", FriendlyError(0, code, err?["message"]?.ToString()));
                    }
                }
                if (completed) break;
            }
            if (!completed && full.Length == 0) throw new AccountException("chatgpt", "ChatGPT stopped answering. Try again.");
            return full.ToString();
        }
    }

    private static async Task<(int Status, JsonObject? Body)> PostJsonAsync(string url, JsonObject payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await OAuth.Http.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        JsonObject? body = null;
        try { body = text.Length > 0 ? JsonNode.Parse(text) as JsonObject : null; } catch (JsonException) { }
        return ((int)resp.StatusCode, body);
    }

    private static (string? Code, string? Detail) ParseError(string text)
    {
        try
        {
            var root = JsonNode.Parse(text) as JsonObject;
            if (root?["error"] is JsonObject err)
                return (err["code"]?.ToString() ?? err["type"]?.ToString(), err["message"]?.ToString());
            return (null, root?["detail"]?.ToString());
        }
        catch { return (null, text.Length > 200 ? text[..200] : text); }
    }

    private static string FriendlyError(int status, string? code, string? detail) => code switch
    {
        "usage_limit_reached" or "usage_not_included" =>
            "You've reached your ChatGPT usage limit for now (Codex usage on your plan). Try again later.",
        "rate_limit_exceeded" => "ChatGPT is busy right now. Try again in a minute.",
        "server_is_overloaded" or "overloaded" or "server_error" or "internal_error" or "service_unavailable" or "slow_down" or "connection" =>
            "ChatGPT is busy right now (tried 3 times). Try again in a moment.",
        _ when status == 401 => "ChatGPT didn't accept this sign-in. " + SignInHint,
        _ when status == 403 => "ChatGPT refused the request" + (detail is { Length: > 0 } ? $": {detail}" : ". Your workspace may not allow Codex."),
        _ when status == 429 => "You've reached your ChatGPT usage limit or it's busy. Try again later.",
        _ => "ChatGPT request failed" + (code != null ? $" ({code})" : status > 0 ? $" (HTTP {status})" : "") + (detail is { Length: > 0 } ? $": {detail}" : "."),
    };
}
