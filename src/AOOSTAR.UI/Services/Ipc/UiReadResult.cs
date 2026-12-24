namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 一次取数的<b>三态</b>结论（与 <see cref="PowerReadState"/> 同构，扩展到全部数据源）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须三态</b>：把"这个版本没有数据源"和"接入了但这一拍失败"折成同一个空值，
/// 页面只能统一渲染成"读不到"，用户会把它读成硬件故障，而真相往往是"这个版本没接线"。
/// 两种原因、两句话，不能共享一个 <c>null</c>。
/// </para>
/// <para>
/// <b>为什么连接失败算 <see cref="Unavailable"/> 而不是 <see cref="NotConnected"/></b>：
/// <see cref="NotConnected"/> 是<b>装配期</b>结论（组合根注入了"未接入"实现），
/// 服务没起来/管道断了是<b>运行期</b>结论。把后者折成前者，界面会永远说"本版本尚未连接服务"，
/// 用户与服务支持都不会去查"服务是不是崩了"。
/// </para>
/// </remarks>
public enum UiReadStatus
{
    /// <summary>本版本没有接入数据源（装配期事实，不是故障）。</summary>
    NotConnected = 0,

    /// <summary>已接入，但这一拍失败（连接未建立 / 超时 / 服务端拒绝 / 解析失败）。</summary>
    Unavailable = 1,

    /// <summary>读到了。</summary>
    Ok = 2,
}

/// <summary>
/// 取数结果：状态 + 可选数据 + 一句人能读的原因。
/// </summary>
/// <typeparam name="T">数据快照类型（只在 <see cref="UiReadStatus.Ok"/> 时非空）。</typeparam>
/// <remarks>
/// <b>两种非法组合在构造点就被拒绝</b>（Ok 无数据、非 Ok 带数据），而不是留给调用方"记得判"：
/// 允许"Ok 但没数据"等于允许页面把上一帧当成本拍读数；允许"失败还带数据"等于让失败路径
/// 悄悄画出数字。构造点唯一，判据只有一处。
/// </remarks>
public sealed record UiReadResult<T>
    where T : class
{
    private UiReadResult(UiReadStatus status, T? value, UiFailure failure)
    {
        Status = status;
        Value = value;
        Failure = failure;
    }

    /// <summary>三态结论。</summary>
    public UiReadStatus Status { get; }

    /// <summary>本拍数据；仅 <see cref="UiReadStatus.Ok"/> 时非空。</summary>
    public T? Value { get; }

    /// <summary>
    /// 失败事实（Ok 时为 <see cref="UiFailure.Empty"/>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不是渲染好的字符串</b>：生产点渲染会把"错误码 → 人话"提前，消费点的词表映射
    /// 从此恒 miss（M11-A1 引入的信息丢失缺陷），且切语言后这一格永远是旧语言。
    /// 事实（键 / 词表串 / 原文）在此存住，渲染由消费点按当前语言做（M11-A2）。
    /// </remarks>
    public UiFailure Failure { get; }

    /// <summary>是否读到了。</summary>
    public bool IsOk => Status == UiReadStatus.Ok && Value is not null;

    /// <summary>装配期就没有数据源。</summary>
    public static UiReadResult<T> NotConnected { get; } =
        new(UiReadStatus.NotConnected, null, UiFailure.Key("S.Ipc.NotConnected"));

    /// <summary>已接入但这一拍失败。</summary>
    /// <param name="failure">失败事实（不得为空：页面要把它显示给用户）。</param>
    public static UiReadResult<T> Unavailable(UiFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new UiReadResult<T>(UiReadStatus.Unavailable, null, failure);
    }

    /// <summary>读到了。</summary>
    /// <param name="value">本拍数据（不得为 null）。</param>
    public static UiReadResult<T> Ok(T value) =>
        new(UiReadStatus.Ok, value ?? throw new ArgumentNullException(nameof(value)), UiFailure.Empty);
}
