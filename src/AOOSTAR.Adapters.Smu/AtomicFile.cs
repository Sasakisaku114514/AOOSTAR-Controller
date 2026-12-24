using System.Text;

namespace AOOSTAR.Adapters.Smu;

/// <summary>
/// 安全关键小文件的原子替换（SDS v1.2 §8.7.1 P0-2）：临时文件 → flush(true) → <see cref="File.Replace(string, string, string?)"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能原地截断重写</b>：pending 与固件基线都是"崩溃后要能判定状态"的文件。
/// 原地截断的窗口里进程被杀会留下不可解析的文件——pending 落进"四态都归不进去"的死锁，
/// 基线落进"永远读不到"的假缺失。
/// </para>
/// <para>
/// 失败一律抛给调用方（<see cref="IOException"/> / <see cref="UnauthorizedAccessException"/> /
/// <see cref="NotSupportedException"/>），由调用方决定"拒写"还是"降级"。这里不吞异常：
/// 吞掉会让调用方把"没写进去"当成"写进去了"。
/// </para>
/// </remarks>
internal static class AtomicFile
{
    /// <summary>原子写入（覆盖）。</summary>
    /// <param name="path">目标文件路径。</param>
    /// <param name="content">完整内容（UTF-8）。</param>
    internal static void Write(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 临时文件放同目录：跨卷时 File.Replace 会失败，同目录保证同一卷。
        var temp = path + ".tmp";
        var moved = false;
        try
        {
            using (var stream = new FileStream(
                       temp,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                var bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            moved = true;
        }
        finally
        {
            if (!moved)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>尽力删除临时文件（不掩盖调用方正在处理的真实异常）。</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响判定：下一次写用 FileMode.Create 覆盖同名临时文件。
        }
    }
}
