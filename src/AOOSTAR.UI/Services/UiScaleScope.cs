using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 缩放作用域：设计坐标恒定 1920×1080，按 <c>renderScale = min(1, 物理宽/1920) / dpiScale</c> 挂变换（SDS §2.8 行 1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>唯一真相</b>（SDS §2.1/§2.8）：
/// <c>renderScale = min(1.0, 窗口物理宽 / 1920.0) / dpiScale</c>，
/// 根容器宽高<b>恒为</b> 1920/1080（设计单位，不随 DPI、不随物理宽变），
/// 于是"设计单位 → 物理像素"的净比 = <c>renderScale × dpiScale = min(1, 物理宽/1920)</c>——
/// 100/125/150/200% 四档的净比都恰好是 1，物理尺寸完全一致。
/// </para>
/// <para>
/// <b>为什么不再按旧版 clamp(宽/1920, 1, 3) 放大</b>：旧实现无条件把 768×432 的内容坐标系放大 2.5 倍
/// （"用放大换可读"），代价是每一笔都落在非整数像素上（字体发虚、1 px 边框被插值成 2~3 px 灰边），
/// 且 1920 物理宽在 125/150/200% 档会被误判成"降级"。现在的公式里 DPI 只改变
/// <c>renderScale</c>（排版倍数），不改变净比，所以高 DPI 档既不需要降级横幅、也不会糊。
/// </para>
/// <para>
/// <b><see cref="IsDegraded"/> 不等于 <c>renderScale &lt; 1</c></b>：1920 物理宽 @125% 时
/// renderScale=0.8，但 0.8×1.25=1.0，物理尺寸与 100% 完全一致——<b>没有降级</b>。
/// 按 renderScale 判会让 125/150/200% 三档常亮"降级"横幅。降级的真正语义是
/// "内容被缩小、物理尺寸变小"，即<b>物理宽 &lt; 1920</b>。
/// </para>
/// <para>
/// <b>transform 只在 <c>renderScale ≠ 1</c> 时挂</b>：倍数 1 时挂一个 <c>ScaleX=1</c> 的空变换，
/// 既没有收益，还会让自检 V1 的"根容器无变换"变成"根容器有恒等变换"这种需要额外解释的形态。
/// </para>
/// </remarks>
public sealed class UiScaleScope
{
    /// <summary>设计宽度（DIP）：内容坐标系宽度，同时也是 100% 档 1:1 时的物理像素宽。</summary>
    public const int DesignWidthPx = 1920;

    /// <summary>设计高度（DIP）：内容坐标系高度，同时也是 100% 档 1:1 时的物理像素高。</summary>
    public const int DesignHeightPx = 1080;

    private readonly FrameworkElement _root;
    private readonly ScaleTransform _transform;

    /// <summary>构造：只接管根容器，<b>不在构造期挂任何变换</b>。</summary>
    /// <param name="root">缩放根容器（<c>ScaleRoot</c>）。</param>
    /// <remarks>
    /// "默认无变换、<c>renderScale ≠ 1</c> 时才挂"让 1:1 成为默认形态而不是计算结果。
    /// </remarks>
    public UiScaleScope(FrameworkElement root)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _transform = new ScaleTransform(1.0, 1.0);
    }

    /// <summary>渲染缩放倍数（挂到 <c>LayoutTransform</c> 上的那个值；= 净比 / dpiScale）。</summary>
    public double Scale { get; private set; } = 1.0;

    /// <summary>
    /// 净比：设计单位 → 物理像素的换算系数，恒等于 <c>Scale × DpiScale</c>，
    /// 即 <c>min(1, 窗口物理宽 / 1920)</c>。四档 DPI 在 1920 物理宽下都等于 1。
    /// </summary>
    public double NetScale { get; private set; } = 1.0;

    /// <summary>
    /// 是否降级：<b>窗口物理宽 &lt; 1920</b>（净比 &lt; 1，内容真的被缩小）。
    /// 高 DPI 档不算降级——那时净比仍是 1。
    /// </summary>
    public bool IsDegraded { get; private set; }

    /// <summary>
    /// 内容坐标系的<b>设计</b>宽度（DIP，<c>LayoutTransform</c> 之前），恒为 1920。
    /// </summary>
    /// <remarks>
    /// 语义是"设计坐标"，<b>不是</b>"当前可见 DIP 宽"：可见宽 = 1920 × renderScale，
    /// 物理宽 = 1920 × 净比。把它当可见宽用会让设置页的"内容宽"读数在 125% 档显示 1536，
    /// 而实际上设计坐标一点没变。
    /// </remarks>
    public double ContentWidthDips => DesignWidthPx;

    /// <summary>内容坐标系的设计高度（DIP，<c>LayoutTransform</c> 之前），恒为 1080。</summary>
    public double ContentHeightDips => DesignHeightPx;

    /// <summary>最近一次计算使用的窗口物理宽（诊断用）。</summary>
    public int WindowPhysicalWidth { get; private set; }

    /// <summary>最近一次计算使用的 dpi 系数（诊断用）。</summary>
    public double DpiScale { get; private set; }

    /// <summary>
    /// 按"窗口物理宽 + dpi 系数"重算并应用缩放。
    /// </summary>
    /// <param name="windowPhysicalWidth">窗口物理像素宽（<b>不得</b>传 DIP 宽）。</param>
    /// <param name="windowPhysicalHeight">窗口物理像素高（与宽一起决定净比）。</param>
    /// <param name="dpiScale"><c>GetDpiForWindow / 96</c>，必须为正。</param>
    /// <returns>成功应用为 <c>true</c>；参数无效（启动早期取到 0）为 <c>false</c>，此时保持上一次的值。</returns>
    /// <remarks>
    /// 参数无效时<b>保持上一次</b>而不是复位成 1.0：复位会让界面在启动的头两拍闪一下大小，
    /// 而"这一拍量不到"不代表"缩放该是 1"。
    /// </remarks>
    public bool TryApply(int windowPhysicalWidth, int windowPhysicalHeight, double dpiScale)
    {
        if (windowPhysicalWidth <= 0 || windowPhysicalHeight <= 0 || dpiScale <= 0)
        {
            return false;
        }

        // 净比取**宽高的较小者**：只按宽算会漏掉"宽度够、高度不够"的形态
        // （RDP 1920×1000、窗口化退化 Maximized 的 1920×1032 工作区）——
        // 那时 net 会算成 1.0、IsDegraded=false，而根容器恒 1080 高，
        // 底部 48~80 px 连状态条一起被裁掉，且用户看不到任何"降级"提示。
        // 四档 DPI 下窗口物理就是 1920×1080，min 仍是 1，行为不变。
        var net = Math.Min(
            1.0,
            Math.Min(windowPhysicalWidth / (double)DesignWidthPx, windowPhysicalHeight / (double)DesignHeightPx));

        // DPI 只改排版倍数（renderScale），不改净比：物理 = 设计 × renderScale × dpi。
        var render = net / dpiScale;

        Scale = render;
        // 直接取 net，不用 render*dpi 反算：反算会和上面算出的 net 差 1 ulp，
        // 而状态条与自检都拿 NetScale 当"物理尺寸没变"的判据，不该有第二套算术。
        NetScale = net;
        IsDegraded = net < 1.0;
        WindowPhysicalWidth = windowPhysicalWidth;
        DpiScale = dpiScale;

        ApplyTransform(render != 1.0);

        // 根容器尺寸恒定（SDS §2.8 行 1）：设计坐标不随 DPI / 物理宽收缩，
        // 物理尺寸由 LayoutTransform 决定。旧版这里写的是 物理宽/(scale*dpi)，
        // 那会让"设计坐标"跟着窗口变，任何按 DIP 写死的页面预算（802 视口）当场失效。
        _root.Width = DesignWidthPx;
        _root.Height = DesignHeightPx;
        return true;
    }

    /// <summary>状态条用的可截图文本（净比与降级两种形态都要能一眼看出来，SDS §2.8 行 5）。</summary>
    /// <remarks>
    /// 必须同时给出 render 与 net：只看 render 会把 1920 物理宽 @125% 的 0.80 读成"缩小了"，
    /// 而 net=1.00 才是"物理尺寸没变"的那句话。降级时才追加"降级显示"。
    /// </remarks>
    public string Describe() => string.Create(
        CultureInfo.InvariantCulture,
        $"render={Scale:0.00} net={NetScale:0.00} dpi={DpiScale:0.00} win={WindowPhysicalWidth}px design={ContentWidthDips:0}×{ContentHeightDips:0} (降级:{(IsDegraded ? "是)" : "否)")}{(IsDegraded ? " 降级显示" : string.Empty)}"); // i18n:ignore 缩放诊断串（只进 selftest 证据与状态条诊断格），不面向用户

    /// <summary>
    /// 挂上/摘下根容器的缩放变换。复用同一个 <see cref="ScaleTransform"/> 实例：
    /// 重复实例化会把上一次的缩放叠加掉，表现为每来一个 <c>WM_DPICHANGED</c> 界面就大一倍。
    /// </summary>
    /// <param name="active"><c>true</c> = 净比（及排版）需要缩放，挂变换；<c>false</c> = 1:1，摘下。</param>
    private void ApplyTransform(bool active)
    {
        if (active)
        {
            _transform.ScaleX = Scale;
            _transform.ScaleY = Scale;

            if (!ReferenceEquals(_root.LayoutTransform, _transform))
            {
                _root.LayoutTransform = _transform;
            }

            return;
        }

        // 1:1 形态：根容器必须干净。留一个 ScaleX=1 的变换虽然视觉等价，
        // 但会让"是否真的没有缩放"这件事无法从元素状态上证明（自检 V1 只能看是否为 null 或 1）。
        if (_root.LayoutTransform is not null)
        {
            _root.LayoutTransform = null;
        }
    }
}
