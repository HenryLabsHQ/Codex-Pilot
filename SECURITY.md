# Privacy and security

Codex Pilot reads the default local Codex profile. Treat that folder as private. Pilot uses local rules to decide when to pause and sends follow-ups through your installed Codex. A follow-up runs with that thread's usual permissions and consumes Codex usage.

- **Before starting**, check the selected threads, the saved prompt and the turn limit. Use a disposable thread the first time. Keep Codex approval settings in place.
- **Feedback** opens a GitHub issue draft in your browser. Its URL contains app and Windows versions, monitor status and aggregate counts. GitHub and your browser can see the draft URL before submission. Review any text you add before posting.
- **On disk**, `ralph-loop-config.json` contains prompts, presets, group names, selections, monitor mode and executable paths. The hooks directory contains run state, local logs and an index of hashed file keys and offsets. Backups can contain earlier configuration and hooks.
- **Installation** changes the per-user app folder, desktop shortcut, uninstall entry and managed hook files. The installer asks before fetching missing runtimes. It never approves a hook for you.
- **Local checks** inspect installed tools, selected threads and the visible Codex window. If the active provider has a loopback base URL, Pilot can open a short TCP connection to that local port. It sends no HTTP request, credentials or prompt. An open port cannot verify upstream quota.
- **Recovery only** disables automatic follow-up prompts in the Stop hook and background queue. It may click Continue for a validated connection failure or an eligible quota retry. The manual wake controls remain separate. Group filters do not change the selected threads.
- **Native recovery** uses Windows UI Automation locally to inspect the Codex window, chat titles, composer state, error indicator and Continue control. During an active guard it can switch chats and resume work that may consume quota. It does not type or paste a follow-up. Close duplicate windows or disable this option in Settings if you do not want chat switching.
- **When stopped**, no new automatic work should be submitted. Check the Codex queue for already submitted requests. If an operation failed halfway through, review that queue before retrying.
- **Updates** check the public GitHub Releases API for this repository once every 24 hours while Pilot is running. GitHub sees ordinary network metadata such as your IP address. No prompts, accounts, thread IDs or configuration are sent to GitHub. You can turn off automatic checks. Update preferences, the last check time and release notes are cached separately in 'pilot-settings.json' in your local Codex profile.
- **Installing an update** requires a click. Pilot rechecks the release, accepts the exact Windows setup asset from this repository over HTTPS, and compares its size, SHA-256 digest, product and version before launch. The checksum and binary are hosted by GitHub. The Windows beta is unsigned, so these checks do not protect against compromise of the publishing account.
- **Optional proxy detection** uses read-only queries against the local Cockpit Tools access log during quota pauses and connection checks. It matches a thread's usage-limit failure with recent successful requests on the same client, key identifier and model. No key material or request bodies are needed. Successful requests elsewhere do not guarantee that this thread will succeed. Disable the early retry in Settings if you prefer to wait for the reset.

## Reporting a problem

For ordinary bugs, open a GitHub issue with the Pilot version, Windows version and steps using a new test thread. Replace real prompts, account names, paths and thread IDs with fictional examples.

For a security issue, use GitHub's private vulnerability reporting option when available. Otherwise open an issue asking for a private contact channel without posting sensitive details. Never attach profile folders, authentication files, raw conversations, unredacted screenshots or session logs.
