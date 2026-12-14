using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace A11yCapture;

internal sealed record DriveFolder(string Id, string Name, string ResourceKey, string AccountId, string Link);
internal sealed record OAuthConfig(string ClientId, string ClientSecret);
internal sealed record OAuthSession(string ClientId, string RefreshToken, string AccessToken, DateTimeOffset Expires, string AccountId, string Email);
internal sealed record UploadResult(string Id, string Link);

internal static class Drive
{
    const string Scope = "https://www.googleapis.com/auth/drive";
    const string Api = "https://www.googleapis.com/drive/v3/";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };
    static string ConfigPath => Path.Combine(Store.Root, "oauth-client.dat");
    static string SessionPath => Path.Combine(Store.Root, "oauth-session.dat");
    public static OAuthSession? Session { get; private set; }
    static OAuthConfig? config;
    static readonly SemaphoreSlim TokenLock = new(1, 1);

    static string Get(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static string Esc(string value) => Uri.EscapeDataString(value);
    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Query(Dictionary<string,string> fields) => string.Join("&", fields.Select(x => Esc(x.Key) + "=" + Esc(x.Value)));
    static void Protect<T>(string path, T value)
    {
        Directory.CreateDirectory(Store.Root);
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(tmp, data); File.Move(tmp, path, true); }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    static T? Unprotect<T>(string path) where T : class => File.Exists(path) ?
        JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser)) : null;
    public static void Restore()
    {
        try
        {
            config = Unprotect<OAuthConfig>(ConfigPath);
            var distributed = Path.Combine(AppContext.BaseDirectory, "credentials.json");
            if (config == null && File.Exists(distributed)) config = ReadConfig(distributed);
            Session = Unprotect<OAuthSession>(SessionPath);
            if (Session?.ClientId != config?.ClientId) Session = null;
        }
        catch { Session = null; config = null; }
    }
    static OAuthConfig ReadConfig(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("installed", out var e))
            throw new IOException("Selecciona credenciales OAuth de tipo Aplicación de escritorio.");
        var id = Get(e, "client_id");
        var secret = Get(e, "client_secret");
        if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(secret))
            throw new IOException("Archivo OAuth de escritorio inválido.");
        return new OAuthConfig(id, secret);
    }
    public static bool HasConfig => config != null;
    public static void ImportConfig(string path)
    {
        if (Session != null) throw new InvalidOperationException("Desconecta la cuenta primero.");
        var next = ReadConfig(path);
        Protect(ConfigPath, next);
        config = next;
    }
    static async Task<JsonElement> ReadResponse(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            string detail = "";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                detail = Get(root, "error_description");
                if (detail.Length == 0 && root.TryGetProperty("error", out var e))
                    detail = e.ValueKind == JsonValueKind.Object ? Get(e, "message") : e.ToString();
            }
            catch { }
            throw new HttpRequestException($"Google: {(int)response.StatusCode} {detail}", null, response.StatusCode);
        }
        using var json = JsonDocument.Parse(body);
        return json.RootElement.Clone();
    }
    static async Task<JsonElement> Token(Dictionary<string,string> values)
    {
        using var body = new FormUrlEncodedContent(values);
        using var response = await Http.PostAsync("https://oauth2.googleapis.com/token", body);
        return await ReadResponse(response);
    }
    static int Lifetime(JsonElement t) => t.TryGetProperty("expires_in", out var x) && x.TryGetInt32(out var n) ? n : 3600;
    static void SaveSession(OAuthSession s) { Protect(SessionPath, s); Session = s; }

    public static async Task Login()
    {
        var c = config ?? throw new IOException("Importa credentials.json primero.");
        var verifier = B64(RandomNumberGenerator.GetBytes(48));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64(RandomNumberGenerator.GetBytes(32));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirect = $"http://127.0.0.1:{port}/";
        var auth = "https://accounts.google.com/o/oauth2/v2/auth?" + Query(new()
        {
            ["client_id"] = c.ClientId, ["redirect_uri"] = redirect, ["response_type"] = "code",
            ["scope"] = Scope + " openid email", ["access_type"] = "offline", ["prompt"] = "consent select_account",
            ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256"
        });
        Process.Start(new ProcessStartInfo(auth) { UseShellExecute = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        string code = "";
        while (code.Length == 0)
        {
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            var line = await reader.ReadLineAsync(timeout.Token);
            if (line == null || !line.StartsWith("GET /", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ');
            if (parts.Length < 3 || parts[1].Length > 16000) continue;
            var uri = new Uri(redirect.TrimEnd('/') + parts[1]);
            var q = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var i = pair.IndexOf('=');
                if (i > 0) q[WebUtility.UrlDecode(pair[..i])] = WebUtility.UrlDecode(pair[(i+1)..]);
            }
            var valid = q.GetValueOrDefault("state") == state;
            var error = q.GetValueOrDefault("error");
            if (valid) code = q.GetValueOrDefault("code") ?? "";
            var message = valid && code.Length > 0 ? "Autorizacion recibida. Regresa a A11y Capture." : "Solicitud no completada.";
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: close\r\nContent-Length: " + message.Length + "\r\n\r\n" + message);
            await stream.WriteAsync(response, timeout.Token);
            if (valid && error != null) throw new IOException("Autorización de Google cancelada o rechazada.");
        }
        var t = await Token(new()
        {
            ["client_id"] = c.ClientId, ["client_secret"] = c.ClientSecret, ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["grant_type"] = "authorization_code"
        });
        var access = Get(t, "access_token");
        var refresh = Get(t, "refresh_token");
        if (!Get(t, "scope").Split(' ').Contains(Scope) || access.Length == 0 || refresh.Length == 0)
            throw new IOException("Google no concedió los permisos de Drive y acceso persistente requeridos.");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var user = await Http.SendAsync(request);
        var info = await ReadResponse(user);
        var account = Get(info, "sub");
        if (account.Length == 0) throw new IOException("No se pudo identificar la cuenta.");
        SaveSession(new OAuthSession(c.ClientId, refresh, access, DateTimeOffset.UtcNow.AddSeconds(Lifetime(t)), account, Get(info, "email")));
    }

    public static void Logout()
    {
        if (File.Exists(SessionPath)) File.Delete(SessionPath);
        Session = null;
    }

    static async Task<string> Access(string account)
    {
        await TokenLock.WaitAsync();
        try
        {
            var s = Session ?? throw new IOException("Inicia sesión en Google.");
            if (s.AccountId != account) throw new IOException("Esta captura corresponde a otra cuenta de Google.");
            if (s.Expires > DateTimeOffset.UtcNow.AddMinutes(2)) return s.AccessToken;
            var c = config ?? throw new IOException("Faltan credenciales OAuth.");
            var t = await Token(new()
            {
                ["client_id"] = c.ClientId, ["client_secret"] = c.ClientSecret,
                ["refresh_token"] = s.RefreshToken, ["grant_type"] = "refresh_token"
            });
            var next = s with { AccessToken = Get(t, "access_token"), Expires = DateTimeOffset.UtcNow.AddSeconds(Lifetime(t)) };
            if (next.AccessToken.Length == 0) throw new IOException("No se pudo renovar la sesión.");
            SaveSession(next);
            return next.AccessToken;
        }
        finally { TokenLock.Release(); }
    }

    static async Task<JsonElement> Send(HttpMethod method, string url, string account, string resource = "", HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Content = content;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Access(account));
        if (resource.Length > 0) request.Headers.TryAddWithoutValidation("X-Goog-Drive-Resource-Keys", resource);
        using var response = await Http.SendAsync(request);
        return await ReadResponse(response);
    }
    static string Key(DriveFolder f) => f.ResourceKey.Length == 0 ? "" : f.Id + "/" + f.ResourceKey;

    public static async Task<DriveFolder> Validate(string link)
    {
        var s = Session ?? throw new IOException("Inicia sesión primero.");
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var u) || u.Scheme != "https" ||
            !u.Host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Pega un enlace HTTPS de una carpeta de drive.google.com.");
        var match = Regex.Match(u.AbsolutePath, @"/folders/([A-Za-z0-9_-]+)(?:/|$)");
        if (!match.Success) throw new IOException("El enlace debe apuntar a una carpeta de Drive (/folders/...).");
        var id = match.Groups[1].Value;
        var key = Regex.Match(u.Query, @"(?:[?&])resourcekey=([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var f = new DriveFolder(id, "", key, s.AccountId, link.Trim());
        var data = await Send(HttpMethod.Get, Api + "files/" + Esc(id) + "?supportsAllDrives=true&fields=id,name,mimeType,trashed,capabilities(canAddChildren),resourceKey", s.AccountId, Key(f));
        if (Get(data, "mimeType") != "application/vnd.google-apps.folder" ||
            (data.TryGetProperty("trashed", out var trash) && trash.ValueKind == JsonValueKind.True) ||
            !data.TryGetProperty("capabilities", out var caps) ||
            !caps.TryGetProperty("canAddChildren", out var can) || can.ValueKind != JsonValueKind.True)
            throw new IOException("La carpeta no admite nuevas capturas con esta cuenta.");
        return f with { Name = Get(data, "name"), ResourceKey = Get(data, "resourceKey") is { Length: > 0 } rk ? rk : key };
    }

    public static async Task<string> GenerateId(DriveFolder f)
    {
        var data = await Send(HttpMethod.Get, Api + "files/generateIds?count=1&space=drive&type=files", f.AccountId);
        return data.GetProperty("ids")[0].GetString() ?? throw new IOException("Drive no generó un ID.");
    }
    public static async Task<UploadResult> Upload(string path, DriveFolder f, string id)
    {
        JsonElement data;
        try
        {
            using var multi = new MultipartContent("related");
            var meta = JsonSerializer.Serialize(new { id, name = Path.GetFileName(path), parents = new[] { f.Id }, mimeType = "image/png" });
            multi.Add(new StringContent(meta, Encoding.UTF8, "application/json"));
            var media = new StreamContent(File.OpenRead(path));
            media.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            multi.Add(media);
            data = await Send(HttpMethod.Post, "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&supportsAllDrives=true&fields=id,name,parents,mimeType,webViewLink,md5Checksum,trashed", f.AccountId, Key(f), multi);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            data = await Send(HttpMethod.Get, Api + "files/" + Esc(id) + "?supportsAllDrives=true&fields=id,name,parents,mimeType,webViewLink,md5Checksum,trashed", f.AccountId);
        }
        using var file = File.OpenRead(path);
        var md5 = Convert.ToHexString(MD5.HashData(file)).ToLowerInvariant();
        if (Get(data,"id") != id || Get(data,"name") != Path.GetFileName(path) || Get(data,"mimeType") != "image/png" ||
            Get(data,"md5Checksum") != md5 || !data.TryGetProperty("parents",out var p) || !p.EnumerateArray().Any(x => x.GetString() == f.Id) ||
            (data.TryGetProperty("trashed",out var trash) && trash.ValueKind == JsonValueKind.True))
            throw new IOException("Drive no confirmó el archivo original en la carpeta seleccionada.");
        return new UploadResult(id, Get(data,"webViewLink") is { Length: > 0 } url ? url : "https://drive.google.com/file/d/" + id + "/view");
    }
}
