using System.Globalization;
using System.Text.Json;
using AOOSTAR.Linux;

const string prefix = "/app/aoostarmonitor";
var target = Environment.GetEnvironmentVariable("TRIM_APPDEST");
if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(target) || !Path.IsPathFullyQualified(target))
    return 1;

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    ContentRootPath = AppContext.BaseDirectory,
    EnvironmentName = Environments.Production,
});
builder.Configuration.Sources.Clear();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 0;
    options.ListenUnixSocket(Path.Combine(target, "app.sock"));
});

var app = builder.Build();
var probe = new Probe(new LinuxFiles("/"));
var gate = new SemaphoreSlim(1);
Snapshot? snapshot = null;
long refreshed = 0;
app.Run(async context =>
{
    var req = context.Request;
    var res = context.Response;
    res.Headers.CacheControl = "no-store";
    res.Headers.XContentTypeOptions = "nosniff";
    res.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'self'; base-uri 'none'";
    if (!uint.TryParse(req.Headers["X-Trim-Userid"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
        !string.Equals(req.Headers["X-Trim-Isadmin"].ToString(), "true", StringComparison.Ordinal))
    {
        res.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!HttpMethods.IsGet(req.Method))
    {
        res.StatusCode = StatusCodes.Status405MethodNotAllowed;
        return;
    }
    var path = req.Path.Value;
    if (path is not (prefix or prefix + "/" or prefix + "/snapshot.json" or prefix + "/report.html"))
    {
        res.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    // Sample on demand. Concurrent tabs share one measurement per interval.
    Snapshot current;
    await gate.WaitAsync(context.RequestAborted);
    try
    {
        if (snapshot == null || Environment.TickCount64 - refreshed >= 2000)
        {
            probe.CpuUsage();
            await Task.Delay(350, context.RequestAborted);
            snapshot = probe.Sample();
            refreshed = Environment.TickCount64;
        }
        current = snapshot;
    }
    finally { gate.Release(); }

    if (path == prefix + "/snapshot.json")
    {
        res.ContentType = "application/json; charset=utf-8";
        res.Headers.ContentDisposition = "attachment; filename=aoostar.json";
        await JsonSerializer.SerializeAsync(res.Body, current, ReportJson.Default.Snapshot, context.RequestAborted);
        return;
    }
    bool zh = req.Query["lang"].ToString() != "en";
    res.ContentType = "text/html; charset=utf-8";
    if (path == prefix + "/report.html")
    {
        res.Headers.ContentDisposition = "attachment; filename=aoostar.html";
        await res.WriteAsync(Report.Html(current, zh), context.RequestAborted);
        return;
    }
    string lang = zh ? "zh" : "en";
    bool live = req.Query["pause"].ToString() != "1";
    string update = live ? (zh ? "暂停刷新" : "Pause") : (zh ? "继续刷新" : "Resume");
    string navigation = $"""
        <nav>
        <a href="{prefix}?lang={lang}&amp;pause={(live ? 1 : 0)}">{update}</a>
        <a href="{prefix}/report.html?lang={lang}" download>{(zh ? "导出报告" : "Save report")}</a>
        <a href="{prefix}/snapshot.json" download>JSON</a>
        <a href="{prefix}?lang={(zh ? "en" : "zh")}&amp;pause={(live ? 0 : 1)}">{(zh ? "English" : "简体中文")}</a>
        </nav>
        """;
    if (live) res.Headers["Refresh"] = "10";
    await res.WriteAsync(Report.Html(current, zh, navigation), context.RequestAborted);
});
await app.RunAsync();
return 0;
