using System.Text.Json;
using ASPAssistant.Core.Services;

namespace ASPAssistant.Tests.Services;

public class GameRoomMemoryReaderTests
{
    [Theory]
    [InlineData(180_000_000, true)]
    [InlineData(240_000_000, true)]
    [InlineData(1_024, false)]
    public void DifferentImageSizesAcceptOnlyReadableRoomRoots(int loadedSize, bool readable)
    {
        var game = new Sample();
        game.EnterLobby();
        var room = game.Read(moduleSize: loadedSize);
        Assert.Equal(readable, room?.Phase == "lobby");
        if (!readable) Assert.Null(room);
    }

    [Fact]
    public void BattleFeedCanCarryAnIndependentRoomObservation()
    {
        var game = new GameRoomObservation("1001", "博士", "00482", "1001", "lobby", [new("1001", "博士", true)]);
        var update = new BattleUpdate(BattleFeedState.WaitingForRound, Room: game);
        var received = JsonSerializer.Deserialize<BattleUpdate>(JsonSerializer.Serialize(update));
        Assert.Equal(BattleFeedState.WaitingForRound, received?.State);
        Assert.Equal(game.RoomId, received?.Room?.RoomId);
        Assert.Equal(game.Members, received?.Room?.Members);
        Assert.Null(JsonSerializer.Deserialize<BattleUpdate>("""{"State":3}""")?.Room);
    }

    [Fact]
    public void ReadsIdentityOnAnOrdinaryPageBeforeTheRoomServiceWasEverStarted()
    {
        var memory = new Sample();
        var game = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("1001", "博士甲", "idle"), (game.SelfUid, game.Nickname, game.Phase));
        Assert.Null(game.RoomId);
        Assert.Null(game.HostUid);
        Assert.Empty(game.Members);
    }

    [Fact]
    public void AnUnrelatedSdkObjectCannotSupplyAnAccountIdentity()
    {
        var memory = new Sample();
        memory.SetSdkWithWrongBase();
        Assert.Null(memory.Read());
    }

    [Fact]
    public void TracksGameHostAndGuestReadinessAndRequiresTheActiveTeamNumber()
    {
        var memory = new Sample();
        memory.EnterLobby();
        var lobby = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("00482", "2002", "lobby"), (lobby.RoomId, lobby.HostUid, lobby.Phase));
        Assert.Equal([new("2002", "队友乙", true), new("1001", "博士甲", false)], lobby.Members);
        memory.Number(0x40000 + 116, 1);
        memory.StringField(0x37000 + 40, "1001");
        memory.Number(0x37000 + 24, 2);
        var matching = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("1001", "matching"), (matching.HostUid, matching.Phase));
        Assert.All(matching.Members, seat => Assert.True(seat.Ready));
        memory.StringField(0x38000 + 112, "a-different-team");
        Assert.Null(memory.Read());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsTheActiveBattleSceneAndItsEntireRosterEvenWithoutAPriorLobby(bool sawLobby)
    {
        var memory = new Sample();
        memory.EnterLobby();
        if (sawLobby) Assert.Equal("00482", memory.Read()?.RoomId);
        else
        {
            memory.Pointer(0x33000 + 48, 0); // Direct reconnect has no active team.
            memory.Pointer(0x33000 + 80, 0);
        }
        memory.EnterBattle();
        var game = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("battle-B", "playing"), (game.RoomId, game.Phase));
        Assert.Null(game.HostUid);
        Assert.Equal(["1001", "3003"], game.Members.Select(seat => seat.Uid));
        Assert.Equal(["博士甲", "官匹队友丙"], game.Members.Select(seat => seat.Nickname));
        memory.StringField(0x35000 + 160, "battle-C");
        Assert.Null(memory.Read());
        memory.StringField(0x36000 + 32, "battle-C");
        Assert.Equal("battle-C", memory.Read()?.RoomId);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 9)]
    public void AfterLeavingOrFinishingOnlyTheStoppedServiceYieldsIdle(bool didPlay, int finalTeamState)
    {
        var memory = new Sample();
        memory.EnterLobby();
        if (didPlay) memory.EnterBattle();
        Assert.Equal(didPlay ? "playing" : "lobby", memory.Read()?.Phase);
        memory.StopBattle(finalTeamState);
        Assert.Null(memory.Read()); // The old team and service instance are still allocated.
        memory.Pointer(0x30000, 0); // ServiceCoreBase<AutoChessService>.Stop clears s_instance.
        var idle = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("idle", "1001", "博士甲"), (idle.Phase, idle.SelfUid, idle.Nickname));
        Assert.Null(idle.RoomId);
        Assert.Empty(idle.Members);
        memory.SoloQueue();
        Assert.Equal("matching", memory.Read()?.Phase);
    }

    [Fact]
    public void RoomRoundReadsEachPlayersOwnBossTotalNotTheirPositionInTheRoster()
    {
        var memory = new Sample();
        memory.EnterLobby(); memory.EnterBattle(); memory.Round(6);
        var game = memory.Read()!;
        var stats = JsonSerializer.Deserialize<BattleUpdate>(
            JsonSerializer.Serialize(new BattleUpdate(BattleFeedState.Live, Room: game)))!.Room!.RoundStats!;
        Assert.Equal(14, stats.Round);
        Assert.True(stats.IsBoss);
        Assert.Equal(765432, stats.ByUid["3003"]);
        Assert.False(stats.ByUid.ContainsKey("1001")); // Missing status isn't zero.
        memory.Number(0x58000 + 44, 0);
        Assert.Equal(0, memory.Read()!.RoundStats!.ByUid["3003"]);
        memory.Number(0x58000 + 16, 0); // Torn player ownership: still a valid room.
        Assert.Empty(memory.Read()!.RoundStats!.ByUid);
        memory.Round(3);
        Assert.Null(memory.Read()!.RoundStats);
    }

    [Fact]
    public void HelpWaveCountsEscapesByOriginalOwnerNotThePlayerWhoKilledThem()
    {
        var memory = new Sample();
        memory.EnterLobby(); memory.EnterBattle(); memory.Round(5);
        memory.HelpWave();
        var stats = memory.Read()!.RoundStats!;
        Assert.False(stats.IsBoss);
        Assert.Equal(2, stats.ByUid["3003"]);
        Assert.Equal(0, stats.ByUid["1001"]);
        memory.ChangeOnSecondRead = 0x65000 + 40;
        Assert.Empty(memory.Read()!.RoundStats!.ByUid);
    }

    [Fact]
    public void BossSharePrefersSceneMaxHpAndUsesOnlyAnExactWikiEncounterAsFallback()
    {
        var memory = new Sample();
        memory.EnterLobby(); memory.EnterBattle(); memory.Round(6);
        memory.BossEncounter("act3autochess_m01", "mode_multi_normal", false, "boss_1", "boss_8", 1200000);
        RoomRoundStats Read() => JsonSerializer.Deserialize<BattleUpdate>(JsonSerializer.Serialize(
            new BattleUpdate(BattleFeedState.Live, Room: memory.Read())))!.Room!.RoundStats!;
        Assert.Equal(new RoomBossHealth(1200000), Read().BossHealth);
        memory.Number(0x71000 + 16, 0);
        Assert.Equal(new RoomBossHealth(1040160, FromWiki: true), Read().BossHealth);
        memory.BossEncounter("act3autochess_m01", "mode_multi_normal", true, "boss_1", "boss_8", 0);
        Assert.Equal(new RoomBossHealth(1723680, FromWiki: true), Read().BossHealth);
        foreach (var (stage, mode, hidden, id) in new[] {
            ("act2autochess_m01", "mode_multi_normal", false, "boss_1"),
            ("act3autochess_m01", "unknown-mode", false, "boss_1"),
            ("act3autochess_m01", "mode_multi_normal", true, "boss_1"), // not a hidden variant
            ("act3autochess_m01", "mode_multi_funny", true, "boss_8"),  // not in the Wiki table
            ("act3autochess_m01", "mode_multi_normal", false, "new-boss") })
        {
            memory.BossEncounter(stage, mode, hidden, id, id, -1);
            var stats = Read();
            Assert.Null(stats.BossHealth);
            Assert.Equal(765432, stats.ByUid["3003"]);
        }
        memory.BossEncounter("act3autochess_m01", "mode_multi_normal", false, "boss_1", "boss_8", 0);
        memory.ChangeOnSecondRead = 0x75000 + 17;
        Assert.Null(Read().BossHealth);
    }

    [Fact]
    public void NormalCountsRequireTheCurrentRoundAndOwner()
    {
        var memory = new Sample();
        memory.EnterLobby(); memory.EnterBattle(); memory.Round(4);
        var garrison = new GarrisonSnapshot(14, 0, null, null, null, null, null, null, null, null,
            Phase: new(4, 3, null)) { EscapedByUid = new() { ["3003"] = 3, ["not-in-room"] = 20 } };
        var room = memory.Read(garrison)!;
        Assert.Equal(3, Assert.Single(room.RoundStats!.ByUid).Value);
        Assert.Empty(memory.Read(garrison with { Round = 13 })!.RoundStats!.ByUid);
        Assert.Empty(memory.Read(garrison with { PlayerIndex = 1 })!.RoundStats!.ByUid);
    }

    [Fact]
    public void AnOfficiallyMatchedTeamWithoutAnOwnerStillReportsAllSeats()
    {
        var memory = new Sample();
        memory.EnterLobby();
        memory.Number(0x37000 + 24, 3);
        memory.StringField(0x37000 + 40, "");
        var game = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("matching", "00482"), (game.Phase, game.RoomId));
        Assert.Null(game.HostUid);
        Assert.Equal(2, game.Members.Length);
        Assert.All(game.Members, seat => Assert.False(seat.Ready));
    }

    [Fact]
    public void AnEmptyOrDestroyedActivePageIsUnknownDuringNavigation()
    {
        var memory = new Sample();
        memory.Pointer(0x25000 + 16, 0);
        Assert.Null(memory.Read());
    }

    [Fact]
    public void GameSoloQueueHasAnIdentityAndNoRoomUntilAMatchArrives()
    {
        var memory = new Sample();
        memory.SoloQueue();
        var queue = Assert.IsType<GameRoomObservation>(memory.Read());
        Assert.Equal(("1001", "matching"), (queue.SelfUid, queue.Phase));
        Assert.Null(queue.RoomId);
        Assert.Empty(queue.Members);
        memory.Number(0x62000 + 20, 2);
        memory.Number(0x62000 + 24, 2); // Successful result is waiting for the game to join its server.
        Assert.Equal("matching", memory.Read()?.Phase);
        memory.Number(0x62000 + 24, 1); // Cancelled by the game.
        Assert.Equal("idle", memory.Read()?.Phase);
    }

    [Fact]
    public void AChangingRosterAMissingSelfOrAnUninitialisedScreenIsUnknown()
    {
        var memory = new Sample();
        memory.EnterLobby();
        memory.ChangeOnSecondRead = 0x37000 + 24;
        Assert.Null(memory.Read());
        memory.ChangeOnSecondRead = 0;
        memory.StringField(0x41000 + 16, "3003");
        Assert.Null(memory.Read());
        memory = new Sample();
        memory.Pointer(0x22000 + 16, 0);
        Assert.Null(memory.Read());
    }

    // The byte addresses below are fictitious. Field/array layouts are taken from the installed 2.7.91 x64 image.
    [Fact]
    public void CurrentLobbyGetsOwnSeatFromTheActivePreparePageWithoutLoginSdk()
    {
        var s=new Sample(); s.EnterLobby(); s.CurrentGameplayLayout();
        var o=s.Read(); Assert.NotNull(o); Assert.Equal(("lobby", "00482","1001","博士甲","2002"),
            (o.Phase,o.RoomId,o.SelfUid,o.Nickname,o.HostUid)); Assert.Equal(2,o.Members.Length);
        s.StringField(0x64000+80,"not-seated"); Assert.Null(s.Read());
    }

    [Fact]
    public void NewLobbyRejectsStalePrepareControllerAndInconsistentActiveRoom()
    {
        var s=new Sample(); s.EnterLobby(); s.CurrentGameplayLayout();
        s.Pointer(0x63000+88,0x55500); Assert.Null(s.Read());
        s.Pointer(0x63000+88,0x25000); s.StringField(0x38000+112,"99999"); Assert.Null(s.Read());
    }

    [Fact]
    public void NewRoomListsDoNotRequireScreenNicknameOrAnyBattleFrame()
    {
        var s=new Sample(); s.EnterLobby(); s.CurrentGameplayLayout();
        s.Pointer(0x17000+16,0);
        Assert.Equal("博士甲",s.Read()?.Nickname);
    }

    private sealed class Sample
    {
        private const string Game = "Torappu.UI.AutoChess", Server = Game + ".Server", Battle = "Torappu.Battle.AutoChess";
        private const int Module = 0x10000000;
        private readonly Dictionary<long, byte> _data = [];
        private readonly Dictionary<long, (string, string)> _types = [];
        private readonly Dictionary<long, string> _strings = [];
        private long _next = 0x100000;
        public long ChangeOnSecondRead;
        private int _seen;

        public Sample()
        {
            var sdkClass = Class("U8SDKInterface", "U8.SDK");
            var windowsSdkClass = Class("SDKInterfaceWIN", "U8.SDK");
            var playerClass = Class("PlayerData", "Torappu");
            var pagesClass = Class("UIPageController", "Torappu.UI");
            var singleton = Class("Singleton`1", "Torappu");
            var mono = Class("SingletonMonoBehaviour`1", "Torappu");
            Pointer(Module + 0x8b03820, sdkClass);
            Pointer(Module + 0x8b68e20, playerClass);
            Pointer(Module + 0x8b47130, pagesClass);
            Pointer(Module + 0x8c61c70, 0x20015cb7); // Untouched build-specific type reference.
            Pointer(sdkClass + 184, 0x12000); Pointer(0x12000, 0x13000); Pointer(0x13000, windowsSdkClass);
            Pointer(windowsSdkClass + 88, sdkClass);
            Pointer(playerClass + 88, singleton); Pointer(singleton + 184, 0x14000);
            Pointer(0x14000, 0x15000); Pointer(0x15000, playerClass);
            Obj(0x16000, "PlayerDataModel", "Torappu"); Pointer(0x15000 + 32, 0x16000);
            Obj(0x17000, "PlayerStatus", "Torappu"); Pointer(0x16000 + 32, 0x17000);
            StringField(0x13000 + 104, "1001"); StringField(0x17000 + 16, "博士甲");
            Pointer(pagesClass + 88, mono); Pointer(mono + 184, 0x21000);
            Pointer(0x21000, 0x22000); Pointer(0x22000, pagesClass); Pointer(0x22000 + 16, 0x90000);
            Byte(0x22000 + 120, 0); Pointer(0x22000 + 104, 0x23000); List(0x23000, 0x24000, 1);
            Pointer(0x24000 + 40, 0x25000); Obj(0x25000, "HomePage", "Torappu.UI"); Pointer(0x25000 + 16, 0xa0000);
        }

        public void EnterLobby()
        {
            var service = Class("AutoChessService", Server);
            var parent = Class("ServiceBase`2", "Torappu.SocketNetwork.SvrCom");
            var core = Class("ServiceCoreBase`1", "Torappu.SocketNetwork.SvrCom");
            Pointer(Module + 0x8c61c70, service); Pointer(service + 88, parent); Pointer(parent + 88, core);
            Pointer(core + 184, 0x30000); Pointer(0x30000, 0x31000); Pointer(0x31000, service);
            Pointer(0x31000 + 24, 0x32000); Obj(0x32000, "AutoChessServiceTeamPhase", Server);
            Pointer(0x31000 + 40, 0x33000); Obj(0x33000, "AutoChessServiceMode", Server);
            Pointer(0x33000 + 40, 0x35000); Obj(0x35000, "AutoChessBattleServer", Server);
            Pointer(0x35000 + 200, 0x36000); Obj(0x36000, "AutoChessServiceBattleInfo", Server);
            Byte(0x36000 + 16, 0); Pointer(0x33000 + 80, 0x37000); Obj(0x37000, "AutoChessServiceTeamInfo", Server);
            Pointer(0x33000 + 48, 0x38000); Obj(0x38000, "AutoChessTeamServer", Server);
            Number(0x37000 + 24, 1); StringField(0x37000 + 40, "2002");
            StringField(0x37000 + 144, "00482"); StringField(0x38000 + 112, "00482");
            Pointer(0x37000 + 64, 0x39000); List(0x39000, 0x3a000, 2);
            Pointer(0x3a000 + 32, 0x40000); Obj(0x40000, "MsgAutoChessPlayerStatus", Server);
            StringField(0x40000 + 16, "2002"); StringField(0x40000 + 24, "队友乙"); Number(0x40000 + 116, 0);
            Pointer(0x3a000 + 40, 0x41000); Obj(0x41000, "MsgAutoChessPlayerStatus", Server);
            StringField(0x41000 + 16, "1001"); StringField(0x41000 + 24, "博士甲"); Number(0x41000 + 116, 0);
        }

        public void EnterBattle()
        {
            Obj(0x32000, "AutoChessServiceBattlePhase", Server);
            Byte(0x36000 + 16, 1); StringField(0x35000 + 160, "battle-B"); StringField(0x36000 + 32, "battle-B");
            Pointer(0x36000 + 48, 0x45000); Obj(0x45000, "AutoChessBattleSceneData", Game);
            Pointer(0x45000 + 24, 0x46000); Obj(0x46000, "AutoChessScenePlayerStaticData", "");
            Pointer(0x46000 + 24, 0x47000); Obj(0x47000, "ScenePlayerStaticData", Battle);
            Pointer(0x47000 + 16, 0x48000); List(0x48000, 0x49000, 2, pairs: true);
            Number(0x49000 + 32, 0); Pointer(0x49000 + 40, 0x4a000); Obj(0x4a000, "StaticScenePlayerData", Battle);
            Number(0x4a000 + 16, 0); StringField(0x4a000 + 24, "1001"); Pointer(0x4a000 + 56, 0x4b000);
            Obj(0x4b000, "PlayerCard", Battle); StringField(0x4b000 + 16, "博士甲");
            Number(0x49000 + 48, 1); Pointer(0x49000 + 56, 0x4c000); Obj(0x4c000, "StaticScenePlayerData", Battle);
            Number(0x4c000 + 16, 1); StringField(0x4c000 + 24, "3003"); Pointer(0x4c000 + 56, 0x4d000);
            Obj(0x4d000, "PlayerCard", Battle); StringField(0x4d000 + 16, "官匹队友丙");
        }

        public void StopBattle(int teamState)
        {
            Obj(0x32000, "AutoChessServiceTeamPhase", Server);
            Byte(0x36000 + 16, 0);
            Number(0x37000 + 24, teamState);
        }

        public void Round(int state)
        {
            Pointer(0x45000 + 40, 0x50000); Obj(0x50000, "AutoChessBattleSceneStateData", "");
            Pointer(0x50000 + 24, 0x51000); Obj(0x51000, "SceneStateData", Battle);
            Number(0x51000 + 16, state); Number(0x51000 + 20, 14);
            Pointer(0x45000 + 48, 0x52000); Obj(0x52000, "AutoChessBattleScenePlayerRunTimeData", "");
            Pointer(0x52000 + 24, 0x53000); Obj(0x53000, "ScenePlayerRunTimeData", Battle);
            Pointer(0x53000 + 16, 0x54000); List(0x54000, 0x55000, 1, pairs: true);
            Number(0x55000 + 32, 1); Pointer(0x55000 + 40, 0x56000);
            Obj(0x56000, "RunTimeScenePlayerData", Battle); Number(0x56000 + 16, 1);
            Pointer(0x56000 + 32, 0x58000); Obj(0x58000, "RunTimeScenePlayerStatus", Battle);
            Number(0x58000 + 16, 1); Number(0x58000 + 44, 765432);
        }

        public void HelpWave()
        {
            Pointer(0x45000 + 80, 0x60000); Obj(0x60000, "AutoChessBattleSceneHelpBattleData", "");
            Pointer(0x60000 + 24, 0x61000); Obj(0x61000, "HelpBattleData", Battle);
            Pointer(0x61000 + 24, 0x62000); List(0x62000, 0x63000, 2);
            Pointer(0x61000 + 16, 0x66000); List(0x66000, 0x67000, 2);
            Number(0x67000 + 32, 1); Number(0x67000 + 36, 0);
            for (int i = 0; i < 2; i++)
            {
                int p = 0x64000 + i * 0x1000;
                Pointer(0x63000 + 32 + i * 8, p); Obj(p, "EscapedEnemyInfo", Battle);
                Number(p + 16, 7 + i); Number(p + 40, 1); Number(p + 48, 0);
            }
        }

        public void BossEncounter(string stage, string mode, bool hidden, string boss, string hiddenBoss, int hp)
        {
            Pointer(0x45000 + 88, 0x70000); Obj(0x70000, "AutoChessBattleSceneBossBattleData", "");
            Pointer(0x70000 + 24, 0x71000); Obj(0x71000, "BossBattleData", Battle); Number(0x71000 + 16, hp);
            Pointer(0x45000 + 16, 0x72000); Obj(0x72000, "AutoChessSceneGameData", "");
            Pointer(0x72000 + 24, 0x73000); Obj(0x73000, "SceneGameData", Battle);
            StringField(0x73000 + 56, stage); StringField(0x73000 + 16, mode);
            Pointer(0x45000 + 104, 0x74000); Obj(0x74000, "AutoChessBattleBossRoundInfoData", "");
            Pointer(0x74000 + 24, 0x75000); Obj(0x75000, "BossRoundInfo", Battle);
            Byte(0x75000 + 16, 1); Byte(0x75000 + 17, (byte)(hidden ? 1 : 0));
            StringField(0x75000 + 24, boss); StringField(0x75000 + 32, hiddenBoss);
        }

        public void SetSdkWithWrongBase()
        {
            long impostor = Class("SDKInterfaceWIN", "U8.SDK");
            Pointer(impostor + 88, Class("OtherInterface", "U8.SDK"));
            Pointer(0x13000, impostor);
        }

        public void SoloQueue()
        {
            Obj(0x25000, "AutoChessPreparePage", Game); Pointer(0x25000 + 256, 0x57000);
            Obj(0x57000, "UICompDialogMgr", "Torappu.UI"); Pointer(0x57000 + 16, 0x58000);
            List(0x58000, 0x59000, 1, pairs: true); Number(0x59000 + 32, 42); Pointer(0x59000 + 40, 0x60000);
            Obj(0x60000, "DialogWrapper", ""); Byte(0x60000 + 16, 0); Byte(0x60000 + 17, 0);
            Pointer(0x60000 + 32, 0x61000); Obj(0x61000, "AutoChessSoloMatchingDialog", Game);
            Byte(0x61000 + 48, 0); Number(0x61000 + 80, 42); Pointer(0x61000 + 152, 0x62000);
            Obj(0x62000, "AutoChessMultiMatchViewModel", Game); Number(0x62000 + 20, 1); Number(0x62000 + 24, 0);
        }

        public void CurrentGameplayLayout()
        {
            void Move(int from,int to)
            {
                Pointer(Module+to,BitConverter.ToInt64(Bytes(Module+from,8))); Pointer(Module+from,0);
            }
            Move(0x8b68e20,147702624); Move(0x8b47130,147591080); Move(0x8c61c70,147056400);
            Pointer(Module+0x8b03820,0);
            Obj(0x25000,"AutoChessPreparePage",Game);
            Pointer(0x25000+248,0x63000);Obj(0x63000,"AutoChessPrepareController",Game);
            Pointer(0x63000+88,0x25000);Pointer(0x63000+152,0x64000);
            Obj(0x64000,"AutoChessPrepareModel",Game);StringField(0x64000+80,"1001");
        }

        public GameRoomObservation? Read(GarrisonSnapshot? garrison = null, int moduleSize = 226140160)
        {
            _seen = 0;
            return new GameRoomMemoryReader(new(Module, moduleSize), Bytes, (p, n, ns) => _types.GetValueOrDefault(p) == (n, ns),
                p => _strings[p]).Read(garrison, out _);
        }

        private long Class(string name, string ns) { var p = _next += 0x200; _types.Add(p, (name, ns)); return p; }
        private void Obj(long p, string name, string ns) => Pointer(p, Class(name, ns));
        private void Byte(long address, byte value) => _data[address] = value;
        public void Number(long p, int i) => Write(p, BitConverter.GetBytes(i));
        public void Pointer(long p, long i) => Write(p, BitConverter.GetBytes(i));
        public void StringField(long field, string value)
        {
            var address = _next += 0x200;
            _strings.Add(address, value);
            Pointer(field, address);
        }
        private void Write(long p, byte[] bytes)
        {
            for (int i = 0; i < bytes.Length; i++) _data[p + i] = bytes[i];
        }
        private byte[] Bytes(long address, int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = _data.GetValueOrDefault(address + i);
            if (address == ChangeOnSecondRead && ++_seen == 2) bytes[0]++;
            return bytes;
        }
        private void List(long list, long array, int count, bool pairs = false)
        {
            Obj(list, pairs ? "ListDict`2" : "List`1", pairs ? "Torappu" : "System.Collections.Generic");
            Pointer(list + 16, array); Number(list + 24, count); Pointer(array + 24, count);
        }
    }
}
