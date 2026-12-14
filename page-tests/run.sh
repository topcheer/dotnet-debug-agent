#!/bin/sh
set -eu

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUT="$SCRIPT_DIR/page.html"

CHAT_PAGE_OUT="$OUT" dotnet test "$REPO_ROOT/tests/DebugAgent.Tests/DebugAgent.Tests.csproj" \
  --filter "FullyQualifiedName~ExportChatPageHtmlForPageTests" \
  --verbosity minimal

node --test "$SCRIPT_DIR/"
