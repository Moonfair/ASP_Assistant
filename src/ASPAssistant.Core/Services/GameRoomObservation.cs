using System.Text.Json.Serialization;

namespace ASPAssistant.Core.Services;

public sealed record GameRoomSeat(string Uid, string Nickname, bool Ready);

public sealed record GameRoomObservation(string SelfUid, string Nickname, string? RoomId,
    string? HostUid, string Phase, GameRoomSeat[] Members)
{
    // Local worker -> sidebar only. The matchmaking service doesn't need battle statistics.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoomRoundStats? RoundStats { get; init; }
}

public sealed record RoomRoundStats(int Round, bool IsBoss, Dictionary<string, int> ByUid, RoomBossHealth? BossHealth = null);
public sealed record RoomBossHealth(int MaxHp, bool FromWiki = false);
