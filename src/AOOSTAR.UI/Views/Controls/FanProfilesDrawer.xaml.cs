using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AOOSTAR.UI.Services.Fan;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 配置抽屉的内容（UI 2.0 §3 / B2）：条目列表、行内重命名、两段式删除、空态、新建。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么"删除确认"在 code-behind 而不在视图模型里</b>：它是纯视觉状态——按钮文字先变成
/// 「确认删除」，3 s 或换选中项后复原。<see cref="FanControlViewModel.DeleteProfileCommand"/> 只回答
/// "选中项存在就删掉"；把"现在是第几次点"塞进视图模型，会让它多一个只有像素在乎的字段，
/// 而那个字段还会污染 <see cref="FanControlViewModel.IsProfileDirty"/> 之类真正的业务状态判定。
/// </para>
/// <para>
/// <b>为什么文案从 <see cref="LocalizerHost"/> 取而不是写在这里</b>：本仓的中文门禁扫 .cs 里的
/// 双引号字符串；写死"确认删除"等于在界面文案表之外又开了一处只有中文的源，切语言时它会变成
/// 唯一的例外。键名是"代码里的常量"，文案永远只有字典一份。
/// </para>
/// <para>
/// <b>为什么在选中项变化时复位</b>：留着「确认删除」这四个字，下一次点击会删掉一条用户这次
/// 根本没看过的配置——确认态必须与"你确认的是哪一条"绑在一起。
/// </para>
/// </remarks>
public partial class FanProfilesDrawer : UserControl
{
    /// <summary>常态文案键。</summary>
    private const string DeleteLabelKey = "S.Fan.Delete";

    /// <summary>确认态文案键。</summary>
    private const string DeleteConfirmLabelKey = "S.Fan.DeleteConfirm";

    /// <summary>确认态有效期：超过它就把按钮复原（与 ConfirmPanel 的 3 s 同一口径）。</summary>
    private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(3);

    private DispatcherTimer? _confirmTimer;

    // 进入确认态的那个按钮与条目 Id：期间换了行或换了选中项都必须重新计时，
    // 不能拿上一行的确认去删这一行。
    private Button? _pendingButton;
    private string? _pendingProfileId;

    private FanControlViewModel? _viewModel;

    /// <summary>构造。</summary>
    public FanProfilesDrawer()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();

        if (DataContext is FanControlViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        ResetDeleteConfirmation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachViewModel();
        ResetDeleteConfirmation();
    }

    /// <summary>选中项一变就复位确认态（见类 remarks 第 3 段）。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FanControlViewModel.SelectedProfile))
        {
            ResetDeleteConfirmation();
        }
    }

    /// <summary>删除：第一次点击只进入确认态，第二次点击才真正删除。</summary>
    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            _viewModel is not { } viewModel ||
            !viewModel.DeleteProfileCommand.CanExecute(null))
        {
            return;
        }

        var entry = button.DataContext as FanCurveProfileEntry ?? viewModel.SelectedProfile;
        if (entry is null)
        {
            return;
        }

        var confirming = ReferenceEquals(_pendingButton, button)
            && string.Equals(_pendingProfileId, entry.Id, StringComparison.Ordinal);

        if (confirming)
        {
            ResetDeleteConfirmation();
            viewModel.DeleteProfileCommand.Execute(null);
            return;
        }

        // 换了一行再点：先把上一行的确认态收掉，屏幕上最多只允许存在一个「确认删除」。
        ResetDeleteConfirmation();

        _pendingButton = button;
        _pendingProfileId = entry.Id;

        // SetCurrentValue 而不是直接赋 Content：Content 上挂着 {ui:LocalizedText} 的绑定，
        // 直接赋值会把它摘掉——之后切语言，这一个按钮会永远停在旧语言（其余行都跟着变）。
        button.SetCurrentValue(ContentControl.ContentProperty, LocalizerHost.Current.Get(DeleteConfirmLabelKey));
        StartConfirmTimer();
    }

    private void StartConfirmTimer()
    {
        StopConfirmTimer();

        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = ConfirmWindow,
        };
        timer.Tick += OnConfirmTick;

        _confirmTimer = timer;
        timer.Start();
    }

    private void OnConfirmTick(object? sender, EventArgs e) => ResetDeleteConfirmation();

    private void ResetDeleteConfirmation()
    {
        StopConfirmTimer();
        _pendingProfileId = null;

        if (_pendingButton is { } button)
        {
            button.SetCurrentValue(ContentControl.ContentProperty, LocalizerHost.Current.Get(DeleteLabelKey));
            _pendingButton = null;
        }
    }

    private void StopConfirmTimer()
    {
        if (_confirmTimer is not { } timer)
        {
            return;
        }

        timer.Stop();
        timer.Tick -= OnConfirmTick;
        _confirmTimer = null;
    }

    private void DetachViewModel()
    {
        if (_viewModel is { } viewModel)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }
    }
}
