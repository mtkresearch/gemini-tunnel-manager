# Antigravity CLI (`agy`) for MTK Linux (Gemini Enterprise free seat + GAISF)

Runs Google's Antigravity CLI (`agy`) on shared MTK Linux GPU servers using the same laptop Chrome reverse SSH tunnel as OpenCode-MTK, or directly on GAISF (`--paid`, Taiwan-local, no laptop required).

## Quick Start

### 1. Laptop (once for sign-in, then daily double-click)
Uses the exact same `laptop/Start_Seat_Tunnel.bat` and Chrome profile (`%LOCALAPPDATA%\mtk-gw-chrome-profile`) as OpenCode-MTK — if you already signed in for OpenCode, you don't need to sign in again.

- **First time**: run `Start_Seat_Tunnel.bat --visible` in Command Prompt, sign in with your MediaTek Google account, then press `Ctrl+C`.
- **Daily**: double-click `Start_Seat_Tunnel.bat` (includes `-C` SSH compression to speed up UK ↔ Taiwan prompt uploads).

### 2. Linux Server
```bash
./run_agy.sh --status                   # check tunnel, GAISF, and agy binary
./run_agy.sh --login                    # verify laptop sign-in (first time)
./run_agy.sh                            # TUI on FREE gemini-4-neon
./run_agy.sh -p "Summarize this repo"   # one-shot headless prompt
./run_agy.sh --model gemini-4-carbon    # choose another seat model
./run_agy.sh --paid                     # PAID GAISF gemini-4-neon (direct from Taiwan, lowest latency)
```

## How It Works

- **Official Gemini API mode**: `run_agy.sh` launches `agy` with a per-run `--settings` file (`modelProvider: "gemini"` + `customModelsConfig` + `TOOL_FORMATTER_TYPE_NONE`) and `GOOGLE_GEMINI_BASE_URL=http://127.0.0.1:<ephemeral-port>`, leaving `~/.gemini/antigravity-cli/settings.json` untouched.
- **Free route**: `relay/agy-relay.mjs` translates native Gemini `/v1beta/models/<model>:streamGenerateContent` requests into the Gemini Enterprise seat flow (`relay/index.js`) over your per-user CDP reverse tunnel (`/proj/MR_dataset/opencode-mtk/ports.py`).
- **Paid route (`--paid`)**: `relay/agy-relay.mjs` proxies `/v1beta` directly to `mlop-azure-gateway.mediatek.inc` with fresh `cch` Bearer tokens, bypassing the laptop tunnel.
- **Multi-user & multi-window safe**: Each `run_agy.sh` instance binds its own ephemeral relay port (`127.0.0.1:0`) and shuts it down cleanly on exit, so it can run alongside OpenCode or other `agy` windows without port collisions.

## Files

- `run_agy.sh` — Launcher (auto-installs `agy` to `~/.local/bin/agy`, starts/stops relay, passes `--settings`)
- `relay/agy-relay.mjs` — Native Gemini `/v1beta` relay (free seat mode + `--paid` GAISF proxy)
- `relay/index.js` — Shared Gemini Enterprise seat CDP driver (with 5-minute page cache TTL for high-RTT tunnels)
- `laptop/Start_Seat_Tunnel.bat` — Windows laptop Chrome supervisor + compressed (`-C`) reverse SSH tunnel
- `bin-linux/seat-state.mjs` — Seat sign-in probe via CDP
