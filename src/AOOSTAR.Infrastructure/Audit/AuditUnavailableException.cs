using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计不可用（<see cref="ErrorCode.AuditUnavailable"/> = 1013）。
/// </summary>
/// <remarks>
/// <para>
/// 抛出即代表<b>写类 op 必须被拒绝</b>（SDS §7 规则 5 fail-closed）：没有审计的写入等于
/// 无人可查的状态变更，宁可不做。读类 op 不走这个异常（读失败 fail-open + UI 横幅）。
/// </para>
/// <para>
/// 携带错误码而不是让调用方猜异常类型：错误码是 IPC 契约，会一路传到 UI 与事件日志。
/// </para>
/// </remarks>
public sealed class AuditUnavailableException : Exception
{
    /// <summary>按消息创建。</summary>
    public AuditUnavailableException(string message)
        : base(message) => Code = ErrorCode.AuditUnavailable;

    /// <summary>按错误码与消息创建。</summary>
    public AuditUnavailableException(ErrorCode code, string message)
        : base(message) => Code = code;

    /// <summary>按错误码、消息与内部异常创建。</summary>
    public AuditUnavailableException(ErrorCode code, string message, Exception innerException)
        : base(message, innerException) => Code = code;

    /// <summary>错误码。</summary>
    public ErrorCode Code { get; }
}
