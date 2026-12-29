<div align="center">

# Codex Pilot

**Keep several Codex threads moving without sending “continue” to each one.**

[![Download for Windows x64](https://img.shields.io/badge/Windows_x64-Download_beta-18181B?style=for-the-badge)](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.5/CodexPilot-Setup.exe)
[![MIT license](https://img.shields.io/badge/License-MIT-606068?style=for-the-badge)](LICENSE)

[简体中文](README.zh-CN.md) · [Release notes](https://github.com/HenryLabsHQ/Codex-Pilot/releases) · [Report a bug](https://github.com/HenryLabsHQ/Codex-Pilot/issues)

</div>

![Thread settings in light mode, showing sample data](docs/light.png)

One thread is fixing a layout. Another is running tests. A third needs your approval. Pilot gives each thread its own follow-up prompt, shows you which one needs attention, and tracks token usage as the work progresses. **Monitoring always starts paused.**

## Get started in three steps

1. Install and sign in to Codex on 64-bit Windows 10 or 11. Pilot uses the default `%USERPROFILE%\.codex` profile. It needs a local `codex.exe` supporting `queue --thread --message --resume`. Check with `codex queue --help` if needed.
2. [Download **CodexPilot-Setup.exe**](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.5/CodexPilot-Setup.exe) and double-click it. Setup checks Python 3.9+ with SQLite and Node.js 18+. It asks before using WinGet to install missing tools. This beta is unsigned. A SHA-256 checksum is attached to the release. Restart Codex and review the Stop hook in its Hooks settings. Setup leaves hook trust decisions to you. The desktop monitor can also detect idle threads through local records.
3. Open **Codex Pilot** from the desktop. It starts paused. Select a low-risk test thread, save its prompt, set **Max turns** to 2 for a first run, then choose **Start**. You can minimize Pilot or keep it in the tray. Choose **Stop** to end monitoring. Already submitted work remains in Codex.

## Beta 5 · Resume a disconnected chat

A proxy outage can leave a chat on **Continue** with no message in its queue. Select the affected chats and click **Start**. Pilot checks the failed turn and clicks the desktop app's **Continue** button. It never sends a saved prompt to recover a connection failure. Once work resumes, normal monitoring rules apply.

- **Watch the status.** The sidebar shows the HTTP status, retry countdown or a reason for waiting. Activity confirms a new turn before reporting a recovery.
- **Keep Codex visible.** Leave one desktop window open, with the selected chats visible in its sidebar and their titles unique. Pilot may briefly switch chats. It checks for an empty composer and tries to return to the previous chat. New input takes priority.
- **Avoid duplicate work.** Pilot waits at least 5, 30 and 120 seconds between consecutive attempts without progress. After three failures it pauses for review. An unconfirmed click is never automatically repeated on the same failed turn.
- **Control recovery.** Disable **Resume after connection failures** in Settings if you prefer to retry yourself. This feature is enabled by default and works only after you start monitoring. The native button must be visible in English or Chinese. A changed interface can prevent detection.
- **Manual stops stay stopped.** Sign-in errors, approvals, generic 429 responses and usage limits do not enter the network retry path.

Already on Beta 3 or 4? Open **Settings → Check for updates**. Stop monitoring before you install.

## Updating Pilot

**Coming from Beta 1 or Beta 2?** Stop monitoring, close Pilot and run the [Windows installer](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.5/CodexPilot-Setup.exe) once. Your prompts, presets, selected threads and pause history stay in place. Earlier builds have no built-in update checker.

Open **Settings** using the gear at the bottom of the sidebar. While Pilot is open, it checks the public GitHub releases once every 24 hours, including beta versions. You can check manually, switch off automatic checks, or snooze a release for a day. The sidebar shows a short preview without interrupting a running thread.

Choose **Update now** to download, verify, install and reopen Pilot. If monitoring is active, confirm **Stop and update** first. Save any drafts before updating. Submitted Codex work continues. Review the selected threads before starting the monitor again.

### Resuming after a usage limit

Cockpit Tools can become available before a thread's original reset time. Pilot can now notice that change without sending a test prompt. It looks for a matching quota rejection in the local Cockpit Tools log, then two recent successes on the same route and model. It allows **one early retry**. You can disable this in Settings, or choose **Retry once** on a monitored thread when you know the service is available.

If the log is missing or inconclusive, Pilot keeps the reported reset time. A generic HTTP 429 alone never triggers a follow-up. Pilot does not change your proxy configuration or switch accounts.

## How it decides

| When Pilot sees | What happens |
| --- | --- |
| A clear completion message | Follow-ups for that thread pause. You can turn completion detection off. |
| A request for input, a pending approval, or an interruption | The thread waits. Handle approvals in Codex. |
| Repeated similar replies without signs of progress | Pilot pauses after three stalled turns by default. Check the thread before resuming. |
| An explicit usage limit | Wait for the reset, evidence of local proxy recovery, or your confirmation. With no reliable signal, the thread stays paused. |
| A stop phrase or turn limit | Follow-ups stop for that thread. A limit of 0 is unlimited. |

Completion and progress checks use local rules. They can miss a result or pause early. For predictable stopping, agree on a unique stop phrase in your prompt and set a turn limit. A queued message may still need attention in Codex if the CLI could not wake the thread. Follow-ups consume your usual Codex allowance.

## Usage and templates

![Per-thread token usage for sample conversations](docs/usage.png)

**Usage** follows the sidebar search and selection filter. Sort by tokens or recency, hover for details, or click a row to edit the thread. Pilot loads 40 recent threads plus older selected threads. Use **Load older threads** for more.

Cached tokens are part of input and reasoning tokens are part of output. Missing data appears as a dash. These local counts cannot determine your bill or remaining plan percentage.

**Edit template** saves the template separately. **Apply** copies it into the editor. **Save changes** commits the prompt to the thread or the shared default. Switching between English and Chinese leaves prompts and drafts intact.

## Build and test

Use Windows PowerShell 5.1, .NET Framework 4.8, Node.js and Python on PATH. No package restore is required.

```powershell
.\build.ps1
.\test.ps1
.\package.ps1
```

The installer is written to `dist\CodexPilot-Setup.exe`. Tests use temporary profiles, local queue stubs and a simulated installer registry. To inspect script changes without applying them, run `.\install.ps1 -Preview`.

## Storage and removal

Setup installs per user in `%LOCALAPPDATA%\Programs\CodexPilot`. Reopen Setup or use Windows Settings → Apps to uninstall. Settings and presets are retained. Backups live in `%USERPROFILE%\.codex\ralph-backups`. See [privacy and reporting](SECURITY.md) before sharing logs.

Codex Pilot is an independent project by HenryLabsHQ. It is unaffiliated with OpenAI. This beta targets Windows x64 only. Codex storage formats and CLI options may change between versions.

