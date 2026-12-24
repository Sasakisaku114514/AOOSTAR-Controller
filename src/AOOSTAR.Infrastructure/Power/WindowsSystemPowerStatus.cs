using System.Runtime.InteropServices;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Infrastructure.Power;

/// <summary>
/// <see cref="ISystemPowerStatus"/> 的 Win32 实现（SDS §8.4 AC/DC 门）。
/// </summary>
/// <remarks>
/// <para>
/// <b>保留原始三值</b>：<c>ACLineStatus</c> 的 1/0/255 直接透传，不折叠成 <c>bool</c>。
/// 255（未知）在 <c>PowerLimitService</c> 里按 DC 处理（fail-closed）：在电池上写 AC 档位
/// 等于把续航交给一个没标定过的假设。
/// </para>
/// <para>
/// <b>失败即 255</b>：内核查询失败、结构体版本不匹配都不抛异常——AC/DC 门必须永远能给出结论，
/// 而不是让一次查询失败把整条功耗路径炸掉。
/// </para>
/// </remarks>
public sealed class WindowsSystemPowerStatus : ISystemPowerStatus
{
    /// <summary>读取失败/未知时返回的值（与 Win32 的 <c>ACLINE_STATUS</c> 未知值一致）。</summary>
    public const int Unknown = 255;

    /// <inheritdoc />
    public int AcLineStatus
    {
        get
        {
            if (!GetSystemPowerStatus(out var status))
            {
                return Unknown;
            }

            return status.AcLineStatus;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }
}
