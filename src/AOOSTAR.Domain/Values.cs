namespace AOOSTAR.Domain;

/// <summary>
/// 传感器规范标识，例如 <c>cpu.temperature.package</c>。用规范名而非显示名做键，
/// 显示名随语言/主题变化，不能进契约。
/// </summary>
public readonly record struct SensorId(string Canonical)
{
    /// <inheritdoc />
    public override string ToString() => Canonical;
}

/// <summary>
/// 单次读数。<see cref="Value"/> 为 <c>null</c> 表示「无值」，
/// <b>任何路径都不得把它折成 0</b>（SDS §3.5）。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Hardware"/> 是产出这条读数的硬件显示名（LHM <c>IHardware.Name</c>），
/// 用来把读数归因到具体那块 CPU/显卡/硬盘——多卡机器上「谁的 55 °C」只能靠它回答。
/// </para>
/// <para>
/// <b>它必须是必填位置参数，不能做成可选 <c>init</c> 属性</b>：可选属性在任何新增构造点都会
/// 静默取到 <c>null</c>，归因链断掉而编译器一声不吭（SDS §2.1）。放最后是为了让既有 7 个参数
/// 的顺序保持不变，改造点只需要追加一个实参。
/// </para>
/// <para>
/// 传播规则：采样失败折叠出的陈旧帧继承原读数（硬件不会因为这一拍读失败就不在机箱里），
/// Mock/故障注入没有真实硬件，传 <c>null</c>。
/// </para>
/// </remarks>
public sealed record SensorReading(
    SensorId Id,
    SensorKind Kind,
    double? Value,
    string Unit,
    DateTimeOffset Timestamp,
    CapabilityState State,
    ErrorCode Error,
    string? Hardware)
{
    /// <summary>是否带有实际数值。</summary>
    public bool HasValue => Value.HasValue;
}

/// <summary>能力目录中的一条记录（对应 <c>capability.json</c> 的一项）。</summary>
public sealed record CapabilityEntry(
    string FeatureId,
    CapabilityState State,
    CapabilityLevel Level,
    string Reason,
    string Detection,
    string GateReportId);

/// <summary>
/// 校验结果。允许「多条错误」而不是仅一条，构造失败时要把全部问题一次报给用户。
/// </summary>
public sealed record ValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    /// <summary>通过。</summary>
    public static ValidationResult Ok { get; } = new(true, Array.Empty<string>());

    /// <summary>失败，携带全部错误项。</summary>
    public static ValidationResult Fail(params string[] errors) => new(false, errors);
}
