namespace AOOSTAR.Infrastructure.Heartbeat;

/// <summary>心跳读取方（Guardian 侧，SDS §5.4 / §5.5）。</summary>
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
