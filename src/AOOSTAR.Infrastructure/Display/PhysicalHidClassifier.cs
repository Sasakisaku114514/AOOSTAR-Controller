namespace AOOSTAR.Infrastructure.Display;

/// <summary>触控设备路径的分类结果（SDS §5.7 #78.2）。</summary>
public enum TouchPathKind
{
    /// <summary>既不是物理 HID，也不是已知的虚拟前缀——<b>按不绑处理</b>（正向白名单的必然结果）。</summary>
    Unknown = 0,

    /// <summary>物理 HID 触控（<c>\\?\HID#…&amp;ColNN#…</c>）。</summary>
    PhysicalHid = 1,

    /// <summary>虚拟/远程注入的数字化仪（<c>\??\…</c>）。</summary>
    VirtualOrRemote = 2,
}

/// <summary>
/// 物理 HID vs 虚拟/远程数字化仪分类（SDS §5.7 #78.2）：<b>纯函数、正向白名单</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须分类</b>：一次绑定"全部 TOUCH"会劫持远程注入的数字化仪。370 实测两个 TOUCH 设备里
/// 一个是 <c>\??\VIRTUAL_DIGITIZER</c>——绑上它之后，用户远程操作时手指位置与光标错位，
/// 而且这种错位只在远程时才出现，本机测试永远复现不了。
/// </para>
/// <para>
/// <b>为什么是白名单而不是黑名单</b>：虚拟/远程形态会随系统版本增加（IddCx、RDP 注入、Miracast 触控……）。
/// 黑名单意味着"没被列举到的新形态默认参与绑定"，而默认参与绑定的代价是把用户的触控改坏；
/// 白名单的代价只是"某个新型号物理屏默认不绑"，用户可以在设置页逐设备勾选（#78.3）。
/// 两种代价不对称，所以选白名单。
/// </para>
/// <para>
/// <b>判据只有前缀，不上 SetupAPI</b>：前缀判定在 370 上对两个真实设备都命中，
/// 而 SetupAPI 会引入设备枚举的开销与更多失败面（无权限、设备正在移除）。
/// <b>也不看 <c>POINTER_DEVICE_INFO</c> 的父设备字段</b>——该结构没有这个字段（#78.2 原文）。
/// </para>
/// </remarks>
public static class PhysicalHidClassifier
{
    /// <summary>物理 HID 的路径前缀（设备接口路径的"文件系统"形态）。</summary>
    public const string HidPrefix = @"\\?\HID#";

    /// <summary>虚拟/远程设备的路径前缀（NT 对象管理器形态）。</summary>
    public const string VirtualPrefix = @"\??\";

    /// <summary>
    /// 集合标识：<c>&amp;Col01</c>。多集合 HID 设备的每个集合各是一条 TOUCH 记录，
    /// 只有带集合号的那条才是"某一组触点"，没有集合号的整设备路径不该被当成单点触控来绑。
    /// </summary>
    public const string CollectionMarker = "&Col";

    /// <summary>该路径是否物理 HID 触控（前缀命中 ∧ 含集合标识）。</summary>
    public static bool IsPhysicalHid(string? devicePath) => Classify(devicePath) == TouchPathKind.PhysicalHid;

    /// <summary>该路径是否虚拟/远程注入设备。</summary>
    public static bool IsVirtualOrRemote(string? devicePath) => Classify(devicePath) == TouchPathKind.VirtualOrRemote;

    /// <summary>
    /// 分类。<b>大小写不敏感</b>：设备路径来自驱动，大小写不保证（370 的 <c>VIRTUAL_DIGITIZER</c> 全大写，
    /// 另一台机器可能是小写）。
    /// </summary>
    public static TouchPathKind Classify(string? devicePath)
    {
        if (string.IsNullOrEmpty(devicePath))
        {
            // 读不到设备名不等于"物理"：缺证据时按不绑处理（与 Unknown 同义）。
            return TouchPathKind.Unknown;
        }

        if (devicePath.StartsWith(VirtualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return TouchPathKind.VirtualOrRemote;
        }

        if (devicePath.StartsWith(HidPrefix, StringComparison.OrdinalIgnoreCase)
            && devicePath.Contains(CollectionMarker, StringComparison.OrdinalIgnoreCase))
        {
            return TouchPathKind.PhysicalHid;
        }

        return TouchPathKind.Unknown;
    }
}
