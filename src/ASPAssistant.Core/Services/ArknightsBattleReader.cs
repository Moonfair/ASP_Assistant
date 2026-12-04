using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ASPAssistant.Core.Services;

public enum BattleFeedState
{
    Connecting, WaitingForClient, WindowsOnly, WaitingForRound, Live, PermissionRequired,
    UnsupportedBuild, ReadInterrupted, ConnectionFailed, Restricted
}

public sealed record BattleUpdate(BattleFeedState State, BattleFrame? Sample = null,
    GarrisonSnapshot? Garrison = null, bool GarrisonInterrupted = false, GameRoomObservation? Room = null)
{
    public GameTargetKind Source { get; init; } = GameTargetKind.Windows;
    public bool RoomInterrupted { get; init; }
    // MuMu supplies the battle stage without publishing a synthetic inventory/HUD snapshot.
    public BattleStage? Stage { get; init; }
    public BattleStage? GetStage() => Garrison is { Phase: { } phase } g
        ? new(phase.State, g.Round, g.PlayerIndex, g.ActivityId, g.BossDamage) : Stage;
}

public sealed record BattleStage(int State, int Round, int PlayerIndex, string? ActivityId, BossDamageBoard? BossDamage);

/// <summary>Reads the fixed-step clock and character counters on the selected Windows client when the sampled objects validate.</summary>
public sealed class ArknightsBattleReader : IDisposable
{
    // Entries in the shipped x64 metadata. Candidate order is not a version gate.
    private const int CurrentBattleType = 147274440, LegacyBattleType = 145816640, LegacySingletonType = 148525152;
    private const int ClassParent = 88, StaticFields = 184, NativeObject = 16;
    private const int BattleLogger = 224, Level = 352, State = 552, Frame = 20, PlayTime = 24;
    private const int LoggerOwner = 24, LoggerStats = 48, CharacterRows = 48, DamageByType = 56;
    private const int ListItems = 16, ArrayLength = 24, ArrayData = 32;

    private readonly SafeProcessHandle _process;
    private readonly LoadedGameImage _module;
    private readonly Dictionary<long, (string Name, string Namespace)> _classes = [];
    private record struct BattleIdentity(long Controller, long Native, long Logger, long Stats, long Level);
    private BattleIdentity? _lastIdentity;
    private uint _lastFrame;
    private double _lastTime;
    private int _round;

    private ArknightsBattleReader(SafeProcessHandle process, LoadedGameImage module) => (_process, _module) = (process, module);

    // Replay validated data shapes without attaching a test to any game process.
    private readonly Func<long, int, byte[]>? _replay;
    internal ArknightsBattleReader(LoadedGameImage module, Func<long, int, byte[]> replay)
        : this(new SafeProcessHandle(IntPtr.Zero, false), module) => _replay = replay;

    public static ArknightsBattleReader? Open(uint expectedWindowPid, out BattleFeedState state)
    {
        state = BattleFeedState.WaitingForClient;
        var target = GameTargetSelection.FindWindowsClient();
        if (target == null || target.WindowPid != expectedWindowPid || !target.HasLiveWindow()) return null;
        state = BattleFeedState.UnsupportedBuild;
        if (!Environment.Is64BitProcess) return null;
        // Keep query and read access separate so a denied read is actionable only for the official game.
        using var query = OpenProcess(0x1000, false, expectedWindowPid);
        if (query.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var length = 1024;
        var image = new StringBuilder(length);
        if (!QueryFullProcessImageName(query, 0, image, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var path = image.ToString();
        if (!WindowsGameIdentity.IsOfficialX64Client(path)) return null;
        var folder = Path.GetDirectoryName(path)!;
        string assembly = Path.Combine(folder, "GameAssembly.dll");
        var handle = OpenProcess(0x1010, false, expectedWindowPid);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            using var process = Process.GetProcessById(checked((int)expectedWindowPid));
            var module = process.Modules.Cast<ProcessModule>().FirstOrDefault(m =>
                string.Equals(m.FileName, assembly, StringComparison.OrdinalIgnoreCase));
            if (module == null || !target.HasLiveWindow())
            {
                state = BattleFeedState.WaitingForClient; // loader/window race: retry the same PID
                return null;
            }
            var reader = new ArknightsBattleReader(handle, new(module.BaseAddress.ToInt64(), module.ModuleMemorySize));
            handle = null; // Ownership passes to the bound reader.
            state = BattleFeedState.WaitingForRound;
            return reader;
        }
        finally { handle?.Dispose(); }
    }

    public bool HasExited => !GetExitCodeProcess(_process, out uint exit) || exit != 259;

    public BattleUpdate Read()
    {
        var battle = ReadBattle();
        try
        {
            var garrison = new GarrisonMemoryReader(Bytes, IsObject, GameIdentifier);
            battle = battle with { Garrison = garrison.Read(FindController) };
        }
        catch (InvalidDataException) { battle = battle with { GarrisonInterrupted = true }; }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 299 or 487 or 998)
        { battle = battle with { GarrisonInterrupted = true }; }
        var room = new GameRoomMemoryReader(_module, Bytes, TypeMatches, GameIdentifier,
            () => new GarrisonMemoryReader(Bytes, IsObject, GameIdentifier).ReadLocalSeat(FindController));
        var observation = room.Read(battle.Garrison, out var interrupted);
        return battle with { Room = observation, RoomInterrupted = interrupted };
    }

    private BattleUpdate ReadBattle()
    {
        // A tick may advance during a read. Retry the entire snapshot rather than mixing frames.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { return ReadFrame(); }
            catch (InvalidDataException) { }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 299 or 487 or 998) { }
        }
        return new(BattleFeedState.ReadInterrupted);
    }

    private enum Roots { Unbound, Current, Legacy }
    private Roots _boundRoots;

    private (long Slot, long Controller) FindController()
    {
        if (_boundRoots != Roots.Unbound)
            return FromRoots(_boundRoots, out _, out _);
        bool pending = false;
        for (var roots = Roots.Current; roots <= Roots.Legacy; roots++)
        {
            try
            {
                var sample = FromRoots(roots, out bool verified, out bool uninitialized);
                if (verified)
                {
                    _boundRoots = roots; // Only after a typed controller class AND its parent agreed.
                    return sample;
                }
                pending |= uninitialized;
            }
            catch (InvalidDataException) { }
            catch (Win32Exception ex) when (ex.NativeErrorCode is 299 or 487 or 998) { }
        }
        Require(pending);
        return default;
    }

    private (long Slot, long Controller) FromRoots(Roots roots, out bool verified, out bool uninitialized)
    {
        verified = uninitialized = false;
        var type = Long(_module.Slot(roots == Roots.Current ? CurrentBattleType : LegacyBattleType));
        // The current primary declaration has a known lazy-initialisation token. Do not
        // follow an uninitialised token or borrow a generic singleton from a different layout.
        long parent = roots == Roots.Legacy ? Long(_module.Slot(LegacySingletonType)) : 0;
        if (IsPointer(type))
        {
            CheckType(type, "BattleController", "Torappu.Battle");
            var declaredParent = Long(type + ClassParent);
            Require(IsPointer(declaredParent) && (!IsPointer(parent) || parent == declaredParent));
            parent = declaredParent;
        }
        if (!IsPointer(parent))
        {
            uninitialized = roots == Roots.Current ? type == (0x20000001u | (45929u << 1))
                : (IsLazyType(type) || IsLazyType(parent)) && (type == 0 || IsLazyType(type)) && (parent == 0 || IsLazyType(parent));
            return default;
        }
        CheckType(parent, "SingletonMonoBehaviour`1", "Torappu");
        verified = IsPointer(type);
        var singleton = Long(parent + StaticFields);
        if (singleton == 0) { uninitialized = true; return default; }
        Require(IsPointer(singleton));
        var controller = Long(singleton);
        if (controller == 0) { uninitialized = true; return default; }
        var klass = ObjectType(controller, "BattleController", "Torappu.Battle");
        Require((!IsPointer(type) || klass == type) && Long(klass + ClassParent) == parent);
        verified = true;
        return (singleton, controller);
    }

    private static bool IsLazyType(long value) => value is >= 0x20000001 and < 0x40000000 && (value & 1) != 0;

    private BattleUpdate ReadFrame()
    {
        var (singleton, controller) = FindController();
        if (controller == 0) return Waiting();
        var klass = Long(controller);
        var native = Long(controller + NativeObject);
        var logger = Long(controller + BattleLogger);
        if (native == 0 || logger == 0) return Waiting();
        ObjectType(logger, "BattleLogger", "Torappu.Battle");
        Require(IsPointer(native) && Long(logger + LoggerOwner) == controller);
        var stats = Long(logger + LoggerStats);
        if (stats == 0) return Waiting();
        ObjectType(stats, "BattleStats", "");
        var rows = Long(stats + CharacterRows);
        if (rows == 0) return Waiting();
        ObjectType(rows, "ListDict`2", "Torappu");

        var identity = new BattleIdentity(controller, native, logger, stats, Long(controller + Level));
        var statics = Long(klass + StaticFields);
        Require(IsPointer(statics));
        var tick = Bytes(statics + Frame, 12);
        var frame = BitConverter.ToUInt32(tick);
        var seconds = BitConverter.ToInt64(tick, PlayTime - Frame) / 4294967296d;
        var state = Int(controller + State);
        Require(seconds is >= 0 and < 259200 && state is >= 0 and <= 3);
        var head = Bytes(rows + ListItems, 16);
        var list = ListContents(head, 128);
        var counters = new Dictionary<string, OperatorCounters>(StringComparer.Ordinal);
        if (list.Count > 0)
        {
            var entries = Bytes(list.Items + ArrayData, list.Count * 16);
            for (var i = 0; i < list.Count; i++)
            {
                var id = OperatorKey(BitConverter.ToInt64(entries, i * 16));
                if (!id.StartsWith("char_", StringComparison.Ordinal)) continue;
                Require(counters.TryAdd(id, Counters(BitConverter.ToInt64(entries, i * 16 + 8))));
            }
        }
        Require(Long(singleton) == controller && Long(controller + NativeObject) == native
            && Long(controller + BattleLogger) == logger && Long(logger + LoggerOwner) == controller
            && Long(logger + LoggerStats) == stats && Long(controller + Level) == identity.Level
            && Long(stats + CharacterRows) == rows && Int(controller + State) == state
            && head.AsSpan().SequenceEqual(Bytes(rows + ListItems, 16))
            && tick.AsSpan().SequenceEqual(Bytes(statics + Frame, 12)));
        if (identity != _lastIdentity || frame < _lastFrame || seconds < _lastTime) _round++;
        (_lastIdentity, _lastFrame, _lastTime) = (identity, frame, seconds);
        return new(BattleFeedState.Live, new(_round, frame, seconds, state == 3, counters));
    }

    private BattleUpdate Waiting()
    {
        _lastIdentity = null;
        return new(BattleFeedState.WaitingForRound);
    }

    private OperatorCounters Counters(long row)
    {
        ObjectType(row, "CharAdvancedStats", "");
        var types = Long(row + DamageByType);
        ObjectType(types, "List`1", "System.Collections.Generic");
        var list = ListContents(Bytes(types + ListItems, 16), 6);
        Require(list.Count == 6);
        var values = Bytes(list.Items + ArrayData, 24);
        double At(int slot)
        {
            var value = BitConverter.ToSingle(values, 4 * slot);
            Require(value is >= 0 and <= 1e15f);
            return value;
        }
        return new(At(1), At(2), At(3), At(5));
    }

    private (long Items, int Count) ListContents(byte[] head, int maximum)
    {
        var items = BitConverter.ToInt64(head);
        var count = BitConverter.ToInt32(head, 8);
        Require(count >= 0 && count <= maximum);
        if (count > 0)
        {
            Require(IsPointer(items));
            var capacity = Long(items + ArrayLength);
            Require(capacity >= count && capacity <= 65536);
        }
        return (items, count);
    }

    private string OperatorKey(long obj)
    {
        var key = GameIdentifier(obj);
        Require(key.Length is > 0 and <= 110 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '#' or '.' or '-'));
        return key;
    }

    private string GameIdentifier(long obj)
    {
        ObjectType(obj, "String", "System");
        var length = Int(obj + 16);
        Require(length is >= 0 and <= 256);
        if (length == 0) return "";
        var key = Encoding.Unicode.GetString(Bytes(obj + 20, length * 2));
        Require(!key.Any(char.IsControl));
        return key;
    }

    private long ObjectType(long obj, string name, string ns)
    {
        Require(IsPointer(obj));
        var type = Long(obj);
        CheckType(type, name, ns);
        return type;
    }

    private void CheckType(long type, string name, string ns)
    {
        Require(TypeMatches(type, name, ns));
    }

    private bool IsObject(long obj, string name, string ns) =>
        IsPointer(obj) && TypeMatches(Long(obj), name, ns);

    private bool TypeMatches(long type, string name, string ns)
    {
        Require(IsPointer(type));
        if (_classes.TryGetValue(type, out var found)) return found == (name, ns);
        var names = Bytes(type + 16, 16);
        bool EqualsName(long p, string expected) =>
            Bytes(p, expected.Length + 1).AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(expected + "\0"));
        if (!EqualsName(BitConverter.ToInt64(names), name) || !EqualsName(BitConverter.ToInt64(names, 8), ns)) return false;
        _classes.Add(type, (name, ns));
        return true;
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Battle snapshot changed or its layout did not match.");
    }
    private static bool IsPointer(long p) => p is >= 0x10000 and < 0x7fffffffffff && (p & 7) == 0;
    private long Long(long address) => BitConverter.ToInt64(Bytes(address, 8));
    private int Int(long address) => BitConverter.ToInt32(Bytes(address, 4));
    private byte[] Bytes(long address, int count)
    {
        Require(count is >= 1 and <= 2048 && address >= 0x10000 && address < 0x7fffffffffff - count);
        if (_replay != null) return _replay(address, count);
        var bytes = new byte[count];
        if (!ReadProcessMemory(_process, (nint)address, bytes, (nuint)count, out var read) || read != (nuint)count)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return bytes;
    }

    public void Dispose() => _process.Dispose();

    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, byte[] data, nuint count, out nuint read);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
}
