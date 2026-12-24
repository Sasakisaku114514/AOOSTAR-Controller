using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Services;

/// <summary>页脚反馈的语义（决定颜色，不决定文案）。</summary>
public enum PageFeedbackKind
{
    /// <summary>进行中（"正在应用曲线…"）：主色，读作"还在动"。</summary>
    Busy,

    /// <summary>中性信息（撤销条一类）：次要色，不抢注意力。</summary>
    Info,

    /// <summary>失败 / 需要用户注意：危险色。</summary>
    Error,
}

/// <summary>
/// 壳层页脚插槽的写入端口（UI 2.0 §4 反馈条）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"写入端口"而不是让页面直接绑 <c>BusyText</c>/<c>FeedbackText</c></b>：U-39 的根因是
/// 反馈渲染在页尾——两级视图后主页能一屏，编辑器仍会滚，把两行文本留在页面里就等于把同一个缺陷
/// 换个页面复现。收成一个位置无关的插槽后，"反馈在哪"不再由页面排版决定。
/// </para>
/// <para>
/// <b>为什么端口只有两个方法</b>：页面只表达"说什么、什么性质"。"多高、什么颜色、几秒消失"
/// 属于壳层的展示决策；让页面参与这些，七个页面就会长出七套语义。
/// </para>
/// </remarks>
public interface IPageFooter
{
    /// <summary>显示一条反馈（空文本等同 <see cref="Clear"/>：调用方不必自己判空）。</summary>
    /// <param name="text">给用户看的一句话。</param>
    /// <param name="kind">语义（决定颜色）。</param>
    void Show(string text, PageFeedbackKind kind);

    /// <summary>清空（插槽回到隐藏态）。</summary>
    void Clear();
}

/// <summary>
/// 页脚反馈的默认实现：一份"当前该显示什么"的状态，供 <c>FeedbackBar</c> 绑定。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是可观察对象而不是直接写控件</b>：写入方是视图模型（1 s 节拍里可能连续变几次），
/// 而读取方是壳层里的一个控件。用属性 + 通知把两者隔开，视图模型才能在无窗口的用例里被断言，
/// 也让"反馈条自己长什么样"不必在视图模型里出现。
/// </para>
/// <para>
/// <b>为什么 <see cref="IsVisible"/> 由文本推导</b>：如果另立一个布尔字段，"显示着一条空反馈"
/// 这种自相矛盾的状态就可能出现（空文本 + 可见 = 一条 76 DIP 的空白条，页脚行照占）。
/// 推导出来只有一个真相来源：有没有话要说。
/// </para>
/// </remarks>
public sealed class PageFooterService : ObservableObject, IPageFooter
{
    private string _text = string.Empty;
    private PageFeedbackKind _kind = PageFeedbackKind.Info;

    /// <summary>当前反馈文本（空串 = 没有反馈）。</summary>
    public string Text
    {
        get => _text;
        private set
        {
            var wasVisible = IsVisible;
            if (!SetProperty(ref _text, value ?? string.Empty))
            {
                return;
            }

            // 只在"可见性真的翻转"时通知：换一条同样非空的文案不该让壳层重排页脚行
            // （1 s 节拍里文案会连续变几次，每次多一条通知就多一次布局）。
            if (wasVisible != IsVisible)
            {
                OnPropertyChanged(nameof(IsVisible));
            }
        }
    }

    /// <summary>当前反馈的语义（决定颜色）。</summary>
    public PageFeedbackKind Kind
    {
        get => _kind;
        private set => SetProperty(ref _kind, value);
    }

    /// <summary>是否有话要说（壳层据此切页脚行的 Hidden/Visible）。</summary>
    public bool IsVisible => !string.IsNullOrWhiteSpace(_text);

    /// <inheritdoc />
    public void Show(string text, PageFeedbackKind kind)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Clear();
            return;
        }

        // 先写语义再写文本：两条通知各自独立，读取方任一时刻拿到的 (Text, Kind) 必须自洽。
        // 反过来先写文本时，中间那一瞬是"新文案 + 旧颜色"（上一次的 Error 红字配这次的忙碌文案）。
        Kind = kind;
        Text = text;
    }

    /// <inheritdoc />
    public void Clear()
    {
        Text = string.Empty;
        Kind = PageFeedbackKind.Info;
    }
}
