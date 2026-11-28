using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Session-wide input monitor for the logon pass.
//
// WHY: the engine must tell "the user manually woke this app" apart from "the app
// showed a window by itself". Window state cannot tell: the OS does not report
// who called ShowWindow, and a tray/taskbar click lands on Explorer's taskbar
// window, not on the app. So for the duration of the pass the engine installs
// low-level mouse/keyboard hooks (the engine still exits when the pass is done)
// and records, for every button-down / key-down:
//   - the top-level window under the cursor (mouse) and the foreground window,
//   - whether the click landed on the taskbar / tray / Start menu.
//
// Attribution lives in Core.ManualWakeReason (pure):
//   - mouse down on a window owned by the app's process      -> manual
//   - key down while the app's process is foreground         -> manual
//   - our hidden window re-appears as the foreground window
//     right after some input                                  -> manual (activation)
//   - our hidden window re-appears right after a shell click  -> manual
//     (tray/taskbar/Start menu clicks never reach the app)
//
// Privacy: events stay in memory (bounded, trimmed every poll tick); a key is
// only stored as "a key went to pid X at tick T" — no characters, nothing on
// disk. Injected input (SendInput / keybd_event) is NOT filtered: automation
// that wakes an app is treated like the user doing it.
namespace StartManager.Shared
{
    public class InputEvent
    {
        public const int MouseDown = 0;
        public const int KeyDown = 1;

        public int Kind;
        public int Tick;               // Environment.TickCount
        public IntPtr RootHwnd;        // top-level window under the cursor / foreground window
        public uint RootPid;
        public IntPtr ForegroundHwnd;  // foreground window at the event moment
        public uint ForegroundPid;
        public bool OnTaskbar;         // click on the taskbar / tray / Start menu / shell flyout
        public int X, Y;               // screen coordinates (diagnostics only)
    }

    // Thread-safe ring of recent input events: the pure half of the feature.
    public class InputLog
    {
        readonly object gate = new object();
        readonly List<InputEvent> events = new List<InputEvent>();

        public void Record(InputEvent e)
        {
            if (e == null) return;
            lock (gate)
            {
                events.Add(e);
                if (events.Count > 256) events.RemoveRange(0, events.Count - 256);
            }
        }

        public void Trim(int nowTick, int keepMs)
        {
            lock (gate)
            {
                int i = 0;
                while (i < events.Count && unchecked(nowTick - events[i].Tick) > keepMs) i++;
                if (i > 0) events.RemoveRange(0, i);
            }
        }

        public int Count { get { lock (gate) return events.Count; } }

        // copy of the live events (diagnostics / tests)
        public List<InputEvent> Snapshot()
        {
            lock (gate) return new List<InputEvent>(events);
        }

        // did `match` accept any event inside [now - windowMs, now]?
        // Environment.TickCount wraps; the unchecked difference keeps it correct.
        public bool Any(Func<InputEvent, bool> match, int nowTick, int windowMs)
        {
            if (match == null) return false;
            lock (gate)
            {
                foreach (var e in events)
                {
                    int age = unchecked(nowTick - e.Tick);
                    if (age < 0 || age > windowMs) continue;
                    if (match(e)) return true;
                }
            }
            return false;
        }

        public bool AnyInput(int nowTick, int windowMs)
        {
            return Any(delegate(InputEvent e) { return true; }, nowTick, windowMs);
        }

        public bool AnyShellClick(int nowTick, int windowMs)
        {
            return Any(delegate(InputEvent e) { return e.Kind == InputEvent.MouseDown && e.OnTaskbar; }, nowTick, windowMs);
        }

        public bool AnyClickOnPid(HashSet<uint> pids, int nowTick, int windowMs)
        {
            if (pids == null || pids.Count == 0) return false;
            return Any(delegate(InputEvent e) { return e.Kind == InputEvent.MouseDown && pids.Contains(e.RootPid); },
                nowTick, windowMs);
        }

        public bool AnyKeyOnPid(HashSet<uint> pids, int nowTick, int windowMs)
        {
            if (pids == null || pids.Count == 0) return false;
            return Any(delegate(InputEvent e) { return e.Kind == InputEvent.KeyDown && pids.Contains(e.ForegroundPid); },
                nowTick, windowMs);
        }
    }

    // Win32 glue for the hooks. Kept in one place so sm_shared stays readable.
    static class NativeInput
    {
        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        public delegate bool EnumProc(IntPtr h, IntPtr p);

        public const int WH_MOUSE_LL = 14;
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_QUIT = 0x0012;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_RBUTTONDOWN = 0x0204;
        public const int WM_MBUTTONDOWN = 0x0207;
        public const uint GA_ROOT = 2;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookExW(int idHook, HookProc proc, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll")] public static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] public static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32.dll")] public static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out NRECT r);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int value);

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct NRECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public POINT pt; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData; public uint flags; public uint time; public IntPtr dwExtraInfo; }
    }

    // Installs the hooks on a dedicated, always-pumping thread and feeds InputLog.
    // The engine still exits when the pass ends: Stop() posts WM_QUIT, the hook
    // thread unhooks and ends, and the thread is a background thread anyway.
    public sealed class InputMonitor
    {
        readonly InputLog log;
        Thread thread;
        uint threadId;
        IntPtr mouseHook, keyHook;
        NativeInput.HookProc mouseProc, keyProc;
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        bool ok;
        readonly List<NativeInput.NRECT> shellRects = new List<NativeInput.NRECT>();

        InputMonitor(InputLog log) { this.log = log; }

        // null = hooks unavailable; the engine then simply keeps hiding for the
        // whole monitor window (logged, never silent).
        public static InputMonitor Start(InputLog log)
        {
            var m = new InputMonitor(log);
            m.thread = new Thread(m.Loop);
            m.thread.IsBackground = true;
            m.thread.Name = "sm-input-hooks";
            m.thread.Start();
            bool up = false;
            try { up = m.ready.WaitOne(2000) && m.ok; } catch { up = false; }
            if (!up)
            {
                Core.Log("input monitor: low-level hooks NOT installed -> manual wake detection disabled");
                m.Stop();
                return null;
            }
            Core.Log("input monitor: mouse+keyboard hooks installed -> manual wake detection enabled");
            return m;
        }

        public void Stop()
        {
            try { if (threadId != 0) NativeInput.PostThreadMessageW(threadId, NativeInput.WM_QUIT, IntPtr.Zero, IntPtr.Zero); }
            catch { }
            try { if (thread != null) thread.Join(1000); } catch { }
            thread = null;
        }

        void Loop()
        {
            // A failure on this thread must never take the engine down: catch
            // everything, report "not installed", and let the pass keep hiding.
            try
            {
                // Low-level hook coordinates are physical pixels; without per-monitor
                // DPI awareness GetWindowRect would hand us virtualized taskbar rects.
                try { NativeInput.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
                catch
                {
                    try { NativeInput.SetProcessDpiAwareness(2); }
                    catch { try { NativeInput.SetProcessDPIAware(); } catch { } }
                }

                threadId = NativeInput.GetCurrentThreadId();
                mouseProc = MouseProc;     // keep roots: the OS holds raw callbacks
                keyProc = KeyProc;
                CacheShellRects();
                IntPtr hMod = NativeInput.GetModuleHandleW(null);
                mouseHook = NativeInput.SetWindowsHookExW(NativeInput.WH_MOUSE_LL, mouseProc, hMod, 0);
                keyHook = NativeInput.SetWindowsHookExW(NativeInput.WH_KEYBOARD_LL, keyProc, hMod, 0);
                ok = mouseHook != IntPtr.Zero && keyHook != IntPtr.Zero;
                ready.Set();
                if (!ok)
                {
                    Core.Log("input monitor: SetWindowsHookEx failed (mouse=" + mouseHook + ", key=" + keyHook
                        + ", lastError=" + Marshal.GetLastWin32Error() + ")");
                    Cleanup();
                    return;
                }

                NativeInput.MSG msg;
                while (NativeInput.GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    NativeInput.TranslateMessage(ref msg);
                    NativeInput.DispatchMessageW(ref msg);
                }
                Cleanup();
            }
            catch (Exception ex)
            {
                try { Core.Log("input monitor: hook thread failed: " + ex.GetType().Name + ": " + ex.Message); }
                catch { }
                try { ready.Set(); } catch { }
                Cleanup();
            }
        }

        void Cleanup()
        {
            try { if (mouseHook != IntPtr.Zero) NativeInput.UnhookWindowsHookEx(mouseHook); } catch { }
            try { if (keyHook != IntPtr.Zero) NativeInput.UnhookWindowsHookEx(keyHook); } catch { }
            mouseHook = IntPtr.Zero;
            keyHook = IntPtr.Zero;
        }

        // Taskbar rectangles (primary + secondary). Cached once per pass; the
        // taskbar does not move while the (short) logon pass runs.
        void CacheShellRects()
        {
            try
            {
                NativeInput.EnumWindows(delegate(IntPtr h, IntPtr p)
                {
                    string cls = ClassName(h);
                    if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    {
                        NativeInput.NRECT r;
                        if (NativeInput.GetWindowRect(h, out r) && r.Right > r.Left && r.Bottom > r.Top)
                            shellRects.Add(r);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        static string ClassName(IntPtr h)
        {
            if (h == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(256);
                NativeInput.GetClassNameW(h, sb, sb.Capacity);
                return sb.ToString();
            }
            catch { return ""; }
        }

        static string ProcessName(uint pid)
        {
            if (pid == 0) return "";
            try
            {
                using (var p = Process.GetProcessById((int)pid)) return p.ProcessName;
            }
            catch { return ""; }
        }

        bool IsShellClick(IntPtr under, IntPtr root, NativeInput.POINT pt, uint rootPid)
        {
            // 1. point inside a taskbar rect (taskbar buttons, tray icons, Start button)
            for (int i = 0; i < shellRects.Count; i++)
            {
                NativeInput.NRECT r = shellRects[i];
                if (pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom) return true;
            }
            // 2. known shell window classes (taskbar, tray, overflow flyout)
            string cls = ClassName(root);
            if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                cls == "TrayNotifyWnd" || cls == "NotifyIconOverflowWindow" ||
                cls == "TopLevelWindowForOverflowXamlIsland")
                return true;
            // 3. Start menu / search / shell flyouts, by owning process
            string pname = ProcessName(rootPid);
            if (pname == "StartMenuExperienceHost" || pname == "SearchHost" || pname == "SearchApp" ||
                pname == "ShellExperienceHost" || pname == "ShellHost")
                return true;
            return false;
        }

        IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = wParam.ToInt32();
                    if (msg == NativeInput.WM_LBUTTONDOWN || msg == NativeInput.WM_RBUTTONDOWN ||
                        msg == NativeInput.WM_MBUTTONDOWN)
                    {
                        var info = (NativeInput.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeInput.MSLLHOOKSTRUCT));
                        var ev = new InputEvent();
                        ev.Kind = InputEvent.MouseDown;
                        ev.Tick = Environment.TickCount;
                        ev.X = info.pt.X;
                        ev.Y = info.pt.Y;

                        IntPtr under = NativeInput.WindowFromPoint(info.pt);
                        IntPtr root = under == IntPtr.Zero ? IntPtr.Zero : NativeInput.GetAncestor(under, NativeInput.GA_ROOT);
                        ev.RootHwnd = root == IntPtr.Zero ? under : root;

                        uint pid = 0;
                        if (ev.RootHwnd != IntPtr.Zero) NativeInput.GetWindowThreadProcessId(ev.RootHwnd, out pid);
                        ev.RootPid = pid;

                        ev.ForegroundHwnd = NativeInput.GetForegroundWindow();
                        uint fpid = 0;
                        if (ev.ForegroundHwnd != IntPtr.Zero) NativeInput.GetWindowThreadProcessId(ev.ForegroundHwnd, out fpid);
                        ev.ForegroundPid = fpid;

                        ev.OnTaskbar = IsShellClick(under, ev.RootHwnd, info.pt, pid);
                        log.Record(ev);
                    }
                }
            }
            catch { }
            return NativeInput.CallNextHookEx(mouseHook, nCode, wParam, lParam);
        }

        IntPtr KeyProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = wParam.ToInt32();
                    if (msg == NativeInput.WM_KEYDOWN || msg == NativeInput.WM_SYSKEYDOWN)
                    {
                        var ev = new InputEvent();
                        ev.Kind = InputEvent.KeyDown;
                        ev.Tick = Environment.TickCount;
                        ev.ForegroundHwnd = NativeInput.GetForegroundWindow();
                        uint pid = 0;
                        if (ev.ForegroundHwnd != IntPtr.Zero)
                            NativeInput.GetWindowThreadProcessId(ev.ForegroundHwnd, out pid);
                        ev.ForegroundPid = pid;
                        ev.RootHwnd = ev.ForegroundHwnd;
                        ev.RootPid = pid;
                        log.Record(ev);
                    }
                }
            }
            catch { }
            return NativeInput.CallNextHookEx(keyHook, nCode, wParam, lParam);
        }
    }
}
