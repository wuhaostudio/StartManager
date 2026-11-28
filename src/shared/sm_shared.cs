using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

// StartManager shared core: configuration + one logon pass.
//
// Scope: start each ENABLED item at logon (once) and hide its windows for the
// configured monitor window. The monitor window is RELATIVE per item: it starts
// when that item's first real window is seen, not when the engine starts, so a
// slow-starting app still gets the full window length. The engine exits when
// every item's watch is done (or its first-window wait expires).
// There is no resident process, no process guard, no window restore, no
// hotkey and no UI: the only thing StartManager does after the pass is stop.
//
// Linked into both sm.exe (CLI) and sm-engine.exe (logon pass).
// Self-contained: config/log live next to the running exe (deploy dir).
namespace StartManager.Shared
{
    [DataContract]
    public class Item
    {
        [DataMember] public string name = "";
        [DataMember] public string exe = "";            // executable to launch (apps and script hosts)
        [DataMember] public string args = "";           // optional command line (e.g. the .ahk path for AutoHotkey64.exe)
        [DataMember] public string processName = "";    // process to track after launch
        [DataMember] public string windowTitle = "";    // optional title filter; empty = every real window
        [DataMember] public int silentWindowMs = 0;     // monitor window AFTER the first window; 0 = default 30000ms
        [DataMember] public bool enabled = true;        // disabled items are not started and not hidden

        // ---- script items (launch-only) ----
        // A script is not directly executable: it is launched through a host
        // interpreter resolved from a learned/built-in launcher. Script items
        // are started at logon but their windows are never hidden (the host
        // process is usually shared with other tools).
        [DataMember] public bool script = false;
        [DataMember] public string launcher = "";       // launcher id (built-in or learned)
        [DataMember] public string hostExe = "";        // resolved host interpreter
        [DataMember] public string hostArgs = "";       // args template, {script} = the script path
    }

    [DataContract]
    public class ExtLauncher
    {
        [DataMember] public string ext = "";        // ".lua" (with dot, lowercase)
        [DataMember] public string id = "";         // launcher name
        [DataMember] public string host = "";       // host exe absolute path (or a PATH name)
        [DataMember] public string args = "";       // args template, {script} = target path
        [DataMember] public string proc = "";       // process name to track
    }

    [DataContract]
    public class Config
    {
        [DataMember] public List<Item> items = new List<Item>();
        [DataMember] public List<ExtLauncher> extLaunchers = new List<ExtLauncher>();
    }

    public static class P
    {
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(Delegate cb, IntPtr p);
        public delegate bool EP(IntPtr h, IntPtr p);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    }

    // ---------- script launchers: host interpreter + command line ----------
    // A "launcher" is the host process that actually runs a script. Resolution
    // priority: learned extension map > built-in extension map. A learned entry
    // can also be selected explicitly by its id (`sm add ... --launcher id`).
    public static class Launchers
    {
        public class Def
        {
            public string Id;
            public string[] Exts;
            public string Host;            // absolute host exe (may be a bare PATH name)
            public string ProcName;        // process to track after launch
            public Func<string, List<string>> Build;
            public bool UseAbsoluteHost;   // if true, File.Exists check applies
            public Def(string id, string[] exts, string host, string proc, bool useAbs, Func<string, List<string>> build)
            { Id = id; Exts = exts; Host = host; ProcName = proc; UseAbsoluteHost = useAbs; Build = build; }
        }

        static readonly List<Def> defs = new List<Def>
        {
            new Def("autohotkey", new[] { ".ahk" },
                @"C:\Program Files\AutoHotkey\v2\AutoHotkey64.exe", "AutoHotkey64", true,
                s => new List<string> { s }),
            new Def("powershell", new[] { ".ps1", ".psm1" },
                @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "powershell", true,
                s => new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", s }),
            new Def("cmd", new[] { ".bat", ".cmd" },
                @"C:\Windows\System32\cmd.exe", "cmd", true,
                s => new List<string> { "/d", "/c", s }),
            new Def("wscript", new[] { ".vbs", ".js", ".jse" },
                @"C:\Windows\System32\wscript.exe", "wscript", true,
                s => new List<string> { s }),
            new Def("python", new[] { ".py", ".pyw" },
                "python.exe", "python", false,
                s => new List<string> { "-B", s }),
        };

        public static string KnownList()
        {
            var sb = new StringBuilder();
            foreach (var d in defs)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append("  ").Append(d.Id).Append("  (");
                string joined = "";
                foreach (var e in d.Exts) joined += (joined.Length > 0 ? ", " : "") + e;
                sb.Append(joined);
                sb.Append(")  host=");
                sb.Append(d.UseAbsoluteHost ? System.IO.Path.GetFileName(d.Host) : d.Host);
            }
            return sb.ToString().Trim();
        }

        // launcher ids for the editor: built-ins first, then learned ones
        public static List<string> Ids(List<ExtLauncher> learned)
        {
            var ids = new List<string>();
            foreach (var d in defs) if (!ids.Contains(d.Id)) ids.Add(d.Id);
            if (learned != null)
                foreach (var e in learned)
                    if (e != null && !string.IsNullOrEmpty(e.id) && !ids.Contains(e.id)) ids.Add(e.id);
            return ids;
        }

        public static bool IsBuiltInExt(string scriptPath)
        {
            string ext = System.IO.Path.GetExtension(scriptPath).ToLowerInvariant();
            foreach (var d in defs)
                foreach (var e in d.Exts)
                    if (e.Equals(ext, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Resolve by explicit launcher name (no fallback), or auto-pick by extension.
        public static Def Resolve(string launcher, string scriptPath)
        {
            string ext = System.IO.Path.GetExtension(scriptPath).ToLowerInvariant();
            Def auto = null;
            foreach (var d in defs)
            {
                bool owns = false;
                foreach (var e in d.Exts) if (e.Equals(ext, StringComparison.OrdinalIgnoreCase)) { owns = true; break; }
                if (owns && auto == null) auto = d;
                if (!string.IsNullOrEmpty(launcher) && d.Id.Equals(launcher.Trim(), StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            return auto;
        }

        public static ExtLauncher GetCustom(string ext, List<ExtLauncher> list)
        {
            if (list == null) return null;
            string key = ext.ToLowerInvariant();
            foreach (var e in list)
                if (e.ext.Equals(key, StringComparison.OrdinalIgnoreCase)) return e;
            return null;
        }

        public static string ToArgsTemplate(Def d)
        {
            var parts = d.Build("{script}");
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Count; i++)
            {
                string tok = parts[i];
                if (i > 0) sb.Append(" ");
                if (tok != "{script}") sb.Append(Core.Quote(tok));
                else sb.Append("{script}");
            }
            return sb.ToString();
        }

        public class Resolved
        {
            public string Id;
            public string Host;
            public string ArgsTemplate;
            public string Proc;
            public bool FromLearned;
            public bool FromBuiltin;
        }

        // resolve the effective launcher for a script path.
        // Priority: explicit launcher name > learned ext > built-in ext.
        // Returns null if nothing matches (caller should reject).
        public static Resolved ResolveFor(string scriptPath, string launcherName, List<ExtLauncher> learned)
        {
            string ext = System.IO.Path.GetExtension(scriptPath);
            ext = ext == null ? "" : ext.ToLowerInvariant();

            // 1. by launcher name (built-in or learned)
            if (!string.IsNullOrEmpty(launcherName))
            {
                string ln = launcherName.Trim();
                foreach (var d in defs)
                    if (d.Id.Equals(ln, StringComparison.OrdinalIgnoreCase))
                        return new Resolved { Id = d.Id, Host = d.Host, ArgsTemplate = ToArgsTemplate(d), Proc = d.ProcName, FromBuiltin = true };
                if (learned != null)
                    foreach (var e in learned)
                        if (e != null && e.id.Equals(ln, StringComparison.OrdinalIgnoreCase))
                            return new Resolved { Id = e.id, Host = e.host, ArgsTemplate = e.args, Proc = e.proc, FromLearned = true };
                return null;
            }

            // 2. by extension: learned first, then built-in
            if (!string.IsNullOrEmpty(ext))
            {
                if (learned != null)
                    foreach (var e in learned)
                        if (e != null && e.ext.Equals(ext, StringComparison.OrdinalIgnoreCase))
                            return new Resolved { Id = e.id, Host = e.host, ArgsTemplate = e.args, Proc = e.proc, FromLearned = true };
                foreach (var d in defs)
                    foreach (var e in d.Exts)
                        if (e.Equals(ext, StringComparison.OrdinalIgnoreCase))
                            return new Resolved { Id = d.Id, Host = d.Host, ArgsTemplate = ToArgsTemplate(d), Proc = d.ProcName, FromBuiltin = true };
            }
            return null;
        }

        // record a learned mapping (replaces any existing entry for ext)
        public static void Learn(string ext, string id, string host, string args, string proc, List<ExtLauncher> list)
        {
            ext = ext.ToLowerInvariant();
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] != null && list[i].ext.Equals(ext, StringComparison.OrdinalIgnoreCase))
                    list.RemoveAt(i);
            list.Add(new ExtLauncher { ext = ext, id = id, host = host, args = args, proc = proc });
        }

        public static ExtLauncher FindByExt(string ext, List<ExtLauncher> list)
        {
            if (list == null) return null;
            ext = ext.ToLowerInvariant();
            foreach (var e in list)
                if (e != null && e.ext.Equals(ext, StringComparison.OrdinalIgnoreCase)) return e;
            return null;
        }

        public static void Forget(string ext, List<ExtLauncher> list)
        {
            if (list == null) return;
            ext = ext.ToLowerInvariant();
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] != null && list[i].ext.Equals(ext, StringComparison.OrdinalIgnoreCase))
                    list.RemoveAt(i);
        }
    }

    // ---------- relative monitor watch (one per APP item) ----------
    // The monitor window T starts at the item's FIRST real window, not at pass
    // start: an app that shows its UI at 3s or at 40s is watched for the full T
    // from that moment. If no window ever shows up, the watch gives up after
    // WaitFirstWindowMs so the engine can still exit.
    //
    // It also remembers the windows it hid. When one of them becomes visible
    // again, DoPass asks the input monitor whether the user caused it (clicked
    // the window, clicked the tray/taskbar icon, activated it, or is typing into
    // it). Only a positively attributed user action releases the item for this
    // pass; an app showing the window by itself is hidden again.
    public enum WatchPhase { Waiting, Started, Watching, Finished, Timeout, Done }

    public class Watch
    {
        public Item item;
        public long startedAt;   // ms since pass start, when the item was launched/observed
        public int monitorMs;    // T: hide windows for this long after the first window
        public long firstSeen = -1;  // ms since pass start of the first real window
        public int hides;        // windows hidden for this item
        public long waitedMs;    // how long we waited for the first window
        public bool done;

        // windows this item hid; value = we have seen it hidden at least once after
        // our own hide, so a later "visible" is not just our action settling
        public Dictionary<IntPtr, bool> hidden = new Dictionary<IntPtr, bool>();

        // Advance one poll tick. Mutates the watch, returns what the caller does.
        public WatchPhase Step(long now, bool hasWindow, int waitFirstMs)
        {
            if (done) return WatchPhase.Done;
            if (firstSeen < 0)
            {
                if (hasWindow) { firstSeen = now; return WatchPhase.Started; }
                waitedMs = now - startedAt;
                if (waitedMs >= waitFirstMs) { done = true; return WatchPhase.Timeout; }
                return WatchPhase.Waiting;
            }
            if (now - firstSeen >= monitorMs) { done = true; return WatchPhase.Finished; }
            return WatchPhase.Watching;
        }

        // remember the windows HideWindows acted on for this item
        public void NoteHidden(List<IntPtr> acted)
        {
            if (acted == null) return;
            foreach (var h in acted) if (!hidden.ContainsKey(h)) hidden[h] = false;
        }

        // Is a window we hid back on screen? Marks the others as "seen hidden"
        // on the way. The caller decides whether that was the user or the app.
        public IntPtr FindRestoredHiddenWindow(Func<IntPtr, bool> isVisible)
        {
            if (hidden.Count == 0) return IntPtr.Zero;
            var keys = new List<IntPtr>(hidden.Keys);
            foreach (var h in keys)
            {
                if (!isVisible(h)) { hidden[h] = true; continue; }
                if (!hidden[h]) continue;       // our own hide may still be settling
                return h;
            }
            return IntPtr.Zero;
        }

        // app re-showed the window: let the next tick treat it as a restore again
        public void ReArm(IntPtr h)
        {
            if (hidden.ContainsKey(h)) hidden[h] = false;
        }
    }

    public static class Core
    {
        public const int SW_HIDE = 0;

        // default monitor window after the first window (used when silentWindowMs is 0)
        public const int DefMonitorMs = 30000;
        // safety cap while waiting for the first window: never seen = skip the item
        public const int WaitFirstWindowMs = 180000;

        // input-attribution windows (hook based, see sm_input.cs)
        public const int ManualInputWindowMs = 2000; // click/key on the app this recent = manual wake
        public const int ActivationGraceMs = 1000;   // input just before our hidden window came back as foreground
        public const int ShellWakeGraceMs = 1000;    // tray/taskbar/Start click just before the window came back

        // Is the restored window the foreground window (or one of the app's)?
        public static bool IsForegroundItem(IntPtr restored, IntPtr foreground, uint foregroundPid, HashSet<uint> pids)
        {
            if (restored != IntPtr.Zero && foreground == restored) return true;
            return foregroundPid != 0 && pids != null && pids.Contains(foregroundPid);
        }

        // Why did the user wake this item? null = keep hiding (the app showed the
        // window itself, or the input went somewhere else).
        //   "click"        mouse down on a window owned by the app's process
        //   "keys"         key down while the app's process was foreground
        //   "activated"    our hidden window came back as the foreground window
        //                  right after some input (taskbar/Start/Win+number/Tray)
        //   "tray/taskbar" our hidden window came back right after a shell click
        //                  (tray/taskbar/Start-menu clicks never reach the app)
        public static string ManualWakeReason(InputLog log, HashSet<uint> pids, int nowTick,
            bool restored, bool restoredIsForeground)
        {
            if (log == null || pids == null || pids.Count == 0) return null;
            if (log.AnyClickOnPid(pids, nowTick, ManualInputWindowMs)) return "click";
            if (log.AnyKeyOnPid(pids, nowTick, ManualInputWindowMs)) return "keys";
            if (!restored) return null;
            if (restoredIsForeground && log.AnyInput(nowTick, ActivationGraceMs)) return "activated";
            if (log.AnyShellClick(nowTick, ShellWakeGraceMs)) return "tray/taskbar";
            return null;
        }

        public static int MonitorMs(Item it)
        {
            return it != null && it.silentWindowMs > 0 ? it.silentWindowMs : DefMonitorMs;
        }

        // One watch per APP item with a process to track. Scripts are launch-only
        // and never get a watch (their host is usually shared with other tools).
        public static List<Watch> BuildWatches(List<Item> enabled, long startedAt)
        {
            var watches = new List<Watch>();
            foreach (var it in enabled)
            {
                if (it == null || it.script || string.IsNullOrEmpty(it.processName)) continue;
                watches.Add(new Watch { item = it, startedAt = startedAt, monitorMs = MonitorMs(it) });
            }
            return watches;
        }

        // Self-contained: config/log live next to the running exe (deploy dir).
        static string Dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
        public static string CfgPath = Path.Combine(Dir, "config.json");
        public static string LogPath = Path.Combine(Dir, "sm.log");

        // ---------- config io ----------
        public static Config Load()
        {
            Config c = null;
            try
            {
                if (File.Exists(CfgPath))
                {
                    using (var fs = File.OpenRead(CfgPath))
                    {
                        var ser = new DataContractJsonSerializer(typeof(Config));
                        c = (Config)ser.ReadObject(fs);
                    }
                }
            }
            catch { c = null; }
            if (c == null) c = new Config();
            if (c.items == null) c.items = new List<Item>();
            if (c.extLaunchers == null) c.extLaunchers = new List<ExtLauncher>();
            // normalize: derive processName; resolve a missing script host from
            // the learned / built-in launcher tables
            foreach (var it in c.items)
            {
                if (it == null) continue;
                // DataContractJsonSerializer leaves absent string members null
                if (it.name == null) it.name = "";
                if (it.exe == null) it.exe = "";
                if (it.args == null) it.args = "";
                if (it.processName == null) it.processName = "";
                if (it.windowTitle == null) it.windowTitle = "";
                if (it.launcher == null) it.launcher = "";
                if (it.hostExe == null) it.hostExe = "";
                if (it.hostArgs == null) it.hostArgs = "";
                if (it.script)
                {
                    if (string.IsNullOrEmpty(it.hostExe) || string.IsNullOrEmpty(it.hostArgs))
                    {
                        var r = Launchers.ResolveFor(it.exe, it.launcher, c.extLaunchers);
                        if (r != null)
                        {
                            it.hostExe = r.Host;
                            it.hostArgs = r.ArgsTemplate;
                            if (!string.IsNullOrEmpty(r.Proc)) it.processName = r.Proc;
                            if (string.IsNullOrEmpty(it.launcher)) it.launcher = r.Id;
                        }
                    }
                    if (string.IsNullOrEmpty(it.processName))
                        it.processName = Path.GetFileNameWithoutExtension(it.hostExe);
                }
                else if (string.IsNullOrEmpty(it.processName) && !string.IsNullOrEmpty(it.exe))
                {
                    it.processName = Path.GetFileNameWithoutExtension(it.exe);
                }
            }
            foreach (var e in c.extLaunchers)
            {
                if (e == null) continue;
                if (e.ext == null) e.ext = "";
                if (e.id == null) e.id = "";
                if (e.host == null) e.host = "";
                if (e.args == null) e.args = "";
                if (e.proc == null) e.proc = "";
            }
            return c;
        }

        public static void Save(Config c)
        {
            Directory.CreateDirectory(Dir);
            using (var fs = File.Create(CfgPath))
            {
                var ser = new DataContractJsonSerializer(typeof(Config));
                ser.WriteObject(fs, c);
            }
        }

        // The engine logs from the pass thread and (on failure) from the hook
        // thread, so serialize the appends.
        static readonly object logGate = new object();

        public static void Log(string m)
        {
            try
            {
                lock (logGate)
                {
                    Directory.CreateDirectory(Dir);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss") + "  " + m + Environment.NewLine);
                }
            }
            catch { }
        }

        // ---------- process / window helpers ----------
        public static int ProcCount(string proc)
        {
            try { var a = Process.GetProcessesByName(proc); int n = a.Length; foreach (var p in a) p.Dispose(); return n; }
            catch { return 0; }
        }

        public static bool StartApp(Item it)
        {
            string host = it.exe;
            string argLine = it.args;

            if (it.script)
            {
                host = it.hostExe;
                if (string.IsNullOrEmpty(host))
                {
                    var r = Launchers.ResolveFor(it.exe, it.launcher, null);
                    if (r != null) host = r.Host;
                }
                if (string.IsNullOrEmpty(host))
                {
                    Log("no host launcher for script '" + it.name + "' (" + it.exe + ")");
                    return false;
                }
                bool isPath = host.IndexOf('\\') >= 0 || host.IndexOf('/') >= 0;
                if (isPath && !File.Exists(host))
                {
                    Log("host missing for script '" + it.name + "': " + host);
                    return false;
                }
                argLine = (it.hostArgs == null ? "" : it.hostArgs).Replace("{script}", Quote(it.exe));
            }
            else if (string.IsNullOrEmpty(host) || !File.Exists(host))
            {
                Log("exe missing for '" + it.name + "': " + it.exe);
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo(host) { UseShellExecute = false };
                if (!string.IsNullOrEmpty(argLine)) psi.Arguments = argLine;
                string dir = Path.GetDirectoryName(host);
                if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
                Process.Start(psi);
                Log(string.Format("started '{0}' -> {1} {2}", it.name, host, argLine));
                return true;
            }
            catch (Exception ex) { Log("start failed '" + it.name + "': " + ex.Message); return false; }
        }

        // quote a single argument token for a raw command line
        public static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            if (s.IndexOf(' ') < 0 && s.IndexOf('"') < 0) return s;
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        // Top-level windows of the process, optionally filtered by a title substring.
        // `pids` is what the input attribution compares click/key targets against.
        public static List<IntPtr> CollectWindows(string proc, string title, out HashSet<uint> pids)
        {
            var res = new List<IntPtr>();
            // `out` parameters cannot be captured by the EnumWindows delegate, so
            // fill a local set and hand it out at the end.
            var found = new HashSet<uint>();
            pids = found;
            try
            {
                var ps = Process.GetProcessesByName(proc);
                foreach (var p in ps) { found.Add((uint)p.Id); p.Dispose(); }
            }
            catch { }
            if (found.Count == 0) return res;
            P.EP cb = delegate(IntPtr h, IntPtr x)
            {
                uint pid;
                P.GetWindowThreadProcessId(h, out pid);
                if (found.Contains(pid))
                {
                    if (string.IsNullOrEmpty(title)) { res.Add(h); }
                    else
                    {
                        var sb = new StringBuilder(512);
                        P.GetWindowText(h, sb, sb.Capacity);
                        if (sb.ToString().Contains(title)) res.Add(h);
                    }
                }
                return true;
            };
            P.EnumWindows(cb, IntPtr.Zero);
            return res;
        }

        // Top-level windows that plausibly belong to the app's own UI.
        // EnumWindows hands back *every* top-level HWND of the process (renderer
        // hosts, tray hosts, IME, zero-sized message windows); hiding that whole
        // set would disturb the app's internals. Keep only "real" windows:
        // unowned, non-tool, non-empty rectangles. Titled windows come first.
        public static List<IntPtr> CollectAppWindows(string proc, string title, out HashSet<uint> pids)
        {
            var titled = new List<IntPtr>();
            var rest = new List<IntPtr>();
            foreach (var h in CollectWindows(proc, title, out pids))
            {
                if (P.GetWindow(h, 4 /*GW_OWNER*/) != IntPtr.Zero) continue;
                int ex = P.GetWindowLong(h, -20 /*GWL_EXSTYLE*/);
                if ((ex & 0x80 /*WS_EX_TOOLWINDOW*/) != 0 && (ex & 0x40000 /*WS_EX_APPWINDOW*/) == 0) continue;
                P.RECT r;
                if (!P.GetWindowRect(h, out r)) continue;
                if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) continue;
                var sb = new StringBuilder(512);
                P.GetWindowText(h, sb, sb.Capacity);
                (sb.Length > 0 ? titled : rest).Add(h);
            }
            titled.AddRange(rest);
            return titled;
        }

        // Hide the app's real windows through its own "minimize to tray" path
        // (SC_MINIMIZE), falling back to SW_HIDE for windows that stay iconic
        // (taskbar minimize; the app has no tray path). `wins` = the item's
        // CollectAppWindows result, so "is there a window?" and hiding share one
        // enumeration. Windows we acted on are appended to `acted` so the watch
        // can tell "the user restored it" from "the app re-showed it".
        public static int HideWindows(List<IntPtr> wins, List<IntPtr> acted)
        {
            int n = 0;
            foreach (var h in wins)
            {
                if (!P.IsWindowVisible(h)) continue;
                if (P.IsIconic(h))
                {
                    if (P.ShowWindow(h, SW_HIDE)) { n++; if (acted != null) acted.Add(h); }
                }
                else
                {
                    P.SendMessage(h, 0x0112 /*WM_SYSCOMMAND*/, new IntPtr(0xF020 /*SC_MINIMIZE*/), IntPtr.Zero);
                    n++;
                    if (acted != null) acted.Add(h);
                }
            }
            return n;
        }

        // ---------- the one logon pass: start if needed + relative hide watch ----------
        // T = the monitor window of that item (silentWindowMs, default 30s) and it
        // starts at the item's FIRST real window, so slow cold starts still get the
        // full T. Every APP item gets its own watch; every 250ms tick hides the
        // visible real windows of the items that are still watching. A watch ends T
        // ms after its first window, or after WaitFirstWindowMs if no window ever
        // appears (the engine has to exit).
        public static void DoPass(Config cfg)
        {
            var enabled = new List<Item>();
            foreach (var i in cfg.items) if (i != null && i.enabled) enabled.Add(i);
            if (enabled.Count == 0) { Log("pass: no enabled items"); return; }

            const int iv = 250; // poll interval

            var sw = Stopwatch.StartNew();

            // 1. launch items that are not running yet
            foreach (var it in enabled)
            {
                if (string.IsNullOrEmpty(it.processName))
                {
                    Log("pass: '" + it.name + "' skipped (no processName)");
                    continue;
                }
                if (ProcCount(it.processName) == 0)
                {
                    bool ok = StartApp(it);
                    Log(string.Format("pass: started '{0}' -> {1}{2}", it.name, ok ? "ok" : "failed",
                        it.script ? " (script, launch-only)" : ""));
                }
                else
                {
                    Log(string.Format("pass: '{0}' already running{1}", it.name,
                        it.script ? " (script, launch-only)" : ""));
                }
            }

            // 2. one relative watch per APP item (scripts are launch-only)
            var watches = BuildWatches(enabled, sw.ElapsedMilliseconds);
            if (watches.Count == 0)
            {
                Log(string.Format("pass done: {0} item(s), 0 hide-op(s), no app items, {1}ms",
                    enabled.Count, sw.ElapsedMilliseconds));
                return;
            }

            // 3. input monitor: low-level mouse/keyboard hooks, only for this pass.
            // They are what lets the engine tell "the user woke the app" from "the
            // app showed a window by itself" (see sm_input.cs / ManualWakeReason).
            var inputLog = new InputLog();
            InputMonitor input = InputMonitor.Start(inputLog);

            // 4. per-item relative watch: poll until every watch is done
            int hides = 0;
            try
            {
                while (true)
                {
                    bool pending = false;
                    long now = sw.ElapsedMilliseconds;
                    int nowTick = Environment.TickCount;
                    inputLog.Trim(nowTick, 5000);

                    foreach (var w in watches)
                    {
                        if (w.done) continue;
                        pending = true;

                        HashSet<uint> pids;
                        var wins = CollectAppWindows(w.item.processName, w.item.windowTitle, out pids);
                        var phase = w.Step(now, wins.Count > 0, WaitFirstWindowMs);

                        if (phase == WatchPhase.Started)
                            Log(string.Format("pass: first window '{0}' at {1}ms -> hide for {2}ms",
                                w.item.name, now - w.startedAt, w.monitorMs));

                        if (phase == WatchPhase.Started || phase == WatchPhase.Watching)
                        {
                            // Did the user wake this item? Only a positively attributed
                            // action releases it: a click on its window, typing into it,
                            // the window coming back as the foreground window right after
                            // input, or a tray/taskbar/Start click. Everything else is
                            // "the app showed it itself" -> hide again.
                            IntPtr restored = w.FindRestoredHiddenWindow(
                                delegate(IntPtr h) { return P.IsWindowVisible(h); });
                            bool restoredForeground = false;
                            if (restored != IntPtr.Zero)
                            {
                                IntPtr fg = P.GetForegroundWindow();
                                uint fgPid = 0;
                                if (fg != IntPtr.Zero) P.GetWindowThreadProcessId(fg, out fgPid);
                                restoredForeground = IsForegroundItem(restored, fg, fgPid, pids);
                            }

                            string reason = ManualWakeReason(inputLog, pids, nowTick,
                                restored != IntPtr.Zero, restoredForeground);
                            if (reason != null)
                            {
                                w.done = true;
                                Log(string.Format("pass: '{0}' user woke it ({1}) -> stop hiding (this pass, {2} hide-op(s))",
                                    w.item.name, reason, w.hides));
                                continue;
                            }

                            if (restored != IntPtr.Zero) w.ReArm(restored);   // app re-show: hide again

                            var acted = new List<IntPtr>();
                            int n = HideWindows(wins, acted);
                            w.hides += n;
                            hides += n;
                            w.NoteHidden(acted);
                        }
                        else if (phase == WatchPhase.Finished)
                            Log(string.Format("pass: '{0}' watch done at {1}ms after first window ({2} hide-op(s))",
                                w.item.name, now - w.firstSeen, w.hides));
                        else if (phase == WatchPhase.Timeout)
                            Log(string.Format("pass: '{0}' no window within {1}ms -> skipped",
                                w.item.name, WaitFirstWindowMs));
                    }
                    if (!pending) break;
                    Thread.Sleep(iv);
                }
            }
            finally
            {
                if (input != null) input.Stop();
            }

            Log(string.Format("pass done: {0} item(s), {1} hide-op(s), relative monitor, {2}ms",
                enabled.Count, hides, sw.ElapsedMilliseconds));
        }

        public static Item FindItem(Config cfg, string name)
        {
            foreach (var i in cfg.items) if (string.Equals(i.name, name, StringComparison.OrdinalIgnoreCase)) return i;
            return null;
        }

        // Fuzzy item lookup for `sm update <name>`: exact item name first, then the
        // tracked process name, then the exe/script file name. Returns every match
        // so the caller can report ambiguity instead of guessing.
        public static List<Item> MatchItems(Config cfg, string key)
        {
            var hits = new List<Item>();
            if (cfg == null || cfg.items == null || string.IsNullOrEmpty(key)) return hits;
            string k = key.Trim().ToLowerInvariant();

            foreach (var it in cfg.items)
                if (it != null && (it.name ?? "").ToLowerInvariant() == k) hits.Add(it);
            if (hits.Count > 0) return hits;

            foreach (var it in cfg.items)
                if (it != null && (it.processName ?? "").ToLowerInvariant() == k) hits.Add(it);
            if (hits.Count > 0) return hits;

            foreach (var it in cfg.items)
                if (it != null && !string.IsNullOrEmpty(it.exe) && Path.GetFileNameWithoutExtension(it.exe).ToLowerInvariant() == k)
                    hits.Add(it);
            if (hits.Count > 0) return hits;

            foreach (var it in cfg.items)
                if (it != null && !string.IsNullOrEmpty(it.exe) && Path.GetFileName(it.exe).ToLowerInvariant() == k)
                    hits.Add(it);
            return hits;
        }
    }
}
