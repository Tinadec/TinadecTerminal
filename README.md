# TinadecTerminal (`tinadec`)

Unified `.NET 11` single-project CLI + detachable native `.NET` Terminal UI (`Terminal.Gui` v2) and always-on headless node/daemon runtime with layered on-demand installation profiles.

## Dual First-Class Roles (Layered & Decoupled)

1. **Tinadec Agent Native Terminal UI (`Full` profile)**: Always-on background `TinadecCore.Runtime` + `TinadecCore.AspNetCore` daemon (isolated `~/.tinadec/terminal/core-data/` SQLite DB, completely independent of `TinadecOffice`) + detachable `Terminal.Gui` v2 frontend (`tinadec` / `tinadec tui`). Closing or detaching the UI never interrupts running background tasks or the Denv Node Bus connection.
2. **Multica-Grade Local Agent Bridge & Daemon (`Hand` + `Full`)**: Auto-discovers locally installed coding agents (**Antigravity `agy`**, **Claude Code**, **Codex**, **OpenCode**, **Gemini CLI**, **Cursor CLI**, **GitHub Copilot CLI**, and full bidirectional **ACP** agents) and connects them to `TinadecDenv` over the Unified Node Bus with **zero extra LLM keys** (reusing each CLI's existing login).

## Layered Profiles

| Profile | Layer | Scope | LLM Key |
|---|---|---|---|
| `hand` | **Layer 0 (`Hand / Bridge`)** | Zero-Core, zero-NuGet, NativeAOT-clean minimal daemon/node: `join`, `daemon start\|stop\|status\|logs`, `node --hand`, `workspace add\|ls\|rm`, `exec --agent`, `status`, `probe`, hardware/toolchain/CLI prober, full external Agent CLI + bidirectional ACP adapters, non-blocking auto-reconnecting Unified Node Bus + P2P signaling, `bindings.json`, workspace-bounded sandboxed tool host (`file_read`/`file_write`/`file_edit`/`file_list`/`text_search`/`shell_exec`/`git_*`/`pty_*`) | **Zero LLM Key** |
| `full` | **Layer 1 (`Full`)** | Additive on Layer 0: always-on embedded `TinadecCore.Runtime` + `TinadecCore.AspNetCore` daemon (durable SQLite sessions, 7 DmaEA engineering modes, approvals), detachable `Terminal.Gui` v2 interactive TUI (`tinadec` / `tinadec tui`), `ProviderProxyClient` (borrows primary machine LLM route with zero local API key) | Optional (zero key via `ProviderProxy` or local `TinadecCore`) |

## Build & Test

### Windows (PowerShell)
```powershell
pwsh -File scripts/build-layered.ps1 -Profile hand
pwsh -File scripts/build-layered.ps1 -Profile full
pwsh -File scripts/setup-dotnet-env.ps1 test TinadecTerminal.slnx
```

### Linux / macOS
```bash
./scripts/build-layered.sh --profile hand
./scripts/build-layered.sh --profile full
dotnet test TinadecTerminal.slnx
```

## Security Philosophy (Trust-First + Non-Overridable Boundaries)
- **3-choice presets**: `self-hand`, `personal-peer`, `team-shared` (optional `--strict` opt-in).
- **Non-overridable guards**:
  - Header-only bearer authentication (`Authorization: Bearer ...`, URL query tokens forbidden)
  - Workspace containment, path traversal refusal, symlink/junction traversal walk check
  - `.git` metadata write protection & `.tinadec` internal storage protection
  - Broad write target refusal (disk root, `$HOME`, OS system directories)
  - Sensitive credential env stripping for all child CLIs & native PTY sessions
  - Guest zero-visibility isolation
  - Anti-TOCTOU gate nonce & idempotency key verification
