namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>SMU 命令号（SDS v1.2 §18.2 / M10-1 §2.3）。<c>arg0</c> 单位 mW，是调用约定，不在代码里换算。</summary>
/// <remarks>
/// <b>每个分量有两条通道</b>：MP1（<c>0x14/0x15/0x16</c>）与 RSMU（<c>0x31/0x32/0x33</c>）。
/// provider 对同一分量<b>先发 MP1 再发 RSMU</b>，两条命令的 <c>arg0</c> 是同一个 mW 值。
/// RSMU <b>不是</b>"仅当 MP1 回 <c>UnknownCmd</c> 才用的回退"：370 三臂实测
/// （<c>docs/impl/m10-0-channel-experiment.md</c>）显示 MP1 返回 <c>Ok</c> 但固件不采纳、读回不动，
/// RSMU 才真正生效，因此 RSMU 是每次写入都发的<b>常态第二通道</b>。旧注释"仅回退一次"会让人
/// 相信"MP1 是主通道、RSMU 是异常路径"，与实测结论正好相反。
/// </remarks>
public static class SmuCommandIds
{
    /// <summary>STAPM（MP1 通道；370 实测返回 Ok 但不生效）。</summary>
    public const uint Stapm = 0x14;

    /// <summary>STAPM 的 RSMU 通道（常态第二通道，不是异常回退）。</summary>
    public const uint StapmRsmu = 0x31;

    /// <summary>PPT fast（MP1 通道）。</summary>
    public const uint PptFast = 0x15;

    /// <summary>PPT fast 的 RSMU 通道。</summary>
    public const uint PptFastRsmu = 0x32;

    /// <summary>PPT slow（MP1 通道）。</summary>
    public const uint PptSlow = 0x16;

    /// <summary>PPT slow 的 RSMU 通道。</summary>
    public const uint PptSlowRsmu = 0x33;

    /// <summary>
    /// 是否是本产品会写的六个限额命令之一（用于"实验工具不得发任意 opcode"的白名单）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要白名单</b>：<c>PowerGate raw-send</c> 是取证工具，随交付包发布。它若接受任意
    /// <c>--opcode</c>，等于把"给固件发任意命令"的能力交给了任何一个解压 zip 的人——
    /// 那已经超出"读写功耗限额"的产品边界，属于不该由本产品提供的硬件写入口。
    /// </para>
    /// <para>
    /// 白名单与常量定义放在一起，而不是写在工具里：新增分量时只有一处要改，
    /// 也不会出现"工具白名单漏了新 opcode 导致合法诊断被拒"这种漂移。
    /// </para>
    /// </remarks>
    public static bool IsLimitOpcode(uint opcode) =>
        opcode is Stapm or PptFast or PptSlow or StapmRsmu or PptFastRsmu or PptSlowRsmu;

    /// <summary>是否是 MP1 邮箱组的命令（<c>0x14/0x15/0x16</c>）。</summary>
    /// <remarks>
    /// 与 <see cref="IsLimitOpcode"/> 分开：那个回答"是不是限额命令"，这个回答"该发到哪个邮箱"。
    /// 把 <c>0x14</c> 发到 RSMU 邮箱不会被模块拒绝，但会让实验结论无法解释——
    /// 我们测的到底是哪条通道，取决于 opcode 与邮箱的对应关系。
    /// </remarks>
    public static bool IsMp1Opcode(uint opcode) => opcode is Stapm or PptFast or PptSlow;

    /// <summary>是否是 RSMU 邮箱组的命令（<c>0x31/0x32/0x33</c>）。</summary>
    public static bool IsRsmuOpcode(uint opcode) => opcode is StapmRsmu or PptFastRsmu or PptSlowRsmu;
}

/// <summary>PM table 读取结果（SDS v1.1 §18.3）。值读不到时为 <c>null</c>，绝不用 0 兜底。</summary>
/// <param name="Ok">通道是否成功完成 resolve + read。</param>
/// <param name="Version">PM table 版本（<c>ioctl_resolve_pm_table</c> 的 <c>out[0]</c>）。</param>
/// <param name="TableBase">PM table 基址（诊断用，不参与判定）。</param>
/// <param name="StapmW">STAPM（float @ 0x0）。</param>
/// <param name="FastW">PPT fast（float @ 0x8）。</param>
/// <param name="SlowW">PPT slow（float @ 0x10）。</param>
/// <param name="Detail">诊断串。</param>
public readonly record struct PmTableReadResult(
    bool Ok,
    uint Version,
    uint TableBase,
    double? StapmW,
    double? FastW,
    double? SlowW,
    string Detail);

/// <summary>
/// SMU 邮箱（SDS v1.1 §18.2）：命令装箱、PM table 读取。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么双通道写在 provider、不在本层</b>：SDS v1.2 §2.2 要求"同一分量的 MP1 与 RSMU 都发完之后
/// 才静默 + 读回 + 校验不变量"。静默与读回是 provider 的事务语义（需要写前快照、回滚、封印），
/// 邮箱只负责"发一条命令并如实回报响应码与 <c>rsp</c>"。把两条命令揉进邮箱会让两次写之间失去
/// 可观测的间隔，也无法按通道分别取证——正是 SDS 明令禁止的形态。
/// 通道事实（MP1 被吞、RSMU 生效）见 <c>docs/impl/m10-0-channel-experiment.md</c>。
/// </para>
/// <para>
/// <b>PM table 不传地址</b>：RyzenSMU.p 的 <c>ioctl_read_pm_table</c> 使用模块内部
/// <c>g_table_base</c>（由 <c>ioctl_resolve_pm_table</c> 设置），调用方只给输出长度。
/// 这一点与"看起来应该把基址传进去"的直觉相反，已在 370 的模块源码中核实。
/// </para>
/// </remarks>
public interface ISmuMailbox
{
    /// <summary>模块 blob 是否已通过大小/哈希校验（通道是否具备执行前提）。</summary>
    bool IsChannelReady { get; }

    /// <summary>通道结论（固定词表，例如 <c>ok</c> / <c>module:sha256-mismatch:...</c>）。</summary>
    string ChannelDetail { get; }

    /// <summary>读取 PM table 三个功耗上限（先 resolve 版本，再 dump 0xD54 字节）。</summary>
    PmTableReadResult ReadPowerTable();

    /// <summary>发送一条 SMU 命令。<paramref name="arg0Milliwatts"/> 原样进入 <c>in[1]</c>。</summary>
    PawnIoExecution Send(uint commandId, uint arg0Milliwatts);
}

/// <summary>基于 PawnIO 模块的 SMU 邮箱实现。</summary>
public sealed class SmuMailbox : ISmuMailbox
{
    /// <summary>PM table 字节数（Strix 家族 0x5D0008/09/0B）。</summary>
    public const int PmTableSizeBytes = 0xD54;

    /// <summary>读取 PM table 需要的 64 位单元数（0xD54 / 8 向上取整 = 427）。</summary>
    public const int PmTableCellCount = (PmTableSizeBytes + sizeof(ulong) - 1) / sizeof(ulong);

    /// <summary>STAPM 的 float 偏移。</summary>
    public const int StapmOffset = 0x0;

    /// <summary>PPT fast 的 float 偏移。</summary>
    public const int FastOffset = 0x8;

    /// <summary>PPT slow 的 float 偏移。</summary>
    public const int SlowOffset = 0x10;

    private const string ResolveFunction = "ioctl_resolve_pm_table";
    private const string UpdateFunction = "ioctl_update_pm_table";
    private const string ReadFunction = "ioctl_read_pm_table";
    private const string SendFunction = "ioctl_send_smu_command";

    private readonly IPawnIoExecutor _executor;

    /// <summary>创建邮箱。</summary>
    /// <param name="executor">执行器（测试用假件）。</param>
    /// <exception cref="ArgumentNullException">执行器为 null。</exception>
    public SmuMailbox(IPawnIoExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        _executor = executor;
    }

    /// <inheritdoc />
    public bool IsChannelReady => _executor.IsModuleLoaded;

    /// <inheritdoc />
    public string ChannelDetail => _executor.ModuleDetail;

    /// <inheritdoc />
    public PmTableReadResult ReadPowerTable()
    {
        var resolved = _executor.Execute(ResolveFunction, Array.Empty<ulong>(), outputCount: 2);
        if (resolved.Status != SmuChannelStatus.Ok || resolved.Output.Length < 2)
        {
            return new PmTableReadResult(false, 0, 0, null, null, null, "resolve:" + resolved.Status + ":" + resolved.Detail);
        }

        var version = (uint)resolved.Output[0];
        var tableBase = (uint)resolved.Output[1];

        // LHM 0.9.6 的标准顺序（RyzenSMU.UpdatePmTable → ReadPmTable，DeepWiki + LHM 源码确认）：
        // read 前必须让 SMU 自己把遥测表刷进 DRAM，否则 read 返回 NOT_READY（0x80070015，
        // 370 实测踩中）。update_pm_table 是遥测刷新（SMU 更新它自己的表），不是配置写——
        // 探针的 wroteAnything 语义（没发 send_smu_command）不受影响。
        var update = _executor.Execute(UpdateFunction, Array.Empty<ulong>(), outputCount: 0);
        if (update.Status != SmuChannelStatus.Ok)
        {
            return new PmTableReadResult(false, version, tableBase, null, null, null,
                "update:" + update.Status + ":" + update.Detail);
        }

        var read = _executor.Execute(ReadFunction, Array.Empty<ulong>(), PmTableCellCount);
        if (read.Status != SmuChannelStatus.Ok || read.Output.Length == 0)
        {
            return new PmTableReadResult(false, version, tableBase, null, null, null, "read:" + read.Status + ":" + read.Detail);
        }

        var bytes = PawnIoModuleSource.ToLittleEndianBytes(read.Output, PmTableSizeBytes);

        // 小端 float 读取：布局来自 RyzenAdj lib/api.c（docs/impl/p0r3-evidence/ryzenadj-api-excerpt.c），
        // 版本判据由 provider 负责——本层只如实回传，避免"读一个未知布局还把 NaN 当值"。
        var stapm = ReadFloat(bytes, StapmOffset);
        var fast = ReadFloat(bytes, FastOffset);
        var slow = ReadFloat(bytes, SlowOffset);

        return new PmTableReadResult(true, version, tableBase, stapm, fast, slow, "ok");
    }

    /// <inheritdoc />
    public PawnIoExecution Send(uint commandId, uint arg0Milliwatts)
    {
        if (commandId > 0xFF)
        {
            // 模块自己也有这条守卫（in[0] & ~0xFF != 0 → STATUS_NOT_SUPPORTED），这里提前挡住，
            // 免得把一个必然失败的调用算进写预算。
            return PawnIoExecution.Fail(SmuChannelStatus.Failed, "cmd-id-out-of-range");
        }

        var input = new ulong[7];
        input[0] = commandId;
        input[1] = arg0Milliwatts;

        return _executor.Execute(SendFunction, input, outputCount: 6);
    }

    private static double? ReadFloat(byte[] bytes, int offset)
    {
        if (offset < 0 || offset + sizeof(float) > bytes.Length)
        {
            return null;
        }

        var value = BitConverter.ToSingle(bytes, offset);
        return double.IsFinite(value) ? value : null;
    }
}
