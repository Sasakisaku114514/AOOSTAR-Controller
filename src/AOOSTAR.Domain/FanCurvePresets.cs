using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;

namespace AOOSTAR.Domain;

/// <summary>
/// 一个出厂风扇曲线预设（SDS #106）：中文名 + 稳定键 + 曲线 + 滞回带宽 + 最低启动占空比。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么带 <see cref="Key"/></b>：<see cref="Name"/> 是给人看的（会随文案调整），
/// 落盘/日志/测试需要一份不随文案变的值，否则「用户选的是安静」这件事会因为改名而失联。
/// </para>
/// <para>
/// <b>为什么带 <see cref="MinStartupPercent"/></b>：曲线首点是 15 %，而
/// <see cref="FanCurveEvaluator"/> 在输出端会把低于最低启动值的结果<b>抬高</b>。若预设不自带
/// 15 % 的启动阈值，首点会被抬回默认值，最低点固化就<b>在成品层面失效</b>——曲线看起来低，
/// 实际下发却是更高的占空比。故阈值必须与曲线一起出厂，二者不可分开配置。
/// </para>
/// </remarks>
/// <param name="Key">稳定键（<c>quiet</c>/<c>standard</c>/<c>aggressive</c>），落盘与诊断用。</param>
/// <param name="Name">显示名（安静/平衡/性能），只给人看，不参与任何判断。</param>
/// <param name="Curve">曲线（构造期已过生产限值校验，见 <see cref="FanCurvePresets"/>）。</param>
/// <param name="HysteresisC">降档滞回带宽（℃）。</param>
/// <param name="MinStartupPercent">最低启动占空比（%）：求值器地板，模板首点不得低于它（当前 15 %）。</param>
public sealed record FanCurvePreset(
    string Key,
    string Name,
    FanCurve Curve,
    double HysteresisC,
    double MinStartupPercent)
{
    /// <summary>曲线点集（= <see cref="Curve"/> 的点，供 profile 落盘与 UI 直接取用）。</summary>
    public IReadOnlyList<FanCurvePoint> Points => Curve.Points;
}

/// <summary>
/// 出厂三档风扇曲线预设：<b>安静（Quiet）/ 平衡（Balanced）/ 性能（Performance）</b>（SDS #106、§7.7）。
/// </summary>
/// <remarks>
/// <para>
/// <b>显示名为什么与功率档同词</b>：2026-11-12 用户裁决 D1 推翻 SDS #102/#106 的「风扇另起一套名」。
/// 原设计担心「平衡」同时指功耗档与风扇曲线会混淆，但实测的代价更大——同一份 UI 里
/// 功率页叫「安静/平衡/性能」、风扇页叫「静音/标准/强冷」，用户要在两套词之间换算，
/// 而这两处说的本来就是同一件事：同一台机器的安静度/性能取舍。故统一为功率页用语。
/// </para>
/// <para>
/// <b>只改显示名，<see cref="Key"/> 一个字母都不动</b>：key 仍是 <c>quiet</c>/<c>standard</c>/<c>aggressive</c>，
/// 它们已写进用户配置与 IPC 日志。改名只是文案层的事，动 key 等于让存量配置「选了却找不回」。
/// 注意 key 与显示名并非字面对应（<c>standard</c> 显示为「平衡」），这是历史键名的代价，
/// 但改名迁移的风险更高，故选择保留。
/// </para>
/// <para>
/// <b>为什么所有曲线首点都是 (10 ℃, 30 %)，且 30 ℃ 之前恒 30 %</b>：2026-11-01 在 370 上以
/// FanGate <c>hold</c>（1 Hz 持续重写、每档 12 s）实测——1 %～15 % 全部落在同一地板 ≈314 rpm，
/// 16 % 跳到 393 rpm，30 % ≈1012 rpm。用户 2026-11-05 真机裁决：<b>常态不低于 30 %</b>，
/// 让风扇在低温段就建立稳定气流，避免"低占空比—温度爬升—再拉高"的往复。
/// 30 ℃ 之前保持水平段，是为了让「10–30 ℃ 同为 30 %」在曲线上可见（用户可自行拖低，产品不拦）。
/// 注意锁存稳定靠的是 1 Hz 持续重写（实测：单次写入数秒内被固件拒绝接管），与 duty 高低无关。
/// </para>
/// <para>
/// <b>为什么 100 ℃ 必须 100 %</b>：SDS §7.4 的硬约束（≥100 ℃ 维持/请求 100 %）。预设是出厂值，
/// 不能因为它自称「安静」就绕开散热保护条款。
/// </para>
/// <para>
/// <b>为什么 75 ℃ ≥ 50 %、85 ℃ ≥ 70 % 不能更低</b>：由「100 ℃ = 100 %」与「点间斜率 ≤ 2 %/℃」
/// 反推得 <c>duty(T) ≥ 2T − 100</c>，于是 75 ℃ ≥ 50 %、85 ℃ ≥ 70 % 是<b>数学下限</b>，
/// 任何点集都做不到更低。安静曲线在常态段（≤60 ℃）仍是 15–30 %（≈314–1012 rpm，
/// 370 满载 Tctl 59.5 ℃、≥75 ℃ 罕见），「安静」依然成立，但它受 §7.4 保护条款约束，
/// 不是「任意温度都低转速」。
/// </para>
/// <para>
/// <b>构造期校验</b>：三个预设都经 <see cref="FanCurve.Validate"/> 用<b>生产限值</b>
/// （<see cref="ProductionLimits"/>，与装配层下发给适配器同一口径）与 2 %/℃ 校验，
/// 失败立即抛异常。预设是编译期常量级配置，配错应在启动时炸掉，而不是等用户开启曲线后
/// 才在控制环里发现「这条曲线不能下发」。
/// </para>
/// </remarks>
public static class FanCurvePresets
{
    /// <summary>
    /// 所有预设共用的最低启动占空比（%）：实测地板的上沿（1–15 % 同为 ≈314 rpm）。
    /// </summary>
    /// <remarks>
    /// <b>不再与曲线首点同值</b>（2026-11-05 起模板首点是 30 %）：求值器取
    /// <c>max(曲线值, 本值)</c>，模板首点 30 时输出仍是 30，两者只有"下方护栏"的关系。
    /// 保留 15 而不是抬到 30，是为了让人工拖到 20 % 的曲线仍按 20 % 下发——
    /// 用户对曲线有最终裁量权，本常量只负责"别掉到无效区间"。
    /// </remarks>
    public const double MinStartupPercent = 15.0;

    /// <summary>曲线允许的最大点间斜率（%/℃）。</summary>
    /// <remarks>
    /// <para>
    /// 判据是 <c>slope &gt; max</c> 才报错，故恰好取值合法。
    /// </para>
    /// <para>
    /// <b>2.0 → 4.5（2026-11-11 用户给定曲线）</b>：新曲线的硬约束是「80 ℃ 60 %、90 ℃ 100 %」——
    /// 10 ℃ 内涨 40 % 就是 4 %/℃，与 2.0 的上限在数学上不可兼得。这条上限本来防的是
    /// 「一段陡坡让风扇突然拔高」，而真正抑制听觉突变的是固件的 <c>maxStepPerSecond</c>
    /// （5 %/s，40 % 的跳变仍要 8 s 才到位），曲线斜率只是校核用的软闸。
    /// 因此把它抬到 4.5（覆盖 4.0 的最陡段并留余量），而不是把用户要的曲线改平。
    /// </para>
    /// </remarks>
    public const double MaxSlopePerDegree = 4.5;

    /// <summary>
    /// 生成预设时使用的生产机器限值：1–100 %、5 %/s、5 s 陈旧阈值。
    /// </summary>
    /// <remarks>
    /// 与 <c>ServiceComposition</c> 装配给 <c>FanLimits</c> 的口径一致（下限取
    /// <see cref="FanLimits.MinAllowedPercent"/>）。此处只用于<b>校验出厂预设</b>，
    /// 不参与下发：真正的限值仍由装配层注入适配器。
    /// </remarks>
    public static FanLimits ProductionLimits { get; } = new(
        minPercent: FanLimits.MinAllowedPercent,
        maxPercent: 100.0,
        maxStepPerSecond: 5.0,
        staleTimeout: TimeSpan.FromSeconds(5));

    /// <summary>
    /// 安静（Quiet）：低负载贴地板，80 ℃ 之后才明显加速，90 ℃ 满转。滞回 4 ℃。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 点集（2026-11-11 用户给定，Ryzen AI 9 HX 370 / 结温上限约 100 ℃）：
    /// ≤45 ℃ → 30 %、55 → 30、65 → 35、72 → 45、80 → 60、85 → 80、<b>90 → 100</b>。
    /// 点数上限 8 + "末点必须 100 ℃/100 %"（配置入库判据）共同决定了：45 ℃ 那个与 55 ℃ 同值的
    /// 采样点省略（30→55 本就走 30 % 水平段，45 ℃ 的读值不变）；90 ℃ 之后保持 100 % 到 100 ℃。
    /// </para>
    /// <para>
    /// 滞回 4 ℃：本曲线在 80–90 ℃ 段最陡（4 %/℃），常态抖动落在这里时 2 ℃ 会反复升降档。
    /// 预期 RPM（370 实测内插，C 类容差 ±30 rpm）：30 %→1012、45 %→1564、60 %→2049、
    /// 80 %→2509、100 %→3154。
    /// </para>
    /// </remarks>
    public static FanCurvePreset Quiet { get; } = 创建(
        key: "quiet",
        name: "安静",
        hysteresisC: 4.0,
        (30.0, 30.0),
        (55.0, 30.0),
        (65.0, 35.0),
        (72.0, 45.0),
        (80.0, 60.0),
        (85.0, 80.0),
        (90.0, 100.0),
        (100.0, 100.0));

    /// <summary>
    /// 平衡（Balanced）：比安静更早加速，把温度压在 75–85 ℃ 区间。滞回 2 ℃。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 点集（2026-11-11 用户给定）：≤40 ℃ → 30 %、50 → 35、60 → 45、70 → 60、78 → 80、
    /// 85 → 95、<b>90 → 100</b>、100 → 100。
    /// <para>
    /// 8 点上限迫使在"≤40 ℃ 恒 30 %"里做一处折中：省掉 40 ℃ 那个与 30 ℃ 同值的采样点，
    /// 30→50 之间线性插值，40 ℃ 读 32.5 %（原表 30 %，差 2.5 个点、听不出来）。
    /// <b>首点必须留在 30 ℃</b>——UI 的启动重放自查要求"首点 ≤30 ℃ 才有低负载档"，
    /// 放到 40 ℃ 会让这条曲线保存后重启就回落到出厂模板。
    /// </para>
    /// 出厂默认 profile 指向本预设。
    /// </para>
    /// <para>
    /// 预期 RPM（370 实测内插，C 类容差 ±30 rpm）：30 %→1012、45 %→1564、60 %→2049、
    /// 80 %→2509、95 %→2967、100 %→3154。
    /// </para>
    /// </remarks>
    public static FanCurvePreset Standard { get; } = 创建(
        key: "standard",
        name: "平衡",
        hysteresisC: 2.0,
        (30.0, 30.0),
        (50.0, 35.0),
        (60.0, 45.0),
        (70.0, 60.0),
        (78.0, 80.0),
        (85.0, 95.0),
        (90.0, 100.0),
        (100.0, 100.0));

    /// <summary>
    /// 性能（Performance）：提前积极散热，目标把温度压在 70–80 ℃。滞回 2 ℃。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 点集（2026-11-11 用户给定，区间 30–35 取上沿 35 %）：≤35 ℃ → 35 %、45 → 40、55 → 55、
    /// 65 → 75、75 → 90、<b>82 → 100</b>、100 → 100。
    /// </para>
    /// <para>
    /// 预期 RPM（370 实测内插，C 类容差 ±30 rpm）：35 %→1214、55 %→1912、75 %→2326、
    /// 90 %→2831、100 %→3154。
    /// </para>
    /// </remarks>
    public static FanCurvePreset Aggressive { get; } = 创建(
        key: "aggressive",
        name: "性能",
        hysteresisC: 2.0,
        (30.0, 35.0),
        (35.0, 35.0),
        (45.0, 40.0),
        (55.0, 55.0),
        (65.0, 75.0),
        (75.0, 90.0),
        (82.0, 100.0),
        (100.0, 100.0));

    /// <summary>三预设的只读集合，顺序即 UI 展示顺序：安静 → 平衡 → 性能。</summary>
    /// <remarks>
    /// 用 <see cref="ReadOnlyCollection{T}"/> 包装而不是直接暴露数组：数组可被调用方转回
    /// <c>FanCurvePreset[]</c> 后改写元素，把「出厂预设」变成可变全局状态。
    /// </remarks>
    public static IReadOnlyList<FanCurvePreset> All { get; } = Array.AsReadOnly(
        new[] { Quiet, Standard, Aggressive });

    /// <summary>按键取预设；键不存在（含 <c>null</c>）时返回 <c>false</c> 且 <paramref name="preset"/> 为 <c>null</c>。</summary>
    /// <param name="key">稳定键，大小写敏感（出厂键恒为小写）。</param>
    /// <param name="preset">命中的预设。</param>
    public static bool TryGet(string? key, [NotNullWhen(true)] out FanCurvePreset? preset)
    {
        // 不 trim、Ordinal 大小写敏感：Key 是我们自己的契约值（quiet/standard/aggressive），
        // 宽容匹配会让 "QUIET" / " quiet" 这类调用方笔误变成静默成功，掩盖配置错误。
        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Key, key, StringComparison.Ordinal))
            {
                preset = candidate;
                return true;
            }
        }

        preset = null;
        return false;
    }

    /// <summary>
    /// 构造并校验一个预设：结构不变量由 <see cref="FanCurve"/> 构造期保证，
    /// 这里补「占空比在机器限值内 + 点间斜率不超阈值」两项设备侧校验。
    /// </summary>
    /// <exception cref="ArgumentException">曲线未通过生产限值校验。</exception>
    private static FanCurvePreset 创建(
        string key,
        string name,
        double hysteresisC,
        params (double Temp, double Duty)[] 点)
    {
        // P2-1（审核）：点集必须以只读视图交给 FanCurve，否则调用方把 profile.Points
        // cast 回数组就能改写全局预设（实测可污染 Standard）。
        var curve = new FanCurve(Array.AsReadOnly(点.Select(p => new FanCurvePoint(p.Temp, p.Duty)).ToArray()));

        // P2-2（审核）：设备限值下限是 1 %（绝对安全下界），但本产品的曲线地板是 15 %
        // ——那是实测的转速地板上沿。两者语义不同，必须分开断言：设备能接受 5 % 不代表
        // 我们的曲线应该下发 5 %（会落在 314 rpm 地板上且增加固件夺回压力）。
        // 注意用 Any 而非 FirstOrDefault：无匹配时 FirstOrDefault 返回 default(元组)（Duty=0），
        // 会让"全部合规"的预设反而抛异常（自测踩过）。
        var belowFloor = 点.Where(p => p.Duty < MinStartupPercent).ToArray();
        if (belowFloor.Length > 0)
        {
            var first = belowFloor[0];
            throw new ArgumentException(
                $"预设「{name}」({key}) 存在低于产品地板 {MinStartupPercent:0.#} % 的点（{first.Temp:0.#} ℃ → {first.Duty:0.#} %）",
                nameof(点));
        }

        var result = curve.Validate(ProductionLimits, MaxSlopePerDegree);
        if (!result.IsValid)
        {
            throw new ArgumentException(
                $"预设「{name}」({key}) 未通过生产限值校验：{string.Join("；", result.Errors)}",
                nameof(点));
        }

        return new FanCurvePreset(key, name, curve, hysteresisC, MinStartupPercent);
    }
}
