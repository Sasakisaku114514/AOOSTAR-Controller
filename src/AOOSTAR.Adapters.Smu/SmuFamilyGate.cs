using System.Security;
using AOOSTAR.Domain;
using System.Runtime.Intrinsics.X86;
using Microsoft.Win32;

namespace AOOSTAR.Adapters.Smu;

/// <summary>CPU 身份（CPUID 叶子 0/1 的规范化结果）。</summary>
/// <param name="Vendor">厂商串（期望 <c>AuthenticAMD</c>）。</param>
/// <param name="Family">规范化 family（含扩展 family）。</param>
/// <param name="Model">规范化 model（含扩展 model）。</param>
public readonly record struct SmuCpuIdentity(string Vendor, uint Family, uint Model)
{
    /// <summary>读不到 CPUID 时的保守值：family/model 均为 0，任何白名单都不会命中。</summary>
    public static SmuCpuIdentity Unknown { get; } = new(string.Empty, 0, 0);
}

/// <summary>型号闸结论。<see cref="Detail"/> 进审计，使用固定词表 + 数值。</summary>
/// <param name="Allowed">是否命中白名单。</param>
/// <param name="Detail">判定依据。</param>
public readonly record struct SmuFamilyVerdict(bool Allowed, string Detail)
{
    // Populated only from live hardware, never the user's selected profile.
    public MachineModel FanModel { get; init; }
}

/// <summary>
/// 型号闸（SDS v1.1 §18.4 G2）：CPUID family/model + 注册表 <c>SystemProductName</c> 双源白名单。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须双源</b>：只信 CPUID 会把所有 Strix Point 机器都放行（同一 family/model 覆盖
/// 多个 OEM 的功耗墙设计），只信 SMBIOS 又可能被改（部分机器 <c>BaseBoard Product</c> 为空，
/// 计划 v0.4 F10 实测可靠源是注册表 <c>SystemProductName</c>）。两源<b>同时</b>命中才放行。
/// </para>
/// <para>
/// <b>未知一律拒写（不猜）</b>：白名单是"我方为这台机器的散热与保修负责"的凭据。
/// 未知型号写到 65 W 的代价远高于"功耗页只读"。
/// </para>
/// <para>
/// <b>为什么允许注入 CPUID/注册表读取</b>：A 类用例必须在无驱动、无真机的 CI 上验证
/// "未知 family/model 拒写"；把读取做成委托，测试才能构造 0x23/0x74 这类 model 负例。
/// </para>
/// </remarks>
public sealed class SmuFamilyGate
{
    /// <summary>
    /// 白名单 family：Zen 5 移动端（Strix Point）= <b>0x1A</b>。
    /// 依据：370 实测注册表 <c>Identifier = "AMD64 Family 26 Model 36"</c>（2026-10-31，
    /// G2 取证 tools/p0r3_g2_g35b.ps1），Family 26 即 0x1A——Zen 5 的 CPUID family；
    /// 计划 v0.4 写的 0x19 是 Zen 4（family 25）的笔误，model 0x24 与实测一致。
    /// </summary>
    public const uint StrixPointFamily = 0x1A;

    /// <summary>白名单 model：Strix Point。</summary>
    public const uint StrixPointModel = 0x24;

    /// <summary>白名单机型串（370 实测注册表 <c>SystemProductName</c>）。</summary>
    public const string StrixPointProduct = "G-FLIP";
    public const string MeasuredBiosVersion = "1.28";

    /// <summary>
    /// 一个受支持的 CPU 家族档：family/model 必须精确命中；机型串与 BIOS 为可选约束
    /// （<c>null</c> = 不限制，靠写后读回校验兜底）。
    /// </summary>
    /// <param name="Family">CPUID family（AMD 规范展开后的值）。</param>
    /// <param name="Model">CPUID model（同上）。</param>
    /// <param name="ProductToken">要求 <c>SystemProductName</c> 包含的机型串；<c>null</c> = 不限。</param>
    /// <param name="ExpectedBios">要求的 BIOS 版本；<c>null</c> = 不限。</param>
    /// <param name="Name">日志/审计用的可读名字。</param>
    public sealed record SmuFamilyProfile(
        uint Family,
        uint Model,
        string? ProductToken,
        string? ExpectedBios,
        string Name);

    /// <summary>
    /// 受支持家族表（2026-11-25 起支持 Zen4 APU）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么 Zen4 能直接复用 370 的命令号</b>：SMU 功耗墙三件套的消息号按 family 分派，
    /// 而 Phoenix / Hawk Point / Rembrandt / Cezanne / Strix Point 在 RyzenAdj 的
    /// <c>lib/api.c</c> 里属于同一个 case 组，统一使用
    /// <c>set_stapm_limit=0x14</c>、<c>set_fast_limit=0x15</c>、<c>set_slow_limit=0x16</c>
    /// （STAPM 失败时回退 PSMU <c>0x31</c>）。所以这里的差异不是"换命令集"，而是"换白名单"。
    /// 本产品的双通道（MP1 + RSMU）在 <see cref="PawnIo.SmuCommandIds"/> 里，与之一致。
    /// </para>
    /// <para>
    /// <b>为什么 Zen4 档不约束机型串与 BIOS</b>：370 档的"G-FLIP + 1.28"是**该组合已实测**的凭据，
    /// Zen4 尚未逐台实测，硬造一个机型串/BIOS 值等于编造证据。这里的放行由
    /// provider 的"写后读回 + 不一致回滚 + 封印"兜底：命令号不被采纳时读回对不上，写入会被判失败并降级只读。
    /// </para>
    /// </remarks>
    public static IReadOnlyList<SmuFamilyProfile> Profiles { get; } =
    [
        new(0x1A, 0x70, "NEX", "1.02", "Strix Halo"),
        new(StrixPointFamily, StrixPointModel, StrixPointProduct, MeasuredBiosVersion, "Strix Point"),
        // Phoenix（7040 系，model 0x74）与 Hawk Point / Hawk Point refresh（8040/260 系，model 0x75）。
        // 2026-11-25 在 204（Ryzen 9 PRO 8945HS）实测 CPUID = 0x19/0x75——按资料推的 0x74 不命中，
        // 说明"Zen4 只有一个 model"是错的，必须按实测值逐个登记。
        new(0x19, 0x74, null, null, "Phoenix"),
        new(0x19, 0x75, null, null, "Hawk Point"),
        new(0x19, 0x44, null, null, "Rembrandt"),
    ];

    private const string BiosKeyPath = @"HARDWARE\DESCRIPTION\System\BIOS";
    private const string ProductValueName = "SystemProductName";
    private const string CpuKeyPath = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

    private readonly Func<SmuCpuIdentity> _readCpu;
    private readonly Func<string?> _readProduct;
    private readonly Func<string?>? _readBios;
    private readonly string? _expectedBios;
    private readonly Func<string?> _readName = ReadProcessorName;

    /// <summary>生产实现：CPUID + 注册表，并要求已实测 BIOS。</summary>
    public SmuFamilyGate()
        : this(ReadCpuIdentity, ReadSystemProductName, ReadBiosVersion, MeasuredBiosVersion)
    {
    }

    public SmuFamilyGate(Func<SmuCpuIdentity> readCpu, Func<string?> readProduct)
    {
        ArgumentNullException.ThrowIfNull(readCpu);
        ArgumentNullException.ThrowIfNull(readProduct);
        _readCpu = readCpu;
        _readProduct = readProduct;
    }

    public SmuFamilyGate(
        Func<SmuCpuIdentity> readCpu,
        Func<string?> readProduct,
        Func<string?> readBios,
        string expectedBios,
        Func<string?>? readName = null)
    {
        ArgumentNullException.ThrowIfNull(readCpu);
        ArgumentNullException.ThrowIfNull(readProduct);
        ArgumentNullException.ThrowIfNull(readBios);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedBios);
        _readCpu = readCpu;
        _readProduct = readProduct;
        _readBios = readBios;
        _expectedBios = expectedBios.Trim();
        _readName = readName ?? ReadProcessorName;
    }

    /// <summary>执行型号判定。<b>任何读取失败都收敛为拒绝</b>。</summary>
    public SmuFamilyVerdict Evaluate()
    {
        SmuCpuIdentity cpu;
        try
        {
            cpu = _readCpu();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            return new SmuFamilyVerdict(false, "cpuid-unavailable:" + ex.GetType().Name);
        }

        string? product;
        try
        {
            product = _readProduct();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return new SmuFamilyVerdict(false, "registry-unavailable:" + ex.GetType().Name);
        }

        if (!string.Equals(cpu.Vendor, "AuthenticAMD", StringComparison.Ordinal))
        {
            return new SmuFamilyVerdict(false, "cpu-vendor:" + (cpu.Vendor.Length == 0 ? "unknown" : cpu.Vendor));
        }

        SmuFamilyProfile? matched = null;
        foreach (var profile in Profiles)
        {
            if (cpu.Family == profile.Family && cpu.Model == profile.Model)
            {
                matched = profile;
                break;
            }
        }

        if (matched is null)
        {
            return new SmuFamilyVerdict(
                false,
                "cpu-model:0x" + cpu.Family.ToString("X", System.Globalization.CultureInfo.InvariantCulture)
                + "/0x" + cpu.Model.ToString("X", System.Globalization.CultureInfo.InvariantCulture));
        }

        // 机型串只在 profile 显式要求时校验（目前仅 Strix 档——那是已实测组合的凭据）。
        var board = FieldMachines.Product(product);
        if (board != MachineModel.Auto)
        {
            try
            {
                var cpuName = _readName();
                if (!FieldMachines.Matches(board, cpu.Family, cpu.Model, cpuName) ||
                    !AOOSTAR.Domain.Power.PowerDefaults.TryResolve(product, _readBios?.Invoke(),
                        cpu.Family, cpu.Model, cpuName, out _))
                    return new(false, "sample:identity-unmatched");
                return new SmuFamilyVerdict(true, $"ok:0x{cpu.Family:X}/0x{cpu.Model:X}/{board}")
                    { FanModel = board };
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return new(false, "sample:identity-unavailable");
            }
        }

        if (matched.ProductToken is { Length: > 0 } productToken)
        {
            if (string.IsNullOrWhiteSpace(product)
                || !product.Contains(productToken, StringComparison.OrdinalIgnoreCase))
            {
                return new SmuFamilyVerdict(false, "product:unmatched");
            }
        }

        // BIOS 同理：只有要求了 BIOS 的档位才校验，且构造期传入的 _expectedBios 优先。
        if (matched.Model != 0x70 && string.Equals(product?.Trim(), "NEX", StringComparison.OrdinalIgnoreCase))
            return new SmuFamilyVerdict(false, "nex:identity-unmatched");

        if (matched.Model == 0x70)
        {
            try
            {
                if (!AOOSTAR.Domain.Power.PowerDefaults.TryResolve(product, _readBios?.Invoke(),
                    cpu.Family, cpu.Model, _readName(), out var defaults) || !defaults.IsNex395)
                    return new SmuFamilyVerdict(false, "nex:identity-unmatched");
                return new SmuFamilyVerdict(true, "ok:0x1A/0x70/NEX") { FanModel = MachineModel.Nex395 };
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return new SmuFamilyVerdict(false, "nex:identity-unavailable");
            }
        }

        var wantedBios = _expectedBios ?? matched.ExpectedBios;
        if (matched.ExpectedBios is not null && _readBios is not null)
        {
            string? bios;
            try
            {
                bios = _readBios();
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return new SmuFamilyVerdict(false, "bios-unavailable:" + ex.GetType().Name);
            }

            if (!string.Equals(bios?.Trim(), wantedBios, StringComparison.OrdinalIgnoreCase))
            {
                return new SmuFamilyVerdict(false, "bios:unmatched");
            }
        }

        // 保持旧格式（ok:0x1A/0x24/G-FLIP）以免破坏审计断言的既有约定；
        // 无机型串约束的档位（Zen4）追加族名，方便事后从审计里看出是哪一代放行的。
        return new SmuFamilyVerdict(
            true,
            matched.ProductToken is null
                ? $"ok:0x{cpu.Family:X}/0x{cpu.Model:X}:{matched.Name}"
                : $"ok:0x{cpu.Family:X}/0x{cpu.Model:X}/{matched.ProductToken}")
        {
            FanModel = string.Equals(product?.Trim(), StrixPointProduct, StringComparison.OrdinalIgnoreCase)
                ? MachineModel.AOOSTARAmd : MachineModel.Auto,
        };
    }

    /// <summary>
    /// 读 CPUID 叶子 0/1。非 x86 或 CPUID 不可用时返回 <see cref="SmuCpuIdentity.Unknown"/>。
    /// </summary>
    /// <remarks>
    /// 厂商串按 EBX→EDX→ECX 的字节序拼接（CPUID 的寄存器序，不是 EDX→ECX→EBX）。
    /// family/model 按 AMD 规范展开：base family = 0xF 时加扩展 family；
    /// 同一条件下 model = base model + (扩展 model &lt;&lt; 4)。
    /// </remarks>
    public static SmuCpuIdentity ReadCpuIdentity()
    {
        if (!X86Base.IsSupported)
        {
            return SmuCpuIdentity.Unknown;
        }

        var leaf0 = X86Base.CpuId(0, 0);
        var vendorBytes = new byte[12];
        BitConverter.TryWriteBytes(vendorBytes.AsSpan(0, 4), leaf0.Ebx);
        BitConverter.TryWriteBytes(vendorBytes.AsSpan(4, 4), leaf0.Edx);
        BitConverter.TryWriteBytes(vendorBytes.AsSpan(8, 4), leaf0.Ecx);
        var vendor = System.Text.Encoding.ASCII.GetString(vendorBytes).TrimEnd('\0');

        var leaf1 = X86Base.CpuId(1, 0);
        var eax = (uint)leaf1.Eax;

        var baseFamily = (eax >> 8) & 0xF;
        var extFamily = (eax >> 20) & 0xFF;
        var family = baseFamily == 0xF ? baseFamily + extFamily : baseFamily;

        var baseModel = (eax >> 4) & 0xF;
        var extModel = (eax >> 16) & 0xF;
        var model = baseFamily == 0xF ? baseModel + (extModel << 4) : baseModel;

        return new SmuCpuIdentity(vendor, family, model);
    }

    /// <summary>读注册表 <c>HARDWARE\DESCRIPTION\System\BIOS\SystemProductName</c>。</summary>
    public static string? ReadSystemProductName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(BiosKeyPath, writable: false);
        return key?.GetValue(ProductValueName) as string;
    }

    /// <summary>读注册表 <c>CentralProcessor\0\ProcessorNameString</c>（如 "AMD Ryzen 7 7735U with Radeon Graphics"）。</summary>
    /// <remarks>
    /// 2026-12-03：7735U 与 6850H 同 CPUID（0x19/0x44），只能靠型号串区分。
    /// 服务进程（LocalSystem/session 0）对该键只读无障碍；读不到返回 <c>null</c>，调用方必须 fail-closed。
    /// </remarks>
    public static string? ReadProcessorName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(CpuKeyPath, writable: false);
        return (key?.GetValue("ProcessorNameString") as string)?.Trim();
    }

    /// <summary>读注册表 BIOS 版本（<c>PowerDefaults</c> 的 BIOS 白名单匹配用）。</summary>
    public static string? ReadBiosVersion()
    {
        using var key = Registry.LocalMachine.OpenSubKey(BiosKeyPath, writable: false);
        return key?.GetValue("BIOSVersion") as string;
    }
}
