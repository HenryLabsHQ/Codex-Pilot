<div align="center">

# Codex Pilot

**Keep several Codex threads moving without sending “continue” to each one.**

[![Download for Windows x64](https://img.shields.io/badge/Windows_x64-Download_beta-18181B?style=for-the-badge)](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.2/CodexPilot-Setup.exe)
[![MIT license](https://img.shields.io/badge/License-MIT-606068?style=for-the-badge)](LICENSE)

[简体中文](README.zh-CN.md) · [Release notes](https://github.com/HenryLabsHQ/Codex-Pilot/releases) · [Report a bug](https://github.com/HenryLabsHQ/Codex-Pilot/issues)

</div>

![Thread settings in light mode, showing sample data](docs/light.png)

One thread is fixing a layout. Another is running tests. A third needs your approval. Pilot gives each thread its own follow-up prompt, shows you which one needs attention, and tracks token usage as the work progresses. **Monitoring always starts paused.**

## Get started in three steps

1. Install and sign in to Codex on 64-bit Windows 10 or 11. Pilot uses the default `%USERPROFILE%\.codex` profile. It needs a local `codex.exe` supporting `queue --thread --message --resume`. Check with `codex queue --help` if needed.
2. [Download **CodexPilot-Setup.exe**](https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/v2.1.0-beta.2/CodexPilot-Setup.exe) and double-click it. Setup checks Python 3.9+ with SQLite and Node.js 18+. It asks before using WinGet to install missing tools. This beta is unsigned. A SHA-256 checksum is attached to the release. Restart Codex and review the Stop hook in its Hooks settings. Setup leaves hook trust decisions to you. The desktop monitor can also detect idle threads through local records.
3. Open **Codex Pilot** from the desktop. It starts paused. Select a low-risk test thread, save its prompt, set **Max turns** to 2 for a first run, then choose **Start**. Minimize to keep monitoring. **Stop** or close the window to end monitoring. Already submitted work remains in Codex.

## Upgrading from Beta 1

Stop monitoring, exit Pilot and run the new installer. Saved prompts and selections are retained. Start monitoring again when ready. Check your queue first if you resumed a thread yourself.

Beta 2 reads retry times from Codex quota errors and preserves the last useful limit reading when a proxy sends an empty update. With only a clock time, Pilot waits until that minute ends. A generic HTTP 429 never triggers a follow-up on its own.

## How it decides

| When Pilot sees | What happens |
| --- | --- |
| A clear completion message | Follow-ups for that thread pause. You can turn completion detection off. |
| A request for input, a pending approval, or an interruption | The thread waits. Handle approvals in Codex. |
| Repeated similar replies without signs of progress | Pilot pauses after three stalled turns by default. Check the thread before resuming. |
| An explicit quota error with a reset time | Pilot waits, rechecks, then makes one resume attempt after the reset. Without a reset time, it waits for manual confirmation. |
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

