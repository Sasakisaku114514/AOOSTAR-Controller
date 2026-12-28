namespace AOOSTAR.Domain;

public static class IntegratedGraphics
{
    public static string? ForCpu(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "5800u" or "5700u" or "5825u" => "Radeon Graphics",
        "7940hx" or "9955hx3d" => "Radeon 610M",
        "6800h" or "6850h" or "6900hx" or "7735u" or "7735h" or "7735hs" => "Radeon 680M",
        "7840hs" or "7940hs" or "8745hs" or "8845hs" or "8945hs" or
            "pro8845hs" or "pro8945hs" or "h255" => "Radeon 780M",
        "hx370" or "hx470" => "Radeon 890M",
        "max395" or "max395s" => "Radeon 8060S",
        "125h" or "155h" => "Intel Arc",
        "1235u" or "12900hk" or "13900h" => "Intel Iris Xe",
        "n100" or "n150" => "Intel UHD",
        "7435hs" => null,
        _ => null,
    };

    private static readonly HashSet<string> RadeonModels = MachineCatalog.AllCpuTokens
        .Select(ForCpu).OfType<string>().Where(name => name.StartsWith("Radeon ", StringComparison.Ordinal))
        .Select(DetectionText.Normalize).ToHashSet(StringComparer.Ordinal);

    public static string AdapterKey(string name) =>
        DetectionText.Normalize(name.Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase));

    // 只对驱动返回的通用名称使用实机 CPU 兜底，不能用用户选择的机型推断当前显卡。
    public static bool IsIntegratedGpu(string? name, string? detectedCpu = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var key = AdapterKey(name);
        if (key.StartsWith("amd", StringComparison.Ordinal)) key = key[3..];
        if (key.StartsWith("radeon", StringComparison.Ordinal))
        {
            if (key == "radeongraphics")
                return ForCpu(detectedCpu)?.StartsWith("Radeon ", StringComparison.Ordinal) == true;
            if (key.EndsWith("graphics", StringComparison.Ordinal)) key = key[..^8];
            return RadeonModels.Contains(key);
        }

        return key switch
        {
            "intelarcgraphics" or "intelarcgraphics7cores" or "intelarcgraphics8cores"
                or "intelirisxegraphics" or "inteluhdgraphics" => true,
            "intelgraphics" => ForCpu(detectedCpu)?.StartsWith("Intel ", StringComparison.Ordinal) == true,
            _ => false,
        };
    }
}
