using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using StartManager.Cli;
using StartManager.Shared;

// update_test — the `sm update` editor (UpdateUi), the script launcher tables and
// the relative monitor watch (Core.Watch.Step / MonitorMs / BuildWatches).
// No console is needed: items/fields/values/validation, launcher resolution,
// level navigation (ApplyKey / Back), the option list and the line-editor feed
// are all pure. Scratch files land in the gitignored tests/bin.
//
// Compile: tests\build_update.cmd  ->  tests\bin\update_test.exe
// Run:     tests\bin\update_test.exe  ->  "N/N  ALL PASS", exit 0
static class UpdateTest
{
    static int total = 0;
    static int fails = 0;
    static string Dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    const string AHK = @"C:\Program Files\AutoHotkey\v2\AutoHotkey64.exe";

    static void Check(bool ok, string what)
    {
        total++;
        if (!ok) { fails++; Console.WriteLine("FAIL  " + what); }
        else Console.WriteLine("ok    " + what);
    }

    static string MakeTarget(string name)
    {
        string p = Path.Combine(Dir, name);
        File.WriteAllText(p, "");
        return p;
    }

    static Item App(string name, string exe)
    {
        return new Item
        {
            name = name,
            exe = exe,
            processName = Path.GetFileNameWithoutExtension(exe),
            windowTitle = "",
            silentWindowMs = 0,
            enabled = true
        };
    }

    static Item Script(string name, string scriptPath)
    {
        return new Item
        {
            name = name,
            exe = scriptPath,
            processName = "AutoHotkey64",
            windowTitle = "",
            silentWindowMs = 0,
            enabled = true,
            script = true,
            launcher = "autohotkey",
            hostExe = AHK,
            hostArgs = "{script}"
        };
    }

    static string Label(List<UpdateUi.Field> fs, string key)
    {
        foreach (var f in fs) if (f.Key == key) return f.Label;
        return null;
    }

    static bool ReadOnly(List<UpdateUi.Field> fs, string key)
    {
        foreach (var f in fs) if (f.Key == key) return f.ReadOnly;
        return false;
    }

    static int FieldIndex(List<UpdateUi.Field> fs, string key)
    {
        for (int i = 0; i < fs.Count; i++) if (fs[i].Key == key) return i;
        return -1;
    }

    static ConsoleKeyInfo K(ConsoleKey k) { return new ConsoleKeyInfo('\0', k, false, false, false); }
    static ConsoleKeyInfo Ch(char c) { return new ConsoleKeyInfo(c, ConsoleKey.A, false, false, false); }

    static int Main()
    {
        string exeA = MakeTarget("probeA.exe");
        string exeB = MakeTarget("probeB.exe");
        string ps1 = MakeTarget("probe.ps1");
        string ahk = MakeTarget("probe.ahk");
        string lua = MakeTarget("probe.lua");

        var learned = new List<ExtLauncher>();
        learned.Add(new ExtLauncher { ext = ".lua", id = "luajit", host = @"C:\Tools\luajit.exe", args = "{script}", proc = "luajit" });

        var cfg = new Config();
        cfg.items.Add(App("ProbeA", exeA));
        cfg.items.Add(Script("ProbeS", ahk));
        cfg.extLaunchers = learned;

        // ---- level 1: items ----
        Check(UpdateUi.BuildItems(cfg, null).Count == 2, "BuildItems(null) -> both items");
        Check(UpdateUi.BuildItems(cfg, "ProbeA").Count == 1, "BuildItems(name) filters to that item");
        Check(UpdateUi.BuildItems(cfg, "nope").Count == 0, "unknown name -> nothing");

        // ---- fields (app vs script) ----
        var app = cfg.items[0];
        var scr = cfg.items[1];
        var af = UpdateUi.Fields(app);
        var sf = UpdateUi.Fields(scr);
        Check(af.Count == 8, "app has 8 fields");
        Check(sf.Count == 8, "script has 8 fields");
        Check(Label(af, "KIND") == "类型" && ReadOnly(af, "KIND"), "type is a read-only field");
        Check(Label(af, "TARGET") == "应用地址", "app target label");
        Check(Label(sf, "TARGET") == "脚本地址", "script target label");
        Check(FieldIndex(af, "LAUNCHER") < 0, "app has no launcher field");
        Check(FieldIndex(af, "TITLE") >= 0 && FieldIndex(af, "MONITOR") >= 0, "app has title + monitor");
        Check(FieldIndex(sf, "LAUNCHER") >= 0 && FieldIndex(sf, "HOST") >= 0, "script has launcher + host");
        Check(FieldIndex(sf, "TITLE") < 0 && FieldIndex(sf, "MONITOR") < 0, "script has no title/monitor");
        Check(!ReadOnly(sf, "LAUNCHER"), "launcher is editable");
        Check(ReadOnly(sf, "HOST"), "host is read-only");
        Check(ReadOnly(sf, "ARGS"), "script host args are read-only");

        // ---- values ----
        Check(UpdateUi.FieldText(app, "KIND") == "应用", "app kind text");
        Check(UpdateUi.FieldText(scr, "KIND") == "脚本", "script kind text");
        Check(UpdateUi.FieldText(app, "ARGS") == "(无)", "empty app args shown as (无)");
        Check(UpdateUi.FieldText(scr, "ARGS") == "{script}", "script args show the host template");
        Check(UpdateUi.FieldText(scr, "LAUNCHER") == "autohotkey", "script launcher text");
        Check(UpdateUi.FieldText(scr, "HOST") == AHK, "script host text");
        Check(UpdateUi.FieldText(app, "TITLE") == "(全部窗口)", "empty title shown as (全部窗口)");
        Check(UpdateUi.FieldText(app, "MONITOR") == "30s", "monitor 0 -> 30s");
        Check(UpdateUi.FieldText(app, "ON") == "是", "enabled -> 是");

        // ---- choices ----
        Check(UpdateUi.Choices(cfg, app, "LAUNCHER") == null, "app has no launcher choices");
        var opts = UpdateUi.Choices(cfg, scr, "LAUNCHER");
        Check(opts != null && opts.Contains("autohotkey") && opts.Contains("powershell") && opts.Contains("luajit"),
            "launcher choices = built-ins + learned");
        Check(UpdateUi.Choices(cfg, scr, "ON") != null, "enabled offers choices");

        // ---- launcher tables (pure) ----
        var rAhk = Launchers.ResolveFor(ahk, null, learned);
        Check(rAhk != null && rAhk.Id == "autohotkey" && rAhk.Proc == "AutoHotkey64" && rAhk.ArgsTemplate == "{script}",
            "auto-match .ahk -> autohotkey");
        var rPs = Launchers.ResolveFor(ps1, null, learned);
        Check(rPs != null && rPs.Id == "powershell" && rPs.ArgsTemplate.Contains("-File {script}"),
            "auto-match .ps1 -> powershell with -File {script}");
        var rLua = Launchers.ResolveFor(lua, null, learned);
        Check(rLua != null && rLua.Id == "luajit" && rLua.FromLearned, "learned .lua wins over built-ins");
        var rExplicit = Launchers.ResolveFor(lua, "autohotkey", learned);
        Check(rExplicit != null && rExplicit.Id == "autohotkey", "explicit --launcher wins over the extension");
        Check(Launchers.ResolveFor(MakeTarget("probe.xyz"), null, learned) == null, "unknown extension -> no launcher");
        Check(Launchers.IsBuiltInExt(ahk) && !Launchers.IsBuiltInExt(lua), "built-in extension detection");
        var ids = Launchers.Ids(learned);
        Check(ids.Contains("autohotkey") && ids.Contains("luajit"), "launcher ids include built-ins + learned");
        var teach = new List<ExtLauncher>();
        Launchers.Learn(".pl", "perl", @"C:\Tools\perl.exe", "{script}", "perl", teach);
        Check(Launchers.FindByExt(".pl", teach) != null, "learn adds a mapping");
        Launchers.Forget(".pl", teach);
        Check(Launchers.FindByExt(".pl", teach) == null, "forget removes a mapping");

        // ---- text edits ----
        Check(UpdateUi.ApplyText(cfg, app, "NAME", "") != null, "empty name rejected");
        Check(UpdateUi.ApplyText(cfg, app, "NAME", "ProbeS") != null, "duplicate name rejected");
        Check(UpdateUi.ApplyText(cfg, app, "NAME", "ProbeC") == null && app.name == "ProbeC", "rename accepted");
        Check(UpdateUi.ApplyText(cfg, app, "TARGET", Path.Combine(Dir, "missing.exe")) != null, "missing target rejected");
        Check(UpdateUi.ApplyText(cfg, app, "TARGET", ahk) != null, "app cannot point at a script");
        Check(UpdateUi.ApplyText(cfg, app, "TARGET", exeB) == null && app.processName == "probeB", "app target re-derives process name");
        Check(UpdateUi.ApplyText(cfg, app, "TARGET", exeA) == null && app.processName == "probeA", "app target restored");
        Check(UpdateUi.ApplyText(cfg, app, "ARGS", "--flag") == null && app.args == "--flag", "app args accepted");
        Check(UpdateUi.ApplyText(cfg, app, "MONITOR", "45s") == null && app.silentWindowMs == 45000, "45s accepted");
        Check(UpdateUi.ApplyText(cfg, app, "MONITOR", "bad") != null, "bad duration rejected");
        Check(UpdateUi.ApplyText(cfg, app, "TITLE", "主窗口") == null && app.windowTitle == "主窗口", "title accepted");
        Check(UpdateUi.ApplyText(cfg, app, "TITLE", "") == null && app.windowTitle == "", "empty title clears it");
        Check(UpdateUi.ApplyText(cfg, app, "LAUNCHER", "autohotkey") != null, "app launcher edit rejected");
        Check(UpdateUi.ApplyText(cfg, scr, "TARGET", exeA) != null, "script cannot point at an .exe");
        Check(UpdateUi.ApplyText(cfg, scr, "ARGS", "x") != null, "script host args are read-only");
        Check(UpdateUi.ApplyText(cfg, scr, "TITLE", "x") != null, "script has no title");
        Check(UpdateUi.ApplyText(cfg, scr, "MONITOR", "5s") != null, "script has no monitor");

        // script target edit re-resolves when the launcher is automatic
        var autoScript = Script("ProbeAuto", ahk);
        autoScript.launcher = "";
        autoScript.hostExe = "";
        autoScript.hostArgs = "";
        cfg.items.Add(autoScript);
        Check(UpdateUi.ApplyText(cfg, autoScript, "TARGET", ps1) == null && autoScript.launcher == "powershell"
            && autoScript.hostExe.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase),
            "script target edit re-resolves the launcher");
        cfg.items.Remove(autoScript);

        // ---- choice edits ----
        Check(UpdateUi.ApplyChoice(cfg, app, "ON", "否") == null && !app.enabled, "enabled -> false");
        Check(UpdateUi.ApplyChoice(cfg, app, "ON", "是") == null && app.enabled, "enabled -> true");
        Check(UpdateUi.ApplyChoice(cfg, scr, "LAUNCHER", "powershell") == null && scr.launcher == "powershell"
            && scr.hostExe.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase)
            && scr.processName == "powershell", "launcher choice rewrites host / proc");
        Check(UpdateUi.ApplyChoice(cfg, scr, "LAUNCHER", "autohotkey") == null && scr.processName == "AutoHotkey64",
            "launcher choice can go back");
        Check(UpdateUi.ApplyChoice(cfg, app, "LAUNCHER", "powershell") != null, "app cannot apply a launcher choice");

        // ---- key navigation ----
        var items = UpdateUi.BuildItems(cfg, null);
        var cur = new UpdateUi.Cursor();
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.DownArrow);
        Check(cur.Item == 1, "Down selects the second item");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.DownArrow);
        Check(cur.Item == 0, "Down wraps to the first item");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(cur.Level == UpdateUi.LevelForm, "Enter opens the form");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.DownArrow);
        Check(cur.Field == 1, "Down moves to the next field");

        // read-only field
        cur.Field = FieldIndex(UpdateUi.Fields(items[cur.Item]), "PROC");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(cur.Status.IndexOf("只读") >= 0, "Enter on a read-only field explains itself");

        // enabled option list
        cur.Field = FieldIndex(UpdateUi.Fields(items[cur.Item]), "ON");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(cur.OptionOpen, "Enter opens the enabled option list");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.DownArrow);
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(!items[cur.Item].enabled, "Enter applies 否");
        Check(cur.Status.StartsWith("已保存"), "status reports the save");

        // launcher option list on the script item
        cur.Item = 1;
        cur.Level = UpdateUi.LevelForm;
        cur.Field = FieldIndex(UpdateUi.Fields(items[1]), "LAUNCHER");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(cur.OptionOpen, "Enter opens the launcher option list");
        int psSel = -1;
        for (int i = 0; i < UpdateUi.Choices(cfg, items[1], "LAUNCHER").Count; i++)
            if (UpdateUi.Choices(cfg, items[1], "LAUNCHER")[i] == "powershell") psSel = i;
        while (cur.OptionSel != psSel) UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.DownArrow);
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Enter);
        Check(items[1].launcher == "powershell", "launcher option list applies the choice");
        Check(cur.Status.StartsWith("已保存"), "launcher choice reports the save");

        // ---- Esc always exits the editor (no step-back to the item list) ----
        cur.Level = UpdateUi.LevelForm;
        Check(UpdateUi.Back(cur), "Esc from the form exits the editor");
        cur.Level = UpdateUi.LevelList;
        Check(UpdateUi.Back(cur), "Esc from the list exits the editor");

        // ---- Space: clear-and-edit / open the choice list ----
        cur.Level = UpdateUi.LevelForm;
        cur.Item = 0;                        // the app item
        cur.Field = FieldIndex(UpdateUi.Fields(items[0]), "ON");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Spacebar);
        Check(cur.OptionOpen, "Space opens the option list on a choice field");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Escape);
        Check(!cur.OptionOpen, "Esc closes the option list without changing it");
        cur.Field = FieldIndex(UpdateUi.Fields(items[0]), "TITLE");
        UpdateUi.ApplyKey(cfg, items, cur, ConsoleKey.Spacebar);
        Check(!cur.OptionOpen, "Space on a text field is left to the line editor");
        Check(UpdateUi.EditInitial(app, "TITLE", false) == "", "placeholder title edits as empty");
        Check(UpdateUi.EditInitial(app, "NAME", false) == app.name, "Enter starts from the current value");
        Check(UpdateUi.EditInitial(app, "NAME", true) == "", "Space starts from an empty buffer");

        // ---- line editor ----
        var st = new UpdateUi.EditState();
        UpdateUi.Feed(st, Ch('a'));
        UpdateUi.Feed(st, Ch('b'));
        UpdateUi.Feed(st, Ch('c'));
        Check(st.Buffer == "abc" && st.Caret == 3, "typing appends");
        UpdateUi.Feed(st, K(ConsoleKey.LeftArrow));
        Check(st.Caret == 2, "Left moves the caret");
        UpdateUi.Feed(st, K(ConsoleKey.Backspace));
        Check(st.Buffer == "ac" && st.Caret == 1, "Backspace deletes before the caret");
        UpdateUi.Feed(st, K(ConsoleKey.Delete));
        Check(st.Buffer == "a", "Delete removes at the caret");
        UpdateUi.Feed(st, K(ConsoleKey.Home));
        UpdateUi.Feed(st, Ch('x'));
        Check(st.Buffer == "xa" && st.Caret == 1, "Home + insert");
        UpdateUi.Feed(st, K(ConsoleKey.End));
        Check(st.Caret == 2, "End jumps to the end");
        UpdateUi.Feed(st, new ConsoleKeyInfo('\u0003', ConsoleKey.A, false, false, false));
        Check(st.Buffer == "xa", "control characters are ignored");
        UpdateUi.Feed(st, K(ConsoleKey.Enter));
        Check(st.Done && !st.Cancelled, "Enter finishes");
        var st2 = new UpdateUi.EditState();
        UpdateUi.Feed(st2, K(ConsoleKey.Escape));
        Check(st2.Cancelled, "Esc cancels");

        // ---- relative monitor watch: the clock starts at the first window ----
        Check(Core.MonitorMs(new Item()) == 30000, "unset monitor defaults to 30s");
        var app15 = App("Probe15", exeA);
        app15.silentWindowMs = 15000;
        Check(Core.MonitorMs(app15) == 15000, "explicit monitor kept");

        var w = new Watch { item = app15, startedAt = 0, monitorMs = Core.MonitorMs(app15) };
        Check(w.Step(0, false, Core.WaitFirstWindowMs) == WatchPhase.Waiting && !w.done, "no window yet -> waiting");
        Check(w.Step(7900, false, Core.WaitFirstWindowMs) == WatchPhase.Waiting, "still waiting at 7.9s");
        Check(w.Step(8000, true, Core.WaitFirstWindowMs) == WatchPhase.Started && w.firstSeen == 8000,
            "first window at 8s starts the clock");
        Check(w.Step(17000, true, Core.WaitFirstWindowMs) == WatchPhase.Watching && !w.done,
            "9s after the first window still watching (absolute timing would have ended at 15s)");
        Check(w.Step(22999, true, Core.WaitFirstWindowMs) == WatchPhase.Watching, "watch runs to first window + 15s");
        Check(w.Step(23000, true, Core.WaitFirstWindowMs) == WatchPhase.Finished && w.done,
            "done 15s after the first window");
        Check(w.Step(30000, true, Core.WaitFirstWindowMs) == WatchPhase.Done, "a finished watch stays done");

        var late = new Watch { item = app15, startedAt = 5000, monitorMs = 15000 };
        Check(late.Step(184999, false, Core.WaitFirstWindowMs) == WatchPhase.Waiting, "wait cap counts from the item launch");
        Check(late.Step(185000, false, Core.WaitFirstWindowMs) == WatchPhase.Timeout && late.done,
            "no window by launch + 180s -> timeout");
        Check(late.waitedMs == 180000, "timed-out watch reports the wait");

        var appDefault = App("ProbeDef", exeA);
        var wd = new Watch { item = appDefault, startedAt = 0, monitorMs = Core.MonitorMs(appDefault) };
        Check(wd.Step(100, true, Core.WaitFirstWindowMs) == WatchPhase.Started, "default watch starts on the first window");
        Check(wd.Step(30100, true, Core.WaitFirstWindowMs) == WatchPhase.Finished, "default monitor is 30s after the first window");

        // ---- hook attribution: only input that belongs to the app releases it ----
        var wpids = new HashSet<uint> { 500 };
        var ilog = new InputLog();
        int tick = 10000;
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 100, RootPid = 500 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == "click",
            "a click on the app's window = manual wake");
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 50, RootPid = 777 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == "click",
            "a click on another app does not mask the app click");

        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.KeyDown, Tick = tick - 100, ForegroundPid = 500 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == "keys",
            "typing into the app = manual wake");
        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.KeyDown, Tick = tick - 100, ForegroundPid = 777 });
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 100, RootPid = 777 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == null,
            "typing/clicking elsewhere does not release the item");

        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 3000, RootPid = 500 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == null, "old app clicks expire");

        // tray/taskbar/Start-menu clicks never reach the app: they count only when
        // one of our hidden windows comes back right after them
        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 200, OnTaskbar = true });
        Check(Core.ManualWakeReason(ilog, wpids, tick, false, false) == null,
            "a shell click alone does not release an item");
        Check(Core.ManualWakeReason(ilog, wpids, tick, true, false) == "tray/taskbar",
            "shell click + our hidden window back = manual wake");
        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.MouseDown, Tick = tick - 2000, OnTaskbar = true });
        Check(Core.ManualWakeReason(ilog, wpids, tick, true, false) == null, "stale shell clicks do not count");

        // a hidden window coming back as the foreground window right after input
        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.KeyDown, Tick = tick - 300, ForegroundPid = 777 });
        Check(Core.ManualWakeReason(ilog, wpids, tick, true, true) == "activated",
            "foreground activation right after input = manual wake");
        Check(Core.ManualWakeReason(ilog, wpids, tick, true, false) == null,
            "activation needs the window in the foreground");
        ilog = new InputLog();
        Check(Core.ManualWakeReason(ilog, wpids, tick, true, true) == null,
            "foreground activation without input is not manual");

        // input log aging
        ilog = new InputLog();
        ilog.Record(new InputEvent { Kind = InputEvent.KeyDown, Tick = tick - 5000, ForegroundPid = 500 });
        ilog.Record(new InputEvent { Kind = InputEvent.KeyDown, Tick = tick - 100, ForegroundPid = 777 });
        Check(ilog.Count == 2, "the input log keeps events");
        ilog.Trim(tick, 1000);
        Check(ilog.Count == 1, "the input log trims stale events");

        // foreground matching
        Check(Core.IsForegroundItem((IntPtr)101, (IntPtr)101, 0, wpids), "same hwnd is foreground");
        Check(Core.IsForegroundItem((IntPtr)101, (IntPtr)202, 500, wpids), "same pid is foreground");
        Check(!Core.IsForegroundItem((IntPtr)101, (IntPtr)202, 777, wpids), "another pid is not foreground");

        // hidden-window restore detection
        var wr = new Watch { item = appDefault, startedAt = 0, monitorMs = 30000 };
        wr.NoteHidden(new List<IntPtr> { (IntPtr)101 });
        bool wvis = false;
        Func<IntPtr, bool> wvisfn = delegate(IntPtr h) { return h == (IntPtr)101 && wvis; };
        Check(wr.FindRestoredHiddenWindow(wvisfn) == IntPtr.Zero && wr.hidden[(IntPtr)101],
            "an invisible tracked window is marked seen-hidden, not restored");
        wvis = true;
        Check(wr.FindRestoredHiddenWindow(wvisfn) == (IntPtr)101, "a tracked window visible again = restored");
        wr.ReArm((IntPtr)101);
        Check(!wr.hidden[(IntPtr)101], "re-arm lets an app re-show be hidden again");
        var wother = new Watch { item = appDefault, startedAt = 0, monitorMs = 30000 };
        wother.NoteHidden(new List<IntPtr> { (IntPtr)303 });
        Check(wother.FindRestoredHiddenWindow(delegate(IntPtr h) { return h == (IntPtr)404; }) == IntPtr.Zero,
            "a different (new) window is not a restore");

        var watches = Core.BuildWatches(cfg.items, 1000);
        Check(watches.Count == 1 && ReferenceEquals(watches[0].item, app) && watches[0].startedAt == 1000
            && watches[0].monitorMs == Core.MonitorMs(app),
            "watches: one per app item, launch time + monitor taken from the item");
        var mixed = new List<Item> { app15, scr, new Item { name = "NoProc", exe = "" } };
        Check(Core.BuildWatches(mixed, 0).Count == 1, "watches: scripts and items without a process are skipped");

        // ---- guided add wizard (pure step machine) ----
        var wcfg = new Config();
        wcfg.items.Add(App("ProbeA", exeA));
        var w1 = Wizard.Reset();
        Check(Wizard.Question(w1).Contains("路径") && Wizard.Default(wcfg, w1) == "",
            "wizard starts by asking for the target");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.step == Wizard.S_TARGET && w1.error.Length > 0, "empty target is rejected");
        Wizard.Submit(wcfg, w1, Path.Combine(Dir, "missing.exe"));
        Check(w1.step == Wizard.S_TARGET && w1.error.Contains("不存在"), "missing target is rejected");
        Wizard.Submit(wcfg, w1, exeB);
        Check(w1.step == Wizard.S_NAME && !w1.isScript && w1.item.exe == Path.GetFullPath(exeB),
            "app target moves to the name step");
        Check(Wizard.Default(wcfg, w1) == "probeB", "name default = exe file name");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.item.name == "probeB" && !w1.overwrite && w1.step == Wizard.S_ARGS,
            "empty name accepts the default");
        Wizard.Submit(wcfg, w1, "--background");
        Check(w1.item.args == "--background" && w1.step == Wizard.S_TITLE, "args are captured");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.item.windowTitle == "" && w1.step == Wizard.S_MONITOR, "empty title = all windows");
        Check(Wizard.Default(wcfg, w1) == "30s", "monitor default = 30s");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.item.silentWindowMs == 0 && w1.step == Wizard.S_ENABLED, "empty monitor keeps the 30s default");
        Wizard.Submit(wcfg, w1, "否");
        Check(!w1.item.enabled && w1.step == Wizard.S_CONFIRM && wcfg.items.Count == 1,
            "nothing is saved before the confirm step");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.savedCount == 1 && w1.step == Wizard.S_MORE && wcfg.items.Count == 2
            && wcfg.items[1].name == "probeB" && wcfg.items[1].args == "--background" && !wcfg.items[1].enabled,
            "Enter on the confirm step saves the item");
        Wizard.Submit(wcfg, w1, "");
        Check(w1.done, "Enter at the more step ends the wizard");

        // custom monitor + bad answers
        var w2 = Wizard.Reset();
        Wizard.Submit(wcfg, w2, exeB);
        Wizard.Submit(wcfg, w2, "ProbeC2");
        Wizard.Submit(wcfg, w2, "");
        Wizard.Submit(wcfg, w2, "");
        Wizard.Submit(wcfg, w2, "45s");
        Check(w2.item.silentWindowMs == 45000 && w2.step == Wizard.S_ENABLED, "custom monitor accepted");
        Wizard.Submit(wcfg, w2, "bad");
        Check(w2.step == Wizard.S_ENABLED && w2.error.Length > 0, "bad enabled answer rejected");
        Wizard.Submit(wcfg, w2, "n");
        Check(!w2.item.enabled && w2.step == Wizard.S_CONFIRM, "n disables the item");

        // script flow: launcher default from the extension
        var w3 = Wizard.Reset();
        Wizard.Submit(wcfg, w3, ahk);
        Check(w3.step == Wizard.S_LAUNCHER && w3.isScript, "script target asks for a launcher");
        Check(Wizard.Default(wcfg, w3) == "autohotkey", "launcher default comes from the extension");
        Wizard.Submit(wcfg, w3, "");
        Check(w3.item.launcher == "autohotkey" && w3.item.hostExe == AHK && w3.step == Wizard.S_NAME,
            "launcher default resolves the host + args");
        Wizard.Submit(wcfg, w3, "");
        Check(w3.item.name == "probe" && w3.step == Wizard.S_ENABLED, "script skips args/title/monitor");
        Wizard.Submit(wcfg, w3, "");
        Wizard.Submit(wcfg, w3, "");
        Check(w3.savedCount == 1 && w3.step == Wizard.S_MORE && wcfg.items.Count == 3
            && wcfg.items[2].script && wcfg.items[2].hostArgs == "{script}",
            "script item saved with the host template");

        // same name = replace, not duplicate
        var w4 = Wizard.Reset();
        Wizard.Submit(wcfg, w4, exeA);
        Wizard.Submit(wcfg, w4, "");
        Check(w4.overwrite, "existing name is flagged for overwrite");
        Wizard.Submit(wcfg, w4, "--new");
        Wizard.Submit(wcfg, w4, "");
        Wizard.Submit(wcfg, w4, "");
        Wizard.Submit(wcfg, w4, "y");
        Wizard.Submit(wcfg, w4, "");
        Check(w4.savedCount == 1 && wcfg.items.Count == 3 && wcfg.items[0].args == "--new",
            "confirm replaces the same-name item instead of duplicating it");
        Wizard.Submit(wcfg, w4, "y");
        Check(w4.step == Wizard.S_TARGET && w4.item.exe == "" && w4.savedCount == 1,
            "y at the more step restarts a fresh item");

        // unknown script extension
        var w5 = Wizard.Reset();
        Wizard.Submit(wcfg, w5, Path.Combine(Dir, "probe.xyz"));
        Check(w5.step == Wizard.S_TARGET && w5.error.Contains("launchers learn"),
            "unknown script extension points at sm launchers learn");

        var wf = Wizard.BuildFrame(wcfg, Wizard.Reset(), "");
        string wfText = string.Join("\n", wf.Lines.ToArray());
        Check(wfText.Contains("引导式添加") && wfText.Contains("路径"), "wizard frame shows the title and the first question");
        Check(wf.Width >= 60, "wizard frame has a stable width");

        // ---- wizard console loop driven by scripted keys (no terminal needed) ----
        var qcfg = new Config();
        var keys = new Queue<ConsoleKeyInfo>();
        foreach (var ch in @"C:\Windows\System32\notepad.exe") keys.Enqueue(Ch(ch));
        for (int i = 0; i < 8; i++) keys.Enqueue(K(ConsoleKey.Enter));
        int frames = 0;
        var qst = Wizard.Drive(qcfg, delegate { return keys.Dequeue(); }, delegate(UpdateUi.Frame f) { frames++; });
        Check(qst.done && !qst.cancelled && qcfg.items.Count == 1 && qcfg.items[0].name == "notepad"
            && qcfg.items[0].exe.EndsWith(@"\notepad.exe", StringComparison.OrdinalIgnoreCase),
            "scripted wizard run adds notepad and finishes");
        Check(keys.Count == 0, "the Enter at the more prompt ends the loop (no keys left over)");
        Check(frames > 8, "the wizard draws one frame per key");

        var ecfg = new Config();
        var ekeys = new Queue<ConsoleKeyInfo>();
        ekeys.Enqueue(K(ConsoleKey.Escape));
        var est = Wizard.Drive(ecfg, delegate { return ekeys.Dequeue(); }, delegate(UpdateUi.Frame f) { });
        Check(est.cancelled && ecfg.items.Count == 0, "Esc ends the wizard without writing");

        // ---- `sm update <name>` fuzzy lookup ----
        Check(Core.MatchItems(cfg, "ProbeC").Count == 1, "match by item name");
        Check(Core.MatchItems(cfg, "probeA").Count == 1, "match falls back to the process name");
        Check(Core.MatchItems(cfg, "probeA.exe").Count == 1, "match falls back to the exe file name");
        Check(Core.MatchItems(cfg, "nope").Count == 0, "unknown key matches nothing");
        var dup = new Config();
        dup.items.Add(App("First", exeA));
        dup.items.Add(App("Second", exeA));
        Check(Core.MatchItems(dup, "probeA").Count == 2, "ambiguous process name returns every match");

        // ---- persistence ----
        cfg.items[1].launcher = "autohotkey";
        cfg.items[1].hostExe = AHK;
        cfg.items[1].hostArgs = "{script}";
        cfg.items[1].processName = "AutoHotkey64";
        Core.Save(cfg);
        var loaded = Core.Load();
        Check(loaded.items.Count == 2, "both items survive save/load");
        Check(loaded.items[0].args == "--flag", "app args survive save/load");
        Check(loaded.items[1].script && loaded.items[1].launcher == "autohotkey", "script fields survive save/load");
        Check(loaded.extLaunchers.Count == 1 && loaded.extLaunchers[0].id == "luajit", "learned launchers survive save/load");

        // ---- frames / width policy ----
        var listFrame = UpdateUi.BuildListFrame(cfg, UpdateUi.BuildItems(cfg, null), 0, "");
        string listText = string.Join("\n", listFrame.Lines.ToArray());
        Check(listText.Contains("名称") && listText.Contains("类型"), "list frame has name + kind headers");
        Check(UpdateUi.SummaryLine(UpdateUi.BuildItems(cfg, null)).Contains("应用 1 · 脚本 1"), "summary counts apps + scripts");
        var formApp = UpdateUi.BuildFormFrame(cfg, cfg.items[0], 1, "");
        Check(string.Join("\n", formApp.Lines.ToArray()).Contains("应用地址"), "app form has the target field");
        var formScr = UpdateUi.BuildFormFrame(cfg, cfg.items[1], 1, "");
        string scrText = string.Join("\n", formScr.Lines.ToArray());
        Check(scrText.Contains("脚本地址") && scrText.Contains("启动器") && scrText.Contains("宿主"),
            "script form has target / launcher / host");
        Check(UpdateUi.RenderWidth(listFrame, 0, 200) == Math.Max(listFrame.Width, 46), "first frame uses its own width");
        Check(UpdateUi.RenderWidth(formApp, listFrame.Width + 10, 200) >= listFrame.Width + 10,
            "narrow frame keeps the previous width (tail cleared)");

        Console.WriteLine();
        if (fails == 0) Console.WriteLine(total + "/" + total + "  ALL PASS");
        else Console.WriteLine((total - fails) + "/" + total + "  PASS, " + fails + " FAIL");
        return fails == 0 ? 0 : 1;
    }
}
