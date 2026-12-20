#!/bin/bash
# ---------------------------------------------------------------------------
# Antigravity CLI (agy) for MTK Linux - run agy on the free Gemini Enterprise
# seat (gemini-4-neon via laptop Chrome tunnel) or directly on GAISF (--paid).
#
# Usage:
#   ./run_agy.sh                          TUI on free gemini-4-neon
#   ./run_agy.sh -p "message"             one-shot headless prompt
#   ./run_agy.sh --paid                   TUI on GAISF [PAID] gemini-4-neon (Taiwan-local, no laptop)
#   ./run_agy.sh --model gemini-4-carbon  pick another seat model
#   ./run_agy.sh --login                  wait for & verify the laptop seat sign-in
#   ./run_agy.sh --status                 seat / GAISF / agy status
#   ./run_agy.sh --cdp-port 29417         override tunnel CDP port
# ---------------------------------------------------------------------------
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
CCH="${CCH_BINARY:-$HOME/.cchelper/coding-cli-helper}"
DOMAIN="${MTK_DOMAIN:-oa}"
PORTS_REG="${MTK_PORTS_REG:-/proj/MR_dataset/opencode-mtk/ports.py}"
NODE_BIN=""
for candidate in "$(command -v node || true)" "$HOME/.cchelper/nodejs/bin/node" "$HOME/.local/share/gemini-tunnel-manager/node/bin/node"; do
  if [ -x "$candidate" ] && "$candidate" -e 'process.exit(Number(process.versions.node.split(".")[0]) >= 22 ? 0 : 1)' >/dev/null 2>&1; then
    NODE_BIN="$candidate"
    break
  fi
done
if [ -z "$NODE_BIN" ]; then echo "[FAIL] Node 22+ is required; run Setup server in Gemini Tunnel Manager." >&2; exit 1; fi
export PATH="$(dirname "$NODE_BIN"):$HOME/.local/bin:$PATH"
RUNTIME_DIR="$HOME/.cache/antigravity-mtk"
mkdir -p "$RUNTIME_DIR"

CDP_PORT_SET=0
if [ -n "${MTK_SEAT_CDP_PORT:-}" ]; then CDP_PORT="$MTK_SEAT_CDP_PORT"; CDP_PORT_SET=1; else CDP_PORT=9233; fi
if [ "$CDP_PORT_SET" -eq 0 ]; then
  REG_OUT=""
  for _ in 1 2 3; do
    REG_OUT="$(python3 "$PORTS_REG" 2>/dev/null)" || REG_OUT=""
    [ -n "$REG_OUT" ] && break
    sleep 1
  done
  if [ -n "$REG_OUT" ]; then
    REG_CDP="$(printf '%s\n' "$REG_OUT" | sed -n 's/^CDP=//p' | head -1)"
    [ -n "$REG_CDP" ] && CDP_PORT="$REG_CDP" && CDP_PORT_SET=1
  else
    echo "[WARN] Port registry unavailable ($PORTS_REG); using fallback CDP port $CDP_PORT." >&2
  fi
fi

host_for_domain() {
  case "$1" in
    oa)      echo "mlop-azure-gateway.mediatek.inc" ;;
    swrd|sw) echo "mlop-gateway-sw.mediatek.inc" ;;
    hwrd)    echo "mlop-gateway-hw.mediatek.inc" ;;
    mpd)     echo "mlop-gateway-mpd.mediatek.inc" ;;
    cdomain) echo "mlop-gateway-cd.mediatek.inc" ;;
    rrd)     echo "mlop-gateway-rrd.mediatek.inc" ;;
    psd)     echo "mlop-gateway-psd.mediatek.inc" ;;
    cpc)     echo "mlop-gateway-cpc.mediatek.inc" ;;
    *)       echo "" ;;
  esac
}

seat_state() {
  "$NODE_BIN" "$ROOT/bin-linux/seat-state.mjs" 2>/dev/null || echo none
}

seat_signed_in() { [ "$(seat_state)" = "signed-in" ]; }

chrome_up() { curl -s -m 3 "http://127.0.0.1:$CDP_PORT/json/version" >/dev/null 2>&1; }

# ---------------------------------------------------------------- args
ROUTE="free"
MODEL=""
USER_SET_MODEL=0
DO_LOGIN=0
DO_STATUS=0
ARGS=()

while [ $# -gt 0 ]; do
  case "$1" in
    --paid) ROUTE="paid"; shift ;;
    --free|--seat|--tunnel) ROUTE="free"; shift ;;
    --domain) DOMAIN="$2"; shift 2 ;;
    --cdp-port) CDP_PORT="$2"; CDP_PORT_SET=1; shift 2 ;;
    --login) DO_LOGIN=1; shift ;;
    --status) DO_STATUS=1; shift ;;
    --model) MODEL="$2"; USER_SET_MODEL=1; shift 2 ;;
    --model=*) MODEL="${1#--model=}"; USER_SET_MODEL=1; shift ;;
    *) ARGS+=("$1"); shift ;;
  esac
done
export MTK_SEAT_CDP_PORT="$CDP_PORT"

if [ -z "$MODEL" ]; then
  MODEL="gemini-4-neon"
fi

# ---------------------------------------------------------------- login / status
if [ "$DO_LOGIN" -eq 1 ]; then
  if ! chrome_up; then
    echo "[FAIL] No seat Chrome on 127.0.0.1:$CDP_PORT. On your laptop, run:" >&2
    echo "         laptop/Start_Seat_Tunnel.bat   (add --port $CDP_PORT if you changed it)" >&2
    exit 1
  fi
  echo "[ACTION] Sign in inside the laptop's Chrome window with your MediaTek Google account." >&2
  echo "         Waiting for the signed-in Gemini Enterprise page (up to 10 min) ..." >&2
  last_state=""
  for _ in $(seq 1 120); do
    sleep 5
    state="$(seat_state)"
    if [ "$state" != "$last_state" ] && [ -n "$state" ]; then
      echo "         ... page state: $state" >&2
      last_state="$state"
    fi
    if [ "$state" = "signed-in" ]; then
      echo "[ OK ] The free seat is signed in. Start agy with: $0" >&2
      exit 0
    fi
  done
  echo "[FAIL] Sign-in not detected within 10 minutes; try again." >&2
  exit 1
fi

find_agy() {
  if [ -x "$HOME/.local/bin/agy" ]; then
    echo "$HOME/.local/bin/agy"
  elif command -v agy >/dev/null 2>&1; then
    command -v agy
  else
    echo ""
  fi
}

if [ "$DO_STATUS" -eq 1 ]; then
  if chrome_up; then
    if seat_signed_in; then echo "  Seat tunnel : up on 127.0.0.1:$CDP_PORT, signed in"
    else echo "  Seat tunnel : up on 127.0.0.1:$CDP_PORT, NOT signed in (run with --login)"; fi
  else
    echo "  Seat tunnel : not answering (start laptop/Start_Seat_Tunnel.bat on your laptop)"
  fi
  if [ -x "$CCH" ] && TOKEN="$("$CCH" auth token --tool opencode --domain "$DOMAIN" 2>/dev/null)" && [ -n "$TOKEN" ]; then
    echo "  GAISF       : signed in via cch (domain=$DOMAIN)"
  else
    echo "  GAISF       : not signed in (only needed for --paid)"
  fi
  AGY_FOUND="$(find_agy)"
  if [ -n "$AGY_FOUND" ]; then
    echo "  Antigravity : $($AGY_FOUND --version 2>/dev/null || echo installed) ($AGY_FOUND)"
  else
    echo "  Antigravity : not installed yet (auto-installed on first run)"
  fi
  exit 0
fi

# ---------------------------------------------------------------- checks
if [ ! -x "$NODE_BIN" ]; then
  echo "[FAIL] node not found (checked PATH and $HOME/.cchelper/nodejs/bin/node)." >&2
  exit 1
fi

if [ "$ROUTE" = "paid" ]; then
  if [ ! -x "$CCH" ]; then
    echo "[FAIL] --paid needs cch at $CCH (install coding-cli-helper first)." >&2
    exit 1
  fi
  if ! TOKEN="$("$CCH" auth token --tool opencode --domain "$DOMAIN" 2>/dev/null)" || [ -z "$TOKEN" ]; then
    echo "[ACTION] Not signed in to GAISF; running 'cch auth login --tool opencode --domain $DOMAIN'..." >&2
    "$CCH" auth login --tool opencode --domain "$DOMAIN"
    TOKEN="$("$CCH" auth token --tool opencode --domain "$DOMAIN")"
    [ -n "$TOKEN" ] || { echo "[FAIL] no GAISF token for domain $DOMAIN" >&2; exit 1; }
  fi
else
  if ! chrome_up; then
    echo "[FAIL] No seat Chrome on 127.0.0.1:$CDP_PORT. On your laptop, run:" >&2
    echo "         laptop/Start_Seat_Tunnel.bat   (keep its window open)" >&2
    exit 1
  fi
  for _ in $(seq 1 18); do
    state="$(seat_state)"
    if [ "$state" = "cert-err" ]; then
      echo "[FAIL] The seat page hits a certificate error - is the laptop Chrome healthy?" >&2
      exit 1
    fi
    if [ "$state" = "signed-in" ] || [ "$state" = "signin" ]; then break; fi
    sleep 5
  done
  if ! seat_signed_in; then
    echo "[WARN] The seat is not signed in; free models will fail." >&2
    echo "       Start the tunnel, sign in inside the laptop Chrome window, then run: $0 --login" >&2
  fi
fi

# ---------------------------------------------------------------- install agy
AGY_BIN="$(find_agy)"
if [ -z "$AGY_BIN" ]; then
  echo "[INFO] Installing Antigravity CLI (one-time, to ~/.local/bin/agy) ..." >&2
  TMP_INSTALLER="$RUNTIME_DIR/.tmp-agy-install.$$.sh"
  curl -fsSL -m 120 https://antigravity.google/cli/install.sh -o "$TMP_INSTALLER" \
    || { rm -f "$TMP_INSTALLER"; echo "[FAIL] could not download Antigravity CLI installer." >&2; exit 1; }
  bash "$TMP_INSTALLER" -d "$HOME/.local/bin" || { rm -f "$TMP_INSTALLER"; echo "[FAIL] Antigravity CLI install failed." >&2; exit 1; }
  rm -f "$TMP_INSTALLER"
  AGY_BIN="$HOME/.local/bin/agy"
fi

# ---------------------------------------------------------------- start relay
export CCH_BINARY="$CCH"
export AUTHGATE_DOMAIN="$DOMAIN"
if [ -z "${MTK_GAI_HOST:-}" ]; then
  HOST="$(host_for_domain "$DOMAIN")"
  [ -n "$HOST" ] && export MTK_GAI_HOST="$HOST"
fi
export MTK_AGY_MODE="$ROUTE"
export MTK_AGY_RELAY_PORT="${MTK_AGY_RELAY_PORT:-0}"

PORT_FILE="$RUNTIME_DIR/agy-relay.$$.port"
LOG_FILE="$RUNTIME_DIR/agy-relay.$$.log"
SETTINGS_FILE="$RUNTIME_DIR/agy-settings.$$.json"
rm -f "$PORT_FILE" "$SETTINGS_FILE"

RELAY_PID=""
cleanup() {
  if [ -n "$RELAY_PID" ] && kill -0 "$RELAY_PID" 2>/dev/null; then
    kill "$RELAY_PID" 2>/dev/null || true
  fi
  rm -f "$PORT_FILE" "$SETTINGS_FILE"
}
trap cleanup EXIT INT TERM

MTK_AGY_PORT_FILE="$PORT_FILE" "$NODE_BIN" "$ROOT/relay/agy-relay.mjs" 2>"$LOG_FILE" &
RELAY_PID=$!

RELAY_PORT=""
for _ in $(seq 1 50); do
  if ! kill -0 "$RELAY_PID" 2>/dev/null; then
    echo "[FAIL] agy-relay exited unexpectedly. Log:" >&2
    cat "$LOG_FILE" >&2
    exit 1
  fi
  if [ -s "$PORT_FILE" ]; then
    RELAY_PORT="$(cat "$PORT_FILE")"
    if curl -s -m 2 "http://127.0.0.1:$RELAY_PORT/health" >/dev/null 2>&1; then
      break
    fi
  fi
  sleep 0.1
done

if [ -z "$RELAY_PORT" ]; then
  echo "[FAIL] agy-relay did not become ready in time. Log:" >&2
  cat "$LOG_FILE" >&2
  exit 1
fi

# Generate per-run settings so ~/.gemini/antigravity-cli/settings.json stays clean.
cat > "$SETTINGS_FILE" <<EOF
{
  "modelProvider": "gemini",
  "model": "$MODEL",
  "customModelsConfig": {
    "customModels": {
      "gemini-4-neon": {
        "modelName": "gemini-api://gemini-4-neon",
        "label": "Gemini 4 Neon ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-4-argon": {
        "modelName": "gemini-api://gemini-4-argon",
        "label": "Gemini 4 Argon ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-4-hydrogen": {
        "modelName": "gemini-api://gemini-4-hydrogen",
        "label": "Gemini 4 Hydrogen ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-4-carbon": {
        "modelName": "gemini-api://gemini-4-carbon",
        "label": "Gemini 4 Carbon ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-3.8-flash": {
        "modelName": "gemini-api://gemini-3.8-flash",
        "label": "Gemini 3.8 Flash ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-3.7-flash": {
        "modelName": "gemini-api://gemini-3.7-flash",
        "label": "Gemini 3.7 Flash ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-3.5-flash": {
        "modelName": "gemini-api://gemini-3.5-flash",
        "label": "Gemini 3.5 Flash ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      },
      "gemini-3.1-pro-preview": {
        "modelName": "gemini-api://gemini-3.1-pro-preview",
        "label": "Gemini 3.1 Pro Preview ($ROUTE)",
        "toolFormatterType": "TOOL_FORMATTER_TYPE_NONE"
      }
    }
  }
}
EOF

# Ensure localhost bypasses any corporate HTTP proxy
for v in NO_PROXY no_proxy; do
  cur="${!v:-}"
  case ",$cur," in
    *,127.0.0.1,*) ;;
    *) export "$v=${cur:+$cur,}localhost,127.0.0.1,::1" ;;
  esac
done

export GOOGLE_GEMINI_BASE_URL="http://127.0.0.1:$RELAY_PORT"
export GEMINI_API_KEY="mtk-agy-relay"

echo "[ OK ] Starting Antigravity CLI ($($AGY_BIN --version 2>/dev/null || echo agy)) on $MODEL [route=$ROUTE, relay=127.0.0.1:$RELAY_PORT]" >&2

"$AGY_BIN" --settings "$SETTINGS_FILE" --model "$MODEL" "${ARGS[@]}"
