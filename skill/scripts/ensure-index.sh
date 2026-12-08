#!/bin/sh
# Triggers the first index build for the current repo. The index self-manages after this -
# every symondex verb re-hashes changed files and refreshes the database inline - so this script
# only needs to run once (e.g. right after the skill is installed) and is safe to re-run.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
SKILL_DIR="$(dirname "$SCRIPT_DIR")"
SKILL_PARENT="$(dirname "$SKILL_DIR")"

find_binary() {
  for candidate in "$SKILL_PARENT/symondex" "$SKILL_PARENT/symondex.exe" "$SKILL_DIR/symondex" "$SKILL_DIR/symondex.exe"; do
    if [ -x "$candidate" ]; then
      echo "$candidate"
      return 0
    fi
  done

  if command -v symondex >/dev/null 2>&1; then
    command -v symondex
    return 0
  fi

  return 1
}

SYMONDEX_BIN="$(find_binary)" || {
  echo "ensure-index: could not find the symondex binary next to the skill or on PATH; skipping." >&2
  exit 0
}

"$SYMONDEX_BIN" find --limit 1 x >/dev/null 2>&1 || true

exit 0
