<div align="center">

# Codex Pilot

**在一个窗口里管理多个 Codex 对话。该继续时续跑，该你决定时停下。**

[![下载 Windows x64 测试版](https://img.shields.io/badge/Windows_x64-下载测试版-18181B?style=for-the-badge)](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.2/CodexPilot-Setup.exe)
[![MIT 许可证](https://img.shields.io/badge/License-MIT-606068?style=for-the-badge)](LICENSE)

[English](README.md) · [发布说明](https://github.com/HenryLabsHQ/Codex-Pilot/releases) · [反馈问题](https://github.com/HenryLabsHQ/Codex-Pilot/issues)

</div>

![深色模式下的对话配置页，使用演示数据](docs/dark.png)

假设你让一个对话修界面，另一个跑测试。前者还在工作，后者已经等你确认。Pilot 会分别显示状态，只向你勾选并允许继续的对话发送指令。**每次打开都处于待机状态。**

## 三步开始

1. **准备 Codex。** 在 Windows 10 或 11 的 64 位电脑上登录 Codex，并打开一个测试对话。需要默认的 `%USERPROFILE%\.codex` 目录和支持 `codex queue --resume` 的本地程序。
2. **[下载并双击安装包](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.2/CodexPilot-Setup.exe)。** 安装器会检查 Python 3.9+ 和 Node.js 18+。缺少组件时，会先征得同意再调用 WinGet。安装后重启 Codex，在 Hooks 设置中查看 Stop 命令，自行决定是否信任。测试版暂未数字签名，发布页附有 SHA-256 校验值。
3. **从桌面打开 Codex Pilot。** 勾选测试对话，保存指令，首次建议把「最大轮数」设为 2，再点「启动守护」。最小化后仍可运行。点击「停止守护」或关闭窗口即可停止新的续跑，已提交的任务会留在 Codex。

## 从 Beta 1 升级

先停止守护，退出 Pilot，再运行新版安装包。模板、指令和勾选记录都会保留。如果之前手动恢复过对话，先看一下队列，再启动守护。

Beta 2 能读出 Codex 额度错误里的重试时间，代理发来的空记录也不会再覆盖有效时间。只有时分、没有秒数时，会等这一分钟结束再尝试。单独的 HTTP 429 不会触发续跑。

## 它什么时候会停

| 对话状态 | Pilot 的动作 |
| --- | --- |
| 明确表示任务已完成 | 单独暂停这个对话。可以关闭「完成后自动停」。 |
| 需要输入、审批或已被中断 | 停下来等你处理。审批仍在 Codex 里完成。 |
| 连续多轮回复相似，且未检测到有效进展 | 默认第 3 轮暂停，检查后可以点「恢复守护」。 |
| 收到明确的额度耗尽错误 | 有重置时间时先等候，到点重新检查并尝试恢复一次。没有时间时，等你确认额度已恢复。 |
| 出现停止暗号或达到最大轮数 | 停止该对话的自动续跑。轮数填 0 表示不限。 |

判断使用本机规则，可能漏判或提前停。需要更可靠的边界时，可以在指令中约定「所有测试通过且任务完成后，最后单独写一行 `PILOT_DONE`」，再把停止暗号设为 `PILOT_DONE`。续跑会正常消耗 Codex 额度。即使进入队列，Codex 也可能需要手动唤醒。

## 看懂每个对话的用量

![各对话的输入、输出和累计 Token，使用演示数据](docs/usage.png)

「用量统计」跟随左侧搜索和勾选筛选。可按用量或最近更新排序，悬停看明细，点击一行回到对应对话。默认显示最近 40 个对话以及更早勾选的对话，列表底部可加载更多。

缓存已经计入输入，推理已经计入输出。缺失数据用横线显示。本机的 Token 数不能换算成套餐剩余百分比或精确账单。

## 模板和隐私

「编辑模板」只保存模板。「套用」先把模板复制到编辑区，点「保存配置」后才会更新本对话或全局默认指令。右上角切换中英文或深浅色不会改写指令。

程序安装到 `%LOCALAPPDATA%\Programs\CodexPilot`，升级备份保存在 `%USERPROFILE%\.codex\ralph-backups`。可在 Windows 的「已安装的应用」中卸载，也可以重新打开安装器。卸载保留设置、模板和对话。分享日志前请看[隐私说明](SECURITY.md)。

[源码构建与测试](README.md#build-and-test) · [MIT 许可证](LICENSE) · HenryLabsHQ 独立开发，与 OpenAI 无隶属关系。当前仅提供 Windows x64 测试版。
