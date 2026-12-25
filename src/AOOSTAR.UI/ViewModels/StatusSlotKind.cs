namespace AOOSTAR.UI.ViewModels;

/// <summary>页内<b>单状态槽</b>的语义（B3a / U-49）：连接态与动作结果共用一条文字：断连遮蔽一切，否则最新结论胜出。</summary>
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
