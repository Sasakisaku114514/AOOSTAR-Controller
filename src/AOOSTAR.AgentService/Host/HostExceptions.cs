namespace AOOSTAR.AgentService.Host;

/// <summary>
/// 配置错误（<b>退出码 1</b>）：settings.json / capability 路径之类的输入不可用。
/// </summary>
/// <remarks>
/// 与「驱动不可用」严格区分：后者是<b>部署形态</b>（未装 PawnIO），服务仍应起来、以只读方式
/// 提供读数与能力信息；前者是<b>配置写错了</b>，继续跑只会把一个明显的错误变成一个隐性的降级。
/// </remarks>
public sealed class HostConfigurationException : Exception
{
    /// <summary>创建配置错误。</summary>
    public HostConfigurationException(string message) : base(message)
    {
    }

    /// <summary>创建配置错误（带内部异常）。</summary>
    public HostConfigurationException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>
/// 装配错误（<b>退出码 1</b>）：某个必须接线的东西没有接上。
/// </summary>
/// <remarks>
/// <b>为什么单独一个类型</b>：装配缺失与配置错误的处置相同（拒绝启动），但排查方向完全不同 ——
/// 这个类型的消息里带的是<b>依赖名</b>（<c>driver-probe</c>、<c>lease-control</c>…），
/// 指向的是代码而不是机器。
/// </remarks>
public sealed class HostCompositionException : Exception
{
    /// <summary>创建装配错误。</summary>
    /// <param name="missing">缺失的依赖名（按声明顺序）。</param>
    public HostCompositionException(IReadOnlyList<string> missing)
        : base("装配缺失：" + string.Join(", ", missing))
    {
        Missing = missing ?? throw new ArgumentNullException(nameof(missing));
    }

    /// <summary>缺失的依赖名。</summary>
    public IReadOnlyList<string> Missing { get; }
}
