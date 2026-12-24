using System.Text;
using System.Text.Json;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 操作日志（SDS §10「操作日志」/ #72.4；AT-16）。
/// </summary>
/// <para>
/// 这张日志的特殊之处在于<b>它是会被用户发出来的</b>（"导出诊断"）。所以本文件的断言分两类：
/// 字段集合<b>恰好</b>是白名单（多一个键就多一个泄漏面），以及敏感串（设备路径/用户名/机器名）
/// 即便被调用方误传也写不进去。第三类是 fail-open：日志不可用时切屏必须照常完成。
/// </para>
public sealed class DisplayActionLogTests
{
    private static readonly string[] Whitelist =
    {
        "ts", "actor", "action", "code", "rc", "targets", "mode", "touchDevices", "rollback", "durMs",
    };

    [Fact]
    public void 单行JSON的键集合恰好是白名单()
    {
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        log.Write(
            actor: "ui",
            action: "show-only-external",
            code: DisplayCode.Ok,
            rc: 0,
            targets: new[] { @"\\.\DISPLAY1" },
            mode: "1920x1080@60",
            touchDevices: new[] { "MPI7003 physical" },
            rollback: false,
            durMs: 12);

        var line = Assert.Single(temp.Lines());
        using var document = JsonDocument.Parse(line);
        var keys = new List<string>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            keys.Add(property.Name);
        }

        // 用"集合相等"而不是"包含"：多出来的键（例如有人顺手加了 devicePath）必须让用例失败。
        Assert.Equal(Whitelist, keys);

        var root = document.RootElement;
        var capturedAt = DateTimeOffset.Parse(root.GetProperty("ts").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(TimeSpan.Zero, capturedAt.Offset);
        Assert.Equal("ui", root.GetProperty("actor").GetString());
        Assert.Equal("show-only-external", root.GetProperty("action").GetString());
        Assert.Equal("Ok", root.GetProperty("code").GetString());
        Assert.Equal(0, root.GetProperty("rc").GetInt32());
        Assert.Equal(@"\\.\DISPLAY1", root.GetProperty("targets")[0].GetString());
        Assert.Equal("1920x1080@60", root.GetProperty("mode").GetString());
        Assert.Equal("MPI7003 physical", root.GetProperty("touchDevices")[0].GetString());
        Assert.False(root.GetProperty("rollback").GetBoolean());
        Assert.Equal(12, root.GetProperty("durMs").GetInt64());
    }

    [Fact]
    public void rc缺失时写null而不是0()
    {
        // 用 0 冒充"没有原生返回码"会让事后排查把"没调用"读成"调用成功返回 0"。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        log.Write("ui", "bind-touch", DisplayCode.NoTouchDevice, rc: null, Array.Empty<string>(), null, Array.Empty<string>(), false, 0);

        using var document = JsonDocument.Parse(Assert.Single(temp.Lines()));
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("rc").ValueKind);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("mode").ValueKind);
    }

    [Fact]
    public void 设备路径与用户名机器名不得进日志()
    {
        // 设备路径里的序列号能唯一定位一台硬件；用户名/机器名是身份信息。
        // 调用方本不该传，但日志是最后一道闸门 —— 它必须自己扛住。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        log.Write(
            actor: Environment.UserName,
            action: "bind-touch",
            code: DisplayCode.Ok,
            rc: null,
            targets: new[] { @"\\?\DISPLAY#GEM12#5&1&0", @"\\.\DISPLAY1" },
            mode: null,
            touchDevices: new[] { @"\\?\HID#VID_0484&PID_5750&Col01#8&1&0", Environment.MachineName },
            rollback: false,
            durMs: 3);

        var line = Assert.Single(temp.Lines());

        Assert.DoesNotContain("HID#", line, StringComparison.Ordinal);
        Assert.DoesNotContain("DISPLAY#", line, StringComparison.Ordinal);

        // 逐字段而不是搜原始串：JSON 会把反斜杠转义成 \\，对原文做子串搜索会给出假阴性。
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal("<redacted>", root.GetProperty("actor").GetString());

        var targets = root.GetProperty("targets");
        Assert.Equal("<redacted>", targets[0].GetString());

        // GDI 名保留（白名单明确允许的形态），否则 targets 字段就没有诊断价值了。
        Assert.Equal(@"\\.\DISPLAY1", targets[1].GetString());

        var devices = root.GetProperty("touchDevices");
        Assert.Equal("<redacted>", devices[0].GetString());
        Assert.Equal("<redacted>", devices[1].GetString());

        // 身份串不含反斜杠，可以直接在原文里搜：这是"整行任何位置都不得出现"的兜底断言。
        Assert.DoesNotContain(Environment.UserName, line, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.MachineName, line, StringComparison.Ordinal);
    }

    [Fact]
    public void 单行超过四千字节时被裁剪且仍是合法JSON()
    {
        // 超长行会让 tail/编辑器直接放弃，也会让"一行一动作"的约定失效。
        // 裁剪而不截断整行：半行 JSON 会让后续所有解析（含本用例自己）失配。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        var targets = new string[200];
        for (var i = 0; i < targets.Length; i++)
        {
            targets[i] = @"\\.\DISPLAY" + new string('x', 500) + i;
        }

        log.Write("ui", "toggle-built-in", DisplayCode.Ok, null, targets, new string('m', 900), Array.Empty<string>(), true, 5);

        var line = Assert.Single(temp.Lines());
        Assert.True(Encoding.UTF8.GetByteCount(line) <= DisplayActionLog.MaxLineBytes, "单行不得超过 4 KiB");

        using var document = JsonDocument.Parse(line);
        Assert.True(document.RootElement.GetProperty("targets").GetArrayLength() <= 8);
    }

    [Fact]
    public void 写入失败只计数不抛异常()
    {
        // fail-open 的实质：磁盘满/目录只读时切屏仍须可用（SDS §10）。
        // 这里用一个"父路径是文件"的路径稳定地制造 IO 失败。
        using var temp = new TempLogFile();
        File.WriteAllText(temp.Path, string.Empty);
        var blocked = Path.Combine(temp.Path, "ui-actions.log");
        var log = new DisplayActionLog(blocked);

        var exception = Record.Exception(() =>
            log.Write("ui", "show-only-external", DisplayCode.Ok, null, Array.Empty<string>(), null, Array.Empty<string>(), false, 1));

        Assert.Null(exception);
        Assert.True(log.Failures > 0, "失败必须计数，否则 fail-open 就变成静默丢日志");
    }

    [Fact]
    public void 目录不存在时自动创建()
    {
        using var temp = new TempLogFile();
        var nested = Path.Combine(Path.GetDirectoryName(temp.Path)!, Guid.NewGuid().ToString("N"), "ui-actions.log");
        var log = new DisplayActionLog(nested);

        log.Write("ui", "bind-touch", DisplayCode.Ok, null, Array.Empty<string>(), null, Array.Empty<string>(), false, 2);

        Assert.Equal(0, log.Failures);
        Assert.True(File.Exists(nested));
        File.Delete(nested);
    }

    [Fact]
    public void 虚拟数字化仪路径必须被redact()
    {
        // #72.4 ③ 钉死"两类前缀都要覆盖"。370 实测同时存在 \\?\HID#…（物理 HID）
        // 与 \??\VIRTUAL_DIGITIZER（远程注入）。只 redact 前者，远程设备的实例路径就会
        // 随"导出诊断"出厂——而这正是最该被隐去的那一类（它标识的是一个远程会话）。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        log.Write(
            actor: "ui",
            action: "bind-touch",
            code: DisplayCode.Ok,
            rc: null,
            targets: Array.Empty<string>(),
            mode: null,
            touchDevices: new[] { @"\??\VIRTUAL_DIGITIZER", @"\??\ROOT#RDP_KBD#1&0" },
            rollback: false,
            durMs: 1);

        var line = Assert.Single(temp.Lines());
        using var document = JsonDocument.Parse(line);
        var devices = document.RootElement.GetProperty("touchDevices");
        Assert.Equal("<redacted>", devices[0].GetString());
        Assert.Equal("<redacted>", devices[1].GetString());
        Assert.DoesNotContain("VIRTUAL_DIGITIZER", line, StringComparison.Ordinal);
    }

    [Fact]
    public void 用户名出现在路径中段时也必须被redact()
    {
        // 最常见的泄漏形态不是"字段恰好等于用户名"，而是 C:\Users\<user>\AppData\...
        // 这种"用户名在路径中段"。只做整串等值比较拦不住它。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));
        var midPath = Path.Combine(
            Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
            "Users",
            Environment.UserName,
            "AppData",
            "Local",
            "AOOSTARController",
            "ui-actions.log");

        log.Write(
            actor: midPath,
            action: "bind-touch",
            code: DisplayCode.Ok,
            rc: null,
            targets: new[] { midPath },
            mode: midPath,
            touchDevices: Array.Empty<string>(),
            rollback: false,
            durMs: 1);

        var line = Assert.Single(temp.Lines());
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        Assert.Equal("<redacted>", root.GetProperty("actor").GetString());
        Assert.Equal("<redacted>", root.GetProperty("targets")[0].GetString());
        Assert.Equal("<redacted>", root.GetProperty("mode").GetString());
        Assert.DoesNotContain(Environment.UserName, line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 写前超过1MB时整卷后移且分卷最多四份()
    {
        // SDS §10「轮转 1 MB × 5」：当前卷 + .1 至 .4。超过就后移，最老的一份删掉。
        // 从高到低搬是硬要求——反过来会把还没搬走的那一份覆盖掉，一份分卷凭空消失。
        using var temp = new TempLogFile();
        Directory.CreateDirectory(Path.GetDirectoryName(temp.Path)!);
        File.WriteAllBytes(temp.Path, new byte[DisplayActionLog.MaxFileBytes + 1]);
        File.WriteAllText(temp.Path + ".1", "第一卷");
        File.WriteAllText(temp.Path + ".2", "第二卷");

        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));
        log.Write("ui", "bind-touch", DisplayCode.Ok, null, Array.Empty<string>(), null, Array.Empty<string>(), false, 1);

        Assert.Equal(0, log.Failures);
        Assert.True(new FileInfo(temp.Path + ".1").Length > DisplayActionLog.MaxFileBytes, "旧的当前卷必须整卷搬到 .1");
        Assert.Equal("第一卷", File.ReadAllText(temp.Path + ".2"));
        Assert.Equal("第二卷", File.ReadAllText(temp.Path + ".3"));
        Assert.Single(temp.Lines());
    }

    [Fact]
    public void 轮转时删除超过30天的分卷()
    {
        using var temp = new TempLogFile();
        Directory.CreateDirectory(Path.GetDirectoryName(temp.Path)!);
        File.WriteAllBytes(temp.Path, new byte[DisplayActionLog.MaxFileBytes + 1]);

        var stale = temp.Path + ".2";
        File.WriteAllText(stale, "上个月的分卷");
        File.SetLastWriteTimeUtc(
            stale,
            TestData.At.UtcDateTime.AddDays(-(DisplayActionLog.VolumeRetentionDays + 1)));

        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));
        log.Write("ui", "bind-touch", DisplayCode.Ok, null, Array.Empty<string>(), null, Array.Empty<string>(), false, 1);

        // 不清理的话，它会在后移里变成 .3 而不是消失。
        Assert.False(File.Exists(temp.Path + ".3"));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void 拿不到互斥体时不阻塞而是无锁直写并计数()
    {
        // #72.4 ①：等锁上限 200 ms，拿不到就**直接写**并计数——不得阻塞切屏。
        // 这条用例用一个真实线程占住命名互斥体（同一线程重复 WaitOne 会递归成功，测不出来）。
        using var temp = new TempLogFile();
        var log = temp.CreateLog(new FakeTimeProvider(TestData.At));

        var held = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: false, @"Local\AOOSTARController.UiActionsLog");
            mutex.WaitOne(TimeSpan.FromSeconds(10));
            held.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            mutex.ReleaseMutex();
        })
        {
            IsBackground = true,
        };

        holder.Start();
        Assert.True(held.Wait(TimeSpan.FromSeconds(10)), "占锁线程未能启动");
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            log.Write("ui", "show-only-external", DisplayCode.Ok, null, Array.Empty<string>(), null, Array.Empty<string>(), false, 1);
            watch.Stop();

            Assert.Equal(0, log.Failures);         // 直写成功，不算失败
            Assert.Equal(1, log.UnguardedWrites);   // 但必须记下"没拿到锁"
            Assert.Single(temp.Lines());
            Assert.True(watch.ElapsedMilliseconds < 5000, "拿不到锁也不得长时间阻塞切屏");
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(10));
        }
    }
}
