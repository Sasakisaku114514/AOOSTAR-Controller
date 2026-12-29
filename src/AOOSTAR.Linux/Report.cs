using System.Net;
using System.Text;

namespace AOOSTAR.Linux;

internal static class Report
{
    internal static string Percent(double? value) => value is double x ? $"{x:0.#}%" : "—";
    internal static string Memory(long? kib) => kib is long n ? $"{n / 1048576d:0.##} GiB" : "—";
    internal static string Bytes(long? bytes) => bytes switch
    {
        null => "—",
        >= 1099511627776 => $"{bytes / 1099511627776d:0.##} TiB",
        >= 1073741824 => $"{bytes / 1073741824d:0.##} GiB",
        _ => $"{bytes / 1048576d:0.#} MiB"
    };
    internal static string Sensor(Reading r) => $"{r.Value:0.###} {r.Unit}";

    internal static string EnvironmentLabel(Snapshot s, bool zh) => s.Environment switch
    {
        "container" => zh ? "容器 · 部分数据可能来自宿主机" : "Container · some readings may reflect the host",
        "vm" => zh ? "虚拟机 · 未确认物理机型" : "Virtual machine · physical model unavailable",
        _ => zh ? "未检测到虚拟化标记" : "No virtualization markers detected"
    };

    internal static IEnumerable<(string Name, string Value)> SystemRows(Snapshot s, bool zh)
    {
        yield return (zh ? "操作系统" : "Operating system", s.Os ?? "—");
        yield return (zh ? "内核" : "Kernel", s.Kernel ?? "—");
        yield return (zh ? "架构" : "Architecture", s.Architecture);
        yield return (zh ? "运行环境" : "Environment", EnvironmentLabel(s, zh));
        yield return (zh ? "整机型号" : "Model", s.Machine ?? "—");
        yield return (zh ? "BIOS 日期" : "BIOS date", s.BiosDate ?? "—");
        yield return (zh ? "处理器" : "Processor", s.Processor ?? "—");
        yield return (zh ? "核心 / 线程" : "Cores / threads", $"{s.Cores?.ToString() ?? "—"} / {s.Threads?.ToString() ?? "—"}");
        yield return (zh ? "根分区总容量" : "Root capacity", Bytes(s.RootVolume?.TotalBytes));
        yield return (zh ? "已用空间" : "Used space", Bytes(s.RootVolume?.UsedBytes));
        yield return (zh ? "可用空间" : "Available space", Bytes(s.RootVolume?.AvailableBytes));
        yield return (zh ? "显示接口" : "Display outputs", s.ConnectedDisplays switch
        {
            null => zh ? "无法读取显示状态" : "Display status unavailable",
            { Count: 0 } => zh ? "未连接显示设备" : "No connected outputs",
            var ports => string.Join(", ", ports)
        });
        yield return (zh ? "小屏候选设备" : "USB panel candidates", s.UsbPanelCandidates?.ToString() ?? "—");
    }

    private static IEnumerable<(string Name, string Value)> Cards(Snapshot s, bool zh)
    {
        yield return (zh ? "CPU 占用" : "CPU usage", Percent(s.CpuPercent));
        yield return (zh ? "内存总量" : "Total memory", Memory(s.MemoryTotalKiB));
        yield return (zh ? "可用内存" : "Available memory", Memory(s.MemoryAvailableKiB));
        yield return (zh ? "有效传感器读数" : "Sensor readings", s.Sensors.Count.ToString());
    }

    internal static string Note(Snapshot s, bool zh) => zh
        ? $"仅显示当前环境可读取的数据。缺失值显示为 —，已跳过 {s.UnavailableInputs} 个无效输入。小屏仅匹配 USB 标识，未连接或写入。"
        : $"Only visible readings are listed. A dash means unavailable. Invalid inputs skipped: {s.UnavailableInputs}. USB IDs only, no panel connection or writes.";

    internal static string Gpu(Graphics gpu, bool zh) =>
        $"{gpu.Card} · PCI {gpu.PciId} · GPU {Percent(gpu.BusyPercent)} · " +
        (zh ? "显存" : "VRAM") + $" {Bytes(gpu.VramUsedBytes)} / {Bytes(gpu.VramTotalBytes)}";

    public static string Text(Snapshot s, bool zh)
    {
        var b = new StringBuilder();
        b.AppendLine($"AOOSTAR Controller · Linux {s.Version} · {(zh ? "只读" : "Read only")} · {s.SampledUtc:u}");
        foreach (var row in SystemRows(s, zh).Concat(Cards(s, zh))) b.AppendLine($"{row.Name,-21} {row.Value}");
        foreach (var gpu in s.Graphics) b.AppendLine(Gpu(gpu, zh));
        foreach (var r in s.Sensors) b.AppendLine($"{r.Chip,-16} {r.Channel,-28} {r.Label,-18} {Sensor(r)}");
        return b.AppendLine(Note(s, zh)).ToString();
    }

    public static string Html(Snapshot s, bool zh)
    {
        static string H(string input) => WebUtility.HtmlEncode(input);
        static string Join(IEnumerable<string> rows) => string.Concat(rows);
        var cards = Join(Cards(s, zh).Select(x => $"<article>{H(x.Name)}<strong>{H(x.Value)}</strong></article>"));
        var info = Join(SystemRows(s, zh).Select(x => $"<div><dt>{H(x.Name)}</dt><dd>{H(x.Value)}</dd></div>"));
        var gpus = Join(s.Graphics.Select(g => $"<p>{H(Gpu(g, zh))}</p>"));
        var sensors = Join(s.Sensors.Select(r =>
            $"<tr><td>{H(r.Chip)}</td><td>{H(r.Label ?? "—")}<small>{H(r.Channel)}</small></td><td>{H(Sensor(r))}</td></tr>"));
        if (sensors == "") sensors = zh ? "<tr><td colspan=3>未发现可用的 hwmon 读数</td></tr>"
            : "<tr><td colspan=3>No readable hwmon sensors</td></tr>";
        return $$"""
            <!doctype html>
            <html lang="{{(zh ? "zh-CN" : "en")}}">
            <meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>AOOSTAR Controller · Linux</title>
            <style>
            :root{color-scheme:dark;--ink:#eff6ff;--mute:#a3b6c9;--line:#263647;--a:#54e4d7}
            *{box-sizing:border-box}body{background:#0a1018;color:var(--ink);font:15px/1.5 system-ui,sans-serif;max-width:1140px;margin:auto;padding:3vw;font-variant-numeric:tabular-nums}
            header,dl div{display:flex;align-items:center;justify-content:space-between;gap:1em}header{padding-bottom:22px;border-bottom:1px solid var(--line);font-weight:700}
            header span{color:var(--a);background:#103234;border-radius:2em;padding:6px 16px;font-size:13px}
            h1{font-size:clamp(24px,3vw,34px);margin:26px 0 0}h2{font-size:19px;margin:0 0 16px}p,footer,dt,article,small,th{color:var(--mute)}
            p{margin:8px 0 22px}.cards,main{display:grid;gap:14px;grid-template-columns:repeat(4,minmax(0,1fr))}
            main{grid-template-columns:1fr 1.2fr;margin:16px 0 22px}section,article{background:#131e2b;border:1px solid var(--line);border-radius:16px;padding:clamp(12px,2vw,22px);min-width:0}
            strong{display:block;font-size:clamp(21px,2.5vw,31px);color:var(--ink);margin-top:8px}article:first-child strong,td:last-child{color:var(--a)}
            article:nth-child(3) strong{color:#b2a2ff}dl{margin:0}dl div{padding:11px 0;border-top:1px solid var(--line)}dt{flex-shrink:0}dd{margin:0;text-align:right}
            table{border-collapse:collapse;width:100%;text-align:left}th,td{border-bottom:1px solid var(--line);padding:9px 4px}th,small,footer{font-size:13px}
            th:last-child,td:last-child{text-align:right;white-space:nowrap}small{display:block}dd,td,p{overflow-wrap:anywhere}
            @media(max-width:820px){.cards{grid-template-columns:repeat(2,1fr)}main{grid-template-columns:1fr}header{margin-top:10px} }
            </style>
            <header>AOOSTAR Controller · Linux<span>{{(zh ? "只读快照" : "Read-only snapshot")}}</span></header>
            <h1>{{H(s.Machine ?? (zh ? "系统概览" : "System overview"))}}</h1>
            <p>{{H(s.Os ?? "Linux")}} · {{s.SampledUtc:u}} · {{H(s.Version)}}</p>
            <div class="cards">{{cards}}</div>
            <main><section><h2>{{(zh ? "设备信息" : "Device details")}}</h2><dl>{{info}}</dl>{{gpus}}</section>
            <section><h2>{{(zh ? "传感器" : "Sensors")}}</h2>
            <table><thead><tr><th>{{(zh ? "驱动" : "Driver")}}</th><th>{{(zh ? "通道" : "Channel")}}</th><th>{{(zh ? "读数" : "Reading")}}</th></tr></thead>
            <tbody>{{sensors}}</tbody></table></section></main>
            <footer>{{H(Note(s, zh))}}</footer></html>
            """;
    }
}
