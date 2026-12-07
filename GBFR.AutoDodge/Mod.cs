using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GBFR.AutoDodge;

/// <summary>
/// v0.7 auto perfect-dodge using the game's own perfect-dodge path.
///
/// The player's "receive hit" handler starts like this (game 2.1.1):
///     if (dodgeComponent->IsInPerfectDodgeWindow())          // vtable +0x48
///         if (perfect dodge allowed && !(hit.flags & undodgeable))
///             hit.avoided = 1; dodgeComponent->OnPerfectDodgeSuccess(); ...; return 0;
/// When an auto-dodge should happen, this mod makes IsInPerfectDodgeWindow() answer "yes" for
/// that single call, so the game itself runs its real perfect dodge (all buffs, gauges, sigil
/// effects, cooldowns and the undodgeable checks such as red grabs follow the game's rules).
/// If the game accepts it, a dodge key press is sent so the character performs the dodge motion.
/// If the game refuses (undodgeable attack, state that cannot perfect dodge), the hit lands normally
/// and no cooldown is used.
///
/// F9 = marker in the log, F10 = toggle auto-dodge.
/// </summary>
public sealed unsafe class Mod : IMod
{
    private const string Tag = "[AutoDodge]";
    private const string ModId = "gbfr.autododge";
    private const int MaxLines = 60000;

    private const int StatusInvincible = 6;   // granted for 5 s by a perfect dodge
    private const int StatusIllusion = 9;
    private const int StatusBarrier = 41;
    private const int StatusStun = 1003;
    private const int StatusComponentOffset = 0xAE0;

    private const int StatusUprightPlus = 121;   // only used to locate AddStatus
    private const int StatusReversedPlus = 122;

    [Function(CallingConventions.Microsoft)]
    public delegate nint ProcessHitFn(nint a1, nint a2, nint a3, byte a4);

    [Function(CallingConventions.Microsoft)]
    public delegate nint ReceiveHitFn(nint self, nint hit, nint a3, nint a4);

    [Function(CallingConventions.Microsoft)]
    public delegate nint WindowCheckFn(nint dodgeComponent);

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
        {4, "減傷"}, {6, "無敵"}, {8, "霸體"}, {9, "幻影?"}, {41, "屏障"}, {1003, "昏厥"}, {1019, "恐懼"},
    };

    // ---- config ---------------------------------------------------------------
    private enum AutoMode { Dodge, Guard, Off }
    private volatile int _mode = (int)AutoMode.Dodge;
    private AutoMode Mode => (AutoMode)_mode;
    private bool _enabled => Mode == AutoMode.Dodge;
    private string _guardKeyName = "R";
    private int _guardVk = 'R';
    private double _lastManualGuard = -100;
    private int _guardTraces;
    private bool _overlay = true;
    private string _dodgeKeyName = "Shift";
    private int _dodgeVk = 0x10;
    private double _cooldown = 2.0;
    private double _manualDodgeGrace = 0.6;
    private double _pressHold = 0.05;

    // ---- hooks / layout ----------------------------------------------------------
    private ILogger? _logger;
    private IHook<ProcessHitFn>? _hitHook;
    private IHook<ReceiveHitFn>? _receiveHook;
    private IHook<WindowCheckFn>? _windowHook;
    private IHook<AddStatusFn>? _addStatusHook;
    private ProcessHitFn? _hitImpl;
    private ReceiveHitFn? _receiveImpl;
    private WindowCheckFn? _windowImpl;
    private AddStatusFn? _addStatusImpl;
    private nint _hookedWindowFn;
    private readonly object _hookLock = new();

    private int _actorOffset;    // receive-hit 'this' + actorOffset = actor (negative)
    private int _dodgeCompOffset; // receive-hit 'this' + offset = dodge component
    private int _windowSlot;      // vtable slot of IsInPerfectDodgeWindow
    private int _controlSlot;     // vtable slot (on the receive-hit 'this') that is non-zero for the player-controlled character
    private readonly Dictionary<nint, nint> _controlSeen = new();

    [ThreadStatic] private static nint t_forceComp;

    // ---- state ----------------------------------------------------------------
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double Now => _clock.Elapsed.TotalSeconds;

    private nint _localActor;           // target of the player hit function (local player)
    private nint _playerStatusComp;
    private double _invincibleUntil;
    private double _stunUntil;
    [ThreadStatic] private static bool t_inHit;
    [ThreadStatic] private static bool t_inReceive;
    [ThreadStatic] private static bool t_receiveSeen;
    private double _cooldownUntil;
    private double _lastManualDodge = -100;
    private double _lastInjection = -100;
    private bool _perfectDuringCall;
    private bool _loggedRelation;

    private int _traces;
    private static long s_textStart, s_textEnd;

    [DllImport("kernel32.dll")]
    private static extern void GetCurrentThreadStackLimits(out nint low, out nint high);

    /// Scans the raw thread stack for return addresses into the game's .text section.
    private static string StackScan()
    {
        byte probe = 0;
        nint sp = (nint)(&probe);
        GetCurrentThreadStackLimits(out _, out var high);
        var sb = new StringBuilder();
        int found = 0;
        long end = Math.Min((long)high, (long)sp + 0x20000);
        for (long a = ((long)sp + 7) & ~7L; a + 8 <= end && found < 40; a += 8)
        {
            long ra = *(long*)a;
            if (ra < s_textStart + 6 || ra >= s_textEnd) continue;
            byte* r = (byte*)ra;
            string kind;
            if (r[-5] == 0xE8)
                kind = $"->+{ra + *(int*)(r - 4) - s_base:X}";
            else if (r[-6] == 0xFF && r[-5] == 0x15) kind = "->[rip]";
            else if (r[-2] == 0xFF && (r[-1] & 0xF8) == 0xD0) kind = "->reg";
            else if (r[-3] == 0xFF && (r[-2] & 0x38) == 0x10) kind = $"->[r+0x{r[-1]:X}]";
            else if (r[-6] == 0xFF && (r[-5] & 0x38) == 0x10) kind = $"->[r+0x{*(int*)(r - 4):X}]";
            else if (r[-2] == 0xFF && (r[-1] & 0x38) == 0x10) kind = "->[r]";
            else continue;
            sb.Append($" +{ra - s_base:X}{kind}");
            found++;
        }
        return sb.ToString();
    }

    private StreamWriter? _file;
    private readonly object _fileLock = new();
    private int _lines, _marker;
    private static long s_base;

    public void Start(IModLoaderV1 loaderApi) => Init((IModLoader)loaderApi);
    public void StartEx(IModLoaderV1 loaderApi, IModConfigV1 _) => Init((IModLoader)loaderApi);

    private Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks? _hooks;

    private void Init(IModLoader loader)
    {
        _logger = (ILogger)loader.GetLogger();
        try
        {
            var dir = loader.GetDirectoryForModId(ModId);
            _file = new StreamWriter(Path.Combine(dir, "autododge_log.txt"), append: false, new UTF8Encoding(false)) { AutoFlush = true };
            Write($"# GBFR AutoDodge v0.11 log  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            LoadConfig(Path.Combine(dir, "autododge.ini"));

            if (loader.GetController<Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks>() is not { } controller ||
                !controller.TryGetTarget(out var hooks))
            {
                Log("reloaded.sharedlib.hooks is not available; mod disabled.");
                return;
            }
            _hooks = hooks;

            var module = Process.GetCurrentProcess().MainModule!;
            var baseAddr = (byte*)module.BaseAddress;
            s_base = (long)baseAddr;
            if (!TryGetTextSection(baseAddr, out var text, out var textSize))
            {
                Log("could not read .text section; mod disabled.");
                return;
            }
            s_textStart = (long)text;
            s_textEnd = (long)text + textSize;

            if (!TryLocateAddStatus(text, textSize, StatusUprightPlus, out var as1) ||
                !TryLocateAddStatus(text, textSize, StatusReversedPlus, out var as2) || as1 != as2)
            {
                Log("AddStatus not found (game updated?). Mod disabled.");
                return;
            }
            if (!TryFindCallTarget(text, textSize,
                    new byte?[] { 0xE8, null, null, null, null, 0x66, 0x83, 0xBC, 0x24 }, out var hitFn))
            {
                Log("hit function not found (game updated?). Mod disabled.");
                return;
            }
            if (!TryLocateReceiveHit(text, textSize, out var receiveFn))
            {
                Log("receive-hit handler not found (game updated?). Mod disabled.");
                return;
            }

            _addStatusImpl = AddStatusImpl;
            _addStatusHook = hooks.CreateHook(_addStatusImpl, (long)as1).Activate();
            _hitImpl = HitImpl;
            _hitHook = hooks.CreateHook(_hitImpl, (long)hitFn).Activate();
            _receiveImpl = ReceiveImpl;
            _receiveHook = hooks.CreateHook(_receiveImpl, (long)receiveFn).Activate();

            new Thread(KeyLoop) { IsBackground = true, Name = "AutoDodgeKeys" }.Start();
            var info = $"hit=+0x{(long)hitFn - s_base:X} receive=+0x{(long)receiveFn - s_base:X} " +
                       $"AddStatus=+0x{(long)as1 - s_base:X} comp=+0x{_dodgeCompOffset:X} slot=0x{_windowSlot:X} ctrl=0x{_controlSlot:X} actor={_actorOffset}";
            Log($"ready. {info} dodgeKey={_dodgeKeyName} mode={ModeText()} (F10 切換模式, F9 標記)");
            if (_overlay) new Thread(OverlayLoop) { IsBackground = true, Name = "AutoDodgeOverlay" }.Start();
            Write($"# {info} dodgeKey={_dodgeKeyName}");
        }
        catch (Exception ex)
        {
            Log($"init failed: {ex}");
        }
    }

    // ---- hooks -------------------------------------------------------------

    // Outer hit function: only used for logging hits on the controlled character.
    private nint HitImpl(nint a1, nint a2, nint a3, byte a4)
    {
        bool local = false;
        try { local = _localActor != 0 && ReadTarget(a1) == _localActor; } catch { }
        if (!local) return _hitHook!.OriginalFunction(a1, a2, a3, a4);
        bool outer = !t_inHit;
        if (outer) { t_inHit = true; t_receiveSeen = false; }
        try { return _hitHook!.OriginalFunction(a1, a2, a3, a4); }
        finally
        {
            if (outer)
            {
                t_inHit = false;
                if (!t_receiveSeen) Write($"HIT  這次命中沒有經過受擊判定函數（mod 無法介入）  ({Decide(Now)})");
            }
        }
    }

    // Player receive-hit handler: decides auto perfect dodge.
    private nint ReceiveImpl(nint self, nint hit, nint a3, nint a4)
    {
        nint actor = self + _actorOffset;
        if (!t_inReceive) UpdateControlled(self, actor);
        if (actor == _localActor && _localActor != 0) t_receiveSeen = true;
        if (!_loggedRelation && _localActor != 0)
        {
            _loggedRelation = true;
            Write($"# first receive-hit: actor=0x{actor:X} local=0x{_localActor:X} match={actor == _localActor}");
        }
        if (actor != _localActor || _localActor == 0 || t_inReceive)
            return _receiveHook!.OriginalFunction(self, hit, a3, a4);

        t_inReceive = true;
        try { return ReceiveLocal(self, hit, a3, a4); }
        finally { t_inReceive = false; }
    }

    // The game asks this (vtable slot 0xB8) before rumbling the controller after a perfect dodge:
    // non-zero only for the character you control. AI teammates return 0.
    private void UpdateControlled(nint self, nint actor)
    {
        try
        {
            nint vtbl = *(nint*)self;
            if (vtbl == 0 || _controlSlot == 0) return;
            var fn = (delegate* unmanaged<nint, int>)(*(nint*)(vtbl + _controlSlot));
            int ctrl = fn(self);
            if (!_controlSeen.TryGetValue(actor, out var prev) || prev != ctrl)
            {
                _controlSeen[actor] = ctrl;
                PlayerTypes.TryGetValue(ActorType(actor), out var pname);
                Write($"# 角色 {pname ?? "?"} actor=0x{actor:X} 操控={(ctrl != 0 ? "你" : "AI/隊友")} ({ctrl})");
            }
            if (ctrl != 0)
            {
                _localActor = actor;
                _playerStatusComp = actor + StatusComponentOffset;
            }
            else if (actor == _localActor)
            {
                _localActor = 0;
                _playerStatusComp = 0;
            }
        }
        catch { /* ignore */ }
    }

    private nint ReceiveLocal(nint self, nint hit, nint a3, nint a4)
    {
        var now = Now;
        string reason = Decide(now);
        if (reason != "INTERVENE" && now - _lastManualGuard < 1.0)
        {
            ulong gf = 0;
            try { gf = *(ulong*)(hit + 0xE8); } catch { }
            byte before = 0;
            try { before = *(byte*)(hit + 0x15B); } catch { }
            var r = _receiveHook!.OriginalFunction(self, hit, a3, a4);
            string tail = "";
            try { for (int i = 0x150; i < 0x168; i++) tail += (*(byte*)(hit + i)).ToString("X2"); } catch { }
            Write($"GHIT 格擋鍵按下 {now - _lastManualGuard:0.000}s 後受擊  hitflags=0x{gf:X} ret=0x{r:X} 15B:{before}->{tail}");
            return r;
        }
        if (reason != "INTERVENE")
        {
            if (reason != "invincible" && reason != "off")
            {
                ulong f = 0;
                try { f = *(ulong*)(hit + 0xE8); } catch { }
                Write($"PASS 不介入：{ReasonText(reason)}  (hitflags=0x{f:X})");
            }
            return _receiveHook!.OriginalFunction(self, hit, a3, a4);
        }

        nint comp = self + _dodgeCompOffset;
        if (!EnsureWindowHook(comp))
            return _receiveHook!.OriginalFunction(self, hit, a3, a4);

        _perfectDuringCall = false;
        nint result;
        t_forceComp = comp;
        try { result = _receiveHook!.OriginalFunction(self, hit, a3, a4); }
        finally { t_forceComp = 0; }

        ulong flags = 0;
        try { flags = *(ulong*)(hit + 0xE8); } catch { }

        if (_perfectDuringCall)
        {
            _cooldownUntil = now + _cooldown;
            bool manual = now - _lastManualDodge < _manualDodgeGrace;
            PressDodge();
            Write($"OK   遊戲觸發精準閃避，已按下閃避鍵{(manual ? "（你剛自己閃過但沒精準，補閃一次）" : "")}，冷卻 {_cooldown}s  (hitflags=0x{flags:X})");
        }
        else
        {
            Write($"SKIP 遊戲不接受這次精準閃避（不可閃避的攻擊或目前狀態不能閃），照常受擊  (hitflags=0x{flags:X} ret=0x{result:X})");
        }
        return result;
    }

    private nint WindowImpl(nint dodgeComponent)
    {
        if (dodgeComponent != 0 && dodgeComponent == t_forceComp)
        {
            t_forceComp = 0;   // only one forced perfect dodge per intervention
            return 1;
        }
        return _windowHook!.OriginalFunction(dodgeComponent);
    }

    private bool EnsureWindowHook(nint comp)
    {
        try
        {
            nint vtbl = *(nint*)comp;
            if (vtbl == 0) return false;
            nint fn = *(nint*)(vtbl + _windowSlot);
            if (fn == 0) return false;
            if (_hookedWindowFn == fn) return true;
            lock (_hookLock)
            {
                if (_hookedWindowFn == fn) return true;
                if (_hookedWindowFn != 0)
                {
                    Write($"WARN 閃避元件的判定函數改變了 (+0x{(long)fn - s_base:X})，不處理");
                    return false;
                }
                _windowImpl = WindowImpl;
                _windowHook = _hooks!.CreateHook(_windowImpl, (long)fn).Activate();
                _hookedWindowFn = fn;
                Write($"# window check hooked @+0x{(long)fn - s_base:X}");
                return true;
            }
        }
        catch (Exception ex)
        {
            Write($"WARN hook window check failed: {ex.Message}");
            return false;
        }
    }

    private string Decide(double now)
    {
        if (!_enabled) return "off";
        if (now < _invincibleUntil) return "invincible";
        if (now < _stunUntil) return "stunned";
        if (now < _cooldownUntil) return "cooldown";
        return "INTERVENE";
    }

    private static string ReasonText(string r) => r switch
    {
        "off" => "目前不是自動閃避模式",
        "stunned" => "昏厥中",
        "cooldown" => "冷卻中",
        "manual-dodge" => "你剛按了閃避鍵",
        "invincible" => "無敵中",
        _ => r,
    };

    private nint AddStatusImpl(
        nint comp, nint outHandle, int statusId, nint owner, float duration, int unk6, int unk7,
        nint paramBegin, nint paramEnd, byte f10, byte f11, byte f12, byte f13, byte f14, byte f15)
    {
        try
        {
            bool player = comp != 0 && comp == _playerStatusComp;
            if (player && (statusId == StatusInvincible || statusId == StatusIllusion) && duration > 0 && duration < 1000)
            {
                var t = Now;
                if (t >= _invincibleUntil) _invincibleUntil = t + duration;   // the game does not refresh a running one
                if (t_inReceive) _perfectDuringCall = true;
            }
            if (player && statusId == StatusStun && duration > 0 && duration < 1000)
                _stunUntil = Math.Max(_stunUntil, Now + duration);
            if (player && Now - _lastManualGuard < 1.0 && _guardTraces < 60)
            {
                _guardTraces++;
                Write($"GSTAT id={statusId} dur={duration:0.##} hit={(t_inHit ? 1 : 0)} recv={(t_inReceive ? 1 : 0)} {StackScan()}");
            }
            if (player && _traces < 40 && (statusId == StatusStun || statusId == 2 || statusId == 1016 || statusId == 1017))
            {
                _traces++;
                Write($"TRACE id={statusId} hit={(t_inHit ? 1 : 0)} recv={(t_inReceive ? 1 : 0)} {StackScan()}");
            }
            if (player)
            {
                StatusNames.TryGetValue(statusId, out var sname);
                Write($"STAT id={statusId}{(sname != null ? "(" + sname + ")" : "")} dur={duration:0.##}");
            }
        }
        catch { /* ignore */ }

        return _addStatusHook!.OriginalFunction(
            comp, outHandle, statusId, owner, duration, unk6, unk7, paramBegin, paramEnd,
            f10, f11, f12, f13, f14, f15);
    }

    // ---- input -----------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT* inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

    private void PressDodge()
    {
        _lastInjection = Now;
        int vk = _dodgeVk;
        double hold = _pressHold;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                SendKey(vk, true);
                Thread.Sleep((int)(hold * 1000));
                SendKey(vk, false);
            }
            catch { /* ignore */ }
        });
    }

    private static void SendKey(int vk, bool down)
    {
        INPUT input = default;
        if (vk is 0x01 or 0x02 or 0x04 or 0x05 or 0x06)
        {
            input.type = 0;
            uint flags = vk switch
            {
                0x01 => down ? 0x0002u : 0x0004u,
                0x02 => down ? 0x0008u : 0x0010u,
                0x04 => down ? 0x0020u : 0x0040u,
                _ => down ? 0x0080u : 0x0100u,
            };
            input.u.mi.dwFlags = flags;
            if (vk is 0x05 or 0x06) input.u.mi.mouseData = vk == 0x05 ? 1u : 2u;
        }
        else
        {
            input.type = 1;
            input.u.ki.wScan = (ushort)MapVirtualKeyW((uint)vk, 0);
            input.u.ki.dwFlags = 0x0008 | (down ? 0u : 0x0002u);
        }
        SendInput(1, &input, sizeof(INPUT));
    }

    private bool _guardDown;

    private string ModeText() => Mode switch
    {
        AutoMode.Dodge => "自動閃避",
        AutoMode.Guard => "自動格擋（收集資料中）",
        _ => "自動：關閉",
    };

    private void KeyLoop()
    {
        const int VK_F9 = 0x78, VK_F10 = 0x79;
        bool f9 = false, f10 = false;
        while (true)
        {
            var now = Now;
            if ((GetAsyncKeyState(_dodgeVk) & 0x8000) != 0 && now - _lastInjection > 0.3)
                _lastManualDodge = now;
            bool g = (GetAsyncKeyState(_guardVk) & 0x8000) != 0;
            if (g && !_guardDown && now - _lastInjection > 0.3)
            {
                _lastManualGuard = now;
                Write($"GUARD 你按了格擋鍵 ({_guardKeyName})");
            }
            _guardDown = g;

            bool n9 = (GetAsyncKeyState(VK_F9) & 0x8000) != 0;
            if (n9 && !f9)
            {
                _marker++;
                Write($"======== 標記 {_marker} ========");
                Log($"標記 {_marker}");
            }
            f9 = n9;

            bool n10 = (GetAsyncKeyState(VK_F10) & 0x8000) != 0;
            if (n10 && !f10)
            {
                _mode = (_mode + 1) % 3;
                Write($"======== 模式：{ModeText()} ========");
                Log($"模式：{ModeText()}");
                _overlayDirty = true;
            }
            f10 = n10;

            Thread.Sleep(15);
        }
    }

    // ---- overlay (only drawn on your own screen) -------------------------------

    private volatile bool _overlayDirty = true;
    private WndProcFn? _wndProc;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WndProcFn(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public nint hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern int FillRect(nint hdc, ref RECT r, nint brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawTextW(nint hdc, string text, int len, ref RECT r, uint fmt);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike,
        uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint hdc, uint color);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);

    private const uint KeyColor = 0x00010101;   // this colour is see-through
    private nint _font, _keyBrush;

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    private nint OverlayWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == 0x000F) // WM_PAINT
        {
            var hdc = BeginPaint(hwnd, out var ps);
            GetClientRect(hwnd, out var rc);
            FillRect(hdc, ref rc, _keyBrush);
            SetBkMode(hdc, 1);
            SelectObject(hdc, _font);
            var (text, color) = Mode switch
            {
                AutoMode.Dodge => ("◆ 自動閃避", Rgb(80, 220, 255)),
                AutoMode.Guard => ("■ 自動格擋（收集資料中）", Rgb(255, 170, 40)),
                _ => ("○ 自動：關閉", Rgb(170, 170, 170)),
            };
            // dark outline so the text stays readable on bright scenes
            SetTextColor(hdc, Rgb(10, 10, 10));
            for (int dx = -2; dx <= 2; dx += 2)
                for (int dy = -2; dy <= 2; dy += 2)
                {
                    if (dx == 0 && dy == 0) continue;
                    var r2 = new RECT { left = rc.left + 6 + dx, top = rc.top + 4 + dy, right = rc.right, bottom = rc.bottom };
                    DrawTextW(hdc, text, -1, ref r2, 0x0020 | 0x0100);
                }
            SetTextColor(hdc, color);
            var r1 = new RECT { left = rc.left + 6, top = rc.top + 4, right = rc.right, bottom = rc.bottom };
            DrawTextW(hdc, text, -1, ref r1, 0x0020 | 0x0100);
            EndPaint(hwnd, ref ps);
            return 0;
        }
        if (msg == 0x0014) return 1; // WM_ERASEBKGND
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static nint FindGameWindow()
    {
        nint fg = GetForegroundWindow();
        if (fg == 0) return 0;
        GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId ? fg : 0;
    }

    private void OverlayLoop()
    {
        try
        {
            _wndProc = OverlayWndProc;
            _keyBrush = CreateSolidBrush(KeyColor);
            _font = CreateFontW(-26, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 3 /*NONANTIALIASED*/, 0, "Microsoft JhengHei");
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandleW(0),
                lpszClassName = "GBFRAutoDodgeOverlay",
            };
            RegisterClassExW(ref wc);
            const uint exStyle = 0x00080000 /*LAYERED*/ | 0x00000020 /*TRANSPARENT*/ | 0x00000008 /*TOPMOST*/
                                 | 0x00000080 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/;
            nint hwnd = CreateWindowExW(exStyle, "GBFRAutoDodgeOverlay", "", 0x80000000 /*POPUP*/, 0, 0, 420, 44, 0, 0, wc.hInstance, 0);
            if (hwnd == 0) { Write("# overlay: 無法建立視窗"); return; }
            SetLayeredWindowAttributes(hwnd, KeyColor, 255, 0x1 /*COLORKEY*/);
            bool shown = false;
            int lastX = int.MinValue, lastY = int.MinValue;
            while (true)
            {
                while (PeekMessageW(out var m, 0, 0, 0, 1))
                {
                    TranslateMessage(ref m);
                    DispatchMessageW(ref m);
                }
                nint game = FindGameWindow();
                if (game != 0 && game != hwnd)
                {
                    GetClientRect(game, out var cr);
                    var pt = new POINT { x = 0, y = 0 };
                    ClientToScreen(game, ref pt);
                    int x = pt.x + 16, y = pt.y + Math.Max(8, (cr.bottom - cr.top) / 40);
                    if (!shown || x != lastX || y != lastY)
                    {
                        SetWindowPos(hwnd, -1 /*TOPMOST*/, x, y, 420, 44, 0x0010 /*NOACTIVATE*/ | 0x0040 /*SHOW*/);
                        lastX = x; lastY = y; shown = true;
                        _overlayDirty = true;
                    }
                }
                else if (shown && GetForegroundWindow() != hwnd)
                {
                    ShowWindow(hwnd, 0);
                    shown = false;
                }
                if (_overlayDirty && shown)
                {
                    _overlayDirty = false;
                    InvalidateRect(hwnd, 0, true);
                }
                Thread.Sleep(50);
            }
        }
        catch (Exception ex)
        {
            Write($"# overlay error: {ex.Message}");
        }
    }

    // ---- config ------------------------------------------------------------------

    private static readonly Dictionary<string, int> KeyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        {"LButton", 0x01}, {"RButton", 0x02}, {"MButton", 0x04}, {"XButton1", 0x05}, {"XButton2", 0x06},
        {"Space", 0x20}, {"Shift", 0x10}, {"LShift", 0xA0}, {"RShift", 0xA1}, {"Ctrl", 0x11}, {"LCtrl", 0xA2},
        {"Alt", 0x12}, {"Tab", 0x09}, {"CapsLock", 0x14},
    };

    private void LoadConfig(string path)
    {
        if (!File.Exists(path))
        {
            File.WriteAllText(path,
                "; 自動精準閃避 設定\n" +
                "; DodgeKey：遊戲裡的閃避鍵。可填 RButton LButton MButton XButton1 XButton2 Space Shift LShift Ctrl Alt Tab，或單一英文字母/數字\n" +
                "DodgeKey=Shift\n" +
                "; GuardKey：遊戲裡的格擋鍵\n" +
                "GuardKey=R\n" +
                "; Mode：啟動時的模式 dodge / guard / off（遊戲中按 F10 依序切換）\n" +
                "Mode=dodge\n" +
                "; Overlay：遊戲畫面左上角顯示目前模式（只有你看得到）\n" +
                "Overlay=true\n" +
                "; 成功精準閃避後的冷卻秒數\n" +
                "Cooldown=2\n", new UTF8Encoding(false));
        }
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(";") || !line.Contains('=')) continue;
            var k = line[..line.IndexOf('=')].Trim();
            var v = line[(line.IndexOf('=') + 1)..].Trim();
            switch (k.ToLowerInvariant())
            {
                case "dodgekey":
                    if (KeyNames.TryGetValue(v, out var vk)) { _dodgeVk = vk; _dodgeKeyName = v; }
                    else if (v.Length == 1 && char.IsLetterOrDigit(v[0])) { _dodgeVk = char.ToUpperInvariant(v[0]); _dodgeKeyName = v.ToUpperInvariant(); }
                    break;
                case "enabled": if (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0") _mode = (int)AutoMode.Off; break;
                case "mode":
                    _mode = v.ToLowerInvariant() switch { "guard" => (int)AutoMode.Guard, "off" => (int)AutoMode.Off, _ => (int)AutoMode.Dodge };
                    break;
                case "overlay": _overlay = !(v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0"); break;
                case "guardkey":
                    if (KeyNames.TryGetValue(v, out var gk)) { _guardVk = gk; _guardKeyName = v; }
                    else if (v.Length == 1 && char.IsLetterOrDigit(v[0])) { _guardVk = char.ToUpperInvariant(v[0]); _guardKeyName = v.ToUpperInvariant(); }
                    break;
                case "cooldown": if (double.TryParse(v, out var c) && c >= 0) _cooldown = c; break;
            }
        }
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

    private void Write(string line)
    {
        lock (_fileLock)
        {
            if (_file == null || _lines >= MaxLines) return;
            _lines++;
            _file.WriteLine($"{Now,9:0.000} {line}");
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

    private static int FindUnique(byte* text, int size, byte?[] pattern)
    {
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
            if (matches > 1) return -1;
        }
        return matches == 1 ? found : -1;
    }

    private static bool TryFindCallTarget(byte* text, int size, byte?[] pattern, out nint target)
    {
        target = 0;
        int at = FindUnique(text, size, pattern);
        if (at < 0) return false;
        target = (nint)(text + at + 5 + *(int*)(text + at + 1));
        return true;
    }

    // Receive-hit handler:
    //   4C 8D B7 <actorOff> 4C 8D BF <compOff> 48 8B 87 <compOff> 4C 89 F9 FF 50 <slot> 84 C0
    // function start: 41 57 41 56 41 55 41 54 56 57 55 53 48 81 EC
    private bool TryLocateReceiveHit(byte* text, int size, out nint function)
    {
        function = 0;
        int at = FindUnique(text, size, new byte?[]
        {
            0x4C, 0x8D, 0xB7, null, null, null, null, 0x4C, 0x8D, 0xBF, null, null, null, null,
            0x48, 0x8B, 0x87, null, null, null, null, 0x4C, 0x89, 0xF9, 0xFF, 0x50, null, 0x84, 0xC0,
        });
        if (at < 0) return false;
        int actorOff = *(int*)(text + at + 3);
        int compOff = *(int*)(text + at + 10);
        int compOff2 = *(int*)(text + at + 17);
        int slot = text[at + 26];
        if (compOff != compOff2) return false;

        ReadOnlySpan<byte> prologue = stackalloc byte[] { 0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x55, 0x53, 0x48, 0x81, 0xEC };
        int from = Math.Max(0, at - 0x100);
        var span = new ReadOnlySpan<byte>(text + from, at - from);
        int start = span.LastIndexOf(prologue);
        if (start < 0) return false;

        // C6 83 5B 01 00 00 01 4C 89 F9 E8 <success> 48 8B 07 48 89 F9 FF 90 <ctrlSlot> 85 C0
        int succ = FindUnique(text, size, new byte?[]
        {
            0xC6, 0x83, 0x5B, 0x01, 0x00, 0x00, 0x01, 0x4C, 0x89, 0xF9, 0xE8, null, null, null, null,
            0x48, 0x8B, 0x07, 0x48, 0x89, 0xF9, 0xFF, 0x90, null, null, null, null, 0x85, 0xC0,
        });
        if (succ < 0 || succ < at || succ - at > 0x100) return false;
        _controlSlot = *(int*)(text + succ + 23);

        _actorOffset = actorOff;
        _dodgeCompOffset = compOff;
        _windowSlot = slot;
        function = (nint)(text + from + start);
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
