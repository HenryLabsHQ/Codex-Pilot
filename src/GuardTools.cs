using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        // null = all groups. Empty string = only threads with no group.
        string groupFilter, groupTarget = "";
        bool editingTools, toolsReady;
        bool ToolsOpen { get { return N<Grid>("ToolOverlay").Visibility == Visibility.Visible; } }

        string GroupOf(string id)
        {
            ThreadConfig t;
            return id != null && cfg.threads.TryGetValue(id, out t) ? t.group ?? "" : "";
        }

        static bool SameGroup(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        bool MatchesGroup(string id)
        {
            return groupFilter == null || SameGroup(GroupOf(id), groupFilter);
        }

        void WireGuardTools()
        {
            N<RadioButton>("RecoveryMode").Checked += (s,e) => SetMode(true);
            N<RadioButton>("ContinuousMode").Checked += (s,e) => SetMode(false);
            N<ComboBox>("GroupFilter").SelectionChanged += (s,e) =>
            {
                if (editingTools) return;
                int i = N<ComboBox>("GroupFilter").SelectedIndex;
                if (i < 0) return;
                groupFilter = i == 0 ? null : i == 1 ? "" : cfg.groups[i-2];
                HideGuardNotice();
                RenderRows(true);
                var first = Filtered(false).FirstOrDefault();
                if (first != null && !MatchesGroup(current)) SelectThread(first.id);
                RenderGuardTools();
            };
            N<ComboBox>("GroupTarget").SelectionChanged += (s,e) =>
            {
                if (editingTools) return;
                int i = N<ComboBox>("GroupTarget").SelectedIndex;
                if (i < 0) return;
                groupTarget = i == 0 ? "" : cfg.groups[i-1];
                E("GroupNameEdit").Clear();
                RenderGroupPage();
            };
            E("GroupNameEdit").TextChanged += (s,e) => Show("GroupNameHint", E("GroupNameEdit").Text.Length == 0);
            Click("EditGroups", () => OpenTools(true));
            Click("CreateGroup", () => EditGroup(false));
            Click("RenameGroup", () => EditGroup(true));
            Click("RemoveGroup", RemoveGroup);
            Click("MoveCurrent", () => MoveToGroup(false));
            Click("MovePicked", () => MoveToGroup(true));
            Click("SelectGroup", SelectGroup);
            Click("ShowChecks", async () => { if (OpenTools(false)) await RunChecks(false); });
            Click("Recheck", async () => await RunChecks(false));
            Click("CloseTools", CloseTools);
            toolsReady = true;
            GroupMenu();
        }

        void SetMode(bool recovery)
        {
            if (editingTools || !toolsReady || cfg.recoveryOnly == recovery) return;
            if (!cfg.enabled && !starting && !sending && !installing && !preflighting && !stopFailed &&
                Change(c => c.recoveryOnly = recovery))
            {
                HideGuardNotice();
                lastInventory = 0;
                checkKey = null;
                foreach (var r in rows) { r.recoveryOnly = recovery; if (!recovery) r.nativeQuota = false; }
                Note(recovery ? T("仅异常守护已保存，不会自动发送续跑指令", "Recovery only saved. No automatic prompts.") :
                    T("持续守护已保存，按配置续跑", "Continuous mode saved. Uses your saved prompts."));
            }
            Status();
        }

        void RenderGuardTools()
        {
            if (!toolsReady) return;
            RenderPauseChecks();
            editingTools = true;
            var normal = N<RadioButton>("ContinuousMode");
            var recovery = N<RadioButton>("RecoveryMode");
            normal.Content = T("持续守护", "Continuous");
            recovery.Content = T("仅异常守护", "Recovery only");
            normal.IsChecked = !cfg.recoveryOnly;
            recovery.IsChecked = cfg.recoveryOnly;
            bool unlocked = !cfg.enabled && !starting && !stopFailed && !sending && !installing && !preflighting;
            recovery.IsEnabled = normal.IsEnabled = unlocked;
            normal.ToolTip = T("任务未完成时，按保存的指令续跑。", "Continue unfinished tasks using saved prompts.");
            recovery.ToolTip = T("仅尝试恢复连接中断和已恢复的额度暂停。只点原生「继续」，不自动发指令。",
                "Only recover connection failures and cleared quota pauses using native Continue. No automatic prompts.");
            var hint = L("ModeHint");
            hint.Text = groupFilter != null ? T("守护范围包含其他分组的勾选", "All selected threads across groups") :
                cfg.recoveryOnly ? (prefs.networkRecovery || cfg.forceContinue ? T("只用原生「继续」，不自动发指令", "Native Continue only · no new prompts") :
                T("仅观察，原生恢复已关闭", "Watch only · native recovery off")) :
                T("任务未完成时按指令续跑", "Continue unfinished tasks with saved prompts");
            hint.ToolTip = hint.Text + (unlocked ? "" : T("\n停止守护后可以切换模式。", "\nStop monitoring to change modes."));
            B("EditGroups").Content = T("分组", "Groups");
            B("EditGroups").IsEnabled = !starting && !installing && !preflighting && !sending;
            B("ShowChecks").IsEnabled = !starting && !preflighting && !installing;
            L("CheckLabel").Text = preflighting ? T("体检中…", "Checking…") :
                checkKey != CheckKey() ? T("守护体检", "Run checks") :
                checkFailures > 0 ? T("体检未通过", "Check failed") :
                checkWarnings > 0 ? T("体检 · ", "Checks · ") + checkWarnings + T(" 项提醒", " notes") : T("体检通过", "Checks passed");
            AutomationProperties.SetName(B("ShowChecks"), L("CheckLabel").Text);
            B("ShowChecks").ToolTip = T("只检查本机状态，不发送消息。启动守护时会自动再检查一次。",
                "Check locally without sending messages. Runs again before every start.");
            editingTools = false;
        }

        void GroupMenu()
        {
            editingTools = true;
            string all = T("全部分组", "All groups"), none = T("未分组", "Ungrouped");
            var filter = N<ComboBox>("GroupFilter");
            var target = N<ComboBox>("GroupTarget");
            filter.ItemsSource = new[] {all,none}.Concat(cfg.groups).ToArray();
            target.ItemsSource = new[] {none}.Concat(cfg.groups).ToArray();
            filter.SelectedIndex = groupFilter == null ? 0 : groupFilter == "" ? 1 : cfg.groups.FindIndex(g=>SameGroup(g,groupFilter))+2;
            target.SelectedIndex = groupTarget == "" ? 0 : cfg.groups.FindIndex(g=>SameGroup(g,groupTarget))+1;
            filter.ToolTip = T("筛选列表，不改变勾选范围", "Filter the list without changing monitored threads");
            AutomationProperties.SetName(filter, T("筛选分组","Filter groups"));
            AutomationProperties.SetName(target, T("目标分组","Destination group"));
            editingTools = false;
        }

        bool OpenTools(bool groups)
        {
            if (Modal || starting || preflighting || installing || closing) return false;
            Show("GroupsPage", groups);
            Show("HealthPage", !groups);
            Show("ForcePage", false);
            Show("ToolOverlay", true);
            AutomationProperties.SetName(B("CloseTools"), T("关闭", "Close"));
            L("ToolTitle").Text = groups ? T("对话分组", "Thread groups") : T("守护体检", "Monitor checks");
            if (groups)
            {
                groupTarget = groupFilter ?? GroupOf(current);
                GroupMenu();
                E("GroupNameEdit").Clear();
                RenderGroupPage();
                E("GroupNameEdit").Focus();
            }
            else B("CloseTools").Focus();
            return true;
        }

        void CloseTools()
        {
            bool groups = N<StackPanel>("GroupsPage").Visibility == Visibility.Visible;
            bool force = N<StackPanel>("ForcePage").Visibility == Visibility.Visible;
            Show("ToolOverlay", false);
            B(force ? "EditForce" : groups ? "EditGroups" : "ShowChecks").Focus();
        }

        void RenderGroupPage(string feedback = null)
        {
            var members = rows.Where(r=>SameGroup(GroupOf(r.id),groupTarget)).ToList();
            var row = rows.FirstOrDefault(r=>r.id==current);
            int picked = rows.Count(r=>Picked(r.id));
            bool named = groupTarget.Length != 0;
            L("GroupHelp").Text = T("每个对话可加入一个分组。筛选只改变列表，守护始终覆盖全部勾选。解散分组会保留对话和配置。",
                "A thread belongs to one group. Filters change the list only. Monitoring covers all selections. Removing a group keeps its threads and settings.");
            L("GroupNameHint").Text = T("输入分组名称", "Group name");
            AutomationProperties.SetName(E("GroupNameEdit"), L("GroupNameHint").Text);
            B("CreateGroup").Content = T("新建", "Create");
            B("RenameGroup").Content = T("重命名", "Rename");
            B("RemoveGroup").Content = T("解散分组", "Remove group");
            B("RemoveGroup").IsEnabled = B("RenameGroup").IsEnabled = named;
            L("GroupScope").Text = (named ? groupTarget : T("未分组", "Ungrouped")) + "   ·   " + members.Count + T(" 个对话", " threads");
            L("GroupMembers").Text = members.Count == 0 ? T("还没有对话，可以从下方移入。", "No threads yet. Move threads here below.") :
                string.Join("   ·   ", members.Take(12).Select(r=>r.name));
            L("GroupMembers").ToolTip = L("GroupMembers").Text;
            B("MoveCurrent").Content = T("移入当前对话", "Move current thread");
            B("MoveCurrent").ToolTip = row == null ? "" : row.name;
            B("MovePicked").Content = T("移入全部勾选  ", "Move all selected  ") + picked;
            B("MovePicked").IsEnabled = ready && rows.Any(r=>Picked(r.id) && !SameGroup(GroupOf(r.id),groupTarget));
            B("MoveCurrent").IsEnabled = ready && row != null && !SameGroup(GroupOf(row.id),groupTarget);
            B("SelectGroup").Content = T("只勾选这一组", "Select only this group");
            B("SelectGroup").IsEnabled = named && !cfg.enabled && !stopFailed && ready && members.Count > 0;
            L("GroupFeedback").Text = feedback ?? (cfg.enabled ? T("停止守护后可整组勾选。", "Stop monitoring to select a whole group.") :
                T("整组勾选会取消其他勾选，不会启动守护。", "Group selection replaces other selections. It never starts monitoring."));
        }

        void GroupChanged(string message)
        {
            GroupMenu();
            E("GroupNameEdit").Clear();
            HideGuardNotice();
            activeSignature = null;
            RenderRows(true);
            Status();
            RenderGroupPage(message);
        }

        void EditGroup(bool rename)
        {
            string value = E("GroupNameEdit").Text.Trim(), old = groupTarget;
            if (rename && old == "") return;
            if (value.Length == 0 || value.Length > 32 || value.Any(char.IsControl) ||
                new[] {"全部分组","未分组","All groups","Ungrouped"}.Any(g=>SameGroup(g,value)) ||
                cfg.groups.Any(g=>SameGroup(g,value) && !(rename && SameGroup(g,old))))
            {
                RenderGroupPage(T("请换个未使用的名称，最多 32 个字符。", "Choose an unused name up to 32 characters."));
                return;
            }
            if (!Change(c => {
                if (!rename) c.groups.Add(value);
                else {
                    c.groups[c.groups.FindIndex(g=>SameGroup(g,old))] = value;
                    foreach (var t in c.threads.Values.Where(t=>SameGroup(t.group,old))) t.group = value;
                }
            })) return;
            if (rename && SameGroup(groupFilter, old)) groupFilter = value;
            groupTarget = value;
            GroupChanged(rename ? T("分组已重命名", "Group renamed") : T("分组已新建，可移入对话。", "Group created. Move threads into it below."));
        }

        void RemoveGroup()
        {
            string old = groupTarget;
            if (old == "" || !Change(c => {
                c.groups.RemoveAll(g=>SameGroup(g,old));
                foreach (var t in c.threads.Values.Where(t=>SameGroup(t.group,old))) t.group = null;
            })) return;
            if (SameGroup(groupFilter, old)) groupFilter = null;
            groupTarget = "";
            GroupChanged(T("分组已解散，对话和配置已保留。", "Group removed. Threads and settings kept."));
        }

        void MoveToGroup(bool picked)
        {
            var targets = rows.Where(r=>picked ? Picked(r.id) : r.id == current).ToList();
            if (!ready || targets.Count == 0 || !Change(c => {
                foreach (var row in targets) Ensure(c,row.id,row.name).group = groupTarget == "" ? null : groupTarget;
            })) return;
            GroupChanged(T("已移动对话  ", "Threads moved  ") + targets.Count);
        }

        void SelectGroup()
        {
            if (!ready || starting || cfg.enabled || sending || stopFailed || groupTarget == "") return;
            var members = rows.Where(r=>SameGroup(GroupOf(r.id),groupTarget)).ToList();
            if (members.Count == 0 || !Change(c => {
                foreach (var t in c.threads.Values) t.enabled = false;
                foreach (var r in members) Ensure(c,r.id,r.name).enabled = true;
            })) return;
            groupFilter = groupTarget;
            E("Search").Clear();
            GroupChanged("");
            CloseTools();
            SelectThread(members[0].id);
            Note(T("已勾选本组，守护仍关闭", "Group selected. Monitoring remains off."));
        }
    }
}
