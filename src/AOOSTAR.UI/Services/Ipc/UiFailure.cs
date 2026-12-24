using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>取数失败事实的形态（M11-A2）。</summary>
public enum UiFailureKind
{
    /// <summary>已是字典键（错误码在生产点就地解析 / UI 自造事实）：直接渲染。</summary>
    Key = 0,

    /// <summary>服务端 wire 词表串（<c>missing:*</c> / <c>timeout</c> / …）：消费点按词表映射，miss 落兜底键。</summary>
    Token = 1,

    /// <summary>外部原文（异常消息 / 通道诊断）：数据而非文案，作参数嵌入。</summary>
    Raw = 2,
}

/// <summary>
/// 一次取数失败的"事实"：可翻译（Key / Token）与不可翻译（Raw）分开，渲染挪到消费点（M11-A2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把渲染从生产点挪走</b>：A1 把错误码在生产点渲染成中文塞进 <see cref="UiReadResult{T}.Reason"/>，
/// 风扇页消费方拿这句中文去查 <c>FanReasonText.Keys</c>（它映射的是**原始词表串**）——恒 miss，
/// 用户永远只看到兜底句。渲染点必须晚于词表映射点。
/// </para>
/// <para>
/// <b>为什么 Raw 不尝试翻译</b>：异常消息的语言由运行时/驱动决定，它本来就是**数据**；
/// 强行放进文案只会得到"一句外文嵌在译文里"（这正是 Raw 与 Key/Token 分开的原因）。
/// </para>
/// </remarks>
public sealed record UiFailure
{
    private UiFailure(UiFailureKind kind, string value, (string Name, object? Value)[] arguments, string fallbackKey)
    {
        Kind = kind;
        Value = value;
        Arguments = arguments;
        FallbackKey = fallbackKey;
    }

    /// <summary>事实形态。</summary>
    public UiFailureKind Kind { get; }

    /// <summary>
    /// 事实内容：Key = 字典键；Token = 服务端词表串；Raw = 外部原文。
    /// <b>日志与证据用它</b>（词表串与原文语言无关，可检索；键名可定位）。
    /// </summary>
    public string Value { get; }

    /// <summary>Key 形态的占位参数（其余形态为空数组）。</summary>
    public (string Name, object? Value)[] Arguments { get; }

    /// <summary>Token 形态映射 miss 时的兜底键（由生产点按链路指定：fan 链 Unknown / 通用链 Fallback）。</summary>
    public string FallbackKey { get; }

    /// <summary>Ok 结果的占位事实：渲染为空串。</summary>
    public static UiFailure Empty { get; } = Key(string.Empty);

    /// <summary>字典键事实（错误码在 <see cref="IpcErrorText.KeyFor"/> 就地解析；UI 自造事实直接给键）。</summary>
    public static UiFailure Key(string key, params (string Name, object? Value)[] args) =>
        new(UiFailureKind.Key, key, args, string.Empty);

    /// <summary>
    /// 服务端词表串事实。
    /// </summary>
    /// <param name="token">wire 词表串（<c>ControlReasons.IsReportable</c> 的判定集合等）。</param>
    /// <param name="fallbackKey">映射 miss 时的兜底键——<b>由生产点按链路指定</b>，不落在消费点猜。</param>
    public static UiFailure Token(string token, string fallbackKey) =>
        new(UiFailureKind.Token, token, [], fallbackKey);

    /// <summary>外部原文事实（数据；渲染时过 <see cref="UiText.Sanitize"/>）。</summary>
    public static UiFailure Raw(string text) =>
        new(UiFailureKind.Raw, text, [], string.Empty);

    /// <summary>
    /// 按当前语言渲染；Ok 占位（空键）渲染为空串。
    /// </summary>
    /// <remarks>
    /// Token 的映射入口是 <see cref="FanReasonText.Keys"/>（它同时收录服务端 wire 词、错误码名与租约别名）；
    /// miss 落 <see cref="FallbackKey"/>。键不存在时中文侧会静默回落英文——由
    /// "中文侧必须是中文"用例兜住（M11-A1 教训）。
    /// </remarks>
    public string Render(ILocalizer? localizer)
    {
        switch (Kind)
        {
            case UiFailureKind.Key:
                return Value.Length == 0
                    ? string.Empty
                    : LocalizedText.Format(localizer, Value, Arguments);
            case UiFailureKind.Token:
                return FanReasonText.Keys.TryGetValue(Value, out var key)
                    ? LocalizedText.Format(localizer, key)
                    : LocalizedText.Format(localizer, FallbackKey);
            default:
                return UiText.Sanitize(Value);
        }
    }

    /// <summary>
    /// 作为外层文案的占位实参：Key / Token 变成**待渲染**的 <see cref="L10n"/>（嵌套，切语言跟着变），
    /// Raw 变成 sanitize 后的原文（数据，语言随它）。
    /// </summary>
    public object AsArgument() => Kind switch
    {
        UiFailureKind.Key => L10n.Of(Value, Arguments),
        UiFailureKind.Token => L10n.Of(
            FanReasonText.Keys.TryGetValue(Value, out var key) ? key : FallbackKey),
        _ => UiText.Sanitize(Value),
    };

    /// <summary>日志/证据用的串：按宿主渲染（日志本就 <c>i18n:ignore</c>；Raw 原文更可检索）。</summary>
    public string LogText => Render(null);

    /// <summary>LogText 的别名，读起来像它在说什么。</summary>
    public override string ToString() => LogText;
}
