using System.Globalization;
using System.Text;
using System.Text.Json;
using AOOSTAR.Linux;

Console.OutputEncoding = new UTF8Encoding(false);
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string usage = """
    AOOSTAR Controller · Linux preview
    aoostar-linux [--json | --html | --watch] [--zh]
    Default: one read-only snapshot. --watch refreshes every 2 seconds, Ctrl+C stops.
    --json and --html print one report to stdout. --zh selects Chinese display labels.
    No root, network listener, driver installation or hardware writes.
    """;
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(usage);
    return 0;
}
if (args.Any(a => a is not ("--json" or "--html" or "--watch" or "--zh")) ||
    args.Count(a => a != "--zh") > 1)
{
    Console.Error.WriteLine(usage);
    return 2;
}
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("Run this probe on a Linux host.");
    return 1;
}

var probe = new Probe(new LinuxFiles("/"));
var watch = args.Contains("--watch");
var zh = args.Contains("--zh");
probe.CpuUsage();
Thread.Sleep(350);
do
{
    var sample = probe.Sample();
    if (watch && !Console.IsOutputRedirected) Console.Write("\u001b[2J\u001b[H");
    Console.WriteLine(args.Contains("--json") ? JsonSerializer.Serialize(sample, ReportJson.Default.Snapshot)
        : args.Contains("--html") ? Report.Html(sample, zh) : Report.Text(sample, zh));
    if (watch) Thread.Sleep(2000);
} while (watch);
return 0;
