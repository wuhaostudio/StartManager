using System;
using System.Collections.Generic;
using System.IO;
using StartManager.Shared;

// Guided add flow: `sm` (no arguments) or `sm add` (no path) walks the user
// through one startup item, asking one question at a time. Every question shows
// its default between parentheses and Enter accepts it, so a plain Enter path
// works for everything except the target itself.
//
// Esc leaves the wizard at any point (nothing is written until the confirm
// step). Space in the update editor clears a field; here the line editor is a
// plain "type / Backspace / Enter" input because every answer is short.
//
// Split for testability: Step state machine (Submit / Question / Default /
// BuildFrame) is console-free; only Run() touches the terminal.
namespace StartManager.Cli
{
    static class Wizard
    {
        public const int S_TARGET = 0;
        public const int S_LAUNCHER = 1;
        public const int S_NAME = 2;
        public const int S_ARGS = 3;
        public const int S_TITLE = 4;
        public const int S_MONITOR = 5;
        public const int S_ENABLED = 6;
        public const int S_CONFIRM = 7;
        public const int S_MORE = 8;
        public const int S_DONE = 9;

        public class State
        {
            public int step = S_TARGET;
            public Item item = new Item();
            public bool isScript;
            public bool overwrite;          // the name already exists; save replaces it
            public bool done;               // wizard finished normally
            public bool cancelled;          // Esc
            public int savedCount;
            public string lastSaved = "";   // summary of the item just written
            public string error = "";
            public int promptLine;          // frame line of the input (set by BuildFrame)
        }

        public static State Reset()
        {
            return new State();
        }

        // start over for "add another": keep savedCount, drop the item
        public static void Restart(State st)
        {
            st.step = S_TARGET;
            st.item = new Item();
            st.isScript = false;
            st.overwrite = false;
            st.error = "";
            st.lastSaved = "";
        }

        public static string MonitorLabel(int ms)
        {
            int t = ms > 0 ? ms : Core.DefMonitorMs;
            return (t % 1000 == 0) ? (t / 1000) + "s" : t + "ms";
        }

        // ---------- questions / defaults (pure) ----------
        public static string Question(State st)
        {
            switch (st.step)
            {
                case S_TARGET: return "应用 .exe 或脚本的完整路径";
                case S_LAUNCHER: return "脚本启动器（编号或 id）";
                case S_NAME: return "条目名称";
                case S_ARGS: return "启动参数（可留空）";
                case S_TITLE: return "窗口标题过滤（可留空 = 全部窗口）";
                case S_MONITOR: return "监控时长（相对：首个窗口出现后）";
                case S_ENABLED: return "是否启用（是/否）";
                case S_CONFIRM: return "回车保存到 config.json";
                case S_MORE: return "继续添加下一个？(y/N)";
                default: return "";
            }
        }

        // the default a plain Enter accepts; "" = there is no default
        public static string Default(Config cfg, State st)
        {
            switch (st.step)
            {
                case S_TARGET: return "";
                case S_LAUNCHER:
                    {
                        var auto = Launchers.ResolveFor(st.item.exe, null, cfg.extLaunchers);
                        return auto != null && !string.IsNullOrEmpty(auto.Id) ? auto.Id : "";
                    }
                case S_NAME:
                    return Path.GetFileNameWithoutExtension(st.item.exe);
                case S_ARGS: return "";
                case S_TITLE: return "";
                case S_MONITOR: return MonitorLabel(Core.DefMonitorMs);
                case S_ENABLED: return "是";
                case S_CONFIRM: return "";
                case S_MORE: return "N";
                default: return "";
            }
        }

        public static string Hint(State st)
        {
            switch (st.step)
            {
                case S_TARGET:
                    return "Enter 下一步    Esc 退出    提示：可直接粘贴路径，或把文件拖进终端";
                case S_CONFIRM:
                    return "Enter 保存    Esc 取消（不写入）";
                case S_MORE:
                    return "Enter 结束（默认 N）    y 再添加一个    Esc 退出";
                default:
                    return "Enter 下一步（直接回车 = 默认值）    Esc 退出";
            }
        }

        // the prompt line prefix shared by BuildFrame and the caret placement
        public static string PromptText(Config cfg, State st)
        {
            string label = Question(st);
            if (st.step == S_DONE) return "";
            string def = Default(cfg, st);
            if (def.Length > 0) label += "（默认 " + def + "）";
            return "  " + label + "  ";
        }

        // ---------- step machine (pure apart from the final save) ----------
        public static void Submit(Config cfg, State st, string input)
        {
            st.error = "";
            string raw = input == null ? "" : input;
            string v = raw.Trim();

            switch (st.step)
            {
                case S_TARGET:
                    {
                        if (v.Length == 0) { st.error = "路径不能为空（Esc 退出）"; return; }
                        v = v.Trim('"');
                        if (!File.Exists(v)) { st.error = "文件不存在：" + v; return; }
                        string full = Path.GetFullPath(v);
                        bool isExe = full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                        if (!isExe && Launchers.ResolveFor(full, null, cfg.extLaunchers) == null && !Program.IsScriptExt(full))
                        {
                            st.error = "不支持的脚本类型 " + Path.GetExtension(full)
                                + "，先 sm launchers learn " + Path.GetExtension(full) + " <id> \"<宿主exe>\"";
                            return;
                        }
                        st.item = new Item { exe = full, enabled = true };
                        st.isScript = !isExe;
                        if (st.isScript)
                        {
                            st.item.script = true;
                            st.item.silentWindowMs = 0;
                            st.item.windowTitle = "";
                            st.item.args = "";
                            st.step = S_LAUNCHER;
                        }
                        else
                        {
                            st.item.processName = Path.GetFileNameWithoutExtension(full);
                            st.step = S_NAME;
                        }
                        return;
                    }

                case S_LAUNCHER:
                    {
                        var ids = Launchers.Ids(cfg.extLaunchers);
                        string pick = v;
                        if (pick.Length == 0)
                        {
                            var auto = Launchers.ResolveFor(st.item.exe, null, cfg.extLaunchers);
                            if (auto == null || string.IsNullOrEmpty(auto.Id))
                            {
                                st.error = "这个后缀没有默认启动器，请输入编号或 id";
                                return;
                            }
                            pick = auto.Id;
                        }
                        else
                        {
                            int n;
                            if (int.TryParse(pick, out n) && n >= 1 && n <= ids.Count) pick = ids[n - 1];
                        }
                        var r = Launchers.ResolveFor(st.item.exe, pick, cfg.extLaunchers);
                        if (r == null) { st.error = "没有这个启动器：" + pick; return; }
                        st.item.launcher = r.Id;
                        st.item.hostExe = r.Host;
                        st.item.hostArgs = r.ArgsTemplate;
                        st.item.processName = r.Proc;
                        st.step = S_NAME;
                        return;
                    }

                case S_NAME:
                    {
                        if (v.Length == 0) v = Path.GetFileNameWithoutExtension(st.item.exe);
                        if (v.Length == 0) { st.error = "名称不能为空"; return; }
                        st.item.name = v;
                        st.overwrite = Core.FindItem(cfg, v) != null;
                        st.step = st.isScript ? S_ENABLED : S_ARGS;
                        return;
                    }

                case S_ARGS:
                    st.item.args = raw;
                    st.step = S_TITLE;
                    return;

                case S_TITLE:
                    st.item.windowTitle = v;
                    st.step = S_MONITOR;
                    return;

                case S_MONITOR:
                    {
                        if (v.Length == 0) { st.item.silentWindowMs = 0; st.step = S_ENABLED; return; }
                        int ms;
                        if (!UpdateUi.TryParseMs(v, out ms)) { st.error = "时长格式不对，示例：30s / 30 / 5000ms / 0"; return; }
                        st.item.silentWindowMs = ms;
                        st.step = S_ENABLED;
                        return;
                    }

                case S_ENABLED:
                    {
                        if (v.Length == 0) { st.item.enabled = true; st.step = S_CONFIRM; return; }
                        string lv = v.ToLowerInvariant();
                        if (lv == "y" || lv == "yes" || lv == "是" || lv == "1" || lv == "t" || lv == "true")
                        { st.item.enabled = true; st.step = S_CONFIRM; return; }
                        if (lv == "n" || lv == "no" || lv == "否" || lv == "0" || lv == "f" || lv == "false")
                        { st.item.enabled = false; st.step = S_CONFIRM; return; }
                        st.error = "请输入 是 / 否（直接回车 = 是）";
                        return;
                    }

                case S_CONFIRM:
                    Save(cfg, st);
                    st.step = S_MORE;
                    return;

                case S_MORE:
                    {
                        if (v.Length == 0) { st.done = true; return; }
                        string lv = v.ToLowerInvariant();
                        if (lv == "n" || lv == "no" || lv == "否" || lv == "0") { st.done = true; return; }
                        if (lv == "y" || lv == "yes" || lv == "是" || lv == "1") { Restart(st); return; }
                        st.error = "输入 y 再添加一个，或直接回车结束";
                        return;
                    }
            }
        }

        static void Save(Config cfg, State st)
        {
            int idx = -1;
            for (int i = 0; i < cfg.items.Count; i++)
                if (cfg.items[i] != null && string.Equals(cfg.items[i].name, st.item.name, StringComparison.OrdinalIgnoreCase))
                { idx = i; break; }

            bool replaced = idx >= 0;
            if (replaced) cfg.items[idx] = st.item; else cfg.items.Add(st.item);
            Core.Save(cfg);

            string detail = st.item.script
                ? "script via " + st.item.launcher + " -> " + st.item.exe
                : st.item.exe + (st.item.args == "" ? "" : " " + st.item.args);
            Core.Log("cli wizard " + (replaced ? "updated" : "added") + " '" + st.item.name + "' " + detail);

            st.savedCount++;
            st.lastSaved = st.item.name + "  →  " + st.item.exe
                + (st.item.script ? "（脚本，只启动）" : "（" + MonitorLabel(st.item.silentWindowMs) + " 后停止监控）");
            st.overwrite = false;
        }

        // ---------- frame (no console I/O) ----------
        public static List<string> Summary(Config cfg, State st)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(st.item.exe))
                lines.Add("目标：" + st.item.exe + (st.isScript ? "  （脚本）" : "  （应用）"));
            if (st.isScript && !string.IsNullOrEmpty(st.item.launcher))
                lines.Add("启动器：" + st.item.launcher + "  →  " + st.item.hostExe);
            if (st.step > S_NAME && !string.IsNullOrEmpty(st.item.name))
                lines.Add("名称：" + st.item.name + (st.overwrite ? "  （已存在，保存将覆盖）" : ""));
            if (!st.isScript && st.step > S_ARGS)
                lines.Add("启动参数：" + (string.IsNullOrEmpty(st.item.args) ? "(无)" : st.item.args));
            if (!st.isScript && st.step > S_TITLE)
                lines.Add("窗口标题：" + (string.IsNullOrEmpty(st.item.windowTitle) ? "(全部窗口)" : st.item.windowTitle));
            if (!st.isScript && st.step > S_MONITOR)
                lines.Add("监控时长：" + MonitorLabel(st.item.silentWindowMs) + "（相对：首个窗口出现后起算）");
            if (st.step > S_ENABLED)
                lines.Add("启用：" + (st.item.enabled ? "是" : "否"));
            return lines;
        }

        public static UpdateUi.Frame BuildFrame(Config cfg, State st, string buffer)
        {
            var f = new UpdateUi.Frame();
            f.Add(" sm · 引导式添加 ", ConsoleColor.White, ConsoleColor.DarkBlue, true);
            f.Add(" config: " + Core.CfgPath, ConsoleColor.DarkGray);
            f.Add("", null);

            foreach (var line in Summary(cfg, st)) f.Add("  " + line, ConsoleColor.DarkGray);

            if (st.savedCount > 0 && st.step == S_MORE)
            {
                f.Add("", null);
                f.Add("  已保存：" + st.lastSaved, ConsoleColor.Green);
            }

            f.Add("", null);
            if (st.step != S_DONE)
            {
                st.promptLine = f.Lines.Count;
                f.Add(PromptText(cfg, st) + buffer, ConsoleColor.White);
                f.Add("  " + Hint(st), ConsoleColor.DarkGray);
            }

            if (st.step == S_LAUNCHER)
            {
                var ids = Launchers.Ids(cfg.extLaunchers);
                string list = "  可选：";
                for (int i = 0; i < ids.Count; i++) list += (i + 1) + ") " + ids[i] + "   ";
                f.Add(list, ConsoleColor.DarkGray);
            }
            if (st.error.Length > 0) f.Add("  " + st.error, ConsoleColor.Yellow);

            int w = 60;
            foreach (var l in f.Lines)
            {
                int dw = Style.DispWidth(l);
                if (dw > w) w = dw;
            }
            f.Width = w;
            return f;
        }

        // ---------- console half ----------
        static bool Interactive()
        {
            try { return !Console.IsInputRedirected && !Console.IsOutputRedirected; }
            catch { return false; }
        }

        static void SetCaret(Config cfg, State st, UpdateUi.EditState edit)
        {
            try
            {
                Console.CursorVisible = true;
                string prefix = PromptText(cfg, st);
                int caret = Math.Min(edit.Caret, edit.Buffer.Length);
                int col = Style.DispWidth(prefix + edit.Buffer.Substring(0, caret));
                int max = Math.Max(0, Console.WindowWidth - 1);
                Console.SetCursorPosition(Math.Min(col, max), Math.Max(0, st.promptLine));
            }
            catch { }
        }

        // The console loop without the terminal: one key at a time from readKey,
        // one frame per iteration to draw. Tests drive this with a scripted key
        // queue; Run() wires it to Console.ReadKey / UpdateUi.Draw.
        public static State Drive(Config cfg, Func<ConsoleKeyInfo> readKey, Action<UpdateUi.Frame> draw)
        {
            return Drive(cfg, readKey, draw, null);
        }

        public static State Drive(Config cfg, Func<ConsoleKeyInfo> readKey, Action<UpdateUi.Frame> draw,
            Action<State, UpdateUi.EditState> afterDraw)
        {
            var st = new State();
            var edit = new UpdateUi.EditState();
            while (true)
            {
                draw(BuildFrame(cfg, st, edit.Buffer));
                if (afterDraw != null) afterDraw(st, edit);

                ConsoleKeyInfo k = readKey();
                UpdateUi.Feed(edit, k);
                if (edit.Cancelled) { st.cancelled = true; break; }
                if (edit.Done)
                {
                    string value = edit.Buffer;
                    edit = new UpdateUi.EditState();
                    Submit(cfg, st, value);
                    if (st.done) break;
                }
            }
            return st;
        }

        public static void Run(Config cfg)
        {
            if (!Interactive())
            {
                Style.Warn("引导式添加需要真实终端（输入/输出未重定向）。");
                Style.Dim("非交互式添加：sm add <exe|script> [--name n] [--args s] [--title t] [--time 15s] [--launcher L]");
                return;
            }

            var sc = new UpdateUi.Screen();
            State st;
            try
            {
                Console.CursorVisible = false;
                UpdateUi.ClearScreen();                           // drop the previous command's output first
                st = Drive(cfg,
                    delegate { return Console.ReadKey(true); },
                    delegate(UpdateUi.Frame f) { UpdateUi.Draw(f, sc); },
                    delegate(State s, UpdateUi.EditState e)
                    {
                        if (s.step != S_DONE) SetCaret(cfg, s, e);
                    });
            }
            finally
            {
                UpdateUi.ClearRegion(sc.Lines + 1);
                try { Console.CursorVisible = true; } catch { }
            }

            if (st.cancelled)
            {
                if (st.savedCount > 0) Style.Ok("已保存 " + st.savedCount + " 项；其余未写入。");
                else Style.Dim("已取消，没有写入配置。");
                return;
            }
            Style.Ok("完成：本次共添加/更新 " + st.savedCount + " 项；下次登录生效。");
            Style.Dim("查看配置：sm list    修改配置：sm update <名称>");
        }
    }
}
