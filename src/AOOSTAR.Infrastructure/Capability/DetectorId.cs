namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// 探测器 ID（SDS §4.5 规则 0）。<c>capability.json</c> 的 <c>detection</c> 字段只能写这些枚举名，
/// <b>不得写自然语言</b>——自然语言无法执行，也就无法复核。
/// </summary>
/// <remarks>
/// 数值只在进程内使用，不进 JSON 契约（JSON 里始终是名字），因此可以按需重排；
/// 但为了让审计日志可读，保持与 SDS 列出的顺序一致。
/// </remarks>
public enum DetectorId
{
    /// <summary>风扇转速传感器存在（<c>FR-06.fan.read</c> 的 G0 前提）。</summary>
    TachSensorPresent = 0,

    /// <summary>风扇控制模式可切到软件模式。</summary>
    ControlModeSoftware = 1,

    /// <summary>tach 与 control 通道已建立映射（P0-R1 的产物）。</summary>
    TachMappedToControl = 2,

    /// <summary>关键温度可读（<c>cpu.temperature.package</c>）。</summary>
    CriticalTempsReadable = 3,

    /// <summary>SMU mailbox 可写。</summary>
    SmuMailboxWritable = 4,

    /// <summary>SMU 写入后读回稳定（P0-R3 的产物）。</summary>
    SmuReadbackStable = 5,

    /// <summary>ADL 温度传感器可用。</summary>
    AdlTempSensor = 6,

    /// <summary>D3DKMT 可读到 GPU 负载。</summary>
    D3dkmtLoadAvailable = 7,

    /// <summary>
    /// 全开 provider 后验 SuperIO 型号匹配配置声明（M5 新增，SDS §5.5 #66/#71）。
    /// <c>FR-07.fan.fallback</c> 的 detection：SetDefault（交还固件）要求弱于手动写——
    /// 不需要 tach 映射，只需 SuperIO 存在且型号可读；不得与 FR-06 的
    /// <see cref="TachMappedToControl"/> 共用 gate，否则 FR-06 降级时 FR-07 被误关。
    /// </summary>
    SuperIOPresent = 8,

    /// <summary>CPUID 与 SystemProductName 同时命中已实测 CPU/SMU 型号；换 CPU 后不得继承旧写权限。</summary>
    SmuFamilyGate = 9,
}

/// <summary>探测器 ID 的严格解析（区别于 <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/>）。</summary>
public static class DetectorIds
{
    /// <summary>
    /// 严格按枚举名解析：<b>大小写敏感</b>，且拒绝数字串。
    /// </summary>
    /// <remarks>
    /// <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> 会把 <c>"1"</c> 解析成
    /// <c>ControlModeSoftware</c>。配置里出现数字 ID 说明生成端写错了，
    /// 静默接受会让「未知 ID 必须 Unsupported」的规则出现绕过口。
    /// </remarks>
    public static bool TryParse(string? text, out DetectorId id)
    {
        id = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!char.IsAsciiLetter(text[0]))
        {
            return false;
        }

        return Enum.TryParse(text, ignoreCase: false, out id) && Enum.IsDefined(id);
    }
}
