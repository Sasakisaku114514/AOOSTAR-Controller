namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>
/// 心跳读取方（Guardian 侧，SDS §5.4 / §5.5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只负责「读一次」</b>：两个判据在 <see cref="HeartbeatSnapshot"/> 上
/// （<see cref="HeartbeatSnapshot.IsFresh"/> / <see cref="HeartbeatSnapshot.IsSeqMonotonic"/>），
/// 因此「新鲜度」与「seq 单调」必然基于<b>同一份快照</b>，不可能各自重新读盘得出矛盾结论。
/// 存活 = 互斥体存在 ∧ 快照新鲜 ∧ seq 单调，三者取合取（SDS §5.5）。
/// </para>
/// <para>
/// 读失败（文件不存在 / 长度不符 / CRC 不符 / 打不开）一律返回 <c>null</c>：
/// Guardian 的全部动作都由「不新鲜」驱动，因此判定必须 fail-safe ——
/// 拿不到可信心跳就当作服务已死。反过来（把坏心跳当好消息）会让 Guardian 在服务挂死时只监控、不回退。
/// </para>
/// <para>
/// <b>不看 mtime（SDS §5.5）</b>：mtime 无法区分「在写」与「5 分钟前写过一次后挂死」。
/// 后者 mtime 是「5 分钟前」，看起来只是慢；而内部 <c>ts</c> 说明的是「服务自己认为的现在」。
/// </para>
/// </remarks>
public sealed class HeartbeatReader
{
    private readonly string _path;

    /// <summary>按文件路径创建（路径不存在不报错，读取时判为不新鲜）。</summary>
    public HeartbeatReader(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = System.IO.Path.GetFullPath(path);
    }

    /// <summary>目标文件路径。</summary>
    public string Path => _path;

    /// <summary>
    /// 读一次快照；文件不存在 / 长度不符 / CRC 不符 → <c>null</c>。
    /// <b>一次判定只读一次</b>，结果交给快照上的两个判据使用。
    /// </summary>
    public HeartbeatSnapshot? Read() => HeartbeatFile.TryRead(_path, out var snapshot) ? snapshot : null;
}
