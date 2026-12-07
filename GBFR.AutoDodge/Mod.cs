using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GBFR.AutoDodge;

/// <summary>
/// v0.6 experimental auto perfect-dodge.
///
/// How it works:
///  * The game's "player receives a hit" function is hooked. Perfect dodge is resolved inside that
///    function (the game grants 無敵 (status 6, 5 s) while processing the hit).
///  * When a hit arrives on the player and the player is NOT invincible, NOT already dodging
///    (dodge key not pressed recently) and the mod is not cooling down, that first hit is skipped
///    and a real dodge key press is sent to the game. The attack's next hit checks then reach the
///    game while the dodge is starting, so the game itself decides whether it is a perfect dodge
///    (undodgeable attacks, states where dodging is impossible, etc. follow the game's own rules).
///  * Cooldown (2 s) only starts when a perfect dodge actually happened.
///  * After pressing dodge, hit checks are held back for a short start-up window (default 0.10 s)
///    so the attack cannot land before the dodge has begun; after that they go to the game, which
///    decides perfect dodge itself. No perfect dodge within 0.6 s → failed, no cooldown.
///
/// Everything is also written to autododge_log.txt for analysis.
/// F9 = write a marker into the log, F10 = toggle auto-dodge on/off.
/// </summary>
public sealed unsafe class Mod : IMod
{
    private const string Tag = "[AutoDodge]";
    private const string ModId = "gbfr.autododge";
    private const int MaxLines = 60000;

    private const int StatusInvincible = 6;   // 無敵 (granted for 5 s by a perfect dodge)
    private const int StatusIllusion = 9;     // illusion
    private const int StatusBarrier = 41;
    private const int StatusStun = 1003;
    private const int StatusComponentOffset = 0xAE0;

    private const int StatusUprightPlus = 121;   // only used to locate AddStatus
    private const int StatusReversedPlus = 122;

    [Function(CallingConventions.Microsoft)]
    public delegate nint ProcessHitFn(nint a1, nint a2, nint a3, byte a4);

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
        {4, "減傷"}, {6, "無敵"}, {8, "霸體"}, {9, "幻影?"}, {10, "protect"}, {11, "protected"},
        {41, "屏障"}, {134, "stundown"}, {1003, "昏厥"}, {1019, "恐懼"},
    };

    // ---- config ---------------------------------------------------------------
    private bool _enabled = true;
    private string _dodgeKeyName = "Shift";
    private int _dodgeVk = 0x10;
    private double _cooldown = 2.0;          // s, starts after a successful perfect dodge
    private double _startup = 0.10;          // s, after pressing dodge: hits are held back until the dodge has started
    private double _resultTimeout = 0.60;    // s, no perfect dodge by then → failed, may intervene again
    private double _manualDodgeGrace = 0.6;  // s, player pressed dodge themselves → do not intervene
    private double _pressHold = 0.05;        // s, how long the synthetic key is held

    // ---- state ----------------------------------------------------------------
    private ILogger? _logger;
    private IHook<ProcessHitFn>? _hitHook;
    private IHook<AddStatusFn>? _addStatusHook;
    private ProcessHitFn? _hitImpl;
    private AddStatusFn? _addStatusImpl;

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double Now => _clock.Elapsed.TotalSeconds;

    private nint _playerStatusComp;      // comp of the last player that received a hit
    private double _invincibleUntil;      // from status 6 / 9 granted to that comp
    private double _cooldownUntil;
    private sealed class Grant
    {
        public double Time;
        public int Id, U6, U7;
        public nint Owner;
        public float Duration;
        public byte[] Param = Array.Empty<byte>();
        public byte F10, F11, F12, F13, F14, F15;
    }

    private readonly List<Grant> _recent = new();      // player grants of the last moments
    private List<Grant>? _template;                     // what one real perfect dodge grants
    private nint _templateComp;
    private double _learnUntil = -1;
    private bool _replaying;
    private nint _paramBuf;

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

    private double _holdUntil;
    private int _held;
    private double _lastIntervention = -100;
    private bool _awaitingResult;
    private double _lastManualDodge = -100;
    private double _lastInjection = -100;

    private StreamWriter? _file;
    private readonly object _fileLock = new();
    private int _lines, _marker, _hitDumps;
    private static long s_base, s_end;

    public void Start(IModLoaderV1 loaderApi) => Init((IModLoader)loaderApi);
    public void StartEx(IModLoaderV1 loaderApi, IModConfigV1 _) => Init((IModLoader)loaderApi);

    private void Init(IModLoader loader)
    {
        _logger = (ILogger)loader.GetLogger();
        try
        {
            var dir = loader.GetDirectoryForModId(ModId);
            _file = new StreamWriter(Path.Combine(dir, "autododge_log.txt"), append: false, new UTF8Encoding(false)) { AutoFlush = true };
            Write($"# GBFR AutoDodge v0.6 log  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            LoadConfig(Path.Combine(dir, "autododge.ini"));

            if (loader.GetController<Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks>() is not { } controller ||
                !controller.TryGetTarget(out var hooks))
            {
                Log("reloaded.sharedlib.hooks is not available; mod disabled.");
                return;
            }

            var module = Process.GetCurrentProcess().MainModule!;
            var baseAddr = (byte*)module.BaseAddress;
            s_base = (long)baseAddr;
            s_end = s_base + module.ModuleMemorySize;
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
                Log("AddStatus not found (game updated?). Mod disabled, nothing was hooked.");
                return;
            }
            if (!TryFindCallTarget(text, textSize,
                    new byte?[] { 0xE8, null, null, null, null, 0x66, 0x83, 0xBC, 0x24 }, out var hitFn))
            {
                Log("hit function not found (game updated?). Mod disabled, nothing was hooked.");
                return;
            }

            _addStatusImpl = AddStatusImpl;
            _addStatusHook = hooks.CreateHook(_addStatusImpl, (long)as1).Activate();
            _hitImpl = HitImpl;
            _hitHook = hooks.CreateHook(_hitImpl, (long)hitFn).Activate();

            new Thread(KeyLoop) { IsBackground = true, Name = "AutoDodgeKeys" }.Start();
            Log($"ready. hit=+0x{(long)hitFn - s_base:X} AddStatus=+0x{(long)as1 - s_base:X} " +
                $"dodgeKey={_dodgeKeyName} auto-dodge={(_enabled ? "ON" : "OFF")}  (F10 切換, F9 標記)");
            Write($"# hit=+0x{(long)hitFn - s_base:X} AddStatus=+0x{(long)as1 - s_base:X} dodgeKey={_dodgeKeyName}");
        }
        catch (Exception ex)
        {
            Log($"init failed: {ex}");
        }
    }

    // ---- hooks -------------------------------------------------------------

    private nint HitImpl(nint a1, nint a2, nint a3, byte a4)
    {
        nint target = 0;
        string? name = null;
        try
        {
            target = ReadTarget(a1);
            if (target != 0 && PlayerTypes.TryGetValue(ActorType(target), out var n))
                name = n;
        }
        catch { /* ignore */ }

        if (name == null)
            return _hitHook!.OriginalFunction(a1, a2, a3, a4);

        var now = Now;
        _playerStatusComp = target + StatusComponentOffset;

        string reason = Decide(now);
        if (reason == "INTERVENE" && _template != null && _templateComp == _playerStatusComp)
        {
            _lastIntervention = now;
            PressDodge();
            ReplayPerfectDodge();
            _cooldownUntil = now + _cooldown;
            Write($"GRANT {name} 攔下命中、按下閃避，並給予精準閃避效果（{_template.Count} 項狀態），冷卻 {_cooldown}s");
            return 0;
        }
        if (reason == "INTERVENE")
        {
            _lastIntervention = now;
            _holdUntil = now + _startup;
            _awaitingResult = true;
            PressDodge();
            Write($"AUTO {name} 攔下命中並按下閃避");
            return 0;
        }
        if (reason == "hold")
        {
            _held++;
            return 0;
        }

        var result = _hitHook!.OriginalFunction(a1, a2, a3, a4);

        if (result != 0 || _hitDumps < 3)
        {
            Write($"HIT  {name} ret=0x{result:X} ({reason})");
            if (result != 0 && _hitDumps < 20)
            {
                _hitDumps++;
                Write($"     a2=0x{a2:X} [{Dump(a2, 0x100)}]");
            }
        }
        return result;
    }

    private string Decide(double now)
    {
        if (!_enabled) return "off";
        if (now < _invincibleUntil) return "invincible";
        if (_awaitingResult && now < _holdUntil) return "hold";
        if (_awaitingResult) return "waiting";
        if (now < _cooldownUntil) return "cooldown";
        if (now - _lastManualDodge < _manualDodgeGrace) return "manual-dodge";
        return "INTERVENE";
    }

    private nint AddStatusImpl(
        nint comp, nint outHandle, int statusId, nint owner, float duration, int unk6, int unk7,
        nint paramBegin, nint paramEnd, byte f10, byte f11, byte f12, byte f13, byte f14, byte f15)
    {
        try
        {
            bool player = comp != 0 && comp == _playerStatusComp;
            var now = Now;
            if (player && !_replaying)
            {
                var g = new Grant
                {
                    Time = now, Id = statusId, U6 = unk6, U7 = unk7, Owner = owner, Duration = duration,
                    F10 = f10, F11 = f11, F12 = f12, F13 = f13, F14 = f14, F15 = f15,
                };
                long len = (long)paramEnd - (long)paramBegin;
                if (paramBegin != 0 && len > 0 && len <= 256)
                {
                    g.Param = new byte[len];
                    Marshal.Copy(paramBegin, g.Param, 0, (int)len);
                }
                if (statusId is StatusInvincible or StatusBarrier && _traces < 30)
                {
                    _traces++;
                    Write($"TRACE id={statusId} {StackScan()}");
                }
                _recent.RemoveAll(r => now - r.Time > 0.08);
                _recent.Add(g);
                if (statusId == StatusInvincible && duration > 0 && duration < 100)
                {
                    // a real perfect dodge: remember everything granted around it
                    _template = new List<Grant>(_recent);
                    _templateComp = comp;
                    _learnUntil = now + 0.08;
                }
                else if (_template != null && now <= _learnUntil && !_template.Contains(g))
                {
                    _template.Add(g);
                }
                if (_template != null && now <= _learnUntil)
                    Write($"LEARN 記住精準閃避效果：{string.Join(", ", _template.Select(t => $"id={t.Id} dur={t.Duration:0.##}"))}");
            }
            if (player && (statusId == StatusInvincible || statusId == StatusIllusion) && duration > 0 && duration < 1000)
            {
                _invincibleUntil = Math.Max(_invincibleUntil, now + duration);
                if (_awaitingResult)
                {
                    _awaitingResult = false;
                    _cooldownUntil = now + _cooldown;
                    Write($"OK   自動閃避成功（{now - _lastIntervention:0.000}s 後精準閃避，期間擋下 {_held} 次判定），冷卻 {_cooldown}s");
                    _held = 0;
                }
            }

            if (player || statusId is StatusInvincible or StatusIllusion or StatusBarrier or StatusStun)
            {
                StatusNames.TryGetValue(statusId, out var sname);
                Write($"STAT {(player ? "玩家" : "其他")} id={statusId}{(sname != null ? "(" + sname + ")" : "")} " +
                      $"dur={duration:0.##} owner=0x{owner:X} u6=0x{unk6:X} u7={unk7}" +
                      "");
            }

        }
        catch { /* ignore */ }

        return _addStatusHook!.OriginalFunction(
            comp, outHandle, statusId, owner, duration, unk6, unk7, paramBegin, paramEnd,
            f10, f11, f12, f13, f14, f15);
    }

    private void ReplayPerfectDodge()
    {
        if (_template == null) return;
        if (_paramBuf == 0) _paramBuf = Marshal.AllocHGlobal(512);
        byte* outBuf = stackalloc byte[0x100];
        _replaying = true;
        try
        {
            foreach (var g in _template)
            {
                new Span<byte>(outBuf, 0x100).Clear();
                nint pb = 0, pe = 0;
                if (g.Param.Length > 0)
                {
                    Marshal.Copy(g.Param, 0, _paramBuf, g.Param.Length);
                    pb = _paramBuf; pe = _paramBuf + g.Param.Length;
                }
                _addStatusHook!.OriginalFunction(_templateComp, (nint)outBuf, g.Id, g.Owner, g.Duration, g.U6, g.U7,
                    pb, pe, g.F10, g.F11, g.F12, g.F13, g.F14, g.F15);
                if (g.Id == StatusInvincible)
                    _invincibleUntil = Math.Max(_invincibleUntil, Now + g.Duration);
            }
        }
        finally { _replaying = false; }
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
            input.type = 0; // mouse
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
            input.type = 1; // keyboard, scan code so DirectInput / raw input games see it
            input.u.ki.wScan = (ushort)MapVirtualKeyW((uint)vk, 0);
            input.u.ki.dwFlags = 0x0008 | (down ? 0u : 0x0002u);
        }
        SendInput(1, &input, sizeof(INPUT));
    }

    private void KeyLoop()
    {
        const int VK_F9 = 0x78, VK_F10 = 0x79;
        bool f9 = false, f10 = false;
        while (true)
        {
            var now = Now;
            if (_awaitingResult && now - _lastIntervention >= _resultTimeout)
            {
                _awaitingResult = false;
                Write($"FAIL 沒有觸發精準閃避（擋下 {_held} 次判定），不進冷卻");
                _held = 0;
            }
            if ((GetAsyncKeyState(_dodgeVk) & 0x8000) != 0 && now - _lastInjection > 0.3)
                _lastManualDodge = now;

            bool n9 = (GetAsyncKeyState(VK_F9) & 0x8000) != 0;
            if (n9 && !f9)
            {
                _marker++;
                _hitDumps = 0;
                Write($"======== 標記 {_marker} ========");
                Log($"標記 {_marker}");
            }
            f9 = n9;

            bool n10 = (GetAsyncKeyState(VK_F10) & 0x8000) != 0;
            if (n10 && !f10)
            {
                _enabled = !_enabled;
                Write($"======== 自動閃避 {(_enabled ? "開啟" : "關閉")} ========");
                Log($"自動閃避 {(_enabled ? "開啟" : "關閉")}");
            }
            f10 = n10;

            Thread.Sleep(15);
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
                "; DodgeKey：遊戲裡的閃避鍵。可填 RButton(滑鼠右鍵) LButton MButton XButton1 XButton2 Space Shift LShift Ctrl Alt Tab，或單一英文字母/數字\n" +
                "DodgeKey=Shift\n" +
                "; 啟動時是否開啟（遊戲中可按 F10 切換）\n" +
                "Enabled=true\n" +
                "; 成功精準閃避後的冷卻秒數\n" +
                "Cooldown=2\n" +
                "; 按下閃避後先擋住攻擊判定的秒數（等閃避動作開始），之後交給遊戲判定精準閃避\n" +
                "Startup=0.10\n", new UTF8Encoding(false));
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
                case "enabled": _enabled = !v.Equals("false", StringComparison.OrdinalIgnoreCase) && v != "0"; break;
                case "cooldown": if (double.TryParse(v, out var c) && c >= 0) _cooldown = c; break;
                case "startup": if (double.TryParse(v, out var st) && st >= 0 && st < 1) _startup = st; break;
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

    [DllImport("kernel32.dll")]
    private static extern ushort RtlCaptureStackBackTrace(uint framesToSkip, uint framesToCapture, nint* backTrace, uint* hash);

    private static string Stack()
    {
        nint* frames = stackalloc nint[48];
        int n = RtlCaptureStackBackTrace(0, 48, frames, null);
        var sb = new StringBuilder();
        int shown = 0;
        for (int i = 0; i < n && shown < 10; i++)
        {
            long a = frames[i];
            if (a >= s_base && a < s_end)
            {
                sb.Append(shown == 0 ? " stack=" : ",").Append($"+{a - s_base:X}");
                shown++;
            }
        }
        return sb.ToString();
    }

    private static string Dump(nint p, int len)
    {
        if (p == 0) return "null";
        var sb = new StringBuilder();
        for (int i = 0; i < len; i += 8)
            sb.Append($"{*(ulong*)(p + i):X16} ");
        return sb.ToString();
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
