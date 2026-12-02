using System.Text.Json;

namespace ASPAssistant.Core.Services;

// Offline multiplayer snapshot for the shipped catalog. Source and regeneration command are
// in scripts/export_prts_boss_health.py. Never guess the difficulty from room size.
internal static class PrtsBossHealth
{
    private sealed record Entry(bool Hidden, Dictionary<string, int> Hp);
    private sealed record Catalog(string[] Stages, Dictionary<string, Entry> Bosses);
    private static readonly Catalog Data = Load();

    private static Catalog Load()
    {
        using var stream = typeof(PrtsBossHealth).Assembly.GetManifestResourceStream("ASPA.PrtsBossHealth.json")!;
        return JsonSerializer.Deserialize<Catalog>(stream)!;
    }

    internal static RoomBossHealth? Lookup(string stage, string mode, string id, bool hidden) =>
        Data.Stages.Contains(stage) && Data.Bosses.TryGetValue(id, out var boss) && boss.Hidden == hidden &&
        boss.Hp.TryGetValue(mode, out var hp) && hp > 0 ? new(hp, FromWiki: true) : null;
}
