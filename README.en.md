# Codex Mode Switcher

<p align="center">
  <b>One-click ChatGPT Multi-Account & Custom API Gateway Switcher for OpenAI Codex Desktop on Windows</b><br/>
  <a href="README.md">简体中文</a> · English
</p>

<p align="center">
  <img src="docs/preview.png" alt="Codex Mode Switcher Preview" width="428" />
</p>

---

**Codex Mode Switcher** is a lightweight, zero-dependency Windows desktop companion built on `.NET 10` WinForms. It lets you switch seamlessly between **ChatGPT Subscription Accounts (Plus / Pro / Team, with multi-account support)** and **Custom API Gateways** (`[model_providers.*]`) in **OpenAI Codex Desktop**—without losing login sessions, leaking tokens to gateways, or breaking existing chat threads.

## Key Problems Solved

1. **Zero Gateway Token Leakage in Account Mode**: Automatically terminates background `cc-switch` watchers and stashes `[model_providers.*]` blocks out of `~/.codex/config.toml` into a local vault while in ChatGPT Account mode (restoring them verbatim when switching back), ensuring existing threads cannot silently hit custom gateway endpoints.
2. **Seamless Cross-Account / Cross-Gateway Thread Continuation**: Automatically strips org-key-bound `encrypted_content` payloads (`reasoning`, `compacted.replacement_history`) while preserving 100% of chat messages, tool calls, UI events, and `thread_history_*.sqlite` pagination offsets—eliminating `The encrypted content for item rs_... could not be verified`.
3. **Unlocks Previous Threads Across Accounts**: Clears `creator_user_id` / `creator_account_id` locks in `state_*.sqlite` via Windows built-in `winsqlite3.dll` and resets `account_scoped` so every historical thread remains accessible across all accounts and gateways.
4. **144Hz Event-Driven Overlay & Multi-Account Vault**: Uses Win32 `SetWinEventHook` + `WS_EX_NOACTIVATE` for zero-lag window attachment without stealing focus (coexisting cleanly alongside `CodexTokenOverlay`), plus a built-in multi-account OAuth vault so you never have to repeat browser sign-ins.
5. **Real-Time 5-Hour Quota Detection & Automatic Failover**: Continuously tracks the active ChatGPT account's 5-hour and weekly rate-limit windows (via instant `.jsonl` `rate_limits` rollout watcher + authoritative `codex app-server` `account/rateLimits/read` JSON-RPC probes), displaying `ChatGPT · 5h XX%` right on the title-bar pill. When the 5-hour quota hits `0%`, it automatically switches to the saved ChatGPT account with the highest remaining 5h quota—or seamlessly falls back to a healthy custom API gateway if all accounts are exhausted.

## CLI Usage

```powershell
CodexModeSwitcher.exe --status
CodexModeSwitcher.exe --check-quota-failover --restart-desktop
CodexModeSwitcher.exe --toggle --restart-desktop
CodexModeSwitcher.exe --switch chatgpt --restart-desktop
CodexModeSwitcher.exe --switch company-gw --restart-desktop
CodexModeSwitcher.exe --repair-sessions --restart-desktop
CodexModeSwitcher.exe --import-auth "C:\path\to\auth.json"
```

## Build & Test

```powershell
dotnet build CodexModeSwitcher.sln -c Release
dotnet run --project tests\CodexModeSwitcher.Tests -c Release --no-build
powershell -ExecutionPolicy Bypass -File scripts\Publish-Local.ps1
```

## License

Released under the [MIT License](LICENSE).
