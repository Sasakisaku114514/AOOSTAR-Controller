namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>
/// <c>raw-send</c> 的准入判定：写闸、值域、通道与 opcode 匹配，三者缺一不可。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把这些规则抽出来</b>：它们原来是 <c>PowerGate.Program</c> 里散落的 if。
/// 工具随交付包发布，而"闸有没有真的挡住""值域有没有真的拦住"只能靠用例证明——
/// 判定留在 main 里的内联分支中，把整段删掉也没有任何东西会变红（2026-11-04 审核实测：
/// 删掉闸调用后全部用例仍绿）。抽成纯函数后，每条规则都能被独立钉死。
/// </para>
/// <para>
/// <b>为什么值域比产品硬夹还严</b>：<c>raw-send</c> 是取证工具，用途是复现"某个额度写下去会怎样"。
/// 它有能力发出产品永远不该发的值（0 mW、负数转 uint 后的 4.29e6 mW），而这类值在 395 上
/// 完全测不出后果、在 370 上却是真实的硬件写入。工具的能力边界不得超过产品的值域边界。
/// </para>
/// <para>
/// <b>为什么 opcode 要与通道匹配</b>：MP1 与 RSMU 是两组独立邮箱。把 <c>0x14</c>（MP1 的 STAPM）
/// 发到 RSMU 邮箱既无意义，也会让"这次实验到底测了哪条通道"变得不可解释——而实验结论正是全部价值所在。
/// </para>
/// </remarks>
public static class RawSendPolicy
{
    /// <summary>允许写入的最小值（mW）。等于产品硬夹下界 15 W。</summary>
    /// <remarks>
    /// 单位是 mW：SMU 的 <c>arg0</c> 用 mW。之所以不换算成 W，是因为工具输出要与
    /// <c>--verify</c> 读回的 mW 对照，两处换单位迟早错一处。
    /// </remarks>
    public const int MinMilliwatts = 15_000;

    /// <summary>允许写入的最大值（mW）。等于产品硬夹上界 70 W。</summary>
    public const int MaxMilliwatts = 70_000;

    /// <summary>判定结果。<see cref="Detail"/> 在拒绝时是机器可读的理由码。</summary>
    /// <param name="Allowed">是否放行。</param>
    /// <param name="Detail">放行时为 <c>ok</c>，拒绝时为理由码（可直接进 JSON）。</param>
    public readonly record struct Decision(bool Allowed, string Detail)
    {
        /// <summary>放行。</summary>
        public static Decision Ok { get; } = new(true, "ok");
    }

    /// <summary>
    /// 判定一次 <c>raw-send</c> 是否可以发出。
    /// </summary>
    /// <param name="gateAllowed">写闸是否放行（<c>SmuWriteGate.Evaluate().Allowed</c>）。</param>
    /// <param name="gateDetail">写闸的理由串（进拒绝理由，便于现场判断是哪道闸）。</param>
    /// <param name="channel">目标通道：<c>mp1</c> / <c>rsmu</c> / <c>both</c>。</param>
    /// <param name="mp1Opcode">将要发往 MP1 邮箱的 opcode。</param>
    /// <param name="rsmuOpcode">将要发往 RSMU 邮箱的 opcode。</param>
    /// <param name="milliwatts">写入值（mW）。</param>
    /// <returns>判定结果；拒绝时 <see cref="Decision.Detail"/> 说明理由。</returns>
    public static Decision Check(
        bool gateAllowed,
        string gateDetail,
        string channel,
        uint mp1Opcode,
        uint rsmuOpcode,
        int milliwatts)
    {
        // 顺序固定：先闸、再值域、最后通道匹配。先闸是因为它最"硬"——
        // 未授权的机器上不该因为参数写错而得到"参数错误"（那会让人以为闸是通的）。
        if (!gateAllowed)
        {
            return new Decision(false, "gate-denied:" + gateDetail);
        }

        if (milliwatts < MinMilliwatts || milliwatts > MaxMilliwatts)
        {
            return new Decision(
                false,
                "milliwatts-out-of-range:" + milliwatts.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "(allowed " + MinMilliwatts + "-" + MaxMilliwatts + ")");
        }

        return channel switch
        {
            "mp1" => SmuCommandIds.IsMp1Opcode(mp1Opcode)
                ? Decision.Ok
                : new Decision(false, "opcode-not-mp1:0x" + mp1Opcode.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),

            "rsmu" => SmuCommandIds.IsRsmuOpcode(rsmuOpcode)
                ? Decision.Ok
                : new Decision(false, "opcode-not-rsmu:0x" + rsmuOpcode.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),

            // both 要求两条 opcode 各自属于自己的邮箱组。--opcode 单值模式因此不能配 both：
            // 同一个 opcode 不可能既属 MP1 又属 RSMU，那种组合是"我以为在双写、其实发了两条一样的命令"。
            "both" => SmuCommandIds.IsMp1Opcode(mp1Opcode) && SmuCommandIds.IsRsmuOpcode(rsmuOpcode)
                ? Decision.Ok
                : new Decision(
                    false,
                    "opcode-channel-pair-invalid:mp1=0x" + mp1Opcode.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)
                    + ";rsmu=0x" + rsmuOpcode.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)),

            _ => new Decision(false, "channel-invalid:" + channel),
        };
    }
}
