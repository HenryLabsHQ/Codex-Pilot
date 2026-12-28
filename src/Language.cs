using System;
using System.Globalization;
using System.IO;
using System.Windows;

namespace CodexRalphController
{
    internal static class Language
    {
        public static bool English { get; private set; }

        public static string Pick(string chinese, string english)
        {
            return English ? english : chinese;
        }

        public static void Init(string home)
        {
            bool useEnglish = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh";
            try
            {
                string path = Path.Combine(home, "ralph-language.txt");
                if (File.Exists(path))
                {
                    string code = File.ReadAllText(path).Trim();
                    if (code == "zh" || code == "en") useEnglish = code == "en";
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Set(useEnglish);
        }

        public static void Set(bool english)
        {
            English = english;
            if (Application.Current == null) return;
            var labels = Application.Current.Resources;
            labels["Text073"] = Pick("加载更早的对话", "Load older threads");
            labels["Text001"] = Pick("Codex 永动控制台", "Codex Pilot");
            labels["Text002"] = Pick("刷新对话列表", "Refresh threads");
            labels["Text003"] = Pick("清空搜索", "Clear search");
            labels["Text004"] = Pick("搜索对话", "Search threads");
            labels["Text005"] = Pick("全部对话", "All threads");
            labels["Text006"] = Pick("已勾选  0", "Selected  0");
            labels["Text007"] = Pick("正在读取对话…", "Loading threads…");
            labels["Text008"] = Pick("向已勾选的空闲对话各发送一次指令", "Send one prompt to each selected idle thread");
            labels["Text009"] = Pick("唤醒已勾选", "Wake selected");
            labels["Text010"] = Pick("对话配置", "Thread");
            labels["Text011"] = Pick("用量统计", "Usage");
            labels["Text012"] = Pick("运行看板", "Activity");
            labels["Text013"] = Pick("待机中", "Idle");
            labels["Text014"] = Pick("启动守护", "Start");
            labels["Text015"] = Pick("English / 中文", "English / 中文");
            labels["Text016"] = Pick("切换深色模式", "Switch to dark mode");
            labels["Text017"] = Pick("切换深浅色", "Toggle appearance");
            labels["Text018"] = Pick("最小化", "Minimize");
            labels["Text019"] = Pick("最大化或还原", "Maximize or restore");
            labels["Text020"] = Pick("关闭并停止守护", "Close and stop monitoring");
            labels["Text021"] = Pick("关闭", "Close");
            labels["Text022"] = Pick("关闭守护提示", "Dismiss notice");
            labels["Text023"] = Pick("勾选当前并启动", "Select & start");
            labels["Text024"] = Pick("恢复守护", "Resume");
            labels["Text025"] = Pick("只向当前对话发送一次指令", "Send one prompt to this thread");
            labels["Text026"] = Pick("唤醒本对话", "Wake once");
            labels["Text027"] = Pick("选择一个对话", "Select a thread");
            labels["Text028"] = Pick("复制对话 ID", "Copy thread ID");
            labels["Text029"] = Pick("从左侧列表选择要配置的对话", "Select a thread from the sidebar");
            labels["Text030"] = Pick("续跑指令", "Follow-up prompt");
            labels["Text031"] = Pick("使用全局默认指令", "Use the default prompt");
            labels["Text032"] = Pick("将当前正文另存为新模板", "Save the current text as a new template");
            labels["Text033"] = Pick("新建模板", "New template");
            labels["Text034"] = Pick("新建", "New");
            labels["Text035"] = Pick("编辑预设的名称与正文", "Edit the template name and text");
            labels["Text036"] = Pick("编辑模板", "Edit template");
            labels["Text037"] = Pick("预设模板", "Template");
            labels["Text038"] = Pick("还没有模板", "No templates yet");
            labels["Text039"] = Pick("套用", "Apply");
            labels["Text040"] = Pick("复制模板内容，保存配置后生效", "Copy this template into the editor. Save to use it.");
            labels["Text041"] = Pick("0 字符", "0 characters");
            labels["Text042"] = Pick("展开或收起编辑区", "Expand or collapse the editor");
            labels["Text043"] = Pick("运行参数", "Controls");
            labels["Text044"] = Pick("完成后自动停", "Stop on completion");
            labels["Text045"] = Pick("按本地规则识别任务完成信号，适用于全部对话。变更立即生效。", "Detect completion locally across all threads. Takes effect immediately.");
            labels["Text046"] = Pick("指令中约定的结束标记", "End marker agreed in your prompt");
            labels["Text047"] = Pick("停止暗号", "Stop phrase");
            labels["Text048"] = Pick("可选", "Optional");
            labels["Text049"] = Pick("仅当前对话，0 表示不限轮数", "This thread only. Set to 0 for no turn limit.");
            labels["Text050"] = Pick("最大轮数", "Max turns");
            labels["Text051"] = Pick("0 为不限", "0 = unlimited");
            labels["Text052"] = Pick("全局设置，2 到 600 秒", "Global delay, 2 to 600 seconds");
            labels["Text053"] = Pick("续跑延迟", "Delay");
            labels["Text054"] = Pick("秒", "s");
            labels["Text055"] = Pick("全局设置，回复快于此值时延长等待时间，5 到 300 秒", "Global setting. Wait longer after responses faster than this, from 5 to 300 seconds.");
            labels["Text056"] = Pick("快速回复阈值", "Fast reply");
            labels["Text057"] = Pick("保存配置 (Ctrl+S)", "Save changes (Ctrl+S)");
            labels["Text058"] = Pick("保存配置", "Save changes");
            labels["Text059"] = Pick("按用量排序", "Most tokens");
            labels["Text060"] = Pick("总 Token", "Total tokens");
            labels["Text061"] = Pick("输入", "Input");
            labels["Text062"] = Pick("其中已缓存", "Cached input");
            labels["Text063"] = Pick("输出", "Output");
            labels["Text064"] = Pick("对话", "Thread");
            labels["Text065"] = Pick("没有匹配的对话", "No matching threads");
            labels["Text066"] = Pick("数据来自本机记录。缓存已计入输入，推理已计入输出。缺失项显示为 —，无法换算成套餐剩余额度。", "Local records include cached input and reasoning output. A dash means unavailable. Tokens do not measure remaining plan quota.");
            labels["Text067"] = Pick("打开目录", "Open folder");
            labels["Text068"] = Pick("最近 120 条记录，仅保存在本机。分享前请检查会话名称和内容。", "The last 120 local entries. Check for sensitive details before sharing.");
            labels["Text069"] = Pick("模板名称", "Template name");
            labels["Text070"] = Pick("模板内容", "Template text");
            labels["Text071"] = Pick("保存模板", "Save template");
            labels["Text072"] = Pick("取消", "Cancel");
        }
    }
}
