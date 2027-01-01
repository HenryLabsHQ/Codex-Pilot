<div align="center">

# Codex Pilot

**Watch several Codex threads. Resume interrupted work or keep unfinished tasks moving.**

[![Download for Windows x64](https://img.shields.io/badge/Windows_x64-Download_beta-18181B?style=for-the-badge)](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.9/CodexPilot-Setup.exe)
[![MIT license](https://img.shields.io/badge/License-MIT-606068?style=for-the-badge)](LICENSE)

[简体中文](README.zh-CN.md) · [Release notes](https://github.com/HenryLabsHQ/Codex-Pilot/releases) · [Report a bug](https://github.com/HenryLabsHQ/Codex-Pilot/issues)

</div>

![Thread settings in light mode, showing sample data](docs/light.png)

One thread is fixing a layout. Another is running tests. A third needs your approval. Pilot gives each thread its own follow-up prompt, shows you which one needs attention, and tracks token usage as the work progresses. **Monitoring always starts paused.**

## Get started in three steps

1. Install and sign in to Codex on 64-bit Windows 10 or 11. Pilot uses the default `%USERPROFILE%\.codex` profile. It needs a local `codex.exe` supporting `queue --thread --message --resume`. Check with `codex queue --help` if needed.
2. [Download **CodexPilot-Setup.exe**](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.9/CodexPilot-Setup.exe) and double-click it. The Windows installer includes private copies of Python and Node.js. You can install it offline without changing your system PATH. This beta is unsigned. A SHA-256 checksum is attached to the release. Restart Codex and review the Stop hook in its Hooks settings. Setup leaves hook trust decisions to you. The desktop monitor can also detect idle threads through local records.
3. Open **Codex Pilot** from the desktop. It starts paused. Select a low-risk test thread, save its prompt, set **Max turns** to 2 for a first run, then choose **Start**. You can minimize Pilot or keep it in the tray. Choose **Stop** to end monitoring. Already submitted work remains in Codex.

## Beta 9 · One offline installer

- **No separate runtime setup.** The 49 MB Windows download includes Python 3.14.11, SQLite and Node.js 24.24.0. Existing versions on your PC stay untouched. You still need Codex installed and signed in.
- **Confirmed startup.** The dashboard waits for the background monitor to acknowledge the current session.
- **Understand an interruption.** Reopen Pilot after an unexpected stop to see a notice and the last matching heartbeat when available. Activity distinguishes manual stops, normal exits and update exits. Monitoring stays off until you start it.

Upgrading keeps your presets, selections and settings. The Stop hook now uses the bundled Node.js, so Codex may ask you to review the command again. Pilot never approves it for you.

## Pick up a paused thread

After Codex closes unexpectedly, a thread can still look busy in its local log while the desktop waits for **Continue**. Pilot can now check both.

- **One thread** — Select it and choose **Check & resume**. For a recorded interruption, use **Resume once** or **Resume queue**.
- **Several threads** — Choose **Resume selected** while monitoring. It checks the selected threads in the current filtered list and asks before resuming an interruption or queued item.
- **While you’re away** — Turn on **Force resume** at the bottom of the sidebar. Click the label to choose **3 seconds** or **30 seconds**. This feature is off by default and starts with 30 seconds. Automatic checks cover selected threads across all groups.

Pilot first checks the working indicator in the Codex sidebar. For a possible pause, it opens the matching thread and rechecks the turn, composer and native Continue control. It skips active threads, scheduled sleep, approvals and drafts. Pause checks never send a template. Look in **Activity** to see whether a new turn started.

**Manual stops stay stopped by default.** Turning on **Include manual stops** also allows a recorded interruption to resume, including a single unchanged paused queue item. With this option on, deselect a thread or stop monitoring before stopping that task in Codex.

**Low CPU overhead.** In a read-only test with three active threads on one Windows PC with 16 logical processors, the sidebar checker averaged **0.08%** of total CPU capacity at 3 seconds (21 scans) and **0.01%** at 30 seconds (5 scans). These figures use the checker process’s CPU time. They exclude Codex, other monitoring features and resumed work. Results vary by machine and workload.

### Did that thread actually start?

**Queued** means Codex accepted a message. **Running** means a new turn appeared in the local activity record. You can follow both steps in Activity.

| What you see | What happens next |
| --- | --- |
| Queued · awaiting start | In Continuous mode, Pilot requests a resume with the original submission. After 12 seconds it can open the matching sidebar entry once to let Codex pick up that item. It never sends a second copy. |
| Still queued · open thread | Check the original queue in Codex. A hidden window, draft, duplicate title, edited message or multiple pending messages can prevent a safe handoff. |
| Interrupted · queue paused | Select the monitored thread and choose **Resume queue**. Confirm once to resume the existing item. If there is no queue, **Resume once** uses the native Continue control. Recorded interruptions stay paused by default. |

Keep one Codex window visible with the sidebar expanded. To disable automatic switching, turn off both **Settings → Connection and queue recovery** and **Force resume** in the sidebar. Opening a chat can start work and use quota.

## Choose when Pilot steps in

| Mode | What Pilot does after you choose Start |
| --- | --- |
| **Continuous** (default) | Uses your saved prompt for unfinished tasks. Completion, approval, stall and turn limits still apply. |
| **Recovery only** | Uses the desktop **Continue** button for a confirmed connection failure or a cleared quota pause. Never sends a follow-up automatically. An idle or completed thread stays quiet. |

Stop monitoring to switch modes. Pilot remembers the choice and always opens paused. A manual interruption, a sign-in problem, an approval request or a generic HTTP 429 will not trigger connection recovery.

### Before you leave the desk

1. **Choose a group.** Open **Groups**, create a group and move the current thread or all selected threads into it. A filter only changes the list. **Select only this group** replaces the selection while monitoring is off. Removing a group keeps its threads and settings.
2. **Run checks.** Pilot checks the local tools, selected records, queue, Codex window and local proxy before each start. You can run the same checks yourself. An unreadable queue blocks startup. An offline proxy is a warning so monitoring can wait for it. Checks send no prompts.
3. **Keep Codex visible.** Leave one desktop window open with the sidebar expanded, unique thread titles and an empty composer. Pilot can switch to a selected chat, click its English or Chinese **Continue** button, then try to switch back. Your input takes priority. If the button is missing or a click is unconfirmed, inspect the thread in Codex. Pilot will not send a template as a fallback.

### If the connection keeps dropping

After consecutive failures without progress, Pilot waits at least 5, 30 and 120 seconds before trying again. It then checks every five minutes and spaces out further attempts up to 30 minutes apart without fresh evidence of recovery. A local proxy listening on a port does not prove upstream availability. Control these retries under **Settings → Connection and queue recovery**. Resumed work can use your normal Codex allowance.

Pilot checks file changes between full scans. In a 61-second idle test with three simulated threads, the background monitor launched the inventory helper 3 times, down from 21 in Beta 5. Both versions detected the next change in under 3 seconds in that test. Results vary with thread activity.

**Already on Beta 3–8?** Open **Settings → Check for updates**.

## Updating Pilot

**Coming from Beta 1 or Beta 2?** Stop monitoring, close Pilot and run the [Windows installer](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.9/CodexPilot-Setup.exe) once. Your prompts, presets, selected threads and pause history stay in place. Earlier builds have no built-in update checker.

Open **Settings** using the gear at the bottom of the sidebar. While Pilot is open, it checks the public GitHub releases once every 24 hours, including beta versions. You can check manually, switch off automatic checks, or snooze a release for a day. The sidebar shows a short preview without interrupting a running thread.

Choose **Update now** to download, verify, install and reopen Pilot. If monitoring is active, confirm **Stop and update** first. Save any drafts before updating. Submitted Codex work continues. Review the selected threads before starting the monitor again.

### Resuming after a usage limit

Cockpit Tools can become available before a thread's original reset time. Pilot can now notice that change without sending a test prompt. It looks for a matching quota rejection in the local Cockpit Tools log, then two recent successes on the same route and model. It allows **one early retry**. You can disable this in Settings, or, in Continuous mode, choose **Retry once** on a monitored thread when you know the service is available.

If the log is missing or inconclusive, Pilot keeps the reported reset time. A generic HTTP 429 alone never triggers a follow-up. Pilot does not change your proxy configuration or switch accounts.

## How Continuous mode decides

| When Pilot sees | What happens |
| --- | --- |
| A clear completion message | Follow-ups for that thread pause. You can turn completion detection off. |
| A request for input or a pending approval | The thread waits for you to respond in Codex. |
| Repeated similar replies without signs of progress | Pilot pauses after three stalled turns by default. Check the thread before resuming. |
| An explicit usage limit | Wait for the reset, evidence of local proxy recovery, or your confirmation. With no reliable signal, the thread stays paused. |
| A stop phrase or turn limit | Follow-ups stop for that thread. A limit of 0 is unlimited. |

Completion and progress checks use local rules. They can miss a result or pause early. For predictable stopping, agree on a unique stop phrase in your prompt and set a turn limit. A queued message may still need attention in Codex if the CLI could not wake the thread. Follow-ups consume your usual Codex allowance.

## Usage and templates

![Per-thread token usage for sample conversations](docs/usage.png)

**Usage** follows the sidebar search, group and selection filters. Sort by tokens or recency, hover for details, or click a row to edit the thread. Pilot loads 40 recent threads plus older selected or grouped threads. Use **Load older threads** for more.

Cached tokens are part of input and reasoning tokens are part of output. Missing data appears as a dash. These local counts cannot determine your bill or remaining plan percentage.

**Edit template** saves the template separately. **Apply** copies it into the editor. **Save changes** commits the prompt to the thread or the shared default. Switching between English and Chinese leaves prompts and drafts intact.

## Build and test

Developers running the source tests need Windows PowerShell 5.1 or PowerShell 7, .NET Framework 4.8, Node.js 18+ and Python 3.9+ with SQLite on PATH. End users only need the installer.

```powershell
.\build.ps1
.\test.ps1
.\package.ps1
```

Packaging verifies the pinned [Python embeddable archive](https://www.python.org/downloads/release/python-31411/) and [Node.js Windows archive](https://nodejs.org/dist/v24.24.0/SHASUMS256.txt) in `dist/cache`, downloading them on the build machine if missing. The private runtime includes both upstream licenses. The installer is written to `dist\CodexPilot-Setup.exe`. Tests use temporary profiles, local queue stubs and a simulated installer registry. To inspect script changes without applying them, run `.\install.ps1 -Preview`.

## Storage and removal

Setup installs per user in `%LOCALAPPDATA%\Programs\CodexPilot`. Reopen Setup or use Windows Settings → Apps to uninstall. Settings and presets are retained. Backups live in `%USERPROFILE%\.codex\ralph-backups`. See [privacy and reporting](SECURITY.md) before sharing logs.

Codex Pilot is an independent project by HenryLabsHQ. It is unaffiliated with OpenAI. This beta targets Windows x64 only. Codex storage formats and CLI options may change between versions.

