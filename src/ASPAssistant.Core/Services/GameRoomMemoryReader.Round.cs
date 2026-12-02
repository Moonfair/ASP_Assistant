using System.ComponentModel;

namespace ASPAssistant.Core.Services;

internal static class RoomBattlePhase
{
    internal const int Normal = 4, Help = 5;
}

internal sealed partial class GameRoomMemoryReader
{
    // Keep the scene/roster check in the parent sample, and check round and optional
    // counters independently. A changing damage value must not disconnect matchmaking.
    private T? StableSection<T>(Func<GameRoomMemoryReader, T?> capture) where T : class
    {
        var section = new GameRoomMemoryReader(module, read, typeMatches, readString);
        try
        {
            var result = capture(section);
            return result != null && section._sample.All(p =>
                p.Value.AsSpan().SequenceEqual(read(p.Key.Address, p.Key.Length))) ? result : null;
        }
        catch (InvalidDataException) { return null; }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 299 or 487 or 998) { return null; }
    }

    private RoomRoundStats? ReadRound(long scene, string selfUid, Dictionary<int, string> owners, GarrisonSnapshot? garrison)
    {
        var model = ObjectAt(scene + 40, "AutoChessBattleSceneStateData", "");
        var data = ObjectAt(model + 24, "SceneStateData", Battle);
        var state = Number(data + 16);
        var round = Number(data + 20);
        if (round < 0) return null;
        Dictionary<string, int>? values;
        RoomBossHealth? health = null;
        switch (state)
        {
            case GarrisonPhase.BossBattle:
                values = StableSection(r => r.ReadPlayerDamage(scene, owners));
                health = StableSection(r => r.ReadBossHealth(scene)) ?? StableSection(r => r.ReadWikiHealth(scene));
                break;
            case RoomBattlePhase.Help:
                values = StableSection(r => r.ReadHelpEscapes(scene, owners));
                break;
            case RoomBattlePhase.Normal:
                values = new();
                if (garrison is { Phase.State: RoomBattlePhase.Normal, EscapedByUid: { } escapes } &&
                    garrison.Round == round && owners.GetValueOrDefault(garrison.PlayerIndex) == selfUid)
                    foreach (var uid in owners.Values)
                        if (escapes.TryGetValue(uid, out var count)) values.Add(uid, count);
                break;
            default:
                return null;
        }
        return new(round, state == GarrisonPhase.BossBattle, values ?? new(), health);
    }

    private RoomBossHealth? ReadBossHealth(long scene)
    {
        var moduleData = ObjectAt(scene + 88, "AutoChessBattleSceneBossBattleData", "");
        var boss = ObjectAt(moduleData + 24, "BossBattleData", Battle);
        // Configured pool used by the game for its damage ratio, not current entity HP.
        var hp = Number(boss + 16);
        return hp > 0 ? new(hp) : null;
    }

    private RoomBossHealth? ReadWikiHealth(long scene)
    {
        var moduleData = ObjectAt(scene + 104, "AutoChessBattleBossRoundInfoData", "");
        var info = ObjectAt(moduleData + 24, "BossRoundInfo", Battle);
        if (!Flag(info + 16)) return null;
        bool hidden = Flag(info + 17);
        var boss = IdAt(info + (hidden ? 32 : 24));
        var gameModule = ObjectAt(scene + 16, "AutoChessSceneGameData", "");
        var game = ObjectAt(gameModule + 24, "SceneGameData", Battle);
        return PrtsBossHealth.Lookup(IdAt(game + 56), IdAt(game + 16), boss, hidden);
    }

    private Dictionary<string, int> ReadPlayerDamage(long scene, Dictionary<int, string> owners)
    {
        var model = ObjectAt(scene + 48, "AutoChessBattleScenePlayerRunTimeData", "");
        var data = ObjectAt(model + 24, "ScenePlayerRunTimeData", Battle);
        var players = ObjectAt(data + 16, "ListDict`2", "Torappu");
        var (array, count) = ListStorage(players, 16);
        var values = new Dictionary<string, int>();
        for (int i = 0; i < count; i++)
        {
            var entry = array + 32 + i * 16;
            int index = Number(entry);
            if (!owners.TryGetValue(index, out var uid)) continue;
            var player = ObjectAt(entry + 8, "RunTimeScenePlayerData", Battle);
            Require(Number(player + 16) == index);
            if (Pointer(player + 32) == 0) continue;
            var status = ObjectAt(player + 32, "RunTimeScenePlayerStatus", Battle);
            Require(Number(status + 16) == index);
            // bossDamage is the player's raw total, before the game's avatar UI converts it to a ratio.
            var damage = Number(status + 44);
            if (damage >= 0) Require(values.TryAdd(uid, damage));
        }
        return values;
    }

    private Dictionary<string, int> ReadHelpEscapes(long scene, Dictionary<int, string> owners)
    {
        var model = ObjectAt(scene + 80, "AutoChessBattleSceneHelpBattleData", "");
        var data = ObjectAt(model + 24, "HelpBattleData", Battle);
        var group = ObjectAt(data + 16, "List`1", "System.Collections.Generic");
        var (members, size) = ListStorage(group, 16);
        var list = ObjectAt(data + 24, "List`1", "System.Collections.Generic");
        var (array, count) = ListStorage(list, 512);
        var values = new Dictionary<string, int>();
        for (int i = 0; i < size; i++)
            if (owners.TryGetValue(Number(members + 32 + i * 4), out var uid)) values[uid] = 0;
        for (int i = 0; i < count; i++)
        {
            var enemy = ObjectAt(array + 32 + i * 8, "EscapedEnemyInfo", Battle);
            // Credit the original lane, not the player who later killed the enemy during help.
            if (owners.TryGetValue(Number(enemy + 40), out var uid))
                values[uid] = values.GetValueOrDefault(uid) + 1;
        }
        return values;
    }
}
