using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;
using Microsoft.Win32;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 安装器写下的机型档案（HKLM\SOFTWARE\AOOSTARController 的 MachineModel / CpuModel）。
/// </summary>
/// <remarks>
/// <b>为什么是一个 record 而不是两个参数</b>：设置页要把它整份交给
/// <see cref="MachineProfileResolver.Resolve"/>——机型与 CPU 是同一次安装动作写下的两个事实，
/// 拆开传参会让"读注册表"这件事出现两半失败态。
/// </remarks>
/// <param name="Model">安装器选择的机型意愿（缺省 = 未写）。</param>
/// <param name="CpuToken">安装器选择的 CPU token（空串 = 未写）。</param>
public readonly record struct InstallerMachineProfile(MachineModel Model, string CpuToken)
{
    /// <summary>缺省值（= 安装器没记任何东西）：自动 + 空 CPU。</summary>
    public static InstallerMachineProfile Empty => new(MachineModel.Auto, string.Empty);
}

/// <summary>
/// 读取安装器写下的机型档案（M14，SDS v1.0 §6.1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么读 HKLM 而不是偏好文件</b>：安装器跑在管理员上下文里，写用户偏好文件时还不知道
/// 是哪个用户；HKLM 是两方约定好的交接点，与安装器写值的路径同源（注册表键名与 token 形态
/// 两边一致，改一边必须改两边）。
/// </para>
/// <para>
/// <b>读不到 ≠ 出错</b>：便携版、旧版本安装包、非本机安装都会让键不存在——那语义上就是
/// "安装器没记"，回缺省即可，只记一条 UiLog 供排障，不向调用方抛。
/// </para>
/// </remarks>
public static class InstallerMachineProfileReader
{
    /// <summary>安装器写机型档案的注册表键。</summary>
    private const string KeyPath = @"SOFTWARE\AOOSTARController";

    /// <summary>机型值名（与安装脚本第 [49] 步写值同名）。</summary>
    private const string ModelValueName = "MachineModel";

    /// <summary>CPU 值名（与安装脚本第 [49] 步写值同名）。</summary>
    private const string CpuValueName = "CpuModel";

    /// <summary>
    /// 读 HKLM\SOFTWARE\AOOSTARController 的 MachineModel / CpuModel。
    /// </summary>
    /// <returns>
    /// 安装器档案；键不存在、读不到值、取值无法识别或任何异常一律回
    /// (<see cref="MachineModel.Auto"/>, "")（= 安装器没记，语义等同缺省）。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>旧 token hx370 的迁移与偏好读侧同一条规则</b>（SDS §2）：注册表里的 MachineModel=hx370
    /// 是 M14 的旧写法，M14.1 起 HX370 只是 G-FLIP-AMD 机型下的一颗 CPU——读出来折成
    /// (G-FLIP-AMD, cpu 为空 ? hx370 : cpu)，注册表旧值不改写。迁移与成对校验
    /// （CPU 不在机型清单 → 清空）统一经 <see cref="MachineModelMigration.Normalize"/>，
    /// 与偏好文件读侧共用同一份判据：两边各写一份，装机记录与软件内显示迟早说岔。
    /// </para>
    /// </remarks>
    public static InstallerMachineProfile Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: false);
            if (key is null)
            {
                // 键不存在是常态（便携版 / 旧安装包 / 没装过）：不记日志，避免每次启动制造噪音。
                return InstallerMachineProfile.Empty;
            }

            var modelToken = key.GetValue(ModelValueName) as string;
            var cpuToken = key.GetValue(CpuValueName) as string;

            // 未知 token 一律落 Auto（= 没写）：安装器只可能写白名单内的 token（含旧值 hx370），
            // 之外的值是手改的——按"没写"处理，不猜型号。
            var rawModel = MachineModelTokens.FromToken(modelToken);

            if (modelToken is not null && rawModel == MachineModel.Auto
                && !string.Equals(modelToken.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                UiLog.Write("ui.prefs", "安装器机型取值无法识别，按自动处理"); // i18n:ignore 诊断日志
            }

            var (model, cpu) = MachineModelMigration.Normalize(rawModel, cpuToken);

            return new InstallerMachineProfile(model, cpu);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // HKLM 读不到（权限收紧/注册表虚拟化）不该挡住设置页：按"安装器没记"走。
            UiLog.Write("ui.prefs", "安装器机型档案读取失败，按缺省处理：" + ex.GetType().Name); // i18n:ignore 诊断日志
            return InstallerMachineProfile.Empty;
        }
    }
}
