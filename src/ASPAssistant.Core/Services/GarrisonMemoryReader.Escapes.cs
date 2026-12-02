namespace ASPAssistant.Core.Services;

internal sealed partial class GarrisonMemoryReader
{
    private Dictionary<string, int>? ReadEscapeCounts(long manager, long center, Dictionary<int, long> players)
    {
        if (ReadPhase(manager, center)?.State != RoomBattlePhase.Normal) return null;
        var status = Pointer(center + 240);
        CheckType(status, "AutoChessBattleStatusDataModel", Chess);
        // PC 2.7.91: OnSelfBattleEnemyReachExit increments enemyEscapedCnt on the owner's
        // SelfBattleRoundStatus in m_selfBattleStatusInfo; HP cost and kill counters are separate.
        var dict = Pointer(status + 32);
        CheckType(dict, "Dictionary`2", Generic);
        var entries = ArrayBytes(Pointer(dict + 24), Number(dict + 32), 24, 32);
        var counts = new Dictionary<string, int>();
        for (int i = 0; i < entries.Length; i += 24)
        {
            if (BitConverter.ToInt32(entries, i) < 0) continue;
            int index = BitConverter.ToInt32(entries, i + 8);
            if (!players.TryGetValue(index, out var player) || player == 0) continue;
            CheckPlayer(player, index);
            var value = BitConverter.ToInt64(entries, i + 16);
            CheckType(value, "SelfBattleRoundStatus", "");
            var escaped = Number(value + 28);
            if (Identifier(player + 24) is { Length: > 0 } uid && escaped >= 0 && !counts.TryAdd(uid, escaped))
                throw new InvalidDataException("漏怪统计的玩家重复");
        }
        return counts;
    }
}
