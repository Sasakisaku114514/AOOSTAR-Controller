namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 每连接一个的 <c>seq</c> 校验器（SDS §4.4.3：<c>seq</c> 必须<b>严格递增</b>，回退或重复即 <c>Unauthorized</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"严格大于"而不是"大于等于"</b>：等于意味着同一个 <c>seq</c> 可以被用两次，
/// 于是重放一次 <c>fan.set</c> 与重放一万次没有区别——攻击者录下一条写命令，原样重发即可
/// 在任意时刻改写风扇。这也正是它在<b>第一次</b>重复时就断连（而不是回一个错误继续会话）的理由：
/// 允许会话继续等于给攻击者一个可以无限重试的重放通道。
/// </para>
/// <para>
/// <b>为什么初值是 0 而不是"允许任何首值"</b>：<c>seq</c> 是正整数计数，从 1 开始。
/// <c>seq = 0</c> 或负数只可能来自"字段缺失"（反序列化默认值）或构造的报文，
/// 两种都该拒。若允许任意首值，一个客户端发 <c>seq = long.MinValue</c> 就能获得
/// 约 2^63 次重放额度。
/// </para>
/// <para>
/// <b>线程模型</b>：每个连接一个实例，只由该连接的读循环使用（单线程），因此不加锁。
/// 跨连接共享会把"一个连接的后退"变成"所有连接连坐"。
/// </para>
/// </remarks>
public sealed class SeqValidator
{
    private long _last;

    /// <summary>最后接受的 <c>seq</c>（未接受过任何请求时为 0）。</summary>
    public long LastAccepted => Volatile.Read(ref _last);

    /// <summary>
    /// 接受一个 <c>seq</c>。<b>只有严格递增才返回 <see langword="true"/></b>；
    /// 返回 <see langword="false"/> 时状态不变（后续请求仍按旧的 <c>last</c> 判定）。
    /// </summary>
    /// <param name="seq">请求里的序号。</param>
    public bool TryAccept(long seq)
    {
        if (seq <= 0)
        {
            return false;
        }

        // 与读取比较放在同一把"逻辑锁"里：本类型是单线程使用，Volatile 只是为了
        // 让诊断属性（LastAccepted）在别的线程读时不至于看到撕裂的长整型。
        var last = _last;
        if (seq <= last)
        {
            return false;
        }

        Volatile.Write(ref _last, seq);
        return true;
    }
}
