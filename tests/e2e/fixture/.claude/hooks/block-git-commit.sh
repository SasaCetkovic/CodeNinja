#!/usr/bin/env bash
# PreToolUse hook (Claude Code format): blocks `git commit` and `git push` run through the Bash tool.
# Reads the hook payload (JSON) on stdin; exit 2 with the reason on stderr denies the call.
set -euo pipefail

payload="$(cat)"
tool_name="$(jq -r '.tool_name // empty' <<<"$payload")"
[[ "$tool_name" == "Bash" ]] || exit 0

command="$(jq -r '.tool_input.command // empty' <<<"$payload")"
if grep -Eq '(^|[^[:alnum:]_-])git([[:space:]]+-[^[:space:]]+([[:space:]]+[^-[:space:]][^[:space:]]*)?)*[[:space:]]+(commit|push)([^[:alnum:]_-]|$)' <<<"$command"; then
  echo "Blocked by project policy: commits and pushes are made by the maintainer. Leave your changes uncommitted." >&2
  exit 2
fi
exit 0
