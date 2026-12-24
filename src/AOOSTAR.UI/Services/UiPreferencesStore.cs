using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 启动时风扇接管的用户偏好（<c>%LOCALAPPDATA%\AOOSTARController\ui-prefs.json</c> 的 <c>fanTakeover</c>）。
/// </summary>
/// <remarks>
/// <b>为什么是三态而不是布尔</b>：布尔只能表达"自动接管 / 不接管"，但"不接管"有两种完全不同的
/// 用户意图——"每次都问我"和"永远别碰我的风扇"。合成一个 <c>false</c> 之后，用户点了「仅监控」
/// 就再也看不到询问，界面上也没有任何地方能把它改回来（设置页三选一正是靠这个区分才有意义）。
/// </remarks>
public enum FanTakeoverPreference
{
    /// <summary>启动时弹同意层询问（默认）。</summary>
    Ask = 0,

    /// <summary>启动后自动接管（连接成功后 <c>lease.acquire → fan.takeover → fan.preset</c>）。</summary>
    Always = 1,

    /// <summary>从不自动接管，只做监控。</summary>
    Never = 2,
}

/// <summary>
/// 内置屏上次成功摆放的矩形（<c>builtInRect</c>，SDS §4.4 / §5.5）。
/// </summary>
/// <remarks>
/// <para>
/// <b>它是"内置屏显式缓存的唯一介质"</b>：内置屏被「仅外接」关掉之后，平台侧读不到它的坐标，
/// 于是"用户的那块 5 寸面板上次在哪"只能靠这份缓存。调用方必须<b>先确认它被某块活动屏覆盖</b>
/// 再采用（<see cref="AOOSTAR.Application.Display.UnresolvedPlacement"/> 负责这一步）——
/// 否则窗口会被摆到一块已经关闭的屏上，"切换成功但看不见"。
/// </para>
/// <para>
/// <b><see cref="Gdi"/> 形如 <c>\\.\DISPLAY1</c>，含反斜杠</b>：写 JSON 时必须由
/// <c>Utf8JsonWriter</c> 转义。手拼会产出非法 JSON，下一次读取整份偏好都会失败
/// （语言与关闭确认跟着被重置）。
/// </para>
/// </remarks>
/// <param name="Gdi">GDI 设备名（<c>\\.\DISPLAYn</c>）。</param>
/// <param name="X">桌面坐标 X（物理像素）。</param>
/// <param name="Y">桌面坐标 Y（物理像素）。</param>
/// <param name="W">宽（物理像素）。</param>
/// <param name="H">高（物理像素）。</param>
public readonly record struct UiBuiltInRect(string Gdi, int X, int Y, int W, int H);

/// <summary>
/// 扩展态下内置屏相对主屏锚的偏移（<c>displayLayoutOffset</c>，B1.5-d）。
/// </summary>
/// <remarks>
/// <para>
/// <b>offset 相对主屏而不是"外接恒在 (0,0)"</b>（§3.5 约束变更）：「设为主屏」落地后，
/// 任何一块屏都可能成为锚。偏移只在这份缓存里暂存，采用前必须由调用方确认两块屏都活动，
/// 否则一次回滚之后按旧偏移摆屏会把内置屏摆到不存在的位置。
/// </para>
/// </remarks>
/// <param name="X">桌面坐标 X 偏移（物理像素，相对主屏锚原点）。</param>
/// <param name="Y">桌面坐标 Y 偏移（物理像素，相对主屏锚原点）。</param>
public readonly record struct UiDisplayLayoutOffset(int X, int Y);

/// <summary>
/// 悬浮框贴的是工作区的哪一条竖边（M13-C）。
/// </summary>
/// <remarks>
/// <b>只有左右两条</b>：5 寸横屏/竖屏两种形态下，上下贴边都会把读数压到任务栏或屏幕标题带附近；
/// 左右竖条才是"随时能点开、又不挡内容"的那一条。存枚举而不是坐标，
/// 是因为换分辨率后旧的对边坐标会失效，而对边的<b>语义</b>不会。
/// </remarks>
public enum FloatingEdge
{
    /// <summary>贴工作区左边。</summary>
    Left = 0,

    /// <summary>贴工作区右边。</summary>
    Right = 1,
}

/// <summary>
/// 监控刷新频率的三个可选档位（SDS E3 / 决策 P1-4）：0.5 / 1 / 2 Hz。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把"Hz"落成毫秒</b>：<c>DispatcherTimer.Interval</c> 与 <c>PeriodicTimer</c> 都吃
/// <see cref="TimeSpan"/>，UI 只在这一层做 Hz ↔ ms 的换算；配置文件里写毫秒，
/// 是因为"每秒半次"在 JSON 里只能写 0.5，而浮点比较会引入"0.5 不等于 0.5000001"这类假失败。
/// </para>
/// <para>
/// <b>按拍数计时的常量以 1 Hz 为基准</b>：<c>SettingsRefreshEveryTicks</c> /
/// <c>FanStateRefreshEveryTicks</c>（各 5 拍）在 0.5 Hz 下变成 10 s、2 Hz 下变成 2.5 s；
/// 风扇去抖（2 拍）同理。改频率时这些常量的"拍"含义不变，但墙钟时长按比例变化——
/// 调用点已逐处标注"按 1 Hz 基准"。
/// </para>
/// </remarks>
public static class UiRefreshIntervals
{
    /// <summary>0.5 Hz（每 2 s 一拍）。</summary>
    public const int SlowMs = 2000;

    /// <summary>1 Hz（每 1 s 一拍，默认值与既有行为一致）。</summary>
    public const int NormalMs = 1000;

    /// <summary>2 Hz（每 0.5 s 一拍）。</summary>
    public const int FastMs = 500;

    /// <summary>是否为受支持的档位（读盘时用它挡掉手改文件产生的野值）。</summary>
    /// <param name="milliseconds">毫秒间隔。</param>
    /// <returns>属于三档之一则 true。</returns>
    public static bool IsSupported(int milliseconds) =>
        milliseconds is SlowMs or NormalMs or FastMs;
}

/// <summary>
/// 用户级界面偏好的读写（风扇接管、退出确认、界面语言、内置屏矩形、监控刷新频率、机器型号、悬浮框、报错朗读）。
/// </summary>
/// <remarks>
/// <para>
/// 抽成接口是为了让设置页与启动编排都能拿到"同一份偏好"，且用例可以注入内存实现，
/// 不必为了断言一次写入而落到真实用户目录。
/// </para>
/// <para>
/// <b>读写都不得抛</b>：偏好是尽力而为的东西——读不出来就按默认（询问）走，写不进去就在本次
/// 会话内照常执行。让一次磁盘故障挡住启动或让设置页崩掉，是把代价从"下次再问一次"放大成
/// "打不开程序"。
/// </para>
/// </remarks>
public interface IUiPreferencesStore
{
    /// <summary>读风扇接管偏好；文件缺失/损坏/取值未知一律回 <see cref="FanTakeoverPreference.Ask"/>。</summary>
    FanTakeoverPreference Read();

    /// <summary>写风扇接管偏好（失败静默，只记 <see cref="UiLog"/>）。</summary>
    /// <param name="preference">要落盘的偏好。</param>
    void Save(FanTakeoverPreference preference);

    /// <summary>
    /// 读"关闭窗口前是否要确认"（B6）；文件缺失/损坏/字段缺失一律回 <c>true</c>。
    /// </summary>
    /// <returns><c>true</c> = 点 × 先弹确认；<c>false</c> = 直接退出。</returns>
    /// <remarks>
    /// <b>默认必须是"提示"</b>：不提示就等于让用户以为 × 只是收起窗口，而实际退出会交还风扇、
    /// 留下无人监控的界面进程之外的事实。读不懂时选"多问一句"，代价是一次点击；
    /// 猜成 <c>false</c> 的代价是用户在不被告知的情况下失去了风扇控制。
    /// </remarks>
    bool ReadConfirmOnClose();

    /// <summary>写"关闭窗口前是否要确认"（失败静默，只记 <see cref="UiLog"/>）。</summary>
    /// <param name="value"><c>false</c> = 用户勾了"以后不再提示"。</param>
    void SaveConfirmOnClose(bool value);

    /// <summary>
    /// 读界面语言（B0-3）。<c>null</c> = 用户没选过（走"系统语言 → 中文"的优先级链）。
    /// </summary>
    /// <returns>语言标记（如 <c>zh-Hans</c>/<c>en</c>）；文件缺失、字段缺失或读取失败一律 <c>null</c>。</returns>
    /// <remarks>
    /// <b>为什么缺失返回 <c>null</c> 而不是默认中文</b>：两者语义不同——<c>null</c> 是"还没选过，
    /// 请按系统语言决定"，而 <c>zh-Hans</c> 是"用户明确选了中文"。读不清时若返回中文，
    /// 英文系统上的用户第一次打开就是中文，且再也没有机会被系统语言纠正。
    /// </remarks>
    string? ReadLanguage();

    /// <summary>写界面语言（失败静默，只记 <see cref="UiLog"/>）；必须带回其余字段。</summary>
    /// <param name="language">语言标记；<c>null</c>/空串表示删掉该字段（回到"跟随系统"）。</param>
    void SaveLanguage(string? language);

    /// <summary>
    /// 读内置屏上次成功摆放的矩形（SDS §4.4 / §5.5）。
    /// </summary>
    /// <returns>
    /// 矩形；文件缺失、字段缺失、结构不符或宽高非正一律 <c>null</c>（= 没有可用的缓存）。
    /// </returns>
    /// <remarks>
    /// <b>不猜默认值</b>：没有缓存时的正确行为是"别用它"（落点交给当前活动拓扑决定），
    /// 而不是编一个 <c>(0,0,1920,1080)</c>——那会把窗口钉到主屏上，正是本缓存要修的问题。
    /// </remarks>
    UiBuiltInRect? ReadBuiltInRect();

    /// <summary>写内置屏矩形（<c>null</c> = 删除该字段）；失败静默，只记 <see cref="UiLog"/>。</summary>
    /// <param name="rect">要落盘的矩形。</param>
    void SaveBuiltInRect(UiBuiltInRect? rect);

    /// <summary>
    /// 读扩展态布局偏移（B1.5-d，相对主屏锚的 <c>int</c> x/y）。
    /// </summary>
    /// <returns>
    /// 偏移；文件缺失、字段缺失、结构不符一律 <c>null</c>（= 用户从未保存过自定义布局，
    /// 启动扩展走左/右预设）。
    /// </returns>
    /// <remarks>
    /// <b>不猜默认值</b>：没有保存过时编一个 <c>(1920, 0)</c> 出来，等于把"用户只点过预设
    /// 单选（预设本来就只记方向不记坐标）"伪装成"用户保存过这份布局"。
    /// </remarks>
    UiDisplayLayoutOffset? ReadDisplayLayoutOffset();

    /// <summary>写扩展态布局偏移（<c>null</c> = 删除该字段）；失败静默，只记 <see cref="UiLog"/>。</summary>
    /// <param name="offset">要落盘的偏移。</param>
    void SaveDisplayLayoutOffset(UiDisplayLayoutOffset? offset);

    /// <summary>
    /// 读监控刷新间隔（毫秒，SDS E3 / D3）。
    /// </summary>
    /// <returns>
    /// 三档之一（<see cref="UiRefreshIntervals"/>）；文件缺失、字段缺失、取值不在三档内一律回
    /// <see cref="UiRefreshIntervals.NormalMs"/>。
    /// </returns>
    /// <remarks>
    /// <b>未知取值为什么回到 1 Hz 而不是就近取整</b>：刷新频率直接决定每条 <c>sense.read</c> 的密度，
    /// 猜一个更快的档位会让用户在一次手改文件之后发现风扇/功耗链路变慢或变吵；
    /// 1 Hz 是本产品一直以来的行为，也是"读不懂时最不意外"的那一档。
    /// </remarks>
    int ReadRefreshIntervalMs();

    /// <summary>写监控刷新间隔（毫秒）；失败静默，只记 <see cref="UiLog"/>。</summary>
    /// <param name="milliseconds">三档之一的毫秒值。</param>
    void SaveRefreshIntervalMs(int milliseconds);

    /// <summary>
    /// 读机器型号偏好（<see cref="MachineCatalog"/> 的机型 token 映射回 <see cref="MachineModel"/>）。
    /// </summary>
    /// <returns>
    /// <see cref="MachineModel"/> 的 9 值之一；文件缺失、字段缺失、取值无法识别一律回
    /// <see cref="MachineModel.Auto"/>。旧 token <c>hx370</c> 原样返回废弃值
    /// <see cref="MachineModel.Hx370"/>——<b>本方法不做迁移</b>：迁移要连 CPU 维度一起折算
    /// （CpuModel 空时补 <c>hx370</c>），单值方法给不了，统一在 <see cref="ReadPrefs"/> 组装处经
    /// <see cref="MachineModelMigration.Normalize"/> 完成。
    /// </returns>
    /// <remarks>
    /// <b>坏值为什么回 Auto 而不是猜一个型号</b>：机型决定"用哪套机型特化参数"，
    /// 猜错的代价不是一句文案，而是按另一台机器的口径去解释读数。Auto 的含义是
    /// "按检测结果走"——它至少不会伪造一个用户没选过的型号。
    /// </remarks>
    MachineModel ReadMachineModel();

    /// <summary>
    /// 读机型偏好的来源三态（M14：软件内显式选择与否决定安装器值能否被采用）。
    /// </summary>
    /// <returns>
    /// 三态之一；文件缺失、字段缺失（旧文件）或取值无法识别一律回
    /// <see cref="MachineModelSource.Unset"/>（= 从未在软件内选过）。
    /// </returns>
    /// <remarks>
    /// <b>为什么缺省是 Unset 而不是 ExplicitAuto</b>：Unset 是"安装器值可以被采用"的唯一许可。
    /// 读不懂时猜成 ExplicitAuto，装机人写下的机型会在用户第一次打开设置页前就静默失效；
    /// 猜成 Explicit 更糟——它把"程序没记过"伪装成"用户选过具体型号"。
    /// </remarks>
    MachineModelSource ReadMachineModelSource();

    /// <summary>
    /// 读 CPU 型号偏好（<see cref="MachineCatalog"/> 的 CPU token）。
    /// </summary>
    /// <returns>
    /// 清单 token；文件缺失、字段缺失一律空串（= 自动/未识别）；
    /// 取值不在全部 CPU token 的全集里也回空串。
    /// </returns>
    /// <remarks>
    /// <para>
    /// <b>坏值为什么回空串而不是就近猜一个型号</b>：CPU 型号是"记下来的事实"，
    /// 手改坏的值没有可信度可言——猜一个等于替用户编造一条部署记录；
    /// 空串的语义（自动/未识别）至少不会说谎。
    /// </para>
    /// <para>
    /// <b>为什么这里按全集校验而不是成对校验</b>：单值读法拿不到机型维度；
    /// 成对校验（CPU 必须属于所配机型，<see cref="MachineCatalog.TryGetCpu"/>）在
    /// <see cref="ReadPrefs"/> 组装处经 <see cref="MachineModelMigration.Normalize"/> 统一做。
    /// </para>
    /// </remarks>
    string ReadCpuModel();

    /// <summary>
    /// 写整机机型档案（机型 + 来源 + CPU，<b>一次整份写回</b>；失败静默，只记 <see cref="UiLog"/>）。
    /// </summary>
    /// <param name="model">机型意愿。</param>
    /// <param name="source">来源三态（<see cref="MachineModelSource.Unset"/> 不是合法写入值）。</param>
    /// <param name="cpuToken">CPU token（空串 = 自动/未识别）。</param>
    /// <remarks>
    /// <b>为什么是"一次整份写回"而不提供单值入口</b>：三个值分开写会在中途失败时留下
    /// "型号已改、来源没改"的半状态，而来源决定是否采信安装器值——半状态的后果是
    /// 下次启动机型自己变。删除单值的 <c>SaveMachineModel</c> 是同一裁定：留着它就会有人
    /// 用它写出半状态。
    /// </remarks>
    void SaveMachineProfile(MachineModel model, MachineModelSource source, string? cpuToken);

    bool TrySaveMachineProfile(MachineModel model, MachineModelSource source, string? cpuToken)
    {
        SaveMachineProfile(model, source, cpuToken);
        return ReadMachineModel() == model && ReadMachineModelSource() == source &&
            string.Equals(ReadCpuModel(), cpuToken ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 读"仅外接时显示悬浮框"开关（M13-C）。
    /// </summary>
    /// <returns>文件缺失、字段缺失或读取失败一律 <c>true</c>（默认显示）。</returns>
    /// <remarks>
    /// <b>默认必须是开</b>：主窗口隐藏后悬浮框是用户唯一的入口。默认关掉等于"仅外接"形态下
    /// 用户既看不到主窗口、也没有任何可见的东西可点——只能靠托盘，而 Win11 会把托盘图标折进溢出区。
    /// </remarks>
    bool ReadFloatingWidgetEnabled();

    /// <summary>写"显示悬浮框"开关（失败静默，只记 <see cref="UiLog"/>）。</summary>
    /// <param name="value">要落盘的开关值。</param>
    void SaveFloatingWidgetEnabled(bool value);

    /// <summary>读悬浮框所在的显示器 GDI 名（M13-C，如 <c>\\.\DISPLAY1</c>）。</summary>
    /// <returns>GDI 名；缺失/空白/读取失败一律 <c>null</c>（回退主屏）。</returns>
    string? ReadFloatingMonitor();

    /// <summary>写悬浮框所在显示器（<c>null</c>/空串 = 删除该字段，下次回退主屏）。</summary>
    /// <param name="gdi">GDI 设备名。</param>
    void SaveFloatingMonitor(string? gdi);

    /// <summary>读悬浮框贴边方向。</summary>
    /// <returns>左右之一；缺失/取值无法识别一律 <see cref="FloatingEdge.Right"/>。</returns>
    /// <remarks>
    /// <b>默认贴右</b>：370 的外接屏在主屏右侧，右边缘离内容区最远，
    /// 收起后的 8 DIP 竖条不会压住任何操作；猜左则会和"外接屏在主屏右侧"的默认布局打架。
    /// </remarks>
    FloatingEdge ReadFloatingEdge();

    /// <summary>写悬浮框贴边方向。</summary>
    /// <param name="edge">要落盘的方向。</param>
    void SaveFloatingEdge(FloatingEdge edge);

    /// <summary>读悬浮框的纵向位置比例（0–1，按工作区可用高度）。</summary>
    /// <returns>夹到 <c>[0,1]</c> 的比例；缺失/非数/读取失败一律 <c>0.5</c>（竖直居中）。</returns>
    /// <remarks>
    /// <b>存比例而不是坐标</b>：换分辨率或任务栏高度变化后，绝对坐标可能落到工作区之外；
    /// 比例在"同一块屏"的语义下始终有效。
    /// </remarks>
    double ReadFloatingTopRatio();

    /// <summary>写悬浮框的纵向位置比例（写盘前夹到 <c>[0,1]</c>）。</summary>
    /// <param name="ratio">比例。</param>
    void SaveFloatingTopRatio(double ratio);

    /// <summary>
    /// 读"报错时哔啵啵"开关（M15）。
    /// </summary>
    /// <returns>文件缺失、字段缺失或读取失败一律 <c>true</c>（默认朗读）。</returns>
    /// <remarks>
    /// <b>默认必须是开</b>：报错的可见通道（状态条）在 10 s 后收成 <c>!</c> 标记，用户背对屏幕
    /// （本产品的典型姿态——面板挂在侧屏）时错过一条 Danger 的代价是"以为切换成功了"。
    /// 声音是唯一不看屏幕也能收到的通道，读不懂时选"读"，代价只是一声哔啵啵。
    /// </remarks>
    bool ReadBibiBoboSpeech();

    /// <summary>写"报错时哔啵啵"开关（失败静默，只记 <see cref="UiLog"/>）。</summary>
    /// <param name="value">要落盘的开关值。</param>
    void SaveBibiBoboSpeech(bool value);

    /// <summary>读小窗模式开关（缺失 / 坏文件一律 <c>false</c>）。</summary>
    // 默认实现（C# 8 DIM）：小窗模式是纯界面开关，测试里的内存桩不必为它逐个补方法；
    bool ReadCompactMode() => false;

    /// <summary>写小窗模式开关（只改这一个字段，其余偏好原样保留）。</summary>
    /// <param name="value">是否启用小窗模式。</param>
    void SaveCompactMode(bool value) { }
}

/// <summary>
/// JSON 文件实现：<c>%LOCALAPPDATA%\AOOSTARController\ui-prefs.json</c>，形如
/// <c>{ "version": 1, "fanTakeover": "ask", "confirmOnClose": true }</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么和 <c>fan-curve.json</c> 分开</b>：那份文件是"写硬件的配置"（丢了风扇会换曲线），
/// 这份只是"界面要不要多问一句"。混在一起会让一次曲线写入失败顺带丢掉用户的接管偏好。
/// </para>
/// <para>
/// <b>为什么写 <c>version</c> 却不在读时校验它</b>：当前只有一个字段，版本号的作用是让将来的
/// 读取端能识别旧文件。现在就用版本号决定"读不读"只会制造一种新的失败态（版本不认识 →
/// 整份偏好作废），而未知字段本来就该被忽略。真正决定取值的是 <c>fanTakeover</c> 的字符串。
/// </para>
/// <para>
/// <b>为什么未知取值回退到 <c>Ask</c> 而不是猜一个</b>：<c>always</c> 会写硬件。文件被手改坏、
/// 或将来新增了取值而当前版本读不懂时，唯一安全的默认是"再问一次"。
/// </para>
/// </remarks>
public sealed class JsonFileUiPreferencesStore : IUiPreferencesStore
{
    /// <summary>当前文件格式版本。</summary>
    public const int CurrentVersion = 1;

    /// <summary>文件格式版本号在 JSON 里的字段名。</summary>
    public const string VersionField = "version";

    /// <summary>风扇接管偏好在 JSON 里的字段名（与设计规格一一对应，改名等于改格式）。</summary>
    public const string FanTakeoverField = "fanTakeover";

    /// <summary>
    /// "关闭前是否确认"在 JSON 里的字段名（B6 新增）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧版本写出的文件里没有它，读到时一律按 <c>true</c>（提示）处理，
    /// 因此只加字段、不升 <see cref="CurrentVersion"/>——升版本会让旧读取端多一个"版本不认识"的失败态，
    /// 而这个字段对它们本来就该被忽略。
    /// </remarks>
    public const string ConfirmOnCloseField = "confirmOnClose";

    /// <summary>
    /// 小窗模式在 JSON 里的字段名（2026-12-02）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：缺失 = 标准窗口，与 <c>confirmOnClose</c> 同一套"只加字段不升版本"的口径。
    /// 用独立的读/写方法而不是塞进 <c>UiPrefs</c> 记录：那条记录有 14 个位置参数，
    /// 为一个界面开关动它会让所有夹具跟着改。
    /// </remarks>
    public const string CompactModeField = "compactMode";

    /// <summary>
    /// 界面语言在 JSON 里的字段名（B0-3）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：缺失 = "没选过"，读取端走优先级链，因此同样不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string LanguageField = "language";

    /// <summary>
    /// 内置屏矩形在 JSON 里的字段名（B1.5，SDS §4.4）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：缺失 = 没缓存过（落点交给活动拓扑），因此同样不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string BuiltInRectField = "builtInRect";

    /// <summary><c>builtInRect.gdi</c>（GDI 名，含反斜杠）。</summary>
    public const string BuiltInRectGdiField = "gdi";

    /// <summary><c>builtInRect.x</c>。</summary>
    public const string BuiltInRectXField = "x";

    /// <summary><c>builtInRect.y</c>。</summary>
    public const string BuiltInRectYField = "y";

    /// <summary><c>builtInRect.w</c>（不是 <c>width</c>：SDS §4.4 写死了 <c>{gdi,x,y,w,h}</c>）。</summary>
    public const string BuiltInRectWField = "w";

    /// <summary><c>builtInRect.h</c>。</summary>
    public const string BuiltInRectHField = "h";

    /// <summary>
    /// 扩展态布局偏移在 JSON 里的字段名（B1.5-d）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：缺失 = 没保存过（启动扩展走左/右预设），与 <see cref="BuiltInRectField"/>
    /// 同一条理由，不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string DisplayLayoutOffsetField = "displayLayoutOffset";

    /// <summary><c>displayLayoutOffset.x</c>。</summary>
    public const string DisplayLayoutOffsetXField = "x";

    /// <summary><c>displayLayoutOffset.y</c>。</summary>
    public const string DisplayLayoutOffsetYField = "y";

    /// <summary>
    /// 监控刷新间隔在 JSON 里的字段名（SDS E3 / D3，单位毫秒）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → 1 Hz（既有行为），因此不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string RefreshIntervalField = "refreshIntervalMs";

    /// <summary>
    /// 机器型号偏好在 JSON 里的字段名（机型接口预留）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → <see cref="MachineModel.Auto"/>（既有行为：不做机型特化），
    /// 因此不升 <see cref="CurrentVersion"/>。取值与安装器注册表同形（<c>auto|gem12|hx370</c>），
    /// 两边不需要各自维护一张映射表。
    /// </remarks>
    public const string MachineModelField = "machineModel";

    /// <summary>
    /// 机型来源三态在 JSON 里的字段名（M14）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → <see cref="MachineModelSource.Unset"/>（= 从未选过，
    /// 安装器值可以被采用），因此不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string MachineModelSourceField = "machineModelSource";

    /// <summary>
    /// CPU 型号在 JSON 里的字段名（M14，值为 <see cref="MachineCatalog"/> 的 CPU token）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → 空串（= 自动/未识别），因此不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string CpuModelField = "cpuModel";

    /// <summary>
    /// 悬浮框开关在 JSON 里的字段名（M13-C）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → <c>true</c>（默认显示），因此不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string FloatingWidgetEnabledField = "floatingWidgetEnabled";

    /// <summary>悬浮框所在显示器 GDI 名（M13-C）。</summary>
    public const string FloatingMonitorField = "floatingMonitor";

    /// <summary>悬浮框贴边方向（M13-C，<c>left|right</c>）。</summary>
    public const string FloatingEdgeField = "floatingEdge";

    /// <summary>悬浮框纵向比例（M13-C，0–1）。</summary>
    public const string FloatingTopRatioField = "floatingTopRatio";

    /// <summary>
    /// "报错时哔啵啵"开关在 JSON 里的字段名（M15）。
    /// </summary>
    /// <remarks>
    /// <b>可选字段</b>：旧文件没有它 → <c>true</c>（默认朗读），因此不升 <see cref="CurrentVersion"/>。
    /// </remarks>
    public const string BibiBoboSpeechField = "bibiBoboSpeech";

    private const string AskToken = "ask";
    private const string AlwaysToken = "always";
    private const string NeverToken = "never";
    private const string MachineAutoToken = "auto";
    private const string FloatingLeftToken = "left";
    private const string FloatingRightToken = "right";

    private readonly string _path;

    /// <summary>构造（默认路径：<c>%LOCALAPPDATA%\AOOSTARController\ui-prefs.json</c>）。</summary>
    public JsonFileUiPreferencesStore()
        : this(DefaultPath())
    {
    }

    /// <summary>构造（显式路径；用例注入临时文件）。</summary>
    /// <param name="path">文件路径。</param>
    public JsonFileUiPreferencesStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    /// <summary>默认文件路径。</summary>
    /// <returns><c>%LOCALAPPDATA%\AOOSTARController\ui-prefs.json</c>。</returns>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AOOSTARController",
        "ui-prefs.json");

    /// <inheritdoc />
    public FanTakeoverPreference Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                // 首次启动不是异常：默认"询问"正是产品要的初体验。
                return FanTakeoverPreference.Ask;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(FanTakeoverField, out var field) ||
                field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "偏好文件结构不符，按询问处理");
                return FanTakeoverPreference.Ask;
            }

            var token = field.GetString();
            switch (token)
            {
                case AlwaysToken:
                    return FanTakeoverPreference.Always;
                case NeverToken:
                    return FanTakeoverPreference.Never;
                case AskToken:
                    return FanTakeoverPreference.Ask;
                default:
                    UiLog.Write("ui.prefs", "偏好取值无法识别，按询问处理");
                    return FanTakeoverPreference.Ask;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 文件被写坏/被占用/没权限：偏好读不出来不该挡住启动。
            // 与 <see cref="Save"/> 同一条承诺——这个类型不向调用方抛异常。
            UiLog.Write("ui.prefs", "偏好读取失败，按询问处理：" + ex.GetType().Name);
            return FanTakeoverPreference.Ask;
        }
    }

    /// <inheritdoc />
    public void Save(FanTakeoverPreference preference) =>
        SavePrefs(ReadPrefs() with { FanTakeover = preference });

    /// <summary>
    /// 整份偏好的快照。
    /// </summary>
    /// <remarks>
    /// <b>为什么要有这个类型</b>：文件是整份重写的，而写入端只有一份固定的键列表。
    /// 之前每个 <c>Save*</c> 都自己"读其余字段再写"，于是每加一个字段就要改三处——
    /// B0-3 刚用这个套路修好 <c>language</c>，却把同样的坑留给了 §4.4 里已排期的
    /// <c>builtInRect</c>（B1.5 一加，三个入口都会静默丢它）。
    /// 改成"一次读全 → <c>with</c> 改一个字段 → 整份写回"后，新增字段只动这里与 Read/Write 两处。
    /// </remarks>
    public readonly record struct UiPrefs(
        FanTakeoverPreference FanTakeover,
        bool ConfirmOnClose,
        string? Language,
        UiBuiltInRect? BuiltInRect,
        UiDisplayLayoutOffset? DisplayLayoutOffset,
        int RefreshIntervalMs,
        MachineModel MachineModel,
        MachineModelSource MachineModelSource,
        string CpuModel,
        bool FloatingWidgetEnabled,
        string? FloatingMonitor,
        FloatingEdge FloatingEdge,
        double FloatingTopRatio,
        bool BibiBoboSpeech);

    /// <summary>读出整份偏好（缺字段/坏文件按各自的默认值补齐，不抛）。</summary>
    /// <remarks>
    /// <para>
    /// <b>机型与 CPU 在组装处统一做读迁移与成对校验</b>（SDS §2/§3）：三个单值 Read* 各自只做
    /// "读得懂就行"，而 hx370 旧值的迁移要连 CPU 维度一起折算（机型 Hx370 → G-FLIP-AMD 且
    /// CpuModel 空时补 hx370），成对校验（CPU 不在机型清单 → 清空）也要两个值凑齐才能判——
    /// 都只能放在这份快照的组装处，经 <see cref="MachineModelMigration.Normalize"/> 一个入口完成。
    /// </para>
    /// </remarks>
    public UiPrefs ReadPrefs()
    {
        var model = ReadMachineModel();
        var source = ReadMachineModelSource();
        var cpu = ReadCpuModel();
        (model, cpu) = MachineModelMigration.Normalize(model, cpu);

        return new(
            Read(),
            ReadConfirmOnClose(),
            ReadLanguage(),
            ReadBuiltInRect(),
            ReadDisplayLayoutOffset(),
            ReadRefreshIntervalMs(),
            model,
            source,
            cpu,
            ReadFloatingWidgetEnabled(),
            ReadFloatingMonitor(),
            ReadFloatingEdge(),
            ReadFloatingTopRatio(),
            ReadBibiBoboSpeech());
    }

    /// <summary>整份写回（唯一落盘入口）。</summary>
    public void SavePrefs(UiPrefs prefs) =>
        Write(
            prefs.FanTakeover,
            prefs.ConfirmOnClose,
            prefs.Language,
            prefs.BuiltInRect,
            prefs.DisplayLayoutOffset,
            prefs.RefreshIntervalMs,
            prefs.MachineModel,
            prefs.MachineModelSource,
            prefs.CpuModel,
            prefs.FloatingWidgetEnabled,
            prefs.FloatingMonitor,
            prefs.FloatingEdge,
            prefs.FloatingTopRatio,
            prefs.BibiBoboSpeech);

    /// <inheritdoc />
    public bool ReadConfirmOnClose()
    {
        try
        {
            if (!File.Exists(_path))
            {
                // 首次启动 / 旧版本没写过这项：默认提示。
                return true;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                UiLog.Write("ui.prefs", "偏好文件结构不符，关闭确认按提示处理");
                return true;
            }

            if (!document.RootElement.TryGetProperty(ConfirmOnCloseField, out var field))
            {
                // 旧文件（只有 fanTakeover）：字段缺失是合法状态，不是损坏，不记日志以免制造噪音。
                return true;
            }

            return field.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => LogAndPrompt(),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与 Read 同一条承诺：偏好读不出来不该挡住启动，也不该让关窗路径抛。
            UiLog.Write("ui.prefs", "关闭确认偏好读取失败，按提示处理：" + ex.GetType().Name);
            return true;
        }
    }

    /// <inheritdoc />
    public void SaveConfirmOnClose(bool value) =>
        SavePrefs(ReadPrefs() with { ConfirmOnClose = value });

    /// <inheritdoc />
    public bool ReadCompactMode()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return false;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(CompactModeField, out var field))
            {
                // 旧文件没有这个字段：合法状态（标准窗口），不记日志。
                return false;
            }

            return field.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "compact-mode-read-failed, fallback=standard: " + ex.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    public void SaveCompactMode(bool value)
    {
        try
        {
            // 只改一个字段：把现有 JSON 当节点树改完写回，其余字段（含将来新增的）原样保留。
            JsonObject root;
            if (File.Exists(_path))
            {
                // 文件坏了也要能写：这条开关只表达「下次用什么窗口」，不该被一份坏 JSON 卡死。
                try
                {
                    root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? new JsonObject();
                }
                catch (JsonException)
                {
                    UiLog.Write("ui.prefs", "prefs-parse-failed-rebuild (compactMode)");
                    root = new JsonObject();
                }
            }
            else
            {
                root = new JsonObject();
            }

            root[VersionField] = CurrentVersion;
            root[CompactModeField] = value;

            Commit(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "compact-mode-write-failed: " + ex.GetType().Name);
        }
    }

    /// <inheritdoc />
    public string? ReadLanguage()
    {
        try
        {
            if (!File.Exists(_path))
            {
                // 首次启动 / 旧版本没写过：null = 没选过，交给优先级链。
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(LanguageField, out var field))
            {
                return null;
            }

            return field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
                ? field.GetString()
                : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与 Read 同一条承诺：偏好读不出来不该挡住启动。语言读不出就按"没选过"走系统语言。
            UiLog.Write("ui.prefs", "语言偏好读取失败，按未选择处理：" + ex.GetType().Name);
            return null;
        }
    }

    /// <inheritdoc />
    public void SaveLanguage(string? language) =>
        SavePrefs(ReadPrefs() with { Language = language });

    /// <inheritdoc />
    public UiBuiltInRect? ReadBuiltInRect()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(BuiltInRectField, out var field) ||
                field.ValueKind != JsonValueKind.Object)
            {
                // 字段缺失（旧文件）是常态，不是损坏：不记日志以免每次启动制造噪音。
                return null;
            }

            var gdi = field.TryGetProperty(BuiltInRectGdiField, out var gdiField)
                && gdiField.ValueKind == JsonValueKind.String
                ? gdiField.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(gdi)
                || !TryInt(field, BuiltInRectXField, out var x)
                || !TryInt(field, BuiltInRectYField, out var y)
                || !TryInt(field, BuiltInRectWField, out var w)
                || !TryInt(field, BuiltInRectHField, out var h))
            {
                UiLog.Write("ui.prefs", "内置屏矩形结构不符，按无缓存处理");
                return null;
            }

            // 零面积矩形不是"一块屏"：与其拿它去摆窗口，不如当作没有缓存。
            return w > 0 && h > 0 ? new UiBuiltInRect(gdi, x, y, w, h) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "内置屏矩形读取失败，按无缓存处理：" + ex.GetType().Name);
            return null;
        }

        static bool TryInt(JsonElement element, string name, out int value)
        {
            value = 0;
            return element.TryGetProperty(name, out var field)
                && field.ValueKind == JsonValueKind.Number
                && field.TryGetInt32(out value);
        }
    }

    /// <inheritdoc />
    public void SaveBuiltInRect(UiBuiltInRect? rect) =>
        SavePrefs(ReadPrefs() with { BuiltInRect = rect });

    /// <inheritdoc />
    public UiDisplayLayoutOffset? ReadDisplayLayoutOffset()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(DisplayLayoutOffsetField, out var field) ||
                field.ValueKind != JsonValueKind.Object)
            {
                // 字段缺失（旧文件）是常态：不记日志，以免每次启动制造噪音。
                return null;
            }

            if (!TryInt(field, DisplayLayoutOffsetXField, out var x)
                || !TryInt(field, DisplayLayoutOffsetYField, out var y))
            {
                UiLog.Write("ui.prefs", "布局偏移结构不符，按未保存处理");
                return null;
            }

            return new UiDisplayLayoutOffset(x, y);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与 Read 同一条承诺：偏好读不出来不该挡住启动。偏移读不出就按预设走。
            UiLog.Write("ui.prefs", "布局偏移读取失败，按未保存处理：" + ex.GetType().Name);
            return null;
        }

        static bool TryInt(JsonElement element, string name, out int value)
        {
            value = 0;
            return element.TryGetProperty(name, out var field)
                && field.ValueKind == JsonValueKind.Number
                && field.TryGetInt32(out value);
        }
    }

    /// <inheritdoc />
    public void SaveDisplayLayoutOffset(UiDisplayLayoutOffset? offset) =>
        SavePrefs(ReadPrefs() with { DisplayLayoutOffset = offset });

    /// <inheritdoc />
    public int ReadRefreshIntervalMs()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return UiRefreshIntervals.NormalMs;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(RefreshIntervalField, out var field))
            {
                // 字段缺失（旧文件）是常态：按 1 Hz（既有行为）处理，不记日志以免每次启动制造噪音。
                return UiRefreshIntervals.NormalMs;
            }

            if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt32(out var milliseconds))
            {
                UiLog.Write("ui.prefs", "刷新间隔结构不符，按 1 Hz 处理");
                return UiRefreshIntervals.NormalMs;
            }

            if (UiRefreshIntervals.IsSupported(milliseconds))
            {
                return milliseconds;
            }

            UiLog.Write("ui.prefs", "刷新间隔取值不在三档内，按 1 Hz 处理");
            return UiRefreshIntervals.NormalMs;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与 Read 同一条承诺：偏好读不出来不该挡住启动，也不该让刷新节拍停在半截。
            UiLog.Write("ui.prefs", "刷新间隔读取失败，按 1 Hz 处理：" + ex.GetType().Name);
            return UiRefreshIntervals.NormalMs;
        }
    }

    /// <inheritdoc />
    public void SaveRefreshIntervalMs(int milliseconds) =>
        SavePrefs(ReadPrefs() with
        {
            // 调用方只该传三档之一（设置页三选一）；传野值时落默认档，避免把非法间隔写进文件
            // 之后每次启动都要走一次"取值不在三档内"的日志。
            RefreshIntervalMs = UiRefreshIntervals.IsSupported(milliseconds)
                ? milliseconds
                : UiRefreshIntervals.NormalMs,
        });

    /// <inheritdoc />
    public MachineModel ReadMachineModel()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return MachineModel.Auto;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(MachineModelField, out var field))
            {
                // 字段缺失（旧文件/从未选过）= 自动，属于常态，不记日志以免每次启动制造噪音。
                return MachineModel.Auto;
            }

            if (field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "机型取值结构不符，按自动处理");
                return MachineModel.Auto;
            }

            var token = field.GetString();
            var model = MachineModelTokens.FromToken(token);

            // 9 值全集的映射收口在 MachineModelTokens（含旧 token hx370 → 废弃值 Hx370 原样返回，
            // 不在这里做映射：迁移要连 CPU 维度一起折算，单值方法给不了，统一在
            // ReadPrefs 组装处经 MachineModelMigration.Normalize 完成）。
            // 这里只补"认不出的野值留一条日志"的既有语义（auto 是合法值，不走日志分支）。
            if (model != MachineModel.Auto)
            {
                return model;
            }

            return string.Equals(token, MachineAutoToken, StringComparison.OrdinalIgnoreCase)
                ? MachineModel.Auto
                : LogAndAuto();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与其余 Read* 同一条承诺：偏好读不出来不该挡住启动，机型退回"按检测走"。
            UiLog.Write("ui.prefs", "机型偏好读取失败，按自动处理：" + ex.GetType().Name);
            return MachineModel.Auto;
        }
    }

    /// <inheritdoc />
    public MachineModelSource ReadMachineModelSource()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return MachineModelSource.Unset;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(MachineModelSourceField, out var field))
            {
                // 字段缺失（旧文件/从未选过）是常态，不是损坏：不记日志以免每次启动制造噪音。
                return MachineModelSource.Unset;
            }

            if (field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "机型来源取值结构不符，按未选择处理"); // i18n:ignore 诊断日志
                return MachineModelSource.Unset;
            }

            return MachineModelSourceTokens.FromToken(field.GetString());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与其余 Read* 同一条承诺：偏好读不出来不该挡住启动。来源读不出按"没选过"走，
            // 让安装器值有机会被采用——那是比"永远不采用"更接近用户意愿的猜测。
            UiLog.Write("ui.prefs", "机型来源读取失败，按未选择处理：" + ex.GetType().Name); // i18n:ignore 诊断日志
            return MachineModelSource.Unset;
        }
    }

    /// <inheritdoc />
    public string ReadCpuModel()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return string.Empty;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(CpuModelField, out var field))
            {
                // 字段缺失（旧文件/从未选过）是常态：空串 = 自动/未识别，不记日志。
                return string.Empty;
            }

            if (field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "CPU 型号取值结构不符，按未识别处理"); // i18n:ignore 诊断日志
                return string.Empty;
            }

            var token = field.GetString();
            if (string.IsNullOrWhiteSpace(token))
            {
                return string.Empty;
            }

            // 坏值（不在全部 CPU token 全集里的 token）回空串 = 回自动：CPU 型号只用于记录与显示，
            // 但"记着一条不存在的型号"与"没识别出来"必须可区分——前者是文件被手改了，
            // 回空串至少不会让摘要一直显示一个没人选过的型号。
            // 全集校验（auto 聚合 = 全部 CPU token + other）；成对校验在 ReadPrefs 组装处做。
            return MachineCatalog.TryGetCpu(MachineModel.Auto, token, out _) ? token : LogAndUnknownCpu();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与其余 Read* 同一条承诺：偏好读不出来不该挡住启动，CPU 型号退回"未识别"。
            UiLog.Write("ui.prefs", "CPU 型号读取失败，按未识别处理：" + ex.GetType().Name); // i18n:ignore 诊断日志
            return string.Empty;
        }
    }

    /// <inheritdoc />
    public void SaveMachineProfile(MachineModel model, MachineModelSource source, string? cpuToken) =>
        TrySaveMachineProfile(model, source, cpuToken);

    public bool TrySaveMachineProfile(MachineModel model, MachineModelSource source, string? cpuToken)
    {
        try
        {
            // Modify a single snapshot. A failed read must not silently reset other preferences.
            JsonObject root;
            try
            {
                root = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject ?? throw new JsonException();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                root = new JsonObject();
            }
            root[VersionField] = CurrentVersion;
            root[MachineModelField] = ToMachineToken(model);
            root[MachineModelSourceField] = MachineModelSourceTokens.ToToken(
                Enum.IsDefined(source) && source != MachineModelSource.Unset ? source : MachineModelSource.ExplicitAuto);
            root[CpuModelField] = CanonicalCpuToken(model, cpuToken);
            Commit(root.ToJsonString());
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "machine-profile-write-failed: " + ex.GetType().Name);
            return false;
        }
    }

    private void Commit(string json) => Commit(System.Text.Encoding.UTF8.GetBytes(json));

    private void Commit(ReadOnlySpan<byte> json)
    {
        var path = Path.GetFullPath(_path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Path.GetRandomFileName());
        bool created = false;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                file.Write(json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    /// <summary>
    /// CPU token 的落盘形态：去空白 + 转小写；空白或与机型不成对（不在该机型清单里）的值折成空串。
    /// </summary>
    /// <param name="model">同一次写入的机型意愿（成对校验的另一半）。</param>
    /// <param name="cpuToken">调用方给的 token。</param>
    /// <returns>清单内的小写 token，或空串（= 自动/未指定）。</returns>
    /// <remarks>
    /// <b>为什么不在这里 Fail 非法 token</b>：偏好存储的契约是"尽力而为、不抛"（见接口）；
    /// 白名单校验的强约束属于安装脚本（非法值直接失败）与调用方（设置页只从所选机型的清单里取值），
    /// 存储层只能保证写进去的东西下一次读回来仍然成立。
    /// </remarks>
    private static string CanonicalCpuToken(MachineModel model, string? cpuToken) =>
        string.IsNullOrWhiteSpace(cpuToken) || !MachineCatalog.TryGetCpu(model, cpuToken, out _)
            ? string.Empty
            : cpuToken.Trim().ToLowerInvariant();

    private static MachineModel LogAndAuto()
    {
        // 手改成别的型号串（或将来新增了本版本不认识的取值）：不猜，退回"按检测走"。
        UiLog.Write("ui.prefs", "机型取值无法识别，按自动处理");
        return MachineModel.Auto;
    }

    private static string LogAndUnknownCpu()
    {
        // token 在清单之外（手改/未来新值）：回空串（= 未识别），不猜型号。
        UiLog.Write("ui.prefs", "CPU 型号取值无法识别，按未识别处理"); // i18n:ignore 诊断日志
        return string.Empty;
    }

    /// <inheritdoc />
    public bool ReadFloatingWidgetEnabled()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return true;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(FloatingWidgetEnabledField, out var field))
            {
                // 字段缺失（旧文件）= 默认开，属于常态：不记日志，以免每次启动制造噪音。
                return true;
            }

            return field.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,

                // 类型被手改坏时回"开"：这一项关掉后 ExternalOnly 下主窗口必须保持可见，
                // 猜错成 false 的代价是用户以为界面全没了。
                _ => LogAndFloatingEnabled(),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与其余 Read* 同一条承诺：偏好读不出来不该挡住启动。
            UiLog.Write("ui.prefs", "悬浮框开关读取失败，按显示处理：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
            return true;
        }
    }

    /// <inheritdoc />
    public void SaveFloatingWidgetEnabled(bool value) =>
        SavePrefs(ReadPrefs() with { FloatingWidgetEnabled = value });

    /// <inheritdoc />
    public string? ReadFloatingMonitor()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(FloatingMonitorField, out var field))
            {
                // 缺失 = 用户没拖过（回退主屏），不是损坏。
                return null;
            }

            if (field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "悬浮框显示器结构不符，按主屏处理"); // i18n:ignore 诊断日志，不进界面
                return null;
            }

            var gdi = field.GetString();
            return string.IsNullOrWhiteSpace(gdi) ? null : gdi;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "悬浮框显示器读取失败，按主屏处理：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
            return null;
        }
    }

    /// <inheritdoc />
    public void SaveFloatingMonitor(string? gdi) =>
        SavePrefs(ReadPrefs() with { FloatingMonitor = string.IsNullOrWhiteSpace(gdi) ? null : gdi });

    /// <inheritdoc />
    public FloatingEdge ReadFloatingEdge()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return FloatingEdge.Right;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(FloatingEdgeField, out var field))
            {
                return FloatingEdge.Right;
            }

            if (field.ValueKind != JsonValueKind.String)
            {
                UiLog.Write("ui.prefs", "悬浮框贴边结构不符，按贴右处理"); // i18n:ignore 诊断日志，不进界面
                return FloatingEdge.Right;
            }

            return field.GetString() switch
            {
                FloatingLeftToken => FloatingEdge.Left,
                FloatingRightToken => FloatingEdge.Right,
                _ => LogAndRightEdge(),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "悬浮框贴边读取失败，按贴右处理：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
            return FloatingEdge.Right;
        }
    }

    /// <inheritdoc />
    public void SaveFloatingEdge(FloatingEdge edge) =>
        SavePrefs(ReadPrefs() with
        {
            // 枚举被强转成野值时落默认边，避免写出一个本版本自己都读不懂的标记。
            FloatingEdge = Enum.IsDefined(edge) ? edge : FloatingEdge.Right,
        });

    /// <inheritdoc />
    public double ReadFloatingTopRatio()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return DefaultTopRatio;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(FloatingTopRatioField, out var field))
            {
                return DefaultTopRatio;
            }

            if (field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var ratio))
            {
                UiLog.Write("ui.prefs", "悬浮框比例结构不符，按居中处理"); // i18n:ignore 诊断日志，不进界面
                return DefaultTopRatio;
            }

            // NaN/Infinity 会让后面的坐标计算全部失效（WPF 直接抛 InvalidOperationException）。
            return double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) : DefaultTopRatio;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("ui.prefs", "悬浮框比例读取失败，按居中处理：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
            return DefaultTopRatio;
        }
    }

    /// <inheritdoc />
    public void SaveFloatingTopRatio(double ratio) =>
        SavePrefs(ReadPrefs() with
        {
            FloatingTopRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0, 1) : DefaultTopRatio,
        });

    /// <summary>悬浮框纵向比例的默认值（竖直居中，紧邻用户视线高度）。</summary>
    private const double DefaultTopRatio = 0.5;

    /// <inheritdoc />
    public bool ReadBibiBoboSpeech()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return true;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(BibiBoboSpeechField, out var field))
            {
                // 字段缺失（旧文件）= 默认朗读，属于常态：不记日志，以免每次启动制造噪音。
                return true;
            }

            return field.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,

                // 类型被手改坏时回"读"：与悬浮框开关同一裁定——默认值的语义是"多一个通知通道"，
                // 猜成 false 等于让一次文件损坏悄悄关掉报错的听觉通道。
                _ => LogAndBibiSpeech(),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 与其余 Read* 同一条承诺：偏好读不出来不该挡住启动。
            UiLog.Write("ui.prefs", "报错朗读开关读取失败，按朗读处理：" + ex.GetType().Name); // i18n:ignore 诊断日志，不进界面
            return true;
        }
    }

    /// <inheritdoc />
    public void SaveBibiBoboSpeech(bool value) =>
        SavePrefs(ReadPrefs() with { BibiBoboSpeech = value });

    private static bool LogAndFloatingEnabled()
    {
        // 取值类型不认识（被手改成字符串/数字等）：唯一安全的解释是"还是显示"。
        UiLog.Write("ui.prefs", "悬浮框开关取值无法识别，按显示处理"); // i18n:ignore 诊断日志，不进界面
        return true;
    }

    private static bool LogAndBibiSpeech()
    {
        // 取值类型不认识（被手改成字符串/数字等）：唯一安全的解释是"还是朗读"。
        UiLog.Write("ui.prefs", "报错朗读开关取值无法识别，按朗读处理"); // i18n:ignore 诊断日志，不进界面
        return true;
    }

    private static FloatingEdge LogAndRightEdge()
    {
        UiLog.Write("ui.prefs", "悬浮框贴边取值无法识别，按贴右处理"); // i18n:ignore 诊断日志，不进界面
        return FloatingEdge.Right;
    }

    private static bool LogAndPrompt()
    {
        // 取值类型不认识（被手改成字符串/数字等）：唯一安全的解释是"还是提示吧"。
        UiLog.Write("ui.prefs", "关闭确认取值无法识别，按提示处理");
        return true;
    }

    /// <summary>
    /// 整份落盘（所有字段总是一起写）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么用 <see cref="Utf8JsonWriter"/> 而不是字符串拼接</b>（B0-3 落实 SDS §4.4）：
    /// 手拼不会转义。即将落盘的 <c>builtInRect.gdi</c> 形如 <c>\\.\DISPLAY1</c>，直接拼进去就是
    /// 非法 JSON（<c>\.</c> 不是合法转义）→ 下次 <see cref="Read"/> 走 <c>JsonDocument.Parse</c> 抛异常
    /// → catch 回默认值 → <b>语言与确认偏好一起被"重置"</b>。这类损坏只在"存过 GDI 名"的机器上出现，
    /// 本地开发永远复现不了。writer 负责转义，同时保留"键名是常量、不交给序列化器的命名策略"这一点。
    /// </para>
    /// <para>
    /// <b>字段顺序固定</b>：<c>version / fanTakeover / confirmOnClose / language / builtInRect /
    /// displayLayoutOffset / refreshIntervalMs / machineModel / machineModelSource / cpuModel /
    /// floatingWidgetEnabled / floatingMonitor / floatingEdge / floatingTopRatio / bibiBoboSpeech</c>。
    /// 文件是人工排障时会看的东西，顺序稳定才好 diff。
    /// </para>
    /// </remarks>
    private void Write(
        FanTakeoverPreference preference,
        bool confirmOnClose,
        string? language,
        UiBuiltInRect? builtInRect,
        UiDisplayLayoutOffset? displayLayoutOffset,
        int refreshIntervalMs,
        MachineModel machineModel,
        MachineModelSource machineModelSource,
        string cpuModel,
        bool floatingWidgetEnabled,
        string? floatingMonitor,
        FloatingEdge floatingEdge,
        double floatingTopRatio,
        bool bibiBoboSpeech)
    {
        try
        {
            var compactMode = ReadCompactMode();
            using var stream = new MemoryStream();
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteNumber(VersionField, CurrentVersion);
            writer.WriteString(FanTakeoverField, ToToken(preference));
            writer.WriteBoolean(ConfirmOnCloseField, confirmOnClose);
            writer.WriteBoolean(CompactModeField, compactMode);

            // null / 空白 = "没选过"：直接不写字段，读取端才会走优先级链。
            if (!string.IsNullOrWhiteSpace(language))
            {
                writer.WriteString(LanguageField, language);
            }

            // builtInRect.gdi 是 "\.\DISPLAY1"（含反斜杠）：必须是 writer 来转义，
            // 手拼会写出非法 JSON，下一次读取整份偏好直接失败（语言与确认偏好一起被重置）。
            if (builtInRect is { } rect && !string.IsNullOrWhiteSpace(rect.Gdi))
            {
                writer.WriteStartObject(BuiltInRectField);
                writer.WriteString(BuiltInRectGdiField, rect.Gdi);
                writer.WriteNumber(BuiltInRectXField, rect.X);
                writer.WriteNumber(BuiltInRectYField, rect.Y);
                writer.WriteNumber(BuiltInRectWField, rect.W);
                writer.WriteNumber(BuiltInRectHField, rect.H);
                writer.WriteEndObject();
            }

            // 偏移是纯 int 对（无字符串），不存在转义风险；写不写只由"是否保存过"决定。
            if (displayLayoutOffset is { } offset)
            {
                writer.WriteStartObject(DisplayLayoutOffsetField);
                writer.WriteNumber(DisplayLayoutOffsetXField, offset.X);
                writer.WriteNumber(DisplayLayoutOffsetYField, offset.Y);
                writer.WriteEndObject();
            }

            writer.WriteNumber(RefreshIntervalField, refreshIntervalMs);
            writer.WriteString(MachineModelField, ToMachineToken(machineModel));
            // 来源三态总是落盘：缺字段与显式 unset 对读取端是同一个语义（没选过），
            // 但落一个显式值能让"这个文件被本版本写过"在人工排障时一眼可辨。
            writer.WriteString(MachineModelSourceField, MachineModelSourceTokens.ToToken(machineModelSource));
            // CPU token 空串也总是落盘：与 machineModelSource 对称，字段存在但为空 =
            // "自动/未识别"，与"字段缺失（旧文件）"在 diff 里可区分。
            writer.WriteString(CpuModelField, cpuModel);
            writer.WriteBoolean(FloatingWidgetEnabledField, floatingWidgetEnabled);

            // GDI 名与 builtInRect 同构（含反斜杠），同样只能交给 writer 转义。
            if (!string.IsNullOrWhiteSpace(floatingMonitor))
            {
                writer.WriteString(FloatingMonitorField, floatingMonitor);
            }

            writer.WriteString(FloatingEdgeField, floatingEdge == FloatingEdge.Left ? FloatingLeftToken : FloatingRightToken);
            writer.WriteNumber(
                FloatingTopRatioField,
                double.IsFinite(floatingTopRatio) ? Math.Clamp(floatingTopRatio, 0, 1) : DefaultTopRatio);
            writer.WriteBoolean(BibiBoboSpeechField, bibiBoboSpeech);

            writer.WriteEndObject();
            writer.Flush();
            Commit(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 写不进去就静默：本次会话已经按用户的选择执行了，下次启动会再问一次。
            // 拦住"一切"而不是只拦 IO/权限：接口承诺过不抛（<see cref="Save"/>），
            // 路径过长、设备被拔出、只在某些 .NET 版本上才抛的 ArgumentException 都属于同一类
            // "偏好是尽力而为"的失败——让一次落盘失败冒到设置页，是把可选功能变成错误。
            UiLog.Write("ui.prefs", "偏好写入失败：" + ex.GetType().Name);
        }
    }

    private static string ToToken(FanTakeoverPreference preference) => preference switch
    {
        FanTakeoverPreference.Always => AlwaysToken,
        FanTakeoverPreference.Never => NeverToken,
        _ => AskToken,
    };

    /// <summary>
    /// 型号 → JSON 标记（与安装器注册表值同形；映射的唯一出口在 <see cref="MachineModelTokens"/>）。
    /// </summary>
    /// <param name="model">型号。</param>
    /// <returns><c>auto</c> / 机型 token（9 值全集，含废弃值 <c>hx370</c> 的读写往返形态）。</returns>
    private static string ToMachineToken(MachineModel model) => MachineModelTokens.ToToken(model);
}
