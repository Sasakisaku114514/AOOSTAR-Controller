using System.Text;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>风扇转速读数的取数与合成为文本（监控页与风扇区共用）。</summary>
/// <remarks>
/// <b>为什么转速要按通道分别显示</b>：一台机器可能有两个风扇，也可能只有一个有转速反馈。
/// 只显示第一路时，第二路停转用户看不见；把没有反馈的那一路也画成 <c>--</c>，
/// 与"这一路根本没装"就无法区分——所以合成时只列<b>真实出现过</b>的 <c>fan.rpm.N</c>。
/// </remarks>
public static class FanReadings
{
    /// <summary>取全部转速通道（按通道号升序）。</summary>
    /// <param name="snapshot">本拍快照。</param>
    public static IReadOnlyList<(int Index, double? Rpm)> Read(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var channels = new List<(int Index, double? Rpm)>();
        foreach (var (index, id) in snapshot.Indexed(SensorIds.FanRpmPrefix))
        {
            channels.Add((index, snapshot.Value(id)));
        }

        return channels;
    }

    /// <summary>
    /// 按"CPU / SSD"语义解析两路转速（总览状态区用）。
    /// </summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <remarks>
    /// <b>通道号不是契约</b>：<c>fan.rpm.N</c> 的 N 来自 LHM 的 <c>Fan #N</c> 尾号，没有尾号时按空闲
    /// 序号补 0/1/2…。370 这台恰好是 2=CPU、3=SSD，但换机型可能是 <c>Fan #1/#2</c>、也可能只有一路。
    /// 所以这里先按 2/3 取（本机型语义），取不到再按通道号升序兜底，仍取不到就返回 <c>null</c>
    /// 并让调用方<b>不出那一格</b>——"这一路没装"和"这一路坏了"是两件事，都画成 Warn 会让正常机器报黄。
    /// </remarks>
    public static (double? CpuRpm, double? SsdRpm, bool HasSsdChannel) ResolveChannels(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var channels = Read(snapshot);
        if (channels.Count == 0)
        {
            return (null, null, false);
        }

        var cpu = channels.FirstOrDefault(channel => channel.Index == CpuChannel);
        var ssd = channels.FirstOrDefault(channel => channel.Index == SsdChannel);

        // 机型不匹配（没有 2/3 通道）：按升序兜底。第一路给 CPU，第二路给 SSD，
        // 但这只是"尽力而为"——所以 HasSsdChannel 只对"真有两路"为真，避免编造第三个风扇。
        if (cpu.Index != CpuChannel && ssd.Index != SsdChannel)
        {
            var ordered = channels.OrderBy(channel => channel.Index).ToArray();
            return (ordered[0].Rpm, ordered.Length > 1 ? ordered[1].Rpm : null, ordered.Length > 1);
        }

        var hasSsd = ssd.Index == SsdChannel;
        return (cpu.Index == CpuChannel ? cpu.Rpm : null, hasSsd ? ssd.Rpm : null, hasSsd);
    }

    /// <summary>370 实机的 CPU 风扇通道号（不保证其它机型成立，见 <see cref="ResolveChannels"/>）。</summary>
    public const int CpuChannel = 2;

    /// <summary>370 实机的 SSD 散热风扇通道号。</summary>
    public const int SsdChannel = 3;

        /// <summary>段间分隔符（列表分隔，不是"两句拼接"——两种语言同形，故不进字典）。</summary>
    private const string SegmentSeparator = " · ";

    /// <summary>合成"CPU 风扇 1850 RPM · 系统风扇 1240 RPM"；一路都没有时返回 <c>--</c>。</summary>
    /// <param name="channels">本拍通道数据（<see cref="Read"/> 的结果）。</param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 按宿主解析。**必填**：留着无参重载就是留第二条中文通路
    /// （通道名是文案，不能随代码硬编码）。
    /// </param>
    /// <remarks>
    /// <b>为什么收通道数据而不是 <c>SensorSnapshot</c></b>：视图模型要保留"这一拍读到了哪些通道"
    /// 才能在切语言时按新语言重算，而快照本身是一次性的、不该被长期持有。
    /// </remarks>
    public static string Compose(
        IReadOnlyList<(int Index, double? Rpm)> channels,
        ILocalizer? localizer)
    {
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Count == 0)
        {
            return SensorValueText.Missing;
        }

        var builder = new StringBuilder();
        foreach (var (index, rpm) in channels)
        {
            if (builder.Length > 0)
            {
                builder.Append(SegmentSeparator);
            }

            // 通用通道的模板是"风扇 {index}"；Cpu/System 没有 {index} 占位，多传参数无害
            // （Format 只替换字典值里真实存在的占位）。
            builder.Append(LocalizedText.Format(localizer, KeyOf(index), ("index", index)));
            builder.Append(' ');
            builder.Append(SensorValueText.Number(rpm, Units.Rpm, 0));
        }

        return builder.ToString();
    }

    /// <summary>
    /// 通道号 → 字典键。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 370（GEM12 / HX 370）实机两路：通道 2 是 CPU 风扇、通道 3 是机身底部的 SSD 散热风扇。
    /// 用户明确要求按这个语义显示（"当前转速分为 CPU 转速以及底部 SSD 散热风扇转速"）。
    /// 其余通道仍按通用命名输出，不硬套——把 SSD 的名字安到 CPU 风扇上比不命名更误导。
    /// </para>
    /// <para>
    /// <b>通道 2/3 复用页面上已在用的 <c>S.Fan.Rpm.Cpu</c> / <c>S.Fan.Rpm.System</c></b>：
    /// 新建一套 <c>S.Fan.Channel.*</c> 会给同一路风扇两个名字——B1 刚为"均衡/标准/性能"三名并用
    /// 打过一次这种仗（见 <c>FanControlViewModel</c> 里 <c>PresetNameL10n</c> 的注释）。
    /// </para>
    /// </remarks>
    private static string KeyOf(int index) => index switch
    {
        2 => "S.Fan.Rpm.Cpu",
        3 => "S.Fan.Rpm.System",
        _ => "S.Fan.Rpm.Channel",
    };

    /// <summary>第一路的原始转速（RPM）；没有任何转速通道时返回 <c>null</c>。</summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <remarks>
    /// <para>
    /// <b>只给"不确定是哪一路"的场景用</b>（风扇页的概要读数）。总览的状态区必须按通道分组，
    /// 用这个出口会让第二路的风扇永远看不见。
    /// </para>
    /// </remarks>
    public static double? FirstRpm(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var channels = Read(snapshot);
        return channels.Count == 0 ? null : channels[0].Rpm;
    }

    /// <summary>某一个通道号的转速（RPM）；本拍没有该通道时返回 <c>null</c>。</summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <param name="channel">通道号（370 实机：2 = CPU 风扇、3 = 底部 SSD 风扇）。</param>
    /// <remarks>
    /// <b>为什么不按出现顺序取第 1/第 2 路</b>：通道号是硬件事实，出现顺序只是本轮读数的顺序。
    /// 服务端少报一路时，顺序编号会把 SSD 风扇的转速顶到"CPU 风扇"那一格上——
    /// 而两格都长得像正常读数，没有任何东西会报错。
    /// </remarks>
    public static double? ChannelRpm(SensorSnapshot snapshot, int channel)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var id = SensorIds.FanRpmPrefix + "." + channel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return snapshot.Value(id);
    }
}
