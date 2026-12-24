namespace AOOSTAR.Application.Display;

/// <summary>
/// 内置屏"已关闭/未识别"时的落点选择（SDS §5.5 / U-66 · U-69）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须有这一层</b>：②③⑤ 三个分支原先各自算落点，其中两支会落到
/// <b>已经关闭的内置矩形</b>上——结果是"切换成功、窗口不可见"，2 s 自检每一拍把窗口
/// 迁回同一个死坐标，状态条永久刷屏（计划 §6.4 的教训）。把"该摆到哪块屏"收成一个纯函数，
/// 三条路径共用同一份判据，就不再有一支能单独跑偏。
/// </para>
/// <para>
/// <b>返回的一定是<b>活动</b>矩形</b>（或<b>被活动屏完整覆盖</b>的缓存矩形）：这是本类的唯一硬约束。
/// 唯一例外是调用方传进来的 <paramref name="activeTargets"/> 本身为空——那时无解，返回 <c>null</c>，
/// 由调用方切窗口化（<c>FullscreenShell.SwitchToWindowed</c>）。
/// </para>
/// <para>
/// <b>纯函数、无 IO</b>：输入只有几何，输出只有几何。这样"缓存被覆盖 / 只剩一块 / 多屏取非主"
/// 六种形态都能在 395 上逐个断言，而不必把机器改成双屏。
/// </para>
/// </remarks>
public static class UnresolvedPlacement
{
    /// <summary>
    /// 选一处"用户看得见"的落点。
    /// </summary>
    /// <param name="cachedBuiltIn">
    /// 缓存的内置屏矩形（<c>ui-prefs</c> 的 <c>builtInRect</c>，或本拍读到的内置 target 矩形）。
    /// <b>只有被某块活动屏完整覆盖时才会被采用</b>——否则它就是一块已经关掉的屏的坐标。
    /// </param>
    /// <param name="activeTargets">当前活动屏的整屏矩形（顺序即输入顺序，用作并列时的确定性次序）。</param>
    /// <param name="primary">主屏矩形（桌面原点那块）；<c>null</c> = 调用方也没法确定主屏。</param>
    /// <param name="isRemote">是否远程会话：远程下"这套全屏形态不成立"，一律无解。</param>
    /// <returns>落点矩形；<c>null</c> = 无解（没有活动屏）。</returns>
    public static DisplayRect? Resolve(
        DisplayRect? cachedBuiltIn,
        IReadOnlyList<DisplayRect> activeTargets,
        DisplayRect? primary,
        bool isRemote)
    {
        ArgumentNullException.ThrowIfNull(activeTargets);

        // 第 0 级：远程会话连"哪块屏是内置"都不成立（RDP 自己就是一块虚拟屏），不猜。
        if (isRemote)
        {
            return null;
        }

        // ④ 无活动屏 → 无解。必须先于其他分支：空集合上做任何"取第几块"都是越界。
        if (activeTargets.Count == 0)
        {
            return null;
        }

        // ① 缓存的内置矩形被某块活动屏完整覆盖 → 用它。
        // 用 Contains 而不是 IntersectsWith：被切掉一半的落点等于"半个窗口在空气里"，
        // 而全屏摆放要的是整块屏的矩形，只有完整覆盖才能保证摆上去之后整窗可见。
        if (cachedBuiltIn is { } cached && IsUsable(cached))
        {
            foreach (var active in activeTargets)
            {
                if (active.Contains(cached))
                {
                    return cached;
                }
            }
        }

        // ③ 只剩一块活动屏 → 就是它（"非主屏那块"在这个形态下不存在，不能去挑主屏的相反面）。
        if (activeTargets.Count == 1)
        {
            return activeTargets[0];
        }

        // ② 多块活动屏 → 取"非主屏那块"。
        // 为什么不是主屏：内置屏被关掉时，用户正在看的是<b>外接</b>那块（主屏此时通常也是外接，
        // 而窗口要的是"和主屏不一样的那块"——5 寸面板与外接屏并排时，两者只有一块是主屏）。
        if (primary is { } primaryRect && IsUsable(primaryRect))
        {
            foreach (var active in activeTargets)
            {
                if (!SameBounds(active, primaryRect))
                {
                    return active;
                }
            }
        }

        // 主屏不在活动集里（例如主屏刚被拔掉）或调用方没给主屏：退回第一块活动屏。
        // 关键点是"它仍然是<b>活动</b>屏"——宁可摆到一块不是最优的活屏上，也不摆到死坐标。
        return activeTargets[0];
    }

    /// <summary>宽高都必须为正：零面积矩形摆上去等于"窗口在 0×0"，与脱屏没有区别。</summary>
    private static bool IsUsable(DisplayRect rect) => rect.Width > 0 && rect.Height > 0;

    private static bool SameBounds(DisplayRect left, DisplayRect right) =>
        left.Left == right.Left && left.Top == right.Top
        && left.Right == right.Right && left.Bottom == right.Bottom;
}
