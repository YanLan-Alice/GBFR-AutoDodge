using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GBFR.AutoDodge;

/// <summary>
/// GBFR AutoDodge 1.0: automatic perfect dodge / perfect guard that runs the game's own code.
///
/// Dodge: the player's receive-hit handler first asks the dodge component whether it is inside
/// the perfect-dodge window (vtable +0x48). For the character you control, when no invincibility
/// or illusion is active, that one question is answered "yes", so the game runs its real perfect
/// dodge (invincibility, gauges, sigils, undodgeable-attack rules); the dodge key is then pressed
/// for the motion. Guard: the same idea on the perfect-guard check inside the guard handler.
///
/// Keys: F10 cycles dodge / guard / off; ` tap = on/off, hold = dodge <-> guard;
/// F9 hold = debug mode (log to autododge_log.txt), F9 tap while debugging = marker.
/// Every game function is found by byte pattern at start-up; if the game changed, nothing is
/// hooked and the on-screen badge says the mod is disabled.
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
    public delegate nint GuardFn(nint actor, nint hit);

    [Function(CallingConventions.Microsoft)]
    public delegate nint PerfectGuardCheckFn(nint guardComponent, nint hit);

    [Function(CallingConventions.Microsoft)]
    public delegate nint GuardGateFn(nint obj);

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
    private double _guardTapInterval = 0.1;

    // ---- hooks / layout ----------------------------------------------------------
    private ILogger? _logger;
    private IHook<ProcessHitFn>? _hitHook;
    private IHook<ReceiveHitFn>? _receiveHook;
    private IHook<GuardFn>? _guardHook;
    private IHook<PerfectGuardCheckFn>? _pgCheckHook;
    private GuardFn? _guardImpl;
    private PerfectGuardCheckFn? _pgCheckImpl;
    private nint _pgSuccessFn;          // called by the game when a perfect guard is accepted
    private int _gateOff1, _gateOff2;   // guard handler: [[actor+off1]+off2]+0x150 -> "guard state" object
    private int _guardCompOff;          // actor + off = guard component passed to the perfect-guard check
    [ThreadStatic] private static nint t_guardActor;     // actor for which a perfect guard is being forced
    [ThreadStatic] private static nint t_gateObj;
    [ThreadStatic] private static bool t_guardReached, t_guardForced;
    [ThreadStatic] private static int t_gateOrig, t_checkOrig;
    [ThreadStatic] private static bool t_windowUsed;
    private double _lastPerfectGuard = -100;
    private double _lastForcedGuard = -100;
    [ThreadStatic] private static nint t_noPerfectComp;
    [ThreadStatic] private static bool t_ringForce;
    private double _ringGuardChance = 30;
    private bool _skipZeroDamage = true;
    private double PerfectGuardReuse = 0.1;   // GuardReuse in the ini
    private IHook<AddStatusFn>? _addStatusHook;
    private ProcessHitFn? _hitImpl;
    private ReceiveHitFn? _receiveImpl;
    private AddStatusFn? _addStatusImpl;
    private readonly object _hookLock = new();

    private int _actorOffset;    // receive-hit 'this' + actorOffset = actor (negative)
    private int _dodgeCompOffset; // receive-hit 'this' + offset = dodge component
    private int _windowSlot;      // vtable slot of IsInPerfectDodgeWindow
    private int _statusListOff;   // receive-hit 'this' + off = begin/end of the active status list
    private int _statusIdOff;     // status object + off = status id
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
    // 1.0.1: the receive-hit record carries the attack's damage as an int at +0xD4
    // (scales with the attack's multiplier at +0xE0); attacks with no damage carry 0.
    private const int HitDamageOffset = 0xD4;
    private int _zeroDumps;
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
    private volatile bool _debug;
    private double _markerFlashUntil;
    private bool _logOpened;
    private string? _logPath, _startupInfo;
    private volatile bool _ready;
    private volatile string? _disabledReason;
    private const string Version = "1.0.5";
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
            _logPath = Path.Combine(dir, "autododge_log.txt");
            LoadConfig(Path.Combine(dir, "autododge.ini"));
            if (_overlay) new Thread(OverlayLoop) { IsBackground = true, Name = "AutoDodgeOverlay" }.Start();

            if (loader.GetController<Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks>() is not { } controller ||
                !controller.TryGetTarget(out var hooks))
            {
                Disable("找不到 Reloaded 的 hooks 函式庫");
                return;
            }
            _hooks = hooks;

            var module = Process.GetCurrentProcess().MainModule!;
            var baseAddr = (byte*)module.BaseAddress;
            s_base = (long)baseAddr;
            if (!TryGetTextSection(baseAddr, out var text, out var textSize))
            {
                Disable("讀不到遊戲程式碼");
                return;
            }
            s_textStart = (long)text;
            s_textEnd = (long)text + textSize;

            // Every game function is found by its byte pattern; if any is missing (game updated),
            // nothing is hooked and the overlay says so instead of risking a crash.
            if (!TryLocateAddStatus(text, textSize, StatusUprightPlus, out var as1) ||
                !TryLocateAddStatus(text, textSize, StatusReversedPlus, out var as2) || as1 != as2 ||
                !TryFindCallTarget(text, textSize,
                    new byte?[] { 0xE8, null, null, null, null, 0x66, 0x83, 0xBC, 0x24 }, out var hitFn) ||
                !TryLocateReceiveHit(text, textSize, out var receiveFn) ||
                _controlSlot == 0 || _statusListOff == 0)
            {
                Disable("遊戲版本不符（可能已更新）");
                return;
            }
            bool guardOk = TryLocateGuard(text, textSize, out var guardFn, out var pgCheck);

            _addStatusImpl = AddStatusImpl;
            _addStatusHook = hooks.CreateHook(_addStatusImpl, (long)as1).Activate();
            _hitImpl = HitImpl;
            _hitHook = hooks.CreateHook(_hitImpl, (long)hitFn).Activate();
            _receiveImpl = ReceiveImpl;
            _receiveHook = hooks.CreateHook(_receiveImpl, (long)receiveFn).Activate();
            if (guardOk)
            {
                _guardImpl = GuardImpl;
                _guardHook = hooks.CreateHook(_guardImpl, (long)guardFn).Activate();
                _pgCheckImpl = PerfectGuardCheckImpl;
                _pgCheckHook = hooks.CreateHook(_pgCheckImpl, (long)pgCheck).Activate();
            }

            _startupInfo =
                $"# hit=+0x{(long)hitFn - s_base:X} receive=+0x{(long)receiveFn - s_base:X} AddStatus=+0x{(long)as1 - s_base:X} " +
                $"comp=+0x{_dodgeCompOffset:X} slot=0x{_windowSlot:X} ctrl=0x{_controlSlot:X} statusList={_statusListOff}/+0x{_statusIdOff:X} actor={_actorOffset}\n" +
                (guardOk
                    ? $"# guard=+0x{(long)guardFn - s_base:X} pgcheck=+0x{(long)pgCheck - s_base:X} pgok=+0x{(long)_pgSuccessFn - s_base:X} gate=[[a+0x{_gateOff1:X}]+0x{_gateOff2:X}]+0x150 comp=+0x{_guardCompOff:X}"
                    : "# 找不到格擋函數，自動格擋無法使用");
            _ready = true;

            new Thread(KeyLoop) { IsBackground = true, Name = "AutoDodgeKeys" }.Start();
            Log($"v{Version} ready. mode={ModeText()}  F10 切換模式／` 點按開關、長按切換閃避格擋／F9 長按調試模式、調試中點按標記");
            if (_debug) SetDebug(true);
        }
        catch (Exception ex)
        {
            Disable("初始化失敗");
            Log($"init failed: {ex}");
        }
    }

    private void Disable(string reason)
    {
        _disabledReason = reason;
        _mode = (int)AutoMode.Off;
        _overlayDirty = true;
        Log($"已停用：{reason}");
    }

    // ---- debug log -------------------------------------------------------------
    // Nothing is recorded unless debug mode is on (hold F9, or Debug=true in the ini).

    private void SetDebug(bool on)
    {
        lock (_fileLock)
        {
            if (on && _file == null && _logPath != null)
            {
                try
                {
                    _file = new StreamWriter(_logPath, append: _logOpened, new UTF8Encoding(false)) { AutoFlush = true };
                    if (!_logOpened)
                    {
                        _file.WriteLine($"{Now,9:0.000} # GBFR AutoDodge v{Version} log  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                        if (_startupInfo != null) foreach (var l in _startupInfo.Split('\n')) _file.WriteLine($"{Now,9:0.000} {l}");
                    }
                    _logOpened = true;
                }
                catch { _file = null; }
            }
            if (on) _debug = true;
        }
        Write($"======== 調試模式 {(on ? "開始" : "結束")} ========");
        if (!on)
        {
            lock (_fileLock) { _debug = false; _file?.Dispose(); _file = null; }
        }
        Log($"調試模式 {(on ? "開啟（記錄寫入 autododge_log.txt）" : "關閉")}");
        _overlayDirty = true;
    }

    // ---- hooks -------------------------------------------------------------

    // Outer hit function: only used for logging hits on the controlled character.
    private nint HitImpl(nint a1, nint a2, nint a3, byte a4)
    {
        bool local = false;
        try { local = _localActor != 0 && ReadTarget(a1) == _localActor; } catch { }
        if (!local) return _hitHook!.OriginalFunction(a1, a2, a3, a4);
        ScanInvincible(_localActor - _actorOffset);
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
        if (Mode != AutoMode.Off && IsZeroDamageHit(hit))
        {
            if (_debug && _zeroDumps < 20)
            {
                _zeroDumps++;
                try { if (_hitDumps < 150) fixed (byte* dst = _hitSnap) Buffer.MemoryCopy((void*)hit, dst, 0x170, 0x170); } catch { }
                DumpHit(hit, "ZERO");
            }
            string zinfo = "";
            if (_debug) try { zinfo = $"類型=0x{*(uint*)(hit + 0xC4):X} 威力={*(float*)(hit + 0xF4):0.##}"; } catch { }
            Write($"ZERO 沒有傷害的攻擊（震波、減速區等），不閃避也不格擋  ({zinfo})");
            return _receiveHook!.OriginalFunction(self, hit, a3, a4);
        }
        if (_debug)
        {
            try
            {
                Write($"RECV 傷害={*(int*)(hit + HitDamageOffset)} 倍率={*(float*)(hit + 0xE0):0.##} 威力={*(float*)(hit + 0xF4):0.##} 類型=0x{*(uint*)(hit + 0xC4):X}");
            }
            catch { }
        }
        if (Mode == AutoMode.Guard && _guardHook != null)
            return ReceiveGuard(self, hit, a3, a4, now);
        string reason = Decide(now);
        int st = ActionState(self + _actorOffset);
        if (reason == "INTERVENE" && CannotAct(st)) reason = "cannot-act";
        ScanInvincible(self);
        if (reason == "INTERVENE" && InvincibleNow(out var inv)) reason = inv == StatusIllusion ? "illusion" : "invincible-status";
        if (_debug && reason != "INTERVENE" && now - _lastManualGuard < 1.0)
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
                Write($"PASS 不介入：{ReasonText(reason)}  (hitflags=0x{f:X} state=0x{st:X})");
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
            Write($"OK   遊戲觸發精準閃避，已按下閃避鍵{(manual ? "（你剛自己閃過但沒精準，補閃一次）" : "")}，冷卻 {_cooldown}s  (hitflags=0x{flags:X} state=0x{ActionState(self + _actorOffset):X})");
        }
        else
        {
            Write($"SKIP 遊戲不接受這次精準閃避（不可閃避的攻擊或目前狀態不能閃），照常受擊  (hitflags=0x{flags:X} ret=0x{result:X} state=0x{ActionState(self + _actorOffset):X})");
        }
        return result;
    }

    // ---- auto perfect guard ----------------------------------------------------

    // The game's own "cannot act" range used by the perfect-guard check: (state - 0x30) < 0x19
    // (knocked down, dead, being revived, ...). Applied to auto-dodge too.
    private const int ActionStateOffset = 0x15318;
    private int ActionState(nint actor)
    {
        try
        {
            if (actor == 0 || _guardCompOff == 0) return -1;
            nint owner = *(nint*)(actor + _guardCompOff + 0x10);   // same object the perfect-guard check reads
            return owner != 0 ? *(int*)(owner + ActionStateOffset) : -1;
        }
        catch { return -1; }
    }
    private static bool CannotAct(int state) => state >= 0 && (uint)(state - 0x30) < 0x19;

    // Reads the player's active statuses directly, so invincibility from any source
    // (a teammate's shield, skills, sigils) is seen even if it never went through AddStatus.
    // ---- invincibility from any source --------------------------------------------
    // The player's active-status list (the one the game itself scans for id 6) also keeps
    // entries after they end, so each invincible/illusion entry is timed by us: active from
    // the moment it first appears until its own duration (float at +0x7C) has passed.
    private readonly Dictionary<nint, (double first, float dur, int id)> _invObjs = new();
    private readonly HashSet<nint> _invSeenNow = new();
    private const int StatusDurationOffset = 0x7C;

    // receiveThis = actor + 0xE80 (the receive-hit handler's 'this')
    private void ScanInvincible(nint receiveThis)
    {
        if (_statusListOff == 0 || receiveThis == 0) return;
        double now = Now;
        try
        {
            nint b = *(nint*)(receiveThis + _statusListOff);
            nint e = *(nint*)(receiveThis + _statusListOff + 8);
            if (b == 0 || e < b || e - b > 8 * 512) return;
            lock (_invObjs)
            {
                _invSeenNow.Clear();
                _hpDownSeenNow.Clear();
                for (nint p = b; p < e; p += 8)
                {
                    nint st = *(nint*)p;
                    if (st == 0) continue;
                    int id = *(int*)(st + _statusIdOff);
                    if (id == StatusMaxHpDown)
                    {
                        _hpDownSeenNow.Add(st);
                        if (_hpDownObjs.Add(st))
                            Write($"DEBUF 身上出現「血量上限減少」(id 37) obj=0x{st:X}");
                        continue;
                    }
                    if (id != StatusInvincible && id != StatusIllusion) continue;
                    float dur = *(float*)(st + StatusDurationOffset);
                    _invSeenNow.Add(st);
                    if (_debug && _invDumps < 250 && (!_invDumpAt.TryGetValue(st, out var lastDump) || now - lastDump >= 1.0))
                    {
                        _invDumpAt[st] = now;
                        _invDumps++;
                        var sb = new StringBuilder();
                        for (int o = 0x40; o < 0x140; o += 4)
                        {
                            uint raw = *(uint*)(st + o);
                            if (raw == 0) continue;
                            float fv = *(float*)(st + o);
                            sb.Append($" {o:X}:").Append((raw & 0x7F800000) != 0 && Math.Abs(fv) < 1e6 && Math.Abs(fv) > 1e-4 ? fv.ToString("0.###") : raw.ToString("X"));
                        }
                        Write($"INVD obj=0x{st:X} id={id}{sb}");
                    }
                    if (!_invObjs.TryGetValue(st, out var rec) || rec.dur != dur || rec.id != id)
                    {
                        _invObjs[st] = (now, dur, id);
                        if (_invLogs < 300)
                        {
                            _invLogs++;
                            Write($"INV  身上出現{(id == StatusIllusion ? "幻影" : "無敵")}（任何來源）持續 {dur:0.##}s  obj=0x{st:X}");
                        }
                    }
                }
                _hpDownObjs.IntersectWith(_hpDownSeenNow);
                if (_invObjs.Count > _invSeenNow.Count)
                {
                    var gone = new List<nint>();
                    foreach (var k in _invObjs.Keys) if (!_invSeenNow.Contains(k)) gone.Add(k);
                    foreach (var k in gone) _invObjs.Remove(k);
                }
            }
        }
        catch { }
    }
    private int _invLogs, _invDumps;
    private const int StatusMaxHpDown = 37;
    private readonly HashSet<nint> _hpDownObjs = new(), _hpDownSeenNow = new();
    private readonly Dictionary<nint, double> _invDumpAt = new();

    private bool InvincibleNow(out int which)
    {
        which = 0;
        double now = Now;
        lock (_invObjs)
        {
            foreach (var v in _invObjs.Values)
            {
                if (v.dur <= 0 || v.dur > 600) continue;
                if (now - v.first < v.dur) { which = v.id; return true; }
            }
        }
        return false;
    }

    private readonly HashSet<nint> _dumpedStatusObjs = new();

    private double _lastInvGrant = -1000;

    private bool HasActiveStatus(nint self, out int which) => HasActiveStatus(self, out which, out _);

    private bool HasActiveStatus(nint self, out int which, out nint found)
    {
        which = 0; found = 0;
        if (_statusListOff == 0) return false;
        try
        {
            nint b = *(nint*)(self + _statusListOff);
            nint e = *(nint*)(self + _statusListOff + 8);
            if (b == 0 || e < b || e - b > 8 * 512) return false;
            for (nint p = b; p < e; p += 8)
            {
                nint st = *(nint*)p;
                if (st == 0) continue;
                int id = *(int*)(st + _statusIdOff);
                if (id == StatusInvincible || id == StatusIllusion) { which = id; found = st; return true; }
            }
        }
        catch { }
        return false;
    }

    private int _hitDumps;
    // v0.19: dump the hit record on each perfect guard, to tell attacks that real play can
    // never perfect-guard (Lucifer's ring shock) apart from normal ones.
    private readonly byte[] _hitSnap = new byte[0x170];
    private void DumpHit(nint hit, string tag)
    {
        if (!_debug || _hitDumps >= 150 || hit == 0) return;
        _hitDumps++;
        var sb = new StringBuilder();
        try
        {
            for (int o = 0; o < 0x170; o += 4)
            {
                uint v = BitConverter.ToUInt32(_hitSnap, o);
                if (v == 0) continue;
                sb.Append($" {o:X}:{v:X}");
            }
        }
        catch { }
        Write($"HDUMP {tag}{sb}");
    }

    // Lucifer's Sky Star ring shock (the one carrying Max HP down), from its hit record:
    // type 0x20004, 0.7 / 22.5 / 1.5, payload 6 / 0x12 / 100.
    private static bool IsLuciferSkyStarRing(nint hit)
    {
        try
        {
            // purple Sky Star: type 0x20004, 22.5; white Sky Star: type 0, 15.0
            uint f4 = *(uint*)(hit + 0xF4);
            return *(uint*)(hit + 0xFC) == 6 &&
                   *(uint*)(hit + 0x16C) == 0x64 &&
                   (f4 == 0x41B40000 || f4 == 0x41700000);
        }
        catch { return false; }
    }

    private string DecideGuard(double now)
    {
        if (now < _invincibleUntil) return "invincible";
        if (now < _stunUntil) return "stunned";
        if (now < _guardCooldownUntil) return "cooldown";
        return "INTERVENE";
    }

    private double _guardCooldown = 0;     // perfect guard gives no invincibility, so no cooldown by default
    private double _guardCooldownUntil;
    private double _lastGuardPress = -100;

    private nint ReceiveGuard(nint self, nint hit, nint a3, nint a4, double now)
    {
        string reason = DecideGuard(now);
        int gst = ActionState(self + _actorOffset);
        if (reason == "INTERVENE" && CannotAct(gst)) reason = "cannot-act";
        ScanInvincible(self);
        if (reason == "INTERVENE" && InvincibleNow(out var ginv)) reason = ginv == StatusIllusion ? "illusion" : "invincible-status";
        ulong flags = 0;
        try { flags = *(ulong*)(hit + 0xE8); } catch { }
        if (reason != "INTERVENE")
        {
            if (reason != "invincible") Write($"GPASS 不介入：{ReasonText(reason)}  (hitflags=0x{flags:X})");
            return _receiveHook!.OriginalFunction(self, hit, a3, a4);
        }

        try { if (_debug && _hitDumps < 150) fixed (byte* dst = _hitSnap) Buffer.MemoryCopy((void*)hit, dst, 0x170, 0x170); } catch { }
        bool ringForce = false;
        if (IsLuciferSkyStarRing(hit))
        {
            // Lucifer's Sky Star ring arrives together with a laser; one guard press only covers one
            // of them, so auto-guard leaves the ring to land except for a set share of the time
            // (RingGuardChance, default 30%), when it is perfect-guarded like a skilled double tap.
            // A press of the player's own is always left to the game's own rules.
            bool modPress = _lastGuardPress > _lastManualGuard;
            if (!modPress)
            {
                Write("GRING 路西法天星的圓圈：最近一次 R 是你自己按的，照遊戲判定");
                return _receiveHook!.OriginalFunction(self, hit, a3, a4);
            }
            if (Random.Shared.NextDouble() * 100 < _ringGuardChance)
            {
                ringForce = true;
                Write($"GRING 路西法天星的圓圈：抽中 {_ringGuardChance:0}% ，這次強制精準格擋");
            }
            else
            {
                Write($"GRING 路西法天星的圓圈：沒抽中（{100 - _ringGuardChance:0}%），照常打中你");
                t_noPerfectComp = self + _actorOffset + _guardCompOff;
                try { return _receiveHook!.OriginalFunction(self, hit, a3, a4); }
                finally { t_noPerfectComp = 0; }
            }
        }
        t_guardActor = self + _actorOffset;
        t_ringForce = ringForce;
        t_guardReached = false; t_guardForced = false; t_windowUsed = false; t_gateOrig = -1; t_checkOrig = -1;
        nint result;
        try { result = _receiveHook!.OriginalFunction(self, hit, a3, a4); }
        finally { t_guardActor = 0; t_gateObj = 0; t_ringForce = false; }

        byte ea = 0;
        try { ea = *(byte*)(hit + 0xEA); } catch { }
        if (t_guardForced)
        {
            _guardCooldownUntil = now + _guardCooldown;
            bool already = t_checkOrig == 1;
            // multi-hit attacks: every hit is guarded, but the key is pressed at most once per 0.1 s
            bool press = !already && now - _lastGuardPress > _guardTapInterval;
            // The key press is delayed by the reuse window: pressed at once it opened a fresh
            // perfect-guard window that turned the next hit (Lucifer's ring) into a second
            // perfect guard a player would never get.
            if (press) { PressKey(_guardVk); _lastGuardPress = now; }
            DumpHit(hit, "GOK");
            Write($"GOK  遊戲觸發精準格擋{(already ? "（你自己就擋到了）" : press ? "，已按下格擋鍵" : "（連段，剛按過格擋鍵）")}  (hitflags=0x{flags:X} gate={t_gateOrig} ret=0x{result:X})");
        }
        else if (t_windowUsed)
        {
            DumpHit(hit, "GUSED");
            Write($"GUSED {PerfectGuardReuse:0.##} 秒內剛精準格擋過，這一下不再強制（跟手動一樣），照常受擊  (hitflags=0x{flags:X})");
        }
        else if (!t_guardReached)
            Write($"GMISS 這次攻擊沒有進入格擋判定，照常受擊  (hitflags=0x{flags:X} ea=0x{ea:X} ret=0x{result:X})");
        else
            Write($"GSKIP 遊戲不接受這次精準格擋（不可格擋的攻擊或目前狀態不能擋），照常受擊  (hitflags=0x{flags:X} ea=0x{ea:X} gate={t_gateOrig} check={t_checkOrig} ret=0x{result:X})");
        return result;
    }

    private nint GuardImpl(nint actor, nint hit)
    {
        if (actor == 0 || actor != t_guardActor)
            return _guardHook!.OriginalFunction(actor, hit);
        t_guardReached = true;
        try
        {
            nint x = *(nint*)(actor + _gateOff1);
            nint y = x != 0 ? *(nint*)(x + _gateOff2) : 0;
            nint obj = y != 0 ? y + 0x150 : 0;
            if (obj != 0 && EnsureGateHook(obj)) t_gateObj = obj;
        }
        catch { }
        try { return _guardHook!.OriginalFunction(actor, hit); }
        finally { t_gateObj = 0; }
    }


    private nint PerfectGuardCheckImpl(nint comp, nint hit)
    {
        if (comp != 0 && comp == t_noPerfectComp) return 0;   // decided before the game's check runs, so nothing is half-done
        nint r = _pgCheckHook!.OriginalFunction(comp, hit);
        bool localComp = _localActor != 0 && comp == _localActor + _guardCompOff;
        if (localComp && (r & 0xFF) != 0) _lastPerfectGuard = Now;
        if (t_guardActor == 0 || comp != t_guardActor + _guardCompOff) return r;
        t_checkOrig = (int)(r & 0xFF);
        if ((r & 0xFF) == 0)
        {
            // A perfect guard uses up the guard window: a second hit right after it (Lucifer's
            // laser + ring arrive together) cannot be perfect-guarded in real play either.
            if (Now - _lastPerfectGuard < PerfectGuardReuse && !t_ringForce)
            {
                t_windowUsed = true;
                return r;
            }
            try
            {
                // keep the game's own rules: unguardable attacks and states that cannot guard
                if ((*(byte*)(hit + 0xEA) & 4) != 0) return r;
                nint owner = *(nint*)(comp + 0x10);
                if (owner == 0) return r;
                uint state = (uint)(*(int*)(owner + 0x15318) - 0x30);
                if (state < 0x19) return r;
                ((delegate* unmanaged<nint, nint, void>)_pgSuccessFn)(comp, hit);
                r = (r & ~(nint)0xFF) | 1;
                _lastPerfectGuard = Now;
                _lastForcedGuard = Now;
            }
            catch { return r; }
        }
        t_guardForced = true;
        return r;
    }

    private sealed class GateHookEntry
    {
        public IHook<GuardGateFn>? Hook;
        public GuardGateFn? Impl;
    }
    private readonly Dictionary<nint, GateHookEntry> _gateHooks = new();

    private bool EnsureGateHook(nint obj)
    {
        nint vtbl = *(nint*)obj;
        if (vtbl == 0) return false;
        nint fn = *(nint*)(vtbl + 0xC0);
        if (fn == 0) return false;
        lock (_hookLock)
        {
            if (_gateHooks.ContainsKey(fn)) return true;
            var entry = new GateHookEntry();
            entry.Impl = o =>
            {
                nint r = entry.Hook!.OriginalFunction(o);
                if (o != 0 && o == t_gateObj)
                {
                    t_gateOrig = (int)r;
                    t_gateObj = 0;                 // only the first question of this hit
                    if (r == 0) return 1;
                }
                return r;
            };
            entry.Hook = _hooks!.CreateHook(entry.Impl, (long)fn).Activate();
            _gateHooks[fn] = entry;
            Write($"# guard gate hooked @+0x{(long)fn - s_base:X} (共 {_gateHooks.Count} 個)");
            return true;
        }
    }

    // Some characters (e.g. Sandalphon) use their own dodge component class, so each
    // distinct "in perfect-dodge window" function gets its own hook.
    private sealed class WindowHookEntry
    {
        public IHook<WindowCheckFn>? Hook;
        public WindowCheckFn? Impl;
    }
    private readonly Dictionary<nint, WindowHookEntry> _windowHooks = new();

    private bool EnsureWindowHook(nint comp)
    {
        try
        {
            nint vtbl = *(nint*)comp;
            if (vtbl == 0) return false;
            nint fn = *(nint*)(vtbl + _windowSlot);
            if (fn == 0) return false;
            lock (_hookLock)
            {
                if (_windowHooks.ContainsKey(fn)) return true;
                var entry = new WindowHookEntry();
                entry.Impl = c =>
                {
                    if (c != 0 && c == t_forceComp)
                    {
                        t_forceComp = 0;   // only one forced perfect dodge per intervention
                        return 1;
                    }
                    return entry.Hook!.OriginalFunction(c);
                };
                entry.Hook = _hooks!.CreateHook(entry.Impl, (long)fn).Activate();
                _windowHooks[fn] = entry;
                Write($"# window check hooked @+0x{(long)fn - s_base:X} (共 {_windowHooks.Count} 個)");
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

    private bool IsZeroDamageHit(nint hit)
    {
        if (!_skipZeroDamage || hit == 0) return false;
        try
        {
            if (*(int*)(hit + HitDamageOffset) <= 0) return true;
            // 1.0.3: attack category 0xE (high half of +0xC4) is a damage-free shockwave, e.g. a boss's
            // enrage burst; its damage field is left over from earlier hits and isn't meaningful.
            uint category = *(uint*)(hit + 0xC4) >> 16;
            return category == 0xE;
        }
        catch { return false; }
    }

    private static string ReasonText(string r) => r switch
    {
        "off" => "目前不是自動閃避模式",
        "stunned" => "昏厥中",
        "cooldown" => "冷卻中",
        "manual-dodge" => "你剛按了閃避鍵",
        "invincible" => "無敵中",
        "cannot-act" => "倒地／陣亡／復活中等無法行動的狀態",
        "invincible-status" => "身上已有無敵（隊友護罩、技能等）",
        "illusion" => "身上已有幻影",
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
                _invincibleUntil = Math.Max(_invincibleUntil, t + duration);   // re-granting refreshes it (Vane's shield re-grants every 0.75 s)
                if (statusId == StatusInvincible) _lastInvGrant = t;
                if (t_inReceive) _perfectDuringCall = true;
            }
            if (player && statusId == StatusStun && duration > 0 && duration < 1000)
                _stunUntil = Math.Max(_stunUntil, Now + duration);
            if (_debug && player && Now - _lastManualGuard < 1.0 && _guardTraces < 60)
            {
                _guardTraces++;
                Write($"GSTAT id={statusId} dur={duration:0.##} hit={(t_inHit ? 1 : 0)} recv={(t_inReceive ? 1 : 0)} {StackScan()}");
            }
            if (_debug && player && _traces < 40 && (statusId == StatusStun || statusId == 2 || statusId == 1016 || statusId == 1017))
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

        var asr = _addStatusHook!.OriginalFunction(
            comp, outHandle, statusId, owner, duration, unk6, unk7, paramBegin, paramEnd,
            f10, f11, f12, f13, f14, f15);
        try
        {
            if (comp != 0 && comp == _playerStatusComp && _localActor != 0)
                ScanInvincible(_localActor - _actorOffset);
        }
        catch { }
        return asr;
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

    private void PressDodge() => PressKey(_dodgeVk);

    private void PressKey(int vk, double delay = 0)
    {
        _lastInjection = Now + delay;
        double hold = _pressHold;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (delay > 0) Thread.Sleep((int)(delay * 1000));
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
    private volatile int _lastActiveMode = (int)AutoMode.Dodge;

    private string ModeText() => Mode switch
    {
        AutoMode.Dodge => "自動閃避",
        AutoMode.Guard => "自動格擋",
        _ => "自動：關閉",
    };

    private void KeyLoop()
    {
        const int VK_F9 = 0x78, VK_F10 = 0x79, VK_BACKTICK = 0xC0;
        bool f9 = false, f10 = false, bt = false, btLongDone = false, f9LongDone = false;
        double f9DownAt = 0;
        double btDownAt = 0;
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

            // F9: hold 0.6 s = debug mode on/off; tap while debugging = marker in the log
            bool n9 = (GetAsyncKeyState(VK_F9) & 0x8000) != 0;
            if (n9 && !f9) { f9DownAt = now; f9LongDone = false; }
            if (n9 && !f9LongDone && now - f9DownAt >= 0.6)
            {
                f9LongDone = true;
                SetDebug(!_debug);
            }
            if (!n9 && f9 && !f9LongDone && _debug)
            {
                _marker++;
                Write($"======== 標記 {_marker} ========");
                Log($"標記 {_marker}");
                _markerFlashUntil = Now + 0.8;
                _overlayDirty = true;
            }
            if (_markerFlashUntil > 0 && now > _markerFlashUntil) { _markerFlashUntil = 0; _overlayDirty = true; }
            f9 = n9;

            bool n10 = (GetAsyncKeyState(VK_F10) & 0x8000) != 0;
            if (n10 && !f10 && _ready)
            {
                _mode = (_mode + 1) % 3;
                Write($"======== 模式：{ModeText()} ========");
                Log($"模式：{ModeText()}");
                _overlayDirty = true;
            }
            f10 = n10;

            // ` key: tap = off / back on (last mode), hold 0.4 s = switch dodge <-> guard (and turn on)
            bool nbt = (GetAsyncKeyState(VK_BACKTICK) & 0x8000) != 0;
            if (!_ready) nbt = false;
            if (nbt && !bt) { btDownAt = now; btLongDone = false; }
            if (nbt && !btLongDone && now - btDownAt >= 0.4)
            {
                btLongDone = true;
                int cur = Mode == AutoMode.Off ? _lastActiveMode : _mode;
                _mode = cur == (int)AutoMode.Guard ? (int)AutoMode.Dodge : (int)AutoMode.Guard;
                _lastActiveMode = _mode;
                Write($"======== 模式：{ModeText()}（` 長按） ========");
                Log($"模式：{ModeText()}");
                _overlayDirty = true;
            }
            if (!nbt && bt && !btLongDone)
            {
                if (Mode == AutoMode.Off) _mode = _lastActiveMode;
                else { _lastActiveMode = _mode; _mode = (int)AutoMode.Off; }
                Write($"======== 模式：{ModeText()}（` 點按） ========");
                Log($"模式：{ModeText()}");
                _overlayDirty = true;
            }
            bt = nbt;
            if (Mode != AutoMode.Off) _lastActiveMode = _mode;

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

    private nint _font;

    private static uint Rgb(int r, int g, int b) => (uint)(r | (g << 8) | (b << 16));

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [DllImport("gdi32.dll")] private static extern bool RoundRect(nint hdc, int l, int t, int r, int b, int w, int h);
    [DllImport("gdi32.dll")] private static extern bool Ellipse(nint hdc, int l, int t, int r, int b);
    [DllImport("gdi32.dll")] private static extern nint CreatePen(int style, int width, uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool GetTextExtentPoint32W(nint hdc, string s, int len, out SIZE size);

    // ---- 1.0.4 overlay: per-pixel-alpha badge, fixed size, drawn with its own antialiasing ----

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint key, ref BLENDFUNCTION blend, uint flags);

    private nint _fontSmall;
    private int _fontScale10;      // font size the fonts were made for (x10), to recreate them on resolution change

    // Palette (kept muted on purpose: the badge should sit quietly in a corner)
    private static readonly (float r, float g, float b) PanelTop = (24, 30, 46), PanelBottom = (12, 15, 24);
    private static readonly (float r, float g, float b) Gold = (186, 160, 106);
    private static readonly (float r, float g, float b) TextOn = (238, 234, 222), TextOff = (140, 144, 154);

    private static (float r, float g, float b) StateColor(AutoMode m, bool disabled) =>
        disabled ? (222f, 84f, 84f) : m switch
        {
            AutoMode.Dodge => (96f, 196f, 240f),
            AutoMode.Guard => (236f, 178f, 74f),
            _ => (128f, 132f, 142f),
        };

    private sealed class Canvas
    {
        public readonly int W, H;
        public readonly float[] R, G, B, A;   // premultiplied
        public Canvas(int w, int h) { W = w; H = h; R = new float[w * h]; G = new float[w * h]; B = new float[w * h]; A = new float[w * h]; }
        public void Over(int i, (float r, float g, float b) c, float a)
        {
            if (a <= 0) return;
            if (a > 1) a = 1;
            float k = 1 - a;
            R[i] = c.r * a + R[i] * k; G[i] = c.g * a + G[i] * k; B[i] = c.b * a + B[i] * k; A[i] = a + A[i] * k;
        }
    }

    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;

    // signed distance to a rounded rectangle (x0,y0)-(x1,y1), radius rad
    private static float RoundRectSd(float px, float py, float x0, float y0, float x1, float y1, float rad)
    {
        float cx = (x0 + x1) / 2, cy = (y0 + y1) / 2, hx = (x1 - x0) / 2 - rad, hy = (y1 - y0) / 2 - rad;
        float qx = Math.Abs(px - cx) - hx, qy = Math.Abs(py - cy) - hy;
        float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        return MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - rad;
    }

    // One panel: dark gradient, thin gold hairline, accent bar on the left in the state colour.
    // 1.0.5: background and text are see-through so the game shows behind; the state colours stay solid
    private const float PanelAlpha = 0.42f, TextAlpha = 0.8f;

    private static void DrawPanel(Canvas c, float x0, float y0, float x1, float y1, float s,
        (float r, float g, float b) accent, float accentAlpha)
    {
        float rad = 4 * s, alpha = PanelAlpha;
        int ix0 = Math.Max(0, (int)x0 - 1), ix1 = Math.Min(c.W, (int)x1 + 2), iy0 = Math.Max(0, (int)y0 - 1), iy1 = Math.Min(c.H, (int)y1 + 2);
        for (int y = iy0; y < iy1; y++)
        {
            float t = Clamp01((y + 0.5f - y0) / (y1 - y0));
            var bg = (PanelTop.r + (PanelBottom.r - PanelTop.r) * t, PanelTop.g + (PanelBottom.g - PanelTop.g) * t, PanelTop.b + (PanelBottom.b - PanelTop.b) * t);
            for (int x = ix0; x < ix1; x++)
            {
                float d = RoundRectSd(x + 0.5f, y + 0.5f, x0, y0, x1, y1, rad);
                float cov = Clamp01(0.5f - d);
                if (cov <= 0) continue;
                int i = y * c.W + x;
                c.Over(i, bg, cov * alpha);
                // hairline border, 1 px (scaled), just inside the edge
                float line = Clamp01(0.5f - Math.Abs(d + 0.5f * s) + 0.5f * s - 0.5f);
                c.Over(i, Gold, line * 0.3f * cov);
                // accent bar
                float bx0 = x0 + 4 * s, bx1 = bx0 + 2.5f * s, by0 = y0 + 6 * s, by1 = y1 - 6 * s;
                float bd = RoundRectSd(x + 0.5f, y + 0.5f, bx0, by0, bx1, by1, 1.2f * s);
                c.Over(i, accent, Clamp01(0.5f - bd) * accentAlpha);
            }
        }
    }

    // Small diamond marker (filled when active, outline only when off)
    private static void DrawDiamond(Canvas c, float cx, float cy, float r, (float r, float g, float b) col, bool filled)
    {
        int x0 = Math.Max(0, (int)(cx - r - 2)), x1 = Math.Min(c.W, (int)(cx + r + 3));
        int y0 = Math.Max(0, (int)(cy - r - 2)), y1 = Math.Min(c.H, (int)(cy + r + 3));
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                float d = (Math.Abs(x + 0.5f - cx) + Math.Abs(y + 0.5f - cy) - r) * 0.7071f;
                float a = filled ? Clamp01(0.5f - d) : Clamp01(0.5f - Math.Abs(d + 0.6f) + 0.6f) ;
                c.Over(y * c.W + x, col, a);
            }
    }

    // Text: rendered white-on-black with grayscale antialiasing into a scratch DIB, then used as coverage.
    private static unsafe void DrawText(Canvas c, nint font, string text, int left, int top, int width, int height,
        (float r, float g, float b) col, bool center, float alpha = 1f)
    {
        nint screen = GetDC(0);
        nint dc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);
        var bi = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
        nint bmp = CreateDIBSection(dc, ref bi, 0, out var bits, 0, 0);
        if (bmp == 0) { DeleteDC(dc); return; }
        var oldBmp = SelectObject(dc, bmp);
        new Span<uint>((void*)bits, width * height).Clear();
        var oldF = SelectObject(dc, font);
        SetBkMode(dc, 1);
        SetTextColor(dc, Rgb(255, 255, 255));
        var r = new RECT { left = 0, top = 0, right = width, bottom = height };
        DrawTextW(dc, text, -1, ref r, 0x0020 | 0x0004 | 0x0100 | (center ? 0x0001u : 0u));
        uint* p = (uint*)bits;
        for (int y = 0; y < height; y++)
        {
            int cy = top + y; if (cy < 0 || cy >= c.H) continue;
            for (int x = 0; x < width; x++)
            {
                int cx = left + x; if (cx < 0 || cx >= c.W) continue;
                uint v = p[y * width + x];
                float a = Math.Max((v >> 16) & 0xFF, Math.Max((v >> 8) & 0xFF, v & 0xFF)) / 255f;
                if (a <= 0) continue;
                // faint 1 px shadow down-right keeps the lighter text readable on bright scenery
                if (cx + 1 < c.W && cy + 1 < c.H) c.Over((cy + 1) * c.W + cx + 1, (0f, 0f, 0f), a * 0.35f * alpha);
                c.Over(cy * c.W + cx, col, a * alpha);
            }
        }
        SelectObject(dc, oldF);
        SelectObject(dc, oldBmp);
        DeleteObject(bmp);
        DeleteDC(dc);
    }

    private static int TextWidth(nint font, string text)
    {
        nint screen = GetDC(0);
        nint dc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);
        var old = SelectObject(dc, font);
        GetTextExtentPoint32W(dc, text, text.Length, out var sz);
        SelectObject(dc, old);
        DeleteDC(dc);
        return sz.cx;
    }

    private void EnsureFonts(float s)
    {
        int key = (int)MathF.Round(s * 10);
        if (key == _fontScale10 && _font != 0) return;
        if (_font != 0) DeleteObject(_font);
        if (_fontSmall != 0) DeleteObject(_fontSmall);
        _font = CreateFontW(-(int)MathF.Round(16 * s), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4 /*ANTIALIASED*/, 0, "Microsoft JhengHei UI");
        _fontSmall = CreateFontW(-(int)MathF.Round(12 * s), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4 /*ANTIALIASED*/, 0, "Microsoft JhengHei UI");
        _fontScale10 = key;
    }

    private static readonly string[] ModeLabels = { "自動閃避", "自動格擋", "自動關閉" };

    // Renders the badge and pushes it to the layered window at (x, y).
    private unsafe void RenderOverlay(nint hwnd, int x, int y, float s)
    {
        EnsureFonts(s);
        bool disabled = _disabledReason != null;
        string label = disabled ? $"已停用：{_disabledReason}" : Mode switch { AutoMode.Dodge => ModeLabels[0], AutoMode.Guard => ModeLabels[1], _ => ModeLabels[2] };
        bool off = !disabled && Mode == AutoMode.Off;
        var accent = StateColor(Mode, disabled);

        // fixed geometry: every mode label has the same width, so nothing moves when the mode changes
        int ph = (int)MathF.Round(28 * s);
        int textX = (int)MathF.Round(30 * s);
        int labelW = 0;
        foreach (var l in ModeLabels) labelW = Math.Max(labelW, TextWidth(_font, l));
        if (disabled) labelW = Math.Max(labelW, TextWidth(_font, label));
        int pw = textX + labelW + (int)MathF.Round(12 * s);

        string? tag = null; int tw = 0, gap = (int)MathF.Round(6 * s);
        if (_debug)
        {
            bool flash = _markerFlashUntil > Now;
            tag = flash ? $"DEBUG  標記 {_marker}" : "DEBUG";
            tw = TextWidth(_fontSmall, "DEBUG  標記 000") + (int)MathF.Round(16 * s);   // fixed too
        }
        int W = pw + (tag != null ? gap + tw : 0) + 2, H = ph + 2;
        var c = new Canvas(W, H);

        DrawPanel(c, 0.5f, 0.5f, pw - 0.5f, ph + 0.5f, s, accent, off ? 0.45f : 1f);
        DrawDiamond(c, 18 * s, 1 + ph / 2f, 4.2f * s, accent, !off);
        DrawText(c, _font, label, textX, 1, labelW + 4, ph, off ? TextOff : TextOn, false, TextAlpha);

        if (tag != null)
        {
            bool flash = _markerFlashUntil > Now;
            float tx0 = pw + gap + 0.5f, th = ph * 0.72f, ty0 = 1 + (ph - th) / 2;
            var red = flash ? (236f, 86f, 100f) : (170f, 56f, 70f);
            DrawPanel(c, tx0, ty0, tx0 + tw - 1, ty0 + th, s, red, 1f);
            DrawText(c, _fontSmall, tag, (int)tx0 + (int)(4 * s), (int)ty0, tw - (int)(4 * s), (int)MathF.Ceiling(th), (255, 236, 238), true, TextAlpha);
        }

        // push to the window (premultiplied BGRA)
        nint screen = GetDC(0);
        nint mem = CreateCompatibleDC(screen);
        var bi = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = W, biHeight = -H, biPlanes = 1, biBitCount = 32 };
        nint bmp = CreateDIBSection(mem, ref bi, 0, out var bits, 0, 0);
        if (bmp != 0)
        {
            var old = SelectObject(mem, bmp);
            uint* p = (uint*)bits;
            for (int i = 0; i < W * H; i++)
            {
                uint a = (uint)Math.Clamp((int)(c.A[i] * 255 + 0.5f), 0, 255);
                uint r = (uint)Math.Clamp((int)(c.R[i] + 0.5f), 0, (int)a);
                uint g = (uint)Math.Clamp((int)(c.G[i] + 0.5f), 0, (int)a);
                uint b = (uint)Math.Clamp((int)(c.B[i] + 0.5f), 0, (int)a);
                p[i] = (a << 24) | (r << 16) | (g << 8) | b;
            }
            var dst = new POINT { x = x, y = y };
            var size = new SIZE { cx = W, cy = H };
            var src = new POINT { x = 0, y = 0 };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /*AC_SRC_ALPHA*/ };
            UpdateLayeredWindow(hwnd, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2 /*ULW_ALPHA*/);
            SelectObject(mem, old);
            DeleteObject(bmp);
        }
        DeleteDC(mem);
        ReleaseDC(0, screen);
    }

    private nint OverlayWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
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
            nint hwnd = CreateWindowExW(exStyle, "GBFRAutoDodgeOverlay", "", 0x80000000 /*POPUP*/, 0, 0, 1, 1, 0, 0, wc.hInstance, 0);
            if (hwnd == 0) { Write("# overlay: 無法建立視窗"); return; }
            bool shown = false;
            int lastX = int.MinValue, lastY = int.MinValue; float lastS = 0;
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
                    int ch = cr.bottom - cr.top;
                    float s = Math.Clamp(ch / 1080f, 1f, 2.5f);
                    int x = pt.x + (int)(14 * s), y = pt.y + (int)(12 * s);
                    if (!shown || x != lastX || y != lastY || s != lastS || _overlayDirty)
                    {
                        _overlayDirty = false;
                        RenderOverlay(hwnd, x, y, s);
                        if (!shown) { SetWindowPos(hwnd, -1 /*TOPMOST*/, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /*NOSIZE|NOMOVE|NOACTIVATE*/ | 0x0040 /*SHOW*/); shown = true; }
                        lastX = x; lastY = y; lastS = s;
                    }
                }
                else if (shown && GetForegroundWindow() != hwnd)
                {
                    ShowWindow(hwnd, 0);
                    shown = false;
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
                "; 自動精準閃避／格擋 設定（修改後重新啟動遊戲生效）\n" +
                "\n" +
                "; 遊戲裡的閃避鍵與格擋鍵。可填 RButton LButton MButton XButton1 XButton2 Space Shift LShift Ctrl Alt Tab，或單一英文字母/數字\n" +
                "DodgeKey=Shift\n" +
                "GuardKey=R\n" +
                "\n" +
                "; 啟動時的模式：dodge（自動閃避）/ guard（自動格擋）/ off（關閉）\n" +
                "Mode=dodge\n" +
                "; 遊戲畫面左上角顯示目前模式（只有你看得到）\n" +
                "Overlay=true\n" +
                "\n" +
                "; 自動閃避成功後的冷卻秒數\n" +
                "Cooldown=2\n" +
                "; 自動格擋成功後的冷卻秒數（格擋沒有無敵時間，預設 0）\n" +
                "GuardCooldown=0\n" +
                "; 精準格擋後幾秒內不再強制下一次精準格擋\n" +
                "GuardReuse=0.1\n" +
                "; 連段時補按格擋鍵的最短間隔（秒）\n" +
                "GuardTapInterval=0.1\n" +
                "; 路西法天星的圓圈被自動精準格擋掉的機率（%），其餘照常打中你\n" +
                "RingGuardChance=30\n" +
                "; 沒有傷害的攻擊（例如 BOSS 狂暴時的震波）不閃避也不格擋\n" +
                "SkipZeroDamage=true\n" +
                "\n" +
                "; 啟動時就開啟調試模式（記錄寫入 autododge_log.txt）。遊戲中長按 F9 也可切換\n" +
                "Debug=false\n", new UTF8Encoding(false));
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
                case "guardreuse": if (double.TryParse(v, out var gr) && gr >= 0 && gr <= 1) PerfectGuardReuse = gr; break;
                case "guardtapinterval": if (double.TryParse(v, out var gt) && gt >= 0.02 && gt <= 1) _guardTapInterval = gt; break;
                case "debug": _debug = v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1"; break;
                case "ringguardchance": if (double.TryParse(v, out var rc) && rc >= 0 && rc <= 100) _ringGuardChance = rc; break;
                case "skipzerodamage": _skipZeroDamage = !(v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0"); break;
                case "guardcooldown": if (double.TryParse(v, out var gc) && gc >= 0) _guardCooldown = gc; break;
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

    private string? _lastLine;
    private double _lastLineTime;
    private int _repeat;

    private void Write(string line)
    {
        if (!_debug) return;
        lock (_fileLock)
        {
            if (_file == null || _lines >= MaxLines) return;
            double t = Now;
            // 1.0.1: identical lines in a burst (multi-hit fields hit every frame) are folded into one
            if (line == _lastLine && t - _lastLineTime < 1.0) { _repeat++; _lastLineTime = t; return; }
            if (_repeat > 0) { _file.WriteLine($"{_lastLineTime,9:0.000}   ↑ 同一行再重複 {_repeat} 次"); _repeat = 0; }
            _lastLine = line; _lastLineTime = t;
            _lines++;
            _file.WriteLine($"{t,9:0.000} {line}");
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

        // the game's own "is the player invincible" scan of the active-status list:
        //   48 8B 87 <begin> 48 8B 8F <end> ... 48 83 C0 08 48 39 C8 74 ?? 48 8B 10 48 85 D2 74 ?? 83 7A <idOff> 06 75
        byte* fstart = text + from + start;
        for (int i = 0; i < 0x400 && _statusListOff == 0; i++)
        {
            byte* q = fstart + i;
            if (q[0] == 0x48 && q[1] == 0x83 && q[2] == 0xC0 && q[3] == 0x08 && q[4] == 0x48 && q[5] == 0x39 && q[6] == 0xC8 &&
                q[7] == 0x74 && q[9] == 0x48 && q[10] == 0x8B && q[11] == 0x10 && q[12] == 0x48 && q[13] == 0x85 && q[14] == 0xD2 &&
                q[15] == 0x74 && q[17] == 0x83 && q[18] == 0x7A && q[20] == 0x06)
            {
                for (int k = 8; k < 0x30; k++)
                {
                    byte* b = q - k;
                    if (b[0] == 0x48 && b[1] == 0x8B && b[2] == 0x87 && b[7] == 0x48 && b[8] == 0x8B && b[9] == 0x8F)
                    {
                        _statusListOff = *(int*)(b + 3);
                        _statusIdOff = q[19];
                        break;
                    }
                }
            }
        }

        _actorOffset = actorOff;
        _dodgeCompOffset = compOff;
        _windowSlot = slot;
        function = (nint)(text + from + start);
        return true;
    }

    // Guard handler, called from the receive-hit handler:
    //   4C 89 E9 48 89 DA E8 <guard> 48 8D 8F ?? ?? ?? ?? BA 4B A8 85 1C E8
    // guard handler start: ... 48 8B 81 <off1> 48 8B 88 <off2> 48 8B 81 50 01 00 00 48 81 C1 50 01 00 00 FF 90 C0 00 00 00
    // perfect-guard check: first "48 89 D9 48 89 FA E8 <check>" inside the guard handler (after "48 8D 9E <compOff>")
    // check success tail: 48 89 F9 48 89 F2 E8 <success> B0 01
    private bool TryLocateGuard(byte* text, int size, out nint guardFn, out nint check)
    {
        guardFn = 0; check = 0;
        int at = FindUnique(text, size, new byte?[]
        {
            0x4C, 0x89, 0xE9, 0x48, 0x89, 0xDA, 0xE8, null, null, null, null,
            0x48, 0x8D, 0x8F, null, null, null, null, 0xBA, 0x4B, 0xA8, 0x85, 0x1C, 0xE8,
        });
        if (at < 0) return false;
        byte* g = text + at + 11 + *(int*)(text + at + 7);
        // gate
        int gi = -1;
        for (int i = 0; i < 0x40; i++)
            if (g[i] == 0x48 && g[i + 1] == 0x8B && g[i + 2] == 0x81 && g[i + 7] == 0x48 && g[i + 8] == 0x8B && g[i + 9] == 0x88 &&
                g[i + 14] == 0x48 && g[i + 15] == 0x8B && g[i + 16] == 0x81 && *(int*)(g + i + 17) == 0x150 &&
                g[i + 28] == 0xFF && g[i + 29] == 0x90 && *(int*)(g + i + 30) == 0xC0) { gi = i; break; }
        if (gi < 0) return false;
        _gateOff1 = *(int*)(g + gi + 3);
        _gateOff2 = *(int*)(g + gi + 10);
        // guard component + check call
        int ci = -1, compOff = 0;
        for (int i = 0; i < 0x200; i++)
        {
            if (g[i] == 0x48 && g[i + 1] == 0x8D && g[i + 2] == 0x9E) compOff = *(int*)(g + i + 3);
            if (g[i] == 0x48 && g[i + 1] == 0x89 && g[i + 2] == 0xD9 && g[i + 3] == 0x48 && g[i + 4] == 0x89 && g[i + 5] == 0xFA && g[i + 6] == 0xE8)
            { ci = i; break; }
        }
        if (ci < 0 || compOff == 0) return false;
        byte* c = g + ci + 11 + *(int*)(g + ci + 7);
        int si = -1;
        for (int i = 0; i < 0x100; i++)
            if (c[i] == 0x48 && c[i + 1] == 0x89 && c[i + 2] == 0xF9 && c[i + 3] == 0x48 && c[i + 4] == 0x89 && c[i + 5] == 0xF2 &&
                c[i + 6] == 0xE8 && c[i + 11] == 0xB0 && c[i + 12] == 0x01) { si = i; break; }
        if (si < 0) return false;
        _pgSuccessFn = (nint)(c + si + 11 + *(int*)(c + si + 7));
        _guardCompOff = compOff;
        guardFn = (nint)g;
        check = (nint)c;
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
