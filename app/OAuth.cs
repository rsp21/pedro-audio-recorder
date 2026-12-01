using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RSPAudioRecorder;

/// <summary>
/// Files under %LOCALAPPDATA%\RSP-Audio-Recorder encrypted for the current Windows user (DPAPI):
/// sign-in tokens for ChatGPT and Outlook. Written atomically; never logged.
/// </summary>
internal static class SecureStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RSP-Audio-Recorder");

    public static JsonObject? Read(string name)
    {
        try
        {
            string path = Path.Combine(Dir, name);
            if (!File.Exists(path)) return null;
            var plain = Dpapi(File.ReadAllBytes(path), protect: false);
            return JsonNode.Parse(Encoding.UTF8.GetString(plain)) as JsonObject;
        }
        catch (Exception ex)
        {
            MainWindow.Log($"secure store: could not read {name}: {ex.GetType().Name}");
            return null;
        }
    }

    public static void Write(string name, JsonObject data)
    {
        Directory.CreateDirectory(Dir);
        string path = Path.Combine(Dir, name);
        var bytes = Dpapi(Encoding.UTF8.GetBytes(data.ToJsonString()), protect: true);
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private const int CryptProtectUiForbidden = 0x1;

    private static byte[] Dpapi(byte[] input, bool protect)
    {
        var inBlob = new DataBlob { cbData = input.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, input.Length)) };
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            bool ok = protect
                ? CryptProtectData(ref inBlob, "RSP Supply Transcriber", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref outBlob);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}

/// <summary>
/// OAuth 2.0 authorization code + PKCE for a desktop app: the system browser signs the user in and
/// redirects to a one-shot listener on the loopback address.
/// </summary>
internal static class OAuth
{
    public static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static string RandomUrlSafe(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Query(IEnumerable<KeyValuePair<string, string>> values) =>
        string.Join("&", values.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

    public static void OpenBrowser(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    /// <summary>A one-shot HTTP listener on 127.0.0.1 (and ::1 when <paramref name="ipv6"/>).</summary>
    public sealed class Loopback : IDisposable
    {
        private readonly List<TcpListener> _listeners = new();
        public int Port { get; }

        public Loopback(int preferredPort, bool ipv6)
        {
            TcpListener v4;
            try { v4 = new TcpListener(IPAddress.Loopback, preferredPort); v4.Start(); }
            catch (SocketException) { v4 = new TcpListener(IPAddress.Loopback, 0); v4.Start(); }
            _listeners.Add(v4);
            Port = ((IPEndPoint)v4.LocalEndpoint).Port;
            if (ipv6)
            {
                // A browser may resolve "localhost" to ::1 first.
                try { var v6 = new TcpListener(IPAddress.IPv6Loopback, Port); v6.Start(); _listeners.Add(v6); }
                catch (SocketException) { }
            }
        }

        /// <summary>Waits for the browser's redirect to <paramref name="path"/> and returns its query parameters.</summary>
        public async Task<Dictionary<string, string>> WaitAsync(string path, string doneMessage, CancellationToken ct)
        {
            while (true)
            {
                var accepts = _listeners.Select(l => l.AcceptTcpClientAsync(ct).AsTask()).ToList();
                var first = await Task.WhenAny(accepts);
                using var client = await first;
                var stream = client.GetStream();
                string requestLine = await ReadRequestLineAsync(stream, ct);
                var parts = requestLine.Split(' ');
                string target = parts.Length > 1 ? parts[1] : "";
                string targetPath = target.Split('?')[0];
                if (!string.Equals(targetPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    await RespondAsync(stream, 404, "Not found", ct);
                    continue;
                }
                var query = new Dictionary<string, string>(StringComparer.Ordinal);
                int q = target.IndexOf('?');
                if (q >= 0)
                    foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = pair.IndexOf('=');
                        string key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
                        string value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                        query[key] = value;
                    }
                bool failed = query.ContainsKey("error");
                await RespondAsync(stream, 200, failed ? "Sign-in was not completed. You can close this tab." : doneMessage, ct);
                return query;
            }
        }

        private static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(total), ct);
                if (n == 0) break;
                total += n;
                string text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n")) break;
            }
            string head = Encoding.ASCII.GetString(buffer, 0, total);
            int end = head.IndexOf("\r\n", StringComparison.Ordinal);
            return end >= 0 ? head[..end] : head;
        }

        private static async Task RespondAsync(NetworkStream stream, int status, string message, CancellationToken ct)
        {
            string html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>RSP Supply Transcriber</title></head>"
                + "<body style=\"font-family:Segoe UI,sans-serif;margin:48px;color:#1f2937\"><h2>RSP Supply Transcriber</h2><p>"
                + WebUtility.HtmlEncode(message) + "</p></body></html>";
            var body = Encoding.UTF8.GetBytes(html);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, ct);
            await stream.WriteAsync(body, ct);
            await stream.FlushAsync(ct);
        }

        public void Dispose()
        {
            foreach (var l in _listeners) { try { l.Stop(); } catch { } }
        }
    }

    /// <summary>Posts a form to a token endpoint. Returns (HTTP status, parsed JSON body or null).</summary>
    public static async Task<(int Status, JsonObject? Body)> PostFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var resp = await Http.PostAsync(url, content, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        JsonObject? body = null;
        try { body = JsonNode.Parse(text) as JsonObject; } catch { }
        return ((int)resp.StatusCode, body);
    }

    /// <summary>The payload of a JWT (not verified).</summary>
    public static JsonObject? JwtPayload(string? jwt)
    {
        try
        {
            var parts = (jwt ?? "").Split('.');
            return parts.Length >= 2 ? JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[1]))) as JsonObject : null;
        }
        catch { return null; }
    }

    /// <summary>Verifies an RS256 JWT signature against a JWKS endpoint.</summary>
    public static async Task<bool> VerifyRs256Async(string jwt, string jwksUrl, CancellationToken ct)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return false;
        var header = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[0]))) as JsonObject;
        if ((string?)header?["alg"] != "RS256") return false;
        string? kid = (string?)header?["kid"];
        var jwks = JsonNode.Parse(await Http.GetStringAsync(jwksUrl, ct)) as JsonObject;
        foreach (var key in (jwks?["keys"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (kid != null && (string?)key["kid"] != kid) continue;
            if ((string?)key["kty"] != "RSA") continue;
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters
            {
                Modulus = FromBase64Url((string?)key["n"] ?? ""),
                Exponent = FromBase64Url((string?)key["e"] ?? ""),
            });
            if (rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]),
                               HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                return true;
        }
        return false;
    }
}

/// <summary>A sign-in problem to show the user (no stack trace).</summary>
public sealed class AccountException : Exception
{
    public string Account { get; }
    public bool NeedsSignIn { get; }
    public AccountException(string account, string message, bool needsSignIn = false) : base(message)
    {
        Account = account;
        NeedsSignIn = needsSignIn;
    }
}
