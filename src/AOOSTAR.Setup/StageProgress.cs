// M11-G G1b：进度真源与 `###` 行分类（纯函数，安装器产品路径与用例共用同一份实现）。
//
// 为什么要独立成文件：`Program.cs` 是 WinExe + 自绘 GDI，测试没法直接跑它；而进度与
// "这行输出该不该推进进度"恰恰是最容易被改坏、又最难在真机上复现的两件事。把判据抽成
// 无状态纯函数，测试就与产品走同一条语句，而不是另写一份"测试专用逻辑"。
namespace AOOSTAR.Setup;

/// <summary>安装/卸载脚本一行输出（以 <c>### </c> 开头）的语义分类。</summary>
internal enum StageLineKind
{
    /// <summary>正常阶段打点：<c>### [n] key :: detail</c>——只有这一类推进进度。</summary>
    Stage,

    /// <summary>回滚提示：<c>### rolling back...</c>（脚本里是英文）或 <c>### 回滚…</c>。</summary>
    Rollback,

    /// <summary>失败原因原文：<c>### INSTALL FAILED :: &lt;why&gt;</c>——保持原样显示。</summary>
    Failed,

    /// <summary>结构化失败码：<c>### FAILKEY &lt;key&gt; &lt;json-args&gt;</c>（G2 起由脚本产出）。</summary>
    FailKey,

    /// <summary>其它 <c>###</c> 行（TOTAL、调试行等）：不推进、不改状态。</summary>
    Unknown,
}

/// <summary>阶段进度与 <c>###</c> 行解析的纯函数集合（M11-G G1b）。</summary>
internal static class StageProgress
{
    /// <summary>进度条上限：最后几步（回滚清理）不占进度，到 97% 为止。</summary>
    internal const int MaxPercent = 97;

    /// <summary>
    /// 下一个进度值：<b>只升不降</b>，并钳在 <c>[0, 97]</c>。
    /// </summary>
    /// <remarks>
    /// <b>为什么不用"已见最大序号 × 97 / 总数"</b>：脚本里 <c>T</c> 的调用分布在函数体内，
    /// 行号顺序不等于执行顺序，总数也会随分支变化；按序号折算会在第 27 步就封顶 97%
    /// （本次修复前的实况），后 43 步进度条纹丝不动。真源改为阶段表自带的 <c>Percent</c>，
    /// 表是人按"用户看到哪一步"排的，分支跳过时最坏只是少走一格。
    /// <b>为什么取 max 而不是直接赋值</b>：表可以按语义排序、执行顺序受分支影响，
    /// 直接赋值会在乱序到达时让进度条倒退——那是比"慢一点"更糟的观感。
    /// </remarks>
    internal static int NextPercent(int current, int mapped) =>
        Math.Max(current, Math.Min(Math.Max(mapped, 0), MaxPercent));

    /// <summary>把一行输出分类（见 <see cref="StageLineKind"/>）。</summary>
    internal static StageLineKind Classify(string? line)
    {
        if (string.IsNullOrEmpty(line) || !line.StartsWith("### ", StringComparison.Ordinal))
        {
            return StageLineKind.Unknown;
        }

        string rest = line[4..];
        if (rest.StartsWith("FAILKEY ", StringComparison.Ordinal))
        {
            return StageLineKind.FailKey;
        }

        if (rest.StartsWith("INSTALL FAILED", StringComparison.Ordinal))
        {
            return StageLineKind.Failed;
        }

        // 脚本里回滚行是英文 `### rolling back...`；中文写法一并认下，免得将来本地化后静默失效。
        if (rest.StartsWith("rolling back", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith("回滚", StringComparison.Ordinal))
        {
            return StageLineKind.Rollback;
        }

        // 阶段行的判据是"有 :: 分隔"；序号可选（早年的脚本没有序号）。
        return rest.Contains(" :: ", StringComparison.Ordinal)
            ? StageLineKind.Stage
            : StageLineKind.Unknown;
    }

    /// <summary>从阶段行里拆出序号、键与详情；不是阶段行返回 <c>false</c>。</summary>
    internal static bool TryParseStage(string line, out int seq, out string key, out string detail)
    {
        seq = 0;
        key = string.Empty;
        detail = string.Empty;
        if (Classify(line) != StageLineKind.Stage)
        {
            return false;
        }

        const string Prefix = "### ";
        int cursor = Prefix.Length;
        if (line.Length > cursor && line[cursor] == '[')
        {
            int close = line.IndexOf(']', cursor);
            if (close > cursor && int.TryParse(line[(cursor + 1)..close], out int parsed))
            {
                seq = parsed;
                cursor = close + 1;
                while (cursor < line.Length && line[cursor] == ' ')
                {
                    cursor++;
                }
            }
        }

        int split = line.IndexOf(" :: ", cursor, StringComparison.Ordinal);
        if (split < 0)
        {
            return false;
        }

        key = line[cursor..split].Trim();
        detail = line[(split + 4)..].Trim();
        return key.Length > 0;
    }

    /// <summary>
    /// 从整段输出里取<b>最后一条</b> <c>### FAILKEY &lt;key&gt; &lt;args&gt;</c>。
    /// </summary>
    /// <remarks>
    /// 取最后一条：一次安装原则上只有一个失败点，但"回滚后自动重试"可能追加第二条，
    /// 后出现的才是用户真正看到的那个结局。没有该行时返回 <c>false</c>——失败页退回原文，
    /// 不因为缺少结构化信息而少给线索。
    /// </remarks>
    internal static bool TryParseFailKey(string? output, out string key, out string args)
    {
        key = string.Empty;
        args = string.Empty;
        if (string.IsNullOrEmpty(output))
        {
            return false;
        }

        const string Prefix = "### FAILKEY ";
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (!line.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            string rest = line[Prefix.Length..].Trim();
            int space = rest.IndexOf(' ');
            string candidate = space < 0 ? rest : rest[..space];
            if (candidate.Length == 0)
            {
                continue;
            }

            key = candidate;
            args = space < 0 ? string.Empty : rest[(space + 1)..].Trim();
        }

        return key.Length > 0;
    }
}
