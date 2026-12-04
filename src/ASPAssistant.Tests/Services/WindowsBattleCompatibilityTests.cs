using System.Text;
using ASPAssistant.Core.Services;

namespace ASPAssistant.Tests.Services;

public class WindowsBattleCompatibilityTests
{
    // Fictional object addresses; only module-relative roots and the relevant field layout model the two builds.
    private sealed class Scene
    {
        internal const long Image = 0x40000000, Type = 0x11000, Parent = 0x12000, Controller = 0x13000;
        internal const int Current = 147274440, Legacy = 145816640, LegacyParent = 148525152;
        private readonly Dictionary<long,byte> _mem = [];
        private long _str = 0x50000;
        internal void Put(long at, byte[] b) { for (int i=0;i<b.Length;i++) _mem[at+i]=b[i]; }
        internal void Ptr(long at,long v) => Put(at,BitConverter.GetBytes(v));
        private void Num(long at,int v) => Put(at,BitConverter.GetBytes(v));
        private void Text(long field,string txt)
        { _str+=256; Ptr(field,_str); Put(_str,Encoding.ASCII.GetBytes(txt+"\0")); }
        private void Names(long k,string name,string ns) { Text(k+16,name);Text(k+24,ns); }
        private void Obj(long at,long k,string name,string ns) { Ptr(at,k);Names(k,name,ns); }
        internal Scene(bool modern)
        {
            Names(Type,"BattleController","Torappu.Battle"); Names(Parent,"SingletonMonoBehaviour`1","Torappu");
            Names(0x14000,"AutoChessBattleUIPlayerInfoView","Torappu.UI.AutoChess.Battle");
            Ptr(Image+Current,modern?Type:0x14000); Ptr(Image+Legacy,modern?0x14000:Type);
            Ptr(Image+LegacyParent,modern?0x14000:Parent);
            Ptr(Type+88,Parent);Ptr(Parent+184,0x18000);Ptr(0x18000,Controller);Ptr(Controller,Type);
            Ptr(Controller+16,0x20000);Ptr(Controller+224,0x21000);Obj(0x21000,0x31000,"BattleLogger","Torappu.Battle");
            Ptr(0x21000+24,Controller);Ptr(0x21000+48,0x22000);Obj(0x22000,0x32000,"BattleStats","");
            Ptr(0x22000+48,0x23000);Obj(0x23000,0x33000,"ListDict`2","Torappu");
            Ptr(Type+184,0x24000);Num(0x24000+20,100);Ptr(0x24000+24,3L<<32);
            Ptr(0x23000+16,0x25000);Num(0x23000+24,1);Ptr(0x25000+24,1);Ptr(0x25000+32,0x26000);Ptr(0x25000+40,0x27000);
            Obj(0x26000,0x36000,"String","System");Num(0x26000+16,9);Put(0x26000+20,Encoding.Unicode.GetBytes("char_test"));
            Obj(0x27000,0x37000,"CharAdvancedStats","");Ptr(0x27000+56,0x28000);
            Obj(0x28000,0x38000,"List`1","System.Collections.Generic");Ptr(0x28000+16,0x29000);
            Num(0x28000+24,6);Ptr(0x29000+24,6);
            var parts=new float[]{0,101,20,3,999,4}; for(int i=0;i<parts.Length;i++) Put(0x29000+32+i*4,BitConverter.GetBytes(parts[i]));
        }
        internal ArknightsBattleReader Open() => new(new(Image,210_000_000),
            (at,n)=>Enumerable.Range(0,n).Select(i=>_mem.GetValueOrDefault(at+i)).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadsIndependentDamageWithOnlyTheCorrectBattleSchema(bool modern)
    {
        var s=new Scene(modern); using var reader=s.Open();
        var result=reader.Read();
        Assert.Equal(BattleFeedState.Live,result.State);
        Assert.Equal(128d,result.Sample!.Operators["char_test"].Damage);
        Assert.Equal(3d,result.Sample.GameSeconds);
        Assert.Null(result.Room);
    }

    [Fact]
    public void UnrecognizedRootsNeverYieldAnEmptyFrameOrClaimAConfirmedLobby()
    {
        var s=new Scene(true);s.Ptr(Scene.Image+Scene.Current,0x14000);
        using var reader=s.Open();var u=reader.Read();
        Assert.Null(u.Sample);Assert.Equal(BattleFeedState.ReadInterrupted,u.State);
    }

    [Fact]
    public void LazyNewDeclarationCanBecomeLiveInTheSameProcess()
    {
        var s=new Scene(true);s.Ptr(Scene.Image+Scene.Current,0x20000001u | (45929u<<1));
        using var reader=s.Open();Assert.Equal(BattleFeedState.WaitingForRound,reader.Read().State);
        s.Ptr(Scene.Image+Scene.Current,Scene.Type);Assert.Equal(BattleFeedState.Live,reader.Read().State);
    }

    [Fact]
    public void RejectsTheWrongLoggerOwnerEvenWhenTheNewControllerIsRecognized()
    {
        var s=new Scene(true);s.Ptr(0x21000+24,0x77700);
        using var reader=s.Open();var u=reader.Read();
        Assert.Equal(BattleFeedState.ReadInterrupted,u.State);Assert.Null(u.Sample);
    }

    [Fact]
    public void VerifiedNewControllerCanWaitInLobbyThenReadTheFirstRoundWithoutReopening()
    {
        var s=new Scene(true);s.Ptr(0x18000,0);using var reader=s.Open();
        var waiting=reader.Read();Assert.Equal(BattleFeedState.WaitingForRound,waiting.State);Assert.Null(waiting.Sample);
        s.Ptr(0x18000,Scene.Controller);Assert.Equal(BattleFeedState.Live,reader.Read().State);
    }
}
