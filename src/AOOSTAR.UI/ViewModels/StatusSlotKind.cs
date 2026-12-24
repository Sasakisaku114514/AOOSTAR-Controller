namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 页内<b>单状态槽</b>的语义（B3a / U-49）：连接态与动作结果共用一条文字：断连遮蔽一切，否则最新结论胜出。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么合槽而不是把两条都留着</b>：断连时 <c>ConnectionHintText</c> 与 <c>NoticeText</c>
/// 会同时说出"服务未连接"这件事的两句不同措辞，用户读到的是重复而不是更强的信号；
/// 而两条各占一行时，功率页还要为此多付一行高度（这一页正在 802 预算债上）。
/// </para>
/// <para>
/// <b>取词规则</b>（B3a-2 审核 P3-⑦ 收窄表述）：<b>断连遮蔽一切</b>，服务在时<b>最新结论胜出</b>
/// （失败与事实常驻到下一次动作，成功 5 s 自愈）。这里没有"四级优先级表"——槽里永远只有一条
/// 结论，类别只决定取色、图标与存活时间；断连不是"优先级更高的一条结论"，而是一道闸门。
/// </para>
/// <para>
/// <b>为什么断连独立成一档</b>：它回答的是"为什么动不了"，而失败/事实/成功回答的是"刚才那一下
/// 怎么样了"。混进 <see cref="NoticeKind"/> 会让 <c>ShowAction</c> 的调用点有权写出"这是一次断连"，
/// 而断连根本不是一个动作的结果。
/// </para>
/// </remarks>
public enum StatusSlotKind
{
    /// <summary>槽内为空（整行收起）。</summary>
    None = 0,

    /// <summary>动作成功的回执（5 s 自消）。</summary>
    Success = 1,

    /// <summary>需要用户知道的事实：封印 / 温度闸 / 能力不支持 / 输入越界。</summary>
    Info = 2,

    /// <summary>动作失败（常驻到下一次动作，不允许清空成空白）。</summary>
    Failure = 3,

    /// <summary>服务未连接（遮蔽一切结论；同时收起撤销条）。</summary>
    Disconnected = 4,
}
