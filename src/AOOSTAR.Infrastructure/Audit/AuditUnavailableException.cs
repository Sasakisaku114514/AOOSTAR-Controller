using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>审计不可用（<see cref="ErrorCode.AuditUnavailable"/> = 1013）。</summary>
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
