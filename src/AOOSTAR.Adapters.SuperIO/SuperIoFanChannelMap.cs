using AOOSTAR.Domain;

namespace AOOSTAR.Adapters.SuperIO;

/// <summary>按主板映射 PWM 和转速反馈。两者编号独立，接管前必须核对芯片和实际反馈。</summary>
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

    // G-FLIP 上只有两路 PWM 有对应的实测转速响应。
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
    public static IReadOnlyList<SuperIoFanChannelMap> ForModel(MachineModel model, bool primaryOnly = false) => model switch
    {
        MachineModel.Nex395 => [Nex395],
        MachineModel.AOOSTARAmd or MachineModel.Nex395S when primaryOnly => [PrimaryTrial],
        MachineModel.AOOSTARAmd => [GFliP],
        MachineModel.Maco or MachineModel.MacoL or MachineModel.Work or MachineModel.Gt37
            or MachineModel.Gem12 or MachineModel.Gem12Pro or MachineModel.Gem12PlusPro or MachineModel.Gem10
            or MachineModel.Gem12Max or MachineModel.Gem12Plus or MachineModel.Gem12ProMax => [PrimaryTrial],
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
