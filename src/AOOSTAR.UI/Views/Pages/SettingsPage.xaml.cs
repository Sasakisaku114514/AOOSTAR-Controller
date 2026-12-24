using System.Windows;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Localization;
using System.Windows.Controls;

namespace AOOSTAR.UI.Views.Pages;

/// <summary>
/// 设置页（三级分区）。数据上下文是 <see cref="ViewModels.SettingsViewModel"/>，由壳层注入。
/// </summary>
/// <remarks>
/// <para>
/// code-behind 刻意保持极薄：任何"点按钮时顺手做点别的"都会绕开
/// <c>DisplaySessionService</c> 的顺序约束（SDS #72.1）。
/// </para>
/// <para>
/// <b>唯一一处必需的行为</b>：触控绑定的确认条（U-51）在显示出来的同一拍就要进入武装态。
/// 这件事只能由视图做——<c>Arm()</c> 是 <c>ConfirmPanel</c> 的实例方法，而"什么时候显示"
/// 由视图模型的 <c>IsBindConfirmOpen</c> 决定。放在这里而不是视图模型里，是因为视图模型
/// 不该持有控件引用（那会让纯逻辑用例必须构造界面）。
/// </para>
/// </remarks>
public partial class SettingsPage : UserControl
{
    /// <summary>构造。</summary>
    public SettingsPage()
    {
        InitializeComponent();
        if (!CloudClient.Current.Enabled)
        {
            CloudUnavailable.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) =>
        {
            DesktopPreferences.PaletteChanged += ShowTheme;
            ShowTheme();
        };
        Unloaded += (_, _) => DesktopPreferences.PaletteChanged -= ShowTheme;
    }

    private void ShowTheme()
    {
        AboutBrand.IsDarkTheme = !DesktopPreferences.IsLight;
        ThemeStatus.Text = PlatformText.Get(DesktopPreferences.Mode);
        foreach (var button in new[] { ThemeSystem, ThemeLight, ThemeDark })
        {
            var selected = Equals(button.Tag, DesktopPreferences.Mode);
            button.SetResourceReference(BorderBrushProperty, selected ? "Brush.Accent" : "Brush.Border");
            button.SetResourceReference(BackgroundProperty, selected ? "Brush.AccentSubtle" : "Brush.Raised");
        }
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode } && DesktopPreferences.Select(mode)) ShowTheme();
        else ThemeStatus.Text = LocalizerHost.Current.Get("S.Platform.Storage");
    }

    private void OpenAccount(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow main) main.OpenAccount();
    }

    public void ShowAd(string text) => AdSlot.Text = text;

    private async void MoveWindows(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow main || sender is not Button button) return;
        button.SetCurrentValue(IsEnabledProperty, false);
        try { await main.MoveWindowsAsync(s => MoveStatus.Text = s); }
        finally { button.GetBindingExpression(IsEnabledProperty)?.UpdateTarget(); }
    }

    /// <summary>
    /// 确认条转为可见时立即武装：用户点"一键绑定"之后只该再点一次「确认」。
    /// </summary>
    /// <param name="sender">确认条。</param>
    /// <param name="e">可见性变化参数。</param>
    /// <remarks>
    /// <b>为什么在可见性事件里 Arm 而不是在按钮命令里</b>：Arm 会尝试把键盘焦点交给「确认」按钮，
    /// 而那一刻模板部件还没参与布局（<c>BeginInvoke(Input)</c> 正是为此）。命令里调用时确认条
    /// 仍是 Collapsed，焦点会丢在一个不可见的控件上——触屏用户看不出区别，键盘/读屏用户会卡住。
    /// </remarks>
    private void OnBindConfirmVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is Visibility.Visible && sender is Controls.ConfirmPanel panel)
        {
            panel.Arm();
        }
    }

    // 一级分区切换已改由 SettingsViewModel.SelectSectionCommand 驱动（2026-11-30）：
    // 左列固定、右侧换内容，不再用"滚动定位"那套 Click 处理器。
}
