using AOOSTAR.Domain;

namespace AOOSTAR.Adapters.SuperIO;

/// <summary>
/// 一块 SuperIO 芯片的「控制通道 → 转速通道」显式映射（per-SKU，缺省不命中）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须有这张表，而不能按编号推</b>：control 侧的 <c>Fan #1..#4</c>（index 0..3）与 tach 侧的
/// <c>Fan #2/#3</c> 是两套彼此独立的枚举，编号相同<b>不代表</b>物理上是同一个风扇。目标机实测：
/// control 有 4 路、tach 只有 2 路，编号本来就不对称。SDS §3.3 规则 4 要求「没有转速反馈就不允许手动控制」，
/// 所以开放控制的前提是<b>已经用硬件因果验证过</b>某条 control 会改变某条 tach 的转速
/// （写 PWM 看 RPM 变化），而不是「编号看起来对得上」。
/// </para>
/// <para>
/// <b>缺省不命中</b>（同 <c>CapabilityCatalog</c> 的「缺省维度 = 不命中」原则）：没有这张表、
/// 表里没有该 control、或 <see cref="Evidence"/> 为空，都等价于「这路没有转速反馈」，
/// 于是该通道不可写、<c>FR-06.fan.manual</c> 判 <c>Unsupported</c>。误开放一次无法验证的写，
/// 比少支持一台机器严重得多。
/// </para>
/// <para>
/// <b><see cref="Evidence"/> 是数据的一部分，不是注释</b>：它记录「这条映射是怎么被验证出来的」，
/// 供审计与复核。空字符串视为未验证 → 整表忽略——一张没有证据的映射表和「猜」没有区别，
/// 不能因为写进了配置文件就获得信任。
/// </para>
/// <para>
/// <b>注入点唯一</b>：本表<b>只</b>交给 <c>LhmFanControlHardwareSession</c>（桥接层），
/// 由它把 tach 序号解析成名字并填进 <c>IFanControlChannel.TachIndex/TachName</c>。
/// <c>SuperIoFanControlProvider</c> 不接收映射表——它只消费解析结果。
/// </para>
/// </remarks>
/// <param name="ChipName">LHM 硬件名（例如 <c>ITE IT8613E</c>），按此与探测到的硬件匹配。</param>
/// <param name="ControlToTach">control index → tach index。只放<b>已验证</b>的对应关系，缺失即不可写。</param>
/// <param name="Evidence">验证证据的自由文本（时间、机器、写入前后的 RPM）；空白 = 未验证 → 整表忽略。</param>
public sealed record SuperIoFanChannelMap(
    string ChipName,
    IReadOnlyDictionary<int, int> ControlToTach,
    string Evidence)
{
    /// <summary>
    /// 空映射（表里什么都没有）。<b>这是默认值</b>：桥接层未收到映射时等价于它在用 <see cref="None"/>，
    /// 所有通道 <c>TachIndex == null</c> → 不可写。与 <c>MockFanOptions.MeasuredShape()</c> 的结论一致。
    /// </summary>
    public static SuperIoFanChannelMap None { get; } = new(
        string.Empty,
        new Dictionary<int, int>(),
        string.Empty);

    /// <summary>
    /// 目标机 G-FLIP（ITE IT8613E）的映射：<b>2026-10-29 真机因果验证</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 验证方法：把某一路 Control 写到 100 %，三秒后读 RPM，随后 <c>SetDefault</c> 交还固件。
    /// 只有「写这一路 → 某一路 RPM 显著上升，另一路不动」才算通过——编号相同不构成证据。
    /// </para>
    /// <para>
    /// <b>可写通道只有 2 路</b>（<c>Control#1</c>/<c>Control#2</c>）：<c>Control#0</c>/<c>Control#3</c>
    /// 写 100 % 后两路转速均无变化，说明对应的风扇在本机型上不存在。
    /// </para>
    /// <para>
    /// <b>芯片名相同不等于接线相同</b>：本表只对 IT8613E 且接线如证据所示的主板成立。
    /// 因此桥接层命中本表后还要做结构校验（每条 tach 都真的存在 <c>SensorType.Fan</c> 传感器），
    /// 校验不过就整表忽略——见 <c>LhmFanControlHardwareSession</c>。
    /// </para>
    /// </remarks>
    public static SuperIoFanChannelMap GFliP { get; } = new(
        ChipName: "ITE IT8613E",
        ControlToTach: new Dictionary<int, int> { [1] = 1, [2] = 2 },
        Evidence: "2026-10-29 目标机实测（写 PWM 看 RPM）：Control#1 100% → Fan(idx1) 1516.85→3110.6 rpm；"
                + "Control#2 100% → Fan(idx2) 1819.41→2824.27 rpm；Control#0/#3 写后转速无变化。"
                + "SetDefault 后转速回落基线。");

    // NEX 395, BIOS 1.02. The physical CPU/SSD positions have not been verified.
    public static SuperIoFanChannelMap Nex395 { get; } = new(
        "ITE IT8613E",
        new Dictionary<int, int> { [1] = 1, [2] = 2 },
        "2026-12-24 NEX 395 A02, 55%: PWM1 883->2039 RPM (other 692->623), "
        + "PWM2 579->1616 RPM (other 694->697). Both back to firmware, 8 independent checks.");

    // Test only the primary IT8613E lane. A live tach is mandatory for takeover.
    // No secondary lane is exposed, even for RestoreAll. This is not field evidence.
    public static SuperIoFanChannelMap PrimaryTrial { get; } = new(
        "ITE IT8613E", new Dictionary<int, int> { [1] = 1 }, string.Empty);

    public bool IsTrial => ReferenceEquals(this, PrimaryTrial);

    // The chips report the same name. Select the board before matching SuperIO.
    public static IReadOnlyList<SuperIoFanChannelMap> ForModel(MachineModel model) => model switch
    {
        MachineModel.Nex395 => [Nex395],
        MachineModel.AOOSTARAmd => [GFliP],
        MachineModel.Maco or MachineModel.MacoL or MachineModel.Work or MachineModel.Gt37
            or MachineModel.Gem12 or MachineModel.Gem12PlusPro => [PrimaryTrial],
        _ => [],
    };

    /// <summary>本表是否带有验证证据。无证据的映射表不参与匹配。</summary>
    public bool IsVerified => !string.IsNullOrWhiteSpace(Evidence);

    /// <summary>
    /// 查某个 control 通道对应的 tach 通道。
    /// </summary>
    /// <returns>
    /// 命中 → <c>true</c>；表未验证、<paramref name="controlIndex"/> 不在表内 → <c>false</c>
    /// （此时 <paramref name="tachIndex"/> 为 -1，调用方<b>不得</b>使用它）。
    /// </returns>
    public bool TryGetTach(int controlIndex, out int tachIndex)
    {
        tachIndex = -1;

        // 未验证的表整表忽略：没有证据的对应关系与猜测同义（见类型 remarks）。
        if ((!IsVerified && !IsTrial) || ControlToTach is null)
        {
            return false;
        }

        // 不能直接 `return ControlToTach.TryGetValue(controlIndex, out tachIndex)`：
        // 字典在未命中时会把 out 写成 default(int) = 0，而 0 是一个**合法**的 tach 序号，
        // 调用方一旦忽略返回值就会去读第 0 路转速（正是「按编号猜」那种错）。
        if (!ControlToTach.TryGetValue(controlIndex, out var found))
        {
            return false;
        }

        tachIndex = found;
        return true;
    }

    /// <summary>
    /// 按硬件名从一组映射里挑出适用的那一张。
    /// </summary>
    /// <remarks>
    /// 只匹配<b>已验证</b>的表，且要求芯片名一致（忽略大小写，驱动版本可能改大小写/空格形态）。
    /// 未命中时 <paramref name="map"/> 为 <see cref="None"/>，调用方必须看返回值——把 <see cref="None"/>
    /// 当成「有效但空」会掩盖「这台机器根本没被验证过」这个事实。
    /// </remarks>
    /// <param name="maps">候选映射表；通常来自配置，允许为空集合。</param>
    /// <param name="hardwareName">探测到的硬件名（<c>IFanControlHardware.HardwareName</c>）。</param>
    /// <param name="map">命中的映射表；未命中为 <see cref="None"/>。</param>
    public static bool TryMatch(
        IReadOnlyList<SuperIoFanChannelMap> maps,
        string hardwareName,
        out SuperIoFanChannelMap map)
    {
        ArgumentNullException.ThrowIfNull(maps);

        foreach (var candidate in maps)
        {
            if (!candidate.IsVerified && !candidate.IsTrial)
            {
                continue;
            }

            if (string.Equals(candidate.ChipName, hardwareName, StringComparison.OrdinalIgnoreCase))
            {
                map = candidate;
                return true;
            }
        }

        map = None;
        return false;
    }
}
