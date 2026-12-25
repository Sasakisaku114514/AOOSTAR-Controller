using AOOSTAR.UI.Services.Ipc;

namespace AOOSTAR.UI.Services;

/// <summary>One read-only GPU selection shared by the desktop and compact renderer.</summary>
internal sealed class GpuRouting
{
    internal sealed record Card(string id, string name, bool integrated, double? load, double? temperature, double? used,
        double? power = null, double? total = null);
    internal sealed record Selection(Card[] cards, string choice, string active, bool unsaved);
    private string _choice = "auto";
    private string _current = "";
    private long _next;
    private bool _unsaved;
    private Card[] _cards = [];

    internal static bool IsId(string id) => id.Length is > 0 and <= 48 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal static bool ValidChoice(string value) => value is "auto" or "rotate5" or "rotate10" or "rotate20"
        || (value.StartsWith("card-", StringComparison.Ordinal) && IsId(value[5..]));
    internal static bool Accepts(string action) => action.StartsWith("gpu-source:", StringComparison.Ordinal)
        && ValidChoice(action[11..]);

    internal GpuRouting(string initial = "auto")
    {
        if (ValidChoice(initial)) _choice = initial;
    }

    internal bool Choose(string choice, Func<string, bool> persist)
    {
        if (!ValidChoice(choice) || (choice.StartsWith("card-", StringComparison.Ordinal)
            && !_cards.Any(c => c.id == choice[5..]))) return false;
        if (_choice != choice) { _next = 0; _current = ""; }
        _choice = choice;
        _unsaved = !persist(choice);
        return true;
    }

    internal Selection Update(Card[] cards, long now)
    {
        _cards = cards;
        if (_choice.StartsWith("card-", StringComparison.Ordinal))
        {
            // A disconnected pinned card stays unavailable until that exact key returns.
            return new(cards, _choice, _choice[5..], _unsaved);
        }
        int seconds = _choice switch { "rotate5" => 5, "rotate10" => 10, "rotate20" => 20, _ => 0 };
        var live = cards.Where(c => c.load.HasValue).OrderByDescending(c => c.integrated)
            .ThenBy(c => c.id, StringComparer.Ordinal).ToArray();
        var index = Array.FindIndex(live, c => c.id == _current);
        if (live.Length == 0)
        {
            _current = "";
            return new(cards, _choice, cards.FirstOrDefault(c => c.integrated)?.id ?? cards.FirstOrDefault()?.id ?? "", _unsaved);
        }
        if (index < 0 || seconds == 0 || now >= _next)
        {
            var pos = index < 0 || seconds == 0 ? 0 : (index + 1) % live.Length;
            _current = live[pos].id;
            _next = now + seconds * 1000;
        }
        return new(cards, _choice, _current, _unsaved);
    }

    internal static Card[] Collect(SensorSnapshot? source, DateTimeOffset now, int interval)
    {
        if (source is null || source.AdapterList.Count == 0) return [];
        var adapters = source.AdapterList;
        var keys = ViewModels.GpuViewModel.ResolveKeys(source, adapters);
        var result = new List<Card>();
        for (var i = 0; i < adapters.Count && result.Count < 16; i++)
        {
            var a = adapters[i];
            var key = keys[i];
            if (a.IsVirtual || !IsId(key) || keys.Count(k => k == key) != 1 ||
                string.IsNullOrWhiteSpace(a.Name) || a.Name.Length > 128 || a.Name.Any(char.IsControl)) continue;
            if (a.Id.Length == 0 && adapters.Count(b => b.Name == a.Name) != 1) continue;
            double? Sample(string suffix)
            {
                var id = $"gpu.{key}.{suffix}";
                double? sample = null;
                foreach (var r in source.Readings)
                {
                    if (r.Id != id || !DesktopHost.Valid(r, now, interval)) continue;
                    if (sample.HasValue) return null;
                    sample = r.Value;
                }
                return sample;
            }
            var load = Sample("load");
            var memory = Sample("memory.used");
            result.Add(new(key, a.Name.Trim(), a.IsIntegrated, load is >= 0 and <= 100 ? load : null,
                Sample("temperature"), memory >= 0 ? memory : null,
                Sample("power"), Sample("memory.total") ?? a.MemoryTotalMb));
        }
        return result.ToArray();
    }
}
