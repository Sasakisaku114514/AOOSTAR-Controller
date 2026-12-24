using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

internal sealed record Campaign(string Id, string Text, int Hours);
internal sealed record AccountSession(string Email, string Token, DateTimeOffset Expires);
internal sealed class CloudError(string key) : Exception(key);

internal sealed class CloudClient : IDisposable
{
    internal static CloudClient Current { get; } = new(ReadUrl());
    private readonly HttpClient _http;
    private readonly string _store;
    public AccountSession? User { get; private set; }
    public bool Enabled => _http.BaseAddress != null;
    private static string? ReadUrl()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "cloud.json");
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Config>(ReadSmallFile(path))?.BaseUrl;
        }
        catch (Exception ex) { UiLog.Write("cloud", ex.GetType().Name); }
        return null;
    }
    private sealed record Config(string BaseUrl);
    internal CloudClient(string? url, HttpMessageHandler? handler = null, string? store = null)
    {
        _store = store ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AOOSTARController", "session.bin");
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 65536
        };
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)) return;
        _http.BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/api/v1/");
        try
        {
            if (!File.Exists(_store)) return;
            var bytes = ProtectedData.Unprotect(ReadSmallFile(_store), Entropy(), DataProtectionScope.CurrentUser);
            var account = JsonSerializer.Deserialize<AccountSession>(bytes);
            if (IsValidSession(account)) User = account;
            else File.Delete(_store);
        }
        catch (Exception ex) { UiLog.Write("session", ex.GetType().Name); }
    }
    private static byte[] ReadSmallFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        if (length is <= 0 or > 65536) throw new InvalidDataException();
        var data = new byte[length];
        stream.ReadExactly(data);
        return data;
    }
    private static bool IsValidSession([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] AccountSession? account) =>
        account is { Token.Length: 64, Email.Length: >= 3 and <= 254 } &&
        account.Expires > DateTimeOffset.UtcNow && account.Token.All(char.IsAsciiHexDigit) &&
        System.Net.Mail.MailAddress.TryCreate(account.Email, out var address) &&
        address.Address == account.Email && address.Host.Contains('.');
    private byte[] Entropy() => System.Text.Encoding.UTF8.GetBytes(_http.BaseAddress!.AbsoluteUri);
    private void Clear()
    {
        User = null;
        try { File.Delete(_store); }
        catch (Exception) { throw new CloudError("Storage"); }
    }
    private async Task<T?> Send<T>(string path, object? body, bool auth, CancellationToken ct,
        bool retry = true, bool empty = false)
    {
        if (!Enabled) throw new CloudError("Offline");
        ct.ThrowIfCancellationRequested();
        var session = User;
        if (auth && session == null) throw new CloudError("Expired");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
                if (body != null) request.Content = JsonContent.Create(body);
                if (auth) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session!.Token);
                using var response = await _http.SendAsync(request, ct);
                var status = (int)response.StatusCode;
                if (status == 401 && auth && ReferenceEquals(session, User)) Clear();
                if (status is 408 or 502 or 503 or 504 or 500) throw new HttpRequestException();
                if (!response.IsSuccessStatusCode)
                    throw new CloudError(status switch
                    {
                        400 when path == "feedback" => "Feedback",
                        400 when path is "login" or "register" => "Invalid",
                        401 when auth => "Expired", 401 when path == "login" => "Denied",
                        409 => "Conflict", 429 => "Limited", _ => "Service"
                    });
                if (empty) return default;
                var result = await response.Content.ReadFromJsonAsync<T>(ct);
                return result ?? throw new CloudError("Service");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
            {
                if (!retry || attempt >= 2) throw new CloudError(ex is OperationCanceledException ? "Timeout" : "Service");
                await Task.Delay(300 << attempt, ct);
            }
        }
    }
    internal async Task<UpdateInfo> CheckUpdate(CancellationToken ct)
    {
        var info = await Send<UpdateInfo>("updates/latest", null, false, ct) ?? throw new CloudError("Service");
        _ = info.Status(UpdateInfo.Installed);
        return info;
    }

    internal async Task SignIn(string email, string password, bool register, CancellationToken ct)
    {
        var input = new { email = email.Trim(), password };
        if (register) await Send<object>("register", input, false, ct, retry: false, empty: true);
        var account = await Send<AccountSession>("login", input, false, ct);
        if (!IsValidSession(account) || !account.Email.Equals(input.email, StringComparison.OrdinalIgnoreCase))
            throw new CloudError("Service");
        ct.ThrowIfCancellationRequested();
        var tmp = _store + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_store)!);
            File.WriteAllBytes(tmp, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(account),
                Entropy(), DataProtectionScope.CurrentUser));
            File.Move(tmp, _store, true);
            User = account;
        }
        catch (Exception) { throw new CloudError("Storage"); }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
    }
    internal async Task SignOut(CancellationToken ct)
    {
        var current = User;
        try { await Send<object>("logout", new { }, true, ct, empty: true); }
        finally { if (ReferenceEquals(current, User)) Clear(); }
    }
    internal Task Validate(CancellationToken ct) => Send<object>("me", null, true, ct);
    internal Task Feedback(string message, CancellationToken ct) =>
        Send<object>("feedback", new { id = Guid.NewGuid(), message }, true, ct);
    internal Task<Campaign[]?> Fetch(bool promo, string device, CancellationToken ct) =>
        Send<Campaign[]>((promo ? "promotions" : "ads") + "?device=" + Uri.EscapeDataString(device), null, false, ct);
    internal static bool CanShow(Campaign item, string stamp, DateTimeOffset now) =>
        !long.TryParse(stamp, out var prior) || prior <= now.AddHours(-Math.Clamp(item.Hours, 1, 720)).ToUnixTimeSeconds();
    public void Dispose() => _http.Dispose();
}
