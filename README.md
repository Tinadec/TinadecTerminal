# TinadecTerminal (`tinadec`)

Unified `.NET 11` single-project CLI + TUI terminal and headless node runtime with layered build/install profiles.

## Layered Profiles

| Profile | Layer | Scope | LLM Key |
|---|---|---|---|
| `hand` | **Layer 0 (`Hand / Bridge`)** | Minimal headless node: `join`, `node --hand`, `status`, `probe`, hardware/toolchain/CLI prober, compile-time `IExternalAgentAdapter` registry (`AcpStdioAdapter`, `CliProcessAdapter` for Claude Code / Codex / OpenCode / Gemini), Unified Node Bus WebSocket client + P2P signaling, workspace-bounded sandboxed tool host | **Zero LLM Key** |
| `full` | **Layer 1 (`Full`)** | Additive on Layer 0: native .NET interactive TUI (`tinadec` / `tinadec tui`), headless Core modes (`Solo`, `Plan`, `Team`, `Spec`, `Review`, `Correction`, `ArtEx`), `ProviderProxyClient` (borrows primary machine LLM route with zero local API key) | Optional (zero key via `ProviderProxy` or 100% offline `LocalCore`) |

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
  - Guest zero-visibility isolation
  - Anti-TOCTOU gate nonce & idempotency key verification
