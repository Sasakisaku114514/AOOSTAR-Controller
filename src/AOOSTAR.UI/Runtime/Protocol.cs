namespace AOOSTAR.UI.Services;

internal static class RuntimeProtocol
{
    internal static bool Accepts(string action) =>
        action is "view-close" or "request-close" ||
        (action.Length <= 16000 && action.StartsWith("ui:{", StringComparison.Ordinal) && action.EndsWith('}'));
}
