// M11-G G2c：安装脚本失败码的**冻结清单**（单一真源）。
//
// 为什么要有这个文件：码由 install.ps1 产出、由安装器消费、由两张文案表提供译文，三处必须一致。
// 靠"记得同步"是不行的——脚本里改一个字母，界面就静默落到通用句，没人会看见。
// 所以码表放在这里：ps1 侧由用例逐码比对，文案表侧按 "setup.fail.key." + code 逐条断言存在。
//
// **码只增不改**：文案可以重写，码不能改名（改了等于把历史包与新安装器的契约切断）。
namespace AOOSTAR.Setup;

/// <summary>脚本失败码（<c>### FAILKEY &lt;code&gt; &lt;json-args&gt;</c> 里的 code）。</summary>
internal static class FailKeys
{
    /// <summary>界面文案的键前缀：完整键 = <c>setup.fail.key.&lt;code&gt;</c>。</summary>
    internal const string Prefix = "setup.fail.key.";

    /// <summary>冻结清单（与 <c>tools/install_aoostar.ps1</c> 的 Fail 站点双向对齐）。</summary>
    internal static readonly string[] All =
    [
        "package-incomplete",
        "platform-architecture",
        "platform-windows",
        "disk-space",
        "disk-space-unknown",
        "pawnio-signature-invalid",
        "cpu-model-invalid",
        "unhandled",
        "admin-required",
        "already-running",
        "source-invalid",
        "bad-manifest",
        "downgrade-blocked",
        "version-unknown",
        "root-occupied",
        "runtime-missing",
        "pawnio-missing",
        "snapshot-failed",
        "old-processes-running",
        "overwrite-failed",
        "hash-mismatch",
        "capability-unsigned",
        "trust-anchor-missing",
        "trust-anchor-mismatch",
        "trust-cert-missing",
        "trust-cert-ca",
        "trust-cert-eku",
        "trust-cert-not-self-signed",
        "trust-cert-not-anchored",
        "trust-cert-signer-mismatch",
        "trust-cert-thumbprint-mismatch",
        "trust-chain-failed",
        "acl-failed",
        "data-lost",
        "system-tool-unavailable",
        "service-failed",
        "agent-cse-env",
        "shortcut-failed",
        "uninstall-key-failed",
        "post-install-verify",
        "hello-handshake",
        // ---- 卸载侧（G2d，uninstall_aoostar.ps1 的四个非成功出口）----
        "uninstall-guard",
        "uninstall-no-admin",
        "uninstall-elevate-failed",
        "uninstall-residual",
    ];

    internal static string SystemToolName(string args)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(args);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("tool", out var tool) &&
                tool.ValueKind == System.Text.Json.JsonValueKind.String &&
                tool.GetString() is string name && name is "sc.exe" or "reg.exe" or "WScript.Shell")
                return name;
        }
        catch (System.Text.Json.JsonException) { }
        return "sc.exe / reg.exe";
    }

    /// <summary>该码是否有冻结登记（未知码按"用原文"处理，不猜文案）。</summary>
    internal static bool IsKnown(string code) => Array.IndexOf(All, code) >= 0;
}
