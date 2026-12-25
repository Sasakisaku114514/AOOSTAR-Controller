using System.ComponentModel;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>机型卡上的一颗 ChoiceRadio（M14：机器型号与 CPU 型号两个维度共用同一行类型）。</summary>
public sealed class MachineChoice : INotifyPropertyChanged
{
    private readonly ILocalizer? _localizer;
    private readonly string? _labelKey;
    private readonly string _fixedLabel;
    private readonly string? _noteKey;
    private readonly Action<string> _onSelected;
    private bool _isSelected;
    private bool _isEnabled;

    /// <summary>构造。</summary>
    /// <param name="token">选中后写盘的标记（机型 = 机型 token；CPU = 清单 token，空串 = 自动）。</param>
    /// <param name="labelKey">走字典的文案键（「自动」项）。</param>
    /// <param name="fixedLabel">语言无关的显示名（产品代号）。</param>
    /// <param name="onSelected">被勾选时触发的回调（VM 在这里落盘并重算档案）。</param>
    /// <param name="localizer">语言服务。</param>
    /// <param name="isSelected">初始选中态。</param>
    /// <param name="isEnabled">是否可点（未适配 CPU 置灰；auto 与 other 恒可选）。</param>
    /// <param name="noteKey">备注的字典键（置灰理由；<c>null</c> = 无备注）。</param>
    public MachineChoice(
        string token,
        string? labelKey,
        string fixedLabel,
        Action<string> onSelected,
        ILocalizer? localizer,
        bool isSelected = false,
        bool isEnabled = true,
        string? noteKey = null)
    {
        Token = token;
        _labelKey = labelKey;
        _fixedLabel = fixedLabel;
        _onSelected = onSelected;
        _localizer = localizer;
        _isSelected = isSelected;
        _isEnabled = isEnabled;
        _noteKey = noteKey;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>选中后写盘的标记。</summary>
    public string Token { get; }

    /// <summary>显示名（「自动」项按当前语言现渲染，其余为固定代号）。</summary>
    public string Label =>
        _labelKey is { } key
            ? Render(key)
            : _fixedLabel;

    /// <summary>备注文案（置灰理由，如「暂未适配」；空串 = 无备注，模板里折叠）。</summary>
    public string Note => _noteKey is { } key ? Render(key) : string.Empty;

    /// <summary>是否有备注（XAML 用它折叠 Note 行，免掉字符串到 Visibility 的转换器）。</summary>
    public bool HasNote => _noteKey is not null;

    /// <summary>
    /// 是否可点（未适配 CPU 置灰）。
    /// </summary>
    /// <remarks>
    /// <b>为什么置灰是数据而不是交互效果</b>：能不能用是目录事实（<see cref="AOOSTAR.Domain.CpuFitState"/>），
    /// WPF 的 IsEnabled 只负责把它变成"点不到"；本 setter 留着是为了让用例与将来的目录刷新
    /// 能改它，绑定的语义（Radio.IsEnabled）不变。
    /// </remarks>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            Raise(nameof(IsEnabled));
        }
    }

    /// <summary>是否被勾选（单选按钮 TwoWay 绑定；变成 true 时触发选择回调）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !_isEnabled)
            {
                return;
            }

            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            Raise(nameof(IsSelected));
            if (value)
            {
                _onSelected(Token);
            }
        }
    }

    /// <summary>语言已切换：「自动」项与备注的显示名重发通知（其余项是固定代号，无需通知）。</summary>
    public void RaiseLanguageChanged()
    {
        if (_labelKey is not null)
        {
            Raise(nameof(Label));
        }

        if (_noteKey is not null)
        {
            Raise(nameof(Note));
        }
    }

    /// <summary>程序化同步选中态（不触发选择回调：落盘由命令/回调那条路负责）。</summary>
    /// <param name="value">目标选中态。</param>
    internal void SetSelectedSilently(bool value)
    {
        if (_isSelected == value)
        {
            return;
        }

        _isSelected = value;
        Raise(nameof(IsSelected));
    }

    private string Render(string key) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, key)
            : System.Windows.Application.Current is null
                ? string.Empty
                : LocalizedText.Format(key);

    private void Raise(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
