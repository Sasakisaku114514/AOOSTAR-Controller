using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16 * 1024);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(
        c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
    o.AddFixedWindowLimiter("feedback", p => { p.PermitLimit = 100; p.Window = TimeSpan.FromMinutes(1); });
});
var app = builder.Build();
var root = Path.GetFullPath(builder.Configuration["DataDirectory"] ?? Path.Combine(app.Environment.ContentRootPath, "data"));
Directory.CreateDirectory(root);
var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
{
    DataSource = Path.Combine(root, "platform.db"), DefaultTimeout = 3
}.ToString();
Microsoft.Data.Sqlite.SqliteConnection Open()
{
    var db = new Microsoft.Data.Sqlite.SqliteConnection(connection);
    db.Open();
    return db;
}
using (var db = Open())
using (var cmd = db.CreateCommand())
{
    cmd.CommandText = """
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS records (
            id TEXT PRIMARY KEY, payload TEXT NOT NULL, expiry INTEGER
        );
        CREATE INDEX IF NOT EXISTS expiry ON records(expiry) WHERE expiry IS NOT NULL;
        """;
    cmd.ExecuteNonQuery();
}
app.Use(async (context, next) =>
{
    // Direct TLS or a loopback listener behind the local TLS terminator.
    if (!context.Request.IsHttps && !(context.Connection.RemoteIpAddress is { } addr && IPAddress.IsLoopback(addr)))
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
    {
        if (!context.Response.HasStarted) context.Response.StatusCode = 503;
    }
});
// Opt in only for a local TLS terminator which overwrites both forwarded headers.
// ASP.NET Core's default known proxies are loopback and the forward limit is one hop.
if (app.Configuration.GetValue<bool>("UseLoopbackProxy"))
{
    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
            Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto,
        ForwardLimit = 1,
        RequireHeaderSymmetry = true
    });
}
app.UseRateLimiter();
var hasher = new PasswordHasher<string>();
var dummy = hasher.HashPassword("unknown", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
static string Key(string kind, string key) =>
    kind + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
bool Insert<T>(string key, T value)
{
    using var db = Open();
    using var cmd = db.CreateCommand();
    if (value is Session session)
    {
        cmd.CommandText = "DELETE FROM records WHERE expiry <= unixepoch()";
        cmd.ExecuteNonQuery();
        cmd.Parameters.AddWithValue("$expiry", session.Expires.ToUnixTimeSeconds());
    }
    else cmd.Parameters.AddWithValue("$expiry", DBNull.Value);
    cmd.CommandText = "INSERT INTO records(id,payload,expiry) VALUES($key,$data,$expiry) ON CONFLICT(id) DO NOTHING";
    cmd.Parameters.AddWithValue("$key", key);
    cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(value));
    return cmd.ExecuteNonQuery() == 1;
}
T? Read<T>(string key) where T : class
{
    using var db = Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT payload FROM records WHERE id=$key";
    cmd.Parameters.AddWithValue("$key", key);
    return cmd.ExecuteScalar() is string data ? JsonSerializer.Deserialize<T>(data) : null;
}
void Revoke(string key)
{
    using var db = Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "DELETE FROM records WHERE id=$key";
    cmd.Parameters.AddWithValue("$key", key);
    cmd.ExecuteNonQuery();
}
static string? Account(Credentials input)
{
    var email = input.Email?.Trim().ToLowerInvariant();
    return email is { Length: >= 3 and <= 254 } && MailAddress.TryCreate(email, out var address)
        && address.Address == email && address.Host.Contains('.') && input.Password is { Length: >= 10 and <= 128 }
        && !string.IsNullOrWhiteSpace(input.Password) ? email : null;
}
string? SessionKey(HttpRequest request)
{
    var header = request.Headers.Authorization.ToString();
    return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && header.Length == 71
        ? Key("sessions", header[7..]) : null;
}
Session? Auth(HttpRequest request)
{
    if (SessionKey(request) is not { } path || Read<Session>(path) is not { } data) return null;
    if (data.Expires > DateTimeOffset.UtcNow) return data;
    Revoke(path);
    return null;
}
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
var api = app.MapGroup("/api/v1");
// Public, read-only metadata. A deployment without a configured release returns no version.
api.MapGet("/updates/latest", (HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    var version = app.Configuration["Updates:Version"]?.Trim();
    return Results.Ok(new { platform = "win-x64", version = string.IsNullOrEmpty(version) ? null : version });
});
api.MapPost("/register", (Credentials input) =>
{
    if (Account(input) is not { } email) return Results.BadRequest();
    var user = new User(email, hasher.HashPassword(email, input.Password!));
    return Insert(Key("users", email), user) ? Results.StatusCode(201) : Results.Conflict();
}).RequireRateLimiting("auth");
api.MapPost("/login", (Credentials input) =>
{
    if (Account(input) is not { } email) return Results.BadRequest();
    var user = Read<User>(Key("users", email));
    var valid = hasher.VerifyHashedPassword(email, user?.PasswordHash ?? dummy, input.Password!);
    if (user == null || valid == PasswordVerificationResult.Failed) return Results.Unauthorized();
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var expires = DateTimeOffset.UtcNow.AddDays(14);
    if (!Insert(Key("sessions", token), new Session(email, expires))) return Results.StatusCode(503);
    return Results.Ok(new { email, token, expires });
}).RequireRateLimiting("auth");
api.MapGet("/me", (HttpRequest request) => Auth(request) is { } user ? Results.Ok(user) : Results.Unauthorized());
api.MapPost("/logout", (HttpRequest request) =>
{
    if (SessionKey(request) is { } path) Revoke(path);
    return Results.NoContent();
});
api.MapPost("/feedback", (Feedback form, HttpRequest request) =>
{
    if (Auth(request) is not { } user) return Results.Unauthorized();
    if (form.Message?.Trim() is not { Length: >= 1 and <= 2000 } message || form.Id == Guid.Empty)
        return Results.BadRequest();
    var path = Key("feedback", user.Email + ":" + form.Id.ToString("N"));
    var entry = new Record(form.Id, user.Email, message, DateTimeOffset.UtcNow);
    if (!Insert(path, entry) && Read<Record>(path)?.Message != message) return Results.Conflict();
    return Results.Ok(new { form.Id });
}).RequireRateLimiting("feedback");

Campaign[] Live(string section, string? device)
{
    var now = DateTimeOffset.UtcNow;
    return (app.Configuration.GetSection(section).Get<Campaign[]>() ?? [])
        .Where(c => c.Id is { Length: > 0 and <= 64 } && c.Text is { Length: > 0 and <= 240 }
            && (c.Device == "*" || string.Equals(c.Device, device, StringComparison.OrdinalIgnoreCase))
            && (c.Start is null || now >= c.Start) && (c.End is null || now < c.End))
        .Take(5).ToArray();
}
api.MapGet("/ads", (string? device) => Live("Ads", device));
api.MapGet("/promotions", (string? device) => Live("Promotions", device));
app.Run();

record Credentials(string? Email, string? Password);
record Session(string Email, DateTimeOffset Expires);
record User(string Email, string PasswordHash);
record Feedback(Guid Id, string? Message);
record Record(Guid Id, string Email, string Message, DateTimeOffset At);
record Campaign(string Id, string Text, string Device = "*", int Hours = 24,
    DateTimeOffset? Start = null, DateTimeOffset? End = null);
