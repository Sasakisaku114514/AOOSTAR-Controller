// Fallback chrome strings (M11-G G1a): the window title and the three buttons must still have text
// when the embedded string table cannot be read. Without this, a broken/missing resource would print
// raw key markers in the title bar, which is worse than showing stale copy.
//
// **This file is intentionally ASCII-only, comments included.** Two independent reasons:
//   1. tools/m11g_scan_setup_text.py treats "zero Han literals in Program.cs / UpgradePlan.cs" as an
//      acceptance criterion; the strings below are the one legitimate exception and are whitelisted
//      by file name. Writing them as \uXXXX keeps the "nothing left to migrate" count exact even if
//      the whitelist is ever lost.
//   2. InstallerTextTests asserts the file contains no Han character at all (file-wide, not just
//      literals), so a Chinese comment here would turn that test red.
// Chinese rationale for translators lives in InstallerText.cs (which has no such restriction).
//
// Keys map 1:1 to entries in Text/setup.zh-Hans.json; the test suite compares both directions, so
// editing one side without the other fails the build of trust.
//
// ---- Why this grew from 5 to 11 entries (M11-G G1a batch 4) ----
// FallbackChrome is not "the five prettiest strings"; it is the set of strings whose absence is
// *visible as a defect* rather than as missing information. Two hard cases forced the growth:
//   a) --probe-uninstall / --dry-run skip InstallerText.Load by contract (SDS 2.2 #3), yet
//      AOOSTAR.SetupDriver asserts the uninstall result page says "\u5DF2\u5378\u8F7D" (done.ok). If the
//      done status were table-only, every probe run would print a key marker and the driver would
//      fail with exit 8 -- a false alarm in CI, not a real regression.
//   b) The failure page is the one page a user must be able to read while telling us what broke
//      (SDS 3.4). Its title template, the uninstall header, and the log-path label are the minimum
//      that makes "the resource is broken" distinguishable from "the install is broken".
//
// ---- Why it grew again, 11 -> 28 (M11-G G1a batch 6 + review) ----
// Batch 6 moved the 16 startup/error-dialog literals into setup.error.*. Those dialogs are the
// *worst* place to show a key marker: they are exactly what the user photographs and sends us, and
// three of the paths that open them run without a table at all:
//   c) --probe-uninstall still runs the whole uninstall root resolution (a machine with no
//      registry entry answers with the "no install found" dialog) while Load is skipped.
//   d) A broken/missing table degrades to chrome-only, and the Install step then fails on its own
//      (payload missing, extract incomplete) -- the failure dialog is the only channel left.
//   e) The confirmation that the uninstall copy failed to start is raised from a process that was
//      launched with arguments only; nothing guarantees its table loaded before the copy failed.
// So every string that can be the *sole* body of a modal box is covered here. The budget is 30
// for this reason: 28 entries stay inside it with room for G1b, and the flat dictionary costs
// nothing at runtime (one lookup per dialog, dialogs are never on a paint path).
namespace AOOSTAR.Setup;

internal static class FallbackChrome
{
    private static readonly Dictionary<string, string> Entries = new(StringComparer.Ordinal)
    {
        ["setup.window.title"] = "AOOSTAR Controller \u5B89\u88C5\u7A0B\u5E8F",
        ["setup.window.title.uninstall"] = "AOOSTAR Controller \u5378\u8F7D\u7A0B\u5E8F",
        ["setup.button.install"] = "\u5B89\u88C5",
        ["setup.button.cancel"] = "\u53D6\u6D88",
        ["setup.fail.title"] = "\u5B89\u88C5\u5931\u8D25",
        ["setup.fail.title.with-code"] = "{title}\uFF08\u9000\u51FA\u7801 {code}\uFF09",
        ["setup.button.close"] = "\u5173\u95ED",

        // Uninstall flow: header + both finish verdicts. The last two are the anchor the
        // --probe-uninstall driver greps for (done.ok) and the failure counterpart next to it.
        ["setup.page.uninstall.title"] = "\u5378\u8F7D AOOSTAR Controller",
        ["setup.page.uninstall.done.ok"] = "\u5DF2\u5378\u8F7D AOOSTAR Controller",
        ["setup.page.uninstall.done.failed"] = "\u5378\u8F7D\u672A\u5B8C\u6210\uFF0C\u8BE6\u89C1\u65E5\u5FD7",

        // Failure page footer: the only actionable line when the install fails.
        ["setup.page.done.log"] = "\u5B89\u88C5\u65E5\u5FD7\uFF1A{log}",

        // ---- Startup / error dialogs (batch 6) ----
        // Each entry below is the complete body of one MessageBoxSafe call (or of the exception
        // message that Main's catch pastes into setup.window.fatal.*), so no caller-side concatenation
        // can leave half a sentence behind when the table is unavailable.
        ["setup.error.uninstall-root-missing"] = "\u672A\u627E\u5230\u5DF2\u5B89\u88C5\u7684 AOOSTAR Controller\uFF1A\u6CE8\u518C\u8868\u91CC\u6CA1\u6709\u5B89\u88C5\u4F4D\u7F6E\uFF0C\u5F53\u524D\u76EE\u5F55\u4E5F\u4E0D\u662F AOOSTAR Controller \u5B89\u88C5\u76EE\u5F55\u3002\u8BF7\u5728\u300C\u8BBE\u7F6E \u2192 \u5E94\u7528\u300D\u91CC\u91CD\u8BD5\uFF0C\u6216\u624B\u52A8\u8FD0\u884C\u5B89\u88C5\u76EE\u5F55\u4E0B\u7684 uninstall.ps1\u3002",
        ["setup.error.admin-required.install"] = "AOOSTAR Controller \u5B89\u88C5\u9700\u8981\u7BA1\u7406\u5458\u6743\u9650\uFF0C\u5DF2\u53D6\u6D88\uFF08\u9000\u51FA\u7801 1223\uFF09\u3002",
        ["setup.error.admin-required.uninstall"] = "AOOSTAR Controller \u5378\u8F7D\u9700\u8981\u7BA1\u7406\u5458\u6743\u9650\uFF0C\u5DF2\u53D6\u6D88\uFF08\u9000\u51FA\u7801 1223\uFF09\u3002",
        ["setup.error.elevated-result-missing"] = "\u65E0\u6CD5\u83B7\u53D6\u5B89\u88C5\u7ED3\u679C\uFF08\u63D0\u6743\u5B50\u8FDB\u7A0B\u672A\u56DE\u4F20\u9000\u51FA\u7801\uFF09\u3002\u8BF7\u67E5\u770B %TEMP% \u4E0B\u6700\u65B0\u7684 AOOSTARController-Setup-*.log\u3002",
        ["setup.error.payload-missing"] = "\u5B89\u88C5\u5305\u4E0D\u5B8C\u6574\uFF0C\u8BF7\u91CD\u65B0\u4E0B\u8F7D\u5B89\u88C5\u7A0B\u5E8F\u3002",
        ["setup.error.package-structure"] = "\u89E3\u538B\u5B8C\u6210\uFF0C\u4F46\u5305\u5185\u627E\u4E0D\u5230 install.cmd\uFF08zip \u7ED3\u6784\u5F02\u5E38\uFF09",
        ["setup.error.package-incomplete"] = "\u89E3\u538B\u4E0D\u5B8C\u6574\uFF0C\u7F3A\u5C11\uFF1A{files}",
        ["setup.error.package-unsafe-entry"] = "zip \u6761\u76EE\u8DEF\u5F84\u8D8A\u754C\uFF1A{entry}",
        ["setup.window.fatal.install"] = "AOOSTAR Controller \u5B89\u88C5\u7A0B\u5E8F\u5185\u90E8\u9519\u8BEF\uFF1A{message}\r\n\u65E5\u5FD7\uFF1A{log}",
        ["setup.window.fatal.uninstall"] = "AOOSTAR Controller \u5378\u8F7D\u7A0B\u5E8F\u5185\u90E8\u9519\u8BEF\uFF1A{message}\r\n\u65E5\u5FD7\uFF1A{log}",
        ["setup.error.self-path-missing"] = "\u65E0\u6CD5\u5B9A\u4F4D\u81EA\u8EAB\u53EF\u6267\u884C\u6587\u4EF6",
        ["setup.error.uninstall-copy-start-failed"] = "\u5378\u8F7D\u526F\u672C\u542F\u52A8\u5931\u8D25\uFF1Ashell \u672A\u8FD4\u56DE\u8FDB\u7A0B\u53E5\u67C4",
        ["setup.error.elevate-restart-failed"] = "\u63D0\u6743\u91CD\u542F\u5931\u8D25\uFF1Ashell \u672A\u8FD4\u56DE\u8FDB\u7A0B\u53E5\u67C4",
        ["setup.error.shortcut-failed"] = "\u684C\u9762\u5FEB\u6377\u65B9\u5F0F\u521B\u5EFA\u5931\u8D25\uFF08\u4E0D\u5F71\u54CD\u5B89\u88C5\u672C\u8EAB\uFF09\uFF0C\u8BE6\u89C1\u65E5\u5FD7\uFF1A{log}",
        ["setup.error.launch-failed"] = "AOOSTAR Controller \u5DF2\u5B89\u88C5\uFF0C\u4F46\u542F\u52A8\u5931\u8D25\uFF1A{message}\r\n\u53EF\u4ECE\u5F00\u59CB\u83DC\u5355\u6216\u684C\u9762\u5FEB\u6377\u65B9\u5F0F\u624B\u52A8\u542F\u52A8\u3002",
        ["setup.error.script-launch-failed.install"] = "\u542F\u52A8 install.cmd \u5931\u8D25\uFF1A{message}",
        ["setup.error.script-launch-failed.uninstall"] = "\u542F\u52A8 uninstall.ps1 \u5931\u8D25\uFF1A{message}",
    };

    /// <summary>The chrome keys covered here; must stay 1:1 with the table (compared by the tests).</summary>
    internal static IReadOnlyCollection<string> Keys => Entries.Keys;

    /// <summary>Looks up a chrome key; <c>false</c> for everything else (the caller then shows the key).</summary>
    internal static bool TryGet(string key, out string value)
    {
        if (!string.IsNullOrEmpty(key) && Entries.TryGetValue(key, out string? hit))
        {
            value = hit;
            return true;
        }

        value = string.Empty;
        return false;
    }
}
