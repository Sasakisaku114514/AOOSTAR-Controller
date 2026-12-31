using System.Runtime.InteropServices;
using AOOSTAR.Domain;
using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private string DisplayModel => MachineCatalog.All.FirstOrDefault(x => x.Token == prefs.Model)?.DisplayName
        ?? latest?.Machine ?? L("This device", "本机设备");

    private void Models(nint parent)
    {
        var header = Card(parent, false);
        var search = Add(header, gtk_search_entry_new());
        bindings.Add(() => gtk_entry_set_placeholder_text(search, L("Search by model, alias or CPU", "搜索型号、别名或 CPU")));
        Button(header, () => $"{(prefs.Model == null ? "✓  " : "")}{L("Automatic", "自动识别")}   ·   {latest?.Machine ?? "—"}",
            () => Select(null));
        Text(header, "key", () => L("A manual choice changes the display name only.", "手动选择仅更改显示机型。"));
        var entries = new List<(MachineOption Model, nint Row)>();
        foreach (var model in MachineCatalog.ForPicker(null))
        {
            var row = Box(parent, false, 16, false, "modelRow");
            Button(row, () => (prefs.Model == model.Token ? "✓   " : "") + model.DisplayName,
                () => Select(model.Token), style: "choice");
            Text(row, "key", () => model.CpuList, true);
            entries.Add((model, row));
        }
        void Select(string? token)
        {
            prefs.Model = token;
            SavePreferences();
            Navigate("overview");
        }
        Connect(search, "search-changed", () =>
        {
            string q = Marshal.PtrToStringUTF8(gtk_entry_get_text(search)) ?? "";
            foreach (var (model, row) in entries)
                gtk_widget_set_visible(row, string.IsNullOrWhiteSpace(q) || model.Matches(q) ? 1 : 0);
        });
    }

    private static string Mhz(double? value) => value.HasValue ? $"{value:0.#} MHz" : "—";
    private static string Degrees(double? value) => value.HasValue ? $"{value:0.#} °C" : "—";
    private static string Watts(double? value) => value is double v ? v is > 0 and < 1 ? $"{v * 1000:0.#} mW" : $"{v:0.##} W" : "—";
    private Reading? CpuTemperature => Inputs("°C").FirstOrDefault(r => r.Chip is "k10temp" or "coretemp" or "zenpower");

    private void Processor(nint parent)
    {
        var cpu = Card(parent, false);
        Heading(cpu, "performance", () => latest?.Processor ?? "CPU");
        var metrics = Columns(cpu);
        void Item(Func<string> name, Func<string> value)
        {
            var box = Box(metrics, true, 4, true);
            Text(box, "key", name, true);
            Text(box, "metric", value);
        }
        Item(() => L("CPU usage", "CPU 占用"), () => Percent(latest?.CpuPercent));
        Item(() => L("Temperature", "处理器温度"), () => Degrees(CpuTemperature?.Value));
        Item(() => L("Average clock", "平均频率"), () => Mhz(latest?.Cpu?.FrequencyMhz));
        Add(cpu, Drawing(0, 90, art => art.History(history, light)));
        var info = Card(parent, false);
        Table(info, () => latest is not { } s ? [] : new (string, string)[]
        {
            (L("Cores / threads", "核心 / 线程"), $"{s.Cores} / {s.Threads}"),
            (L("Architecture", "架构"), s.Architecture),
            (L("Maximum clock", "最高频率"), Mhz(s.Cpu?.MaxMhz)),
            (L("L3 cache · CPU 0", "CPU 0 所在的三级缓存"), Report.Bytes(s.Cpu?.L3KiB * 1024)),
            (L("Frequency driver", "调频驱动"), s.Cpu?.Driver ?? "—"),
            (L("Governor", "调频策略"), s.Cpu?.Governor ?? "—"),
            (L("Microcode", "微码版本"), s.Cpu?.Microcode ?? "—"),
            (L("CPU package", "CPU 封装功耗"), Watts(Inputs("W").FirstOrDefault(r => r.Domain == PowerDomain.CpuPackage)?.Value))
        });
    }

    private int rotation;
    private long rotateAt;
    private Graphics? SelectedGpu
    {
        get
        {
            if (latest?.Graphics is not { Count: > 0 } cards) return null;
            if (prefs.Gpu != null)
                return cards.FirstOrDefault(g => g.Card + "/" + g.PciId == prefs.Gpu) ?? cards[0];
            return cards[rotation % cards.Count];
        }
    }

    private void GraphicsDetails(nint parent)
    {
        var card = Card(parent, false);
        Heading(card, "displays", () => SelectedGpu?.Model ?? SelectedGpu?.Card ?? L("Graphics", "显卡"));
        Table(card, GpuRows);
        Table(card, () => SelectedGpu is not { } g ? [] :
        [
            ("PCI ID", g.PciId),
            (L("Core clock", "核心频率"), Mhz(g.FrequencyMhz)),
            (L("GPU temperature", "显卡温度"), Degrees(g.TemperatureC)),
            (L("GPU power", "显卡功耗"), Watts(g.PowerW)),
            ("VBIOS", g.VideoBios ?? "—")
        ]);
        var pick = Card(parent, false);
        bindings.Add(() => gtk_widget_set_visible(pick, latest?.Graphics.Count > 1 ? 1 : 0));
        Heading(pick, "displays", () => L("GPU to monitor", "选择监控显卡"));
        Text(pick, "key", () => L("This only changes monitoring.", "仅影响监测读数。"));
        Button(pick, () => prefs.Gpu == null ? L("Rotate every 6 seconds", "每 6 秒轮换") :
            latest?.Graphics.FirstOrDefault(g => g.Card + "/" + g.PciId == prefs.Gpu) is { } g
                ? $"{g.Card} · {g.Model ?? g.PciId}" : L("Disconnected · default GPU", "已断开 · 默认显卡"), () =>
        {
            var choices = latest?.Graphics.Select(g => g.Card + "/" + g.PciId).ToList() ?? [];
            int index = prefs.Gpu == null ? 0 : choices.IndexOf(prefs.Gpu) + 1;
            prefs.Gpu = index < choices.Count ? choices[index] : null;
            SavePreferences();
            Render();
        });
    }

    private string? chosenDisk;
    private PhysicalDisk? CurrentDisk => latest?.Disks.FirstOrDefault(d => d.Device == chosenDisk) ?? latest?.Disks.FirstOrDefault();
    private void DriveDetails(nint parent)
    {
        var card = Card(parent, false);
        var head = Box(card, false, 12);
        Text(head, "section", () => CurrentDisk is { } d ? $"{d.Model ?? d.Kind}  ·  {d.Device}" : L("No disks detected", "未发现物理盘"), true);
        var next = Button(head, () => L("Next disk", "下一块硬盘"), () =>
        {
            var disks = latest?.Disks.ToList();
            if (disks is not { Count: > 1 }) return;
            chosenDisk = disks[(disks.FindIndex(d => d == CurrentDisk) + 1) % disks.Count].Device;
            Render();
        });
        bindings.Add(() => gtk_widget_set_visible(next, latest?.Disks.Count > 1 ? 1 : 0));
        Table(card, () => CurrentDisk == null ? [] : Report.DiskRows(CurrentDisk, false)
            .Zip(Report.DiskRows(CurrentDisk, true), (en, cn) => (L(en.Name, cn.Name), L(en.Value, cn.Value))));
        var parts = Card(parent, false);
        Heading(parts, "storage", () => L("Partitions", "分区"));
        Table(parts, () => CurrentDisk?.Partitions.Select(p => (
            p.Device + (p.Root ? "    /" : ""),
            p.Space is { } v
                ? $"{Report.Bytes(v.TotalBytes)}    ·    {L("Used", "已用")} {Report.Bytes(v.UsedBytes)}    ·    {L("Free", "可用")} {Report.Bytes(v.AvailableBytes)}"
                : Report.Bytes(p.SizeBytes))).DefaultIfEmpty((L("No visible partitions", "无可见分区"), "—")) ?? []);
    }
}
