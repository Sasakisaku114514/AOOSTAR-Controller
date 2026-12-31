using System.Globalization;
using System.Text;
using AOOSTAR.Linux;

Console.OutputEncoding = new UTF8Encoding(false);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string usage = """
    AOOSTAR Controller · Linux
    aoostar-linux [--desktop | --json | --jsonl | --html | --watch] [--zh | --en]
    Default: one read-only snapshot. --desktop opens the GTK 3 monitor.
    --watch and --jsonl sample every two seconds. Ctrl+C stops.
    --json and --html print a single report. --zh and --en select output labels.
    --version prints the core version. CLI reports are read-only.
    On supported hardware the desktop can request changes through the optional local control service.
    """;
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(usage);
    return 0;
}
if (args is ["--version"])
{
    Console.WriteLine(LinuxMonitor.Version);
    return 0;
}
var modes = args.Where(a => a is not ("--zh" or "--en")).ToArray();
var mode = modes.FirstOrDefault();
if (modes.Length > 1 || args.Length - modes.Length > 1 ||
    mode is not (null or "--json" or "--jsonl" or "--html" or "--watch" or "--desktop"))
{
    Console.Error.WriteLine(usage);
    return 2;
}
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("Run this monitor on a Linux host.");
    return 1;
}

var monitor = new LinuxMonitor();
var zh = args.Contains("--zh") || (mode == "--desktop" && !args.Contains("--en") &&
    new[] { "LC_ALL", "LC_MESSAGES", "LANG" }.Select(Environment.GetEnvironmentVariable)
        .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true);
if (mode == "--desktop") return Desktop.Run(monitor.ReadAsync, zh);

var watch = mode is "--watch" or "--jsonl";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    long next = Environment.TickCount64;
    do
    {
        var sample = await monitor.ReadAsync(stop.Token);
        if (mode == "--watch" && !Console.IsOutputRedirected) Console.Write("\u001b[2J\u001b[H");
        Console.WriteLine(mode switch
        {
            "--json" => sample.ToJson(),
            "--jsonl" => sample.ToJson(indented: false),
            "--html" => Report.Html(sample, zh),
            _ => Report.Text(sample, zh),
        });
        if (watch)
        {
            next += 2000;
            var now = Environment.TickCount64;
            if (next <= now) next = now + 2000;
            await Task.Delay((int)(next - now), stop.Token);
        }
    } while (watch);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
return 0;
