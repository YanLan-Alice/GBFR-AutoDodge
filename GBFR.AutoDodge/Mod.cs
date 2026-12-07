using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GBFR.AutoDodge;

/// <summary>
/// v0.1 diagnostic build. Changes nothing in the game.
/// Logs every damage event whose target is a player character and every status
/// the game grants, so the real auto-dodge can be built on verified data.
/// Press F9 in game to write a numbered marker into the log.
/// </summary>
public sealed unsafe class Mod : IMod
{
    private const string Tag = "[AutoDodge]";
    private const string ModId = "gbfr.autododge";
    private const int MaxLines = 30000;

    // Fraux ◆◆◆ status ids, used only to locate the game's AddStatus function.
    private const int StatusUprightPlus = 121;
    private const int StatusReversedPlus = 122;

    [Function(CallingConventions.Microsoft)]
    public delegate nint ProcessDamageFn(nint a1, nint a2, nint a3, byte a4);

    [Function(CallingConventions.Microsoft)]
    public delegate nint AddStatusFn(
        nint statusComponent, nint outHandle, int statusId, nint owner,
        float duration, int unk6, int unk7, nint paramBegin, nint paramEnd,
        byte flag10, byte flag11, byte flag12, byte flag13, byte flag14, byte flag15);

    private static readonly Dictionary<uint, string> PlayerTypes = new()
    {
        {0x26A4848A, "Pl0000"}, {0x9498420D, "Pl0100"}, {0x34D4FD8F, "Pl0200"}, {0xF8D73D33, "Pl0300"},
        {0x7B5934AD, "Pl0400"}, {0x443D46BB, "Pl0500"}, {0xA9D6569E, "Pl0600"}, {0xFBA6615D, "Pl0700"},
        {0x63A7C3F0, "Pl0800"}, {0xF96A90C2, "Pl0900"}, {0x28AC1108, "Pl1000"}, {0x94E2514E, "Pl1100"},
        {0x2B4AA114, "Pl1200"}, {0xC97F3365, "Pl1300"}, {0x601AA977, "Pl1400"}, {0xBCC238DE, "Pl1500"},
        {0xC3155079, "Pl1600"}, {0xD16CFBDE, "Pl1700"}, {0x6FDD6932, "Pl1800"}, {0x8056ABCD, "Pl1900"},
        {0xF5755C0E, "Pl2000"}, {0x9C89A455, "Pl2100"}, {0x59DB0CD9, "Pl2200"}, {0xDA5A8E25, "Pl2300"},
        {0x4C714F77, "Pl2400"}, {0xE330418F, "Pl2500"}, {0xE3D1BE26, "Pl2600"}, {0x91418145, "Pl2700"},
        {0x48ADDA36, "Pl2800"}, {0x0A58FB4D, "Pl2900"}, {0x98F51AA6, "Pl3000"},
    };

    private static readonly Dictionary<int, string> StatusNames = new()
    {
        {4, "減傷"}, {6, "無敵"}, {8, "霸體"}, {9, "幻影"}, {10, "protect"}, {11, "protected"},
        {41, "屏障"}, {134, "stundown"}, {1003, "昏厥(stun)"}, {1019, "恐懼"},
    };

    private ILogger? _logger;
    private IHook<ProcessDamageFn>? _damageHook;
    private IHook<AddStatusFn>? _addStatusHook;
    private ProcessDamageFn? _damageImpl;
    private AddStatusFn? _addStatusImpl;

    private StreamWriter? _file;
    private readonly object _fileLock = new();
    private int _lines;
    private int _marker;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public void Start(IModLoaderV1 loaderApi) => Init((IModLoader)loaderApi);
    public void StartEx(IModLoaderV1 loaderApi, IModConfigV1 _) => Init((IModLoader)loaderApi);

    private void Init(IModLoader loader)
    {
        _logger = (ILogger)loader.GetLogger();
        try
        {
            var dir = loader.GetDirectoryForModId(ModId);
            var path = Path.Combine(dir, "autododge_log.txt");
            _file = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            Write($"# GBFR AutoDodge v0.1 偵測版 log  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

            if (loader.GetController<Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks>() is not { } controller ||
                !controller.TryGetTarget(out var hooks))
            {
                Log("reloaded.sharedlib.hooks is not available; mod disabled.");
                return;
            }

            var module = Process.GetCurrentProcess().MainModule!;
            var baseAddr = (byte*)module.BaseAddress;
            if (!TryGetTextSection(baseAddr, out var text, out var textSize))
            {
                Log("could not read .text section; mod disabled.");
                return;
            }

            // ProcessDamageEvent: E8 <rel32> 66 83 BC 24 ?? ?? ?? ?? ??
            if (TryFindCallTarget(text, textSize,
                    new byte?[] { 0xE8, null, null, null, null, 0x66, 0x83, 0xBC, 0x24 }, out var damageFn))
            {
                _damageImpl = DamageImpl;
                _damageHook = hooks.CreateHook(_damageImpl, (long)damageFn).Activate();
                Log($"damage hook @+0x{(long)damageFn - (long)baseAddr:X}");
            }
            else
            {
                Log("damage function not found (game updated?)");
            }

            if (TryLocateAddStatus(text, textSize, StatusUprightPlus, out var a1) &&
                TryLocateAddStatus(text, textSize, StatusReversedPlus, out var a2) && a1 == a2)
            {
                _addStatusImpl = AddStatusImpl;
                _addStatusHook = hooks.CreateHook(_addStatusImpl, (long)a1).Activate();
                Log($"status hook @+0x{(long)a1 - (long)baseAddr:X}");
            }
            else
            {
                Log("AddStatus not found (game updated?)");
            }

            new Thread(MarkerLoop) { IsBackground = true, Name = "AutoDodgeMarker" }.Start();
            Log("ready. 偵測版只記錄資料，不改變遊戲行為。遊戲中按 F9 可插入標記。");
        }
        catch (Exception ex)
        {
            Log($"init failed: {ex}");
        }
    }

    // ---- hooks -------------------------------------------------------------

    private nint DamageImpl(nint a1, nint a2, nint a3, byte a4)
    {
        nint target = 0;
        uint targetType = 0;
        int dmgBefore = 0;
        ulong flags = 0;
        try
        {
            target = ReadTarget(a1);
            if (target != 0)
                targetType = ActorType(target);
            if (a2 != 0)
            {
                dmgBefore = *(int*)(a2 + 0xD0);
                flags = *(ulong*)(a2 + 0xD8);
            }
        }
        catch { /* ignore */ }

        var result = _damageHook!.OriginalFunction(a1, a2, a3, a4);

        try
        {
            if (targetType != 0 && PlayerTypes.TryGetValue(targetType, out var name))
            {
                int dmgAfter = *(int*)(a2 + 0xD0);
                int action = *(int*)(a2 + 0x154);
                float stun = *(float*)(a2 + 0xE8);
                uint idx = *(uint*)(target + 0x170);

                string src = "?";
                nint srcEntity = *(nint*)(a2 + 0x18);
                if (srcEntity != 0)
                {
                    nint srcInst = *(nint*)(srcEntity + 0x70);
                    if (srcInst != 0)
                    {
                        uint t = ActorType(srcInst);
                        src = PlayerTypes.TryGetValue(t, out var pn) ? pn : $"0x{t:X8}";
                    }
                }

                Write($"HIT  target={name}#{idx} inst=0x{target:X} dmg={dmgBefore}->{dmgAfter} " +
                      $"flags=0x{flags:X16} action=0x{action:X} stun={stun:0.##} src={src} a4={a4} ret=0x{result:X}");
            }
        }
        catch { /* ignore */ }

        return result;
    }

    private nint AddStatusImpl(
        nint comp, nint outHandle, int statusId, nint owner, float duration, int unk6, int unk7,
        nint paramBegin, nint paramEnd, byte f10, byte f11, byte f12, byte f13, byte f14, byte f15)
    {
        try
        {
            StatusNames.TryGetValue(statusId, out var sname);
            Write($"STAT id={statusId}{(sname != null ? "(" + sname + ")" : "")} dur={duration:0.##} " +
                  $"comp=0x{comp:X} owner=0x{owner:X} u6=0x{unk6:X} u7={unk7} " +
                  $"f={f10},{f11},{f12},{f13},{f14},{f15}");
        }
        catch { /* ignore */ }

        return _addStatusHook!.OriginalFunction(
            comp, outHandle, statusId, owner, duration, unk6, unk7, paramBegin, paramEnd,
            f10, f11, f12, f13, f14, f15);
    }

    // ---- helpers -------------------------------------------------------------

    private static nint ReadTarget(nint a1)
    {
        if (a1 == 0) return 0;
        nint p = *(nint*)(a1 + 0x08);
        if (p == 0) return 0;
        return *(nint*)p;
    }

    private static uint ActorType(nint actor)
    {
        nint vtbl = *(nint*)actor;
        if (vtbl == 0) return 0;
        var fn = (delegate* unmanaged<nint, uint*, nint>)(*(nint*)(vtbl + 0x58));
        uint type = 0;
        fn(actor, &type);
        return type;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private void MarkerLoop()
    {
        const int VK_F9 = 0x78;
        bool down = false;
        while (true)
        {
            bool now = (GetAsyncKeyState(VK_F9) & 0x8000) != 0;
            if (now && !down)
            {
                _marker++;
                Write($"======== 標記 {_marker} ========");
                Log($"標記 {_marker}");
            }
            down = now;
            Thread.Sleep(30);
        }
    }

    private void Write(string line)
    {
        lock (_fileLock)
        {
            if (_file == null || _lines >= MaxLines) return;
            _lines++;
            _file.WriteLine($"{_clock.Elapsed.TotalSeconds,9:0.000} {line}");
            if (_lines == MaxLines) _file.WriteLine("# log limit reached");
        }
    }

    // ---- signature scanning ---------------------------------------------------

    private static bool TryGetTextSection(byte* baseAddr, out byte* text, out int size)
    {
        text = null; size = 0;
        int peOff = *(int*)(baseAddr + 0x3C);
        byte* nt = baseAddr + peOff;
        if (*(uint*)nt != 0x00004550) return false;
        ushort sections = *(ushort*)(nt + 6);
        ushort optSize = *(ushort*)(nt + 20);
        byte* sec = nt + 24 + optSize;
        for (int i = 0; i < sections; i++, sec += 40)
        {
            if (sec[0] == '.' && sec[1] == 't' && sec[2] == 'e' && sec[3] == 'x' && sec[4] == 't')
            {
                size = *(int*)(sec + 8);
                text = baseAddr + *(uint*)(sec + 12);
                return size > 0;
            }
        }
        return false;
    }

    /// Finds exactly one match of the pattern (which must start with E8 rel32) and returns the call target.
    private static bool TryFindCallTarget(byte* text, int size, byte?[] pattern, out nint target)
    {
        target = 0;
        int matches = 0, found = -1;
        byte first = pattern[0]!.Value;
        for (int i = 0; i + pattern.Length <= size; i++)
        {
            if (text[i] != first) continue;
            bool ok = true;
            for (int j = 1; j < pattern.Length; j++)
            {
                if (pattern[j] is byte b && text[i + j] != b) { ok = false; break; }
            }
            if (!ok) continue;
            matches++; found = i;
            if (matches > 1) return false;
        }
        if (matches != 1) return false;
        target = (nint)(text + found + 5 + *(int*)(text + found + 1));
        return true;
    }

    // 41 B8 <id> 00 00 00 E8 <AddStatus> 48 8D 8E ?? ?? ?? ?? 48 8B 86 ?? ?? ?? ?? FF 90 B8 00 00 00
    private static bool TryLocateAddStatus(byte* text, int size, int statusId, out nint addStatus)
    {
        addStatus = 0;
        var span = new ReadOnlySpan<byte>(text, size);
        ReadOnlySpan<byte> anchor = stackalloc byte[] { 0x41, 0xB8, (byte)statusId, 0x00, 0x00, 0x00, 0xE8 };
        int found = -1, matches = 0, pos = 0;
        while (pos < size)
        {
            int idx = span.Slice(pos).IndexOf(anchor);
            if (idx < 0) break;
            int at = pos + idx;
            pos = at + 1;
            if (at + 31 > size) break;
            if (text[at + 11] == 0x48 && text[at + 12] == 0x8D && text[at + 13] == 0x8E &&
                text[at + 18] == 0x48 && text[at + 19] == 0x8B && text[at + 20] == 0x86 &&
                text[at + 25] == 0xFF && text[at + 26] == 0x90 && text[at + 27] == 0xB8)
            {
                found = at; matches++;
            }
        }
        if (matches != 1) return false;
        int callAt = found + 6;
        addStatus = (nint)(text + callAt + 5 + *(int*)(text + callAt + 1));
        return true;
    }

    private void Log(string message) => _logger?.WriteLine($"{Tag} {message}");

    // ---- IMod ---------------------------------------------------------------
    public void Suspend() { }
    public void Resume() { }
    public void Unload() { }
    public bool CanUnload() => false;
    public bool CanSuspend() => false;
    public Action Disposing { get; } = () => { };
}
