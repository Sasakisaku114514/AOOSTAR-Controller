using System.Diagnostics;
using System.Text;
using AOOSTAR.Adapters.UsbPanel;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.PanelProbe;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var interactive = args.Length == 0 && !Console.IsInputRedirected;
        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        try
        {
            Console.WriteLine("AOOSTAR   /   USB 小屏验证工具    1.1.x  ·  Preview 1");
            if (interactive)
            {
                Console.WriteLine("回车  离线自检    1  查看匹配端口    2  开关屏握手    3  色条测试    Q  退出");
                args = Console.ReadLine()?.Trim() switch
                {
                    "" => ["--self-test"],
                    "1" => ["--list"],
                    "2" => SelectDevice("--handshake"),
                    "3" => SelectDevice("--test"),
                    _ => ["--cancel"]
                };
            }

            switch (args)
            {
                case ["--cancel"]: return 0;
                case [] or ["--self-test"]:
                    await TestPattern.OfflineAsync(null, shutdown.Token);
                    return 0;
                case ["--trace", var path]:
                    await TestPattern.OfflineAsync(path, shutdown.Token);
                    return 0;
                case ["--list"]:
                    return ListPorts().Count > 0 ? 0 : 2;
                case ["--test" or "--handshake", var key, var port]:
                    return await RunDeviceAsync(key, port, args[0] == "--test", shutdown.Token);
                default:
                    Console.WriteLine("--self-test | --trace NEW.bin | --list | --handshake MODEL COMn | --test MODEL COMn");
                    Console.WriteLine(string.Join("  ", UsbPanelCatalog.Reserved.Select(p => p.ModelToken)));
                    return 2;
            }
        }
        catch (OperationCanceledException) { Console.WriteLine("已停止。"); return 130; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"FAIL  {ex.GetType().Name}  {ex.Message}");
            return 1;
        }
        finally
        {
            if (interactive && !shutdown.IsCancellationRequested)
            {
                Console.WriteLine("按回车退出。");
                Console.ReadLine();
            }
        }
    }

    private static IReadOnlyList<string> ListPorts()
    {
        var ports = WindowsPanelAdapter.ListPorts();
        Console.WriteLine($"USB 0416:90A1    匹配端口数 {ports.Count}");
        foreach (var port in ports) Console.WriteLine(port);
        if (ports.Count == 0) Console.WriteLine("未找到匹配端口。请记录设备管理器中的硬件 ID，勿附设备序列号。");
        return ports;
    }

    private static string[] SelectDevice(string mode)
    {
        var ports = ListPorts();
        if (ports.Count == 0) return ["--cancel"];
        var profiles = UsbPanelCatalog.Reserved;
        for (int i = 0; i < profiles.Count; i++)
            Console.WriteLine($"{i + 1}    {profiles[i].DisplayName}");
        Console.Write("请输入机型序号，直接回车取消  ");
        if (!int.TryParse(Console.ReadLine(), out int n) || n < 1 || n > profiles.Count) return ["--cancel"];
        Console.WriteLine("请先退出 AOOSTAR-X。本次会开屏，结束时会发送关屏命令。");
        Console.Write("输入上方完整端口名以确认，直接回车取消  ");
        var name = Console.ReadLine()?.Trim() ?? "";
        return ports.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? [mode, profiles[n - 1].ModelToken, name] : ["--cancel"];
    }

    private static async Task<int> RunDeviceAsync(string key, string port, bool test, CancellationToken ct)
    {
        var profile = UsbPanelCatalog.Reserved.SingleOrDefault(p => p.ModelToken.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (profile is null || !System.Text.RegularExpressions.Regex.IsMatch(port, @"\A[Cc][Oo][Mm][1-9][0-9]{0,3}\z"))
        {
            Console.Error.WriteLine("机型或端口格式无效。未打开设备。");
            return 2;
        }
        Console.WriteLine($"{profile.DisplayName}    {port}    1500000 8N1");
        var adapters = new Dictionary<string, IUsbPanelAdapter> { [profile.ModelToken] = new WindowsPanelAdapter(profile, port) };
        var endpoint = UsbPanelEndpoint.Resolve(profile.DisplayName, adapters: adapters)!;
        await using var session = await endpoint.TryOpenAsync(ct);
        if (session is not PanelSession panel)
        {
            Console.Error.WriteLine("指定端口没有唯一匹配的设备，已停止。");
            return 2;
        }
        var reply = panel.InitialReply;
        Console.WriteLine($"RX[{reply.Length}]  {Convert.ToHexString(reply.Span[..Math.Min(reply.Length, 32)])}    握手符合旧版规则");
        if (test)
        {
            Console.WriteLine("请观察白色边框和红绿蓝青紫黄六色条。底部白块应先在左侧，再移到右侧。");
            var left = TestPattern.Frame(false);
            var right = TestPattern.Frame(true);
            foreach (var (name, frame, force) in new[] { ("FULL", left, true), ("DELTA", right, false), ("RESYNC", right, true) })
            {
                var timer = Stopwatch.StartNew();
                var result = await panel.SendFrameAsync(frame, force, ct);
                Console.WriteLine($"{name}    blocks={result.BlocksSent}    bytes={result.WireBytes}    ms={timer.ElapsedMilliseconds}");
                await Task.Delay(3000, ct);
            }
            Console.WriteLine("串口写入结束。请记录实际显示效果，特别是 DELTA 与 RESYNC 是否一致。");
        }
        Console.WriteLine("正在关屏并释放串口。");
        return 0;
    }
}
