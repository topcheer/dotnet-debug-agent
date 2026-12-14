#!/bin/sh
# M8 rule K9: key dump of the contracted tools of dotnet-debug-agent. Not shipped with the package.
#
# Runs every contracted tool this port has once, through the path the engine uses (M5 timeout, M3
# redaction, M6 budget), and writes {"<tool name>": ["top-level key", ...]} to the file named by
# DEBUG_AGENT_KEYS_OUT (a tool that did not answer is null). The file is also printed to stdout.
#
# Usage (from anywhere), on a throwaway export (git archive) or on the checkout itself; no network
# is needed (xunit and the test host come from the NuGet cache):
#
#   M8_CONTRACTS=/path/contracts.json DEBUG_AGENT_KEYS_OUT=/path/dotnet-debug-agent.json \
#     sh scripts/m8_key_dump.sh [source dir]
#
#   source dir   default: the repository this script lives in
#   M8_GAPS      optional path to gaps.json: tools the port has to add are dumped even before the
#                contract's port list names the port
#
# m8_key_dump.cs is copied into the test project as ZzM8KeyDump.cs, only that class runs, and the copy
# is removed again (trap on exit). Build output (bin, obj) lands only inside the source tree.
# When the net8.0 runtime is not installed, the newest Microsoft.AspNetCore.App runtime is used, the way
# AGENTS.md documents: -p:TestFramework=net<N>.0 -p:TestHostVersion=<N>.0.0.
set -eu

HERE="$(cd "$(dirname "$0")" && pwd)"
SRC="${1:-$(cd "$HERE/.." && pwd)}"
SRC="$(cd "$SRC" && pwd)"
: "${M8_CONTRACTS:?M8_CONTRACTS must name docs/design/probes/m8/contracts.json}"
: "${DEBUG_AGENT_KEYS_OUT:?DEBUG_AGENT_KEYS_OUT must name the file to write}"

if [ ! -f "$SRC/tests/DebugAgent.Tests/DebugAgent.Tests.csproj" ]; then
  echo "not a dotnet-debug-agent source tree: $SRC" >&2
  exit 2
fi
if [ ! -f "$M8_CONTRACTS" ]; then
  echo "contracts file not found: $M8_CONTRACTS" >&2
  exit 2
fi

CLASS="ZzM8KeyDump"
DST="$SRC/tests/DebugAgent.Tests/$CLASS.cs"
LOG="$(mktemp -t m8keys-dotnet-log)"
trap 'rm -f "$DST" "$LOG"' EXIT INT TERM
if [ -e "$DST" ]; then
  echo "refusing to overwrite $DST" >&2
  exit 2
fi
cp "$HERE/m8_key_dump.cs" "$DST"

HOST_ARGS=""
if ! dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 8\.'; then
  MAJOR="$(dotnet --list-runtimes | sed -n 's/^Microsoft.AspNetCore.App \([0-9][0-9]*\)\..*/\1/p' | sort -n | tail -1)"
  if [ -z "$MAJOR" ]; then
    echo "no Microsoft.AspNetCore.App runtime is installed" >&2
    exit 2
  fi
  HOST_ARGS="-p:TestFramework=net${MAJOR}.0 -p:TestHostVersion=${MAJOR}.0.0"
  echo "test host: net${MAJOR}.0 (the net8.0 runtime is not installed)" >&2
fi

status=0
export M8_CONTRACTS DEBUG_AGENT_KEYS_OUT
[ -n "${M8_GAPS:-}" ] && export M8_GAPS
# shellcheck disable=SC2086 # HOST_ARGS is a word list on purpose
dotnet test "$SRC/tests/DebugAgent.Tests/DebugAgent.Tests.csproj" \
  --filter "FullyQualifiedName~$CLASS" $HOST_ARGS -v q >"$LOG" 2>&1 || status=$?

if [ "$status" -ne 0 ] || [ ! -s "$DEBUG_AGENT_KEYS_OUT" ]; then
  echo "key dump failed (exit $status); last log lines:" >&2
  grep -vE '^\s*$' "$LOG" | tail -30 >&2 || true
  exit 1
fi
cat "$DEBUG_AGENT_KEYS_OUT"
