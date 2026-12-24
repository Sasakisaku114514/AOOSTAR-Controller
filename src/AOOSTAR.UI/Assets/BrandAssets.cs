using System;
using System.Windows.Media.Imaging;

namespace AOOSTAR.UI.Assets;

/// <summary>
/// 品牌图片的取用入口（M6 计划 §11.1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么抽接口</b>：WPF 的 <c>&lt;Resource&gt;</c> 是编译期内嵌，运行时删不掉，
/// 所以「缺图降级为纯文字」这条判据（A13b）只能靠接缝注入 null 来验证；
/// 否则那条分支永远测不到，也就等于没写。
/// </para>
/// <para>
/// <b>为什么不直接写 pack URI</b>：<c>Application.GetResourceStream</c> 是实例方法，
/// 需要 <c>Application.Current</c> —— 而 D1 明确禁止 ViewModel/Services 触碰它
/// （测试线程上为 null，会让 A 类判据不可测）。用 <c>BitmapImage</c> + 相对 pack URI
/// 就能在无 Application 的进程里取到资源。
/// </para>
/// </remarks>
public interface IBrandAssetSource
{
    /// <summary>取一张品牌图片；不存在或解码失败返回 <c>null</c>（调用方降级为文字）。</summary>
    BitmapImage? Load(string fileName);
}

/// <summary>从程序集内嵌资源（<c>Assets/</c> 目录）读品牌图片。</summary>
public sealed class ResourceBrandAssetSource : IBrandAssetSource
{
    /// <summary>内嵌资源的 pack URI 前缀（<c>;component/</c> 不可省，否则会被当成站点相对路径）。</summary>
    private const string Prefix = "pack://application:,,,/AOOSTARController.UI;component/Assets/";

    /// <inheritdoc />
    public BitmapImage? Load(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(Prefix + fileName, UriKind.Absolute);
            // 立即加载并冻结：避免首次渲染时才解码（首帧时延判据 A10 需要启动期把这件事做完）。
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is System.IO.IOException or NotSupportedException or UriFormatException
            or System.IO.FileNotFoundException or InvalidOperationException)
        {
            // 资源缺失/损坏 → null，由调用方降级；绝不因一张图把窗口挂掉。
            return null;
        }
    }
}

/// <summary>品牌资产访问的当前实现（测试可替换为返回 null 的假件）。</summary>
public static class BrandAssets
{
    private static IBrandAssetSource _current = new ResourceBrandAssetSource();

    /// <summary>当前取用实现。生产恒为 <see cref="ResourceBrandAssetSource"/>。</summary>
    /// <remarks>
    /// 可写是为了 A13b（缺图降级）：那是唯一需要注入假件的场景，测试改完必须还原。
    /// </remarks>
    public static IBrandAssetSource Current
    {
        get => _current;
        set => _current = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>按主题与紧凑模式选出文件名（深色用 <c>*-dark</c>，浅色用 <c>*-light</c>）。</summary>
    public static string FileNameFor(bool darkTheme, bool compact) =>
        (compact ? "badge-" : "brand-") + (darkTheme ? "dark" : "light") + ".png";
}
