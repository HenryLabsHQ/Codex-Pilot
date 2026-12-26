# Privacy and security

Codex Pilot reads the default local Codex profile. Treat that folder as private. Pilot uses local rules to decide when to pause and sends follow-ups through your installed Codex. A follow-up runs with that thread's usual permissions and consumes Codex usage.

- **Before starting**, check the selected threads, the saved prompt and the turn limit. Use a disposable thread the first time. Keep Codex approval settings in place.
- **On disk**, `ralph-loop-config.json` contains prompts, presets, selections and executable paths. The hooks directory contains run state, local logs and an index of hashed file keys and offsets. Backups can contain earlier configuration and hooks.
- **Installation** changes the per-user app folder, desktop shortcut, uninstall entry and managed hook files. The installer asks before fetching missing runtimes. It never approves a hook for you.
- **When stopped**, no new automatic work should be submitted. Check the Codex queue for already submitted requests. If an operation failed halfway through, review that queue before retrying.

## Reporting a problem

For ordinary bugs, open a GitHub issue with the Pilot version, Windows version and steps using a new test thread. Replace real prompts, account names, paths and thread IDs with fictional examples.

For a security issue, use GitHub's private vulnerability reporting option when available. Otherwise open an issue asking for a private contact channel without posting sensitive details. Never attach profile folders, authentication files, raw conversations, unredacted screenshots or session logs.
