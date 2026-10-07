#!/usr/bin/env bash
# Runs, from the repository root and stopping at the first failing step, the warning-free build of CodeNinja.slnx,
# its xunit tests and the e2e harness self-tests (tests/e2e/harness). The fixture's own tests
# (tests/e2e/fixture/TextStats.slnx) are not run here; they run in the e2e image build (--docker). The harness tests
# that start codeninja use the tool packed from the current source into e2e-out/tools (gitignored; not /tmp: /tmp can
# be a small tmpfs and the install is ~700 MB). Works from any directory; see --help.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: tests/run-all.sh [--no-tool] [--docker]

Runs from the repository root and stops at the first failing step:
  build    dotnet build CodeNinja.slnx -warnaserror
  test     dotnet test CodeNinja.slnx; without pwsh on PATH, the PowerShell tests that run the real pwsh are
           skipped, with a note on stderr (pwsh is not a prerequisite)
  tool     pack src/CodeNinja and install it into e2e-out/tools (emptied first; local package only)
  harness  python3 -m unittest discover -s tests/e2e/harness, with CODENINJA_CMD set to the installed tool;
           any skipped test fails this step (except with --no-tool)
  docker   docker build -f tests/e2e/Dockerfile -t codeninja-e2e .   (only with --docker; this image build
           also runs the fixture's tests, tests/e2e/fixture/TextStats.slnx)

Options:
  --no-tool   skip the tool step; the harness tests that need codeninja are skipped (E2E_SKIP_CODENINJA=1)
  --docker    also build the e2e image, tagged codeninja-e2e; fails when docker is not on PATH
  -h, --help  show this help
EOF
}

no_tool=0
docker=0
for arg in "$@"; do
  case "$arg" in
    --no-tool) no_tool=1 ;;
    --docker) docker=1 ;;
    -h | --help) usage; exit 0 ;;
    *) echo "run-all: unknown argument: $arg" >&2; usage >&2; exit 2 ;;
  esac
done

# Prerequisites, all checked before anything is built
missing=0
for cmd in dotnet python3 jq git bash rg; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "missing prerequisite: $cmd" >&2
    missing=1
  fi
done
if command -v rg >/dev/null 2>&1; then
  rg_version="$(rg --version 2>/dev/null || true)"
  rg_version="${rg_version%%$'\n'*}"
  rg_pattern='^ripgrep ([0-9]+)\.'
  if [[ ! $rg_version =~ $rg_pattern ]] || (( 10#${BASH_REMATCH[1]} < 15 )); then
    echo "missing prerequisite: rg >= 15 (found: ${rg_version:-no version output})" >&2
    missing=1
  fi
fi
if [[ $docker -eq 1 ]] && ! command -v docker >/dev/null 2>&1; then
  echo "missing prerequisite: docker (--docker needs docker on PATH)" >&2
  missing=1
fi
if [[ $missing -ne 0 ]]; then
  exit 1
fi
# Not a prerequisite: without it only the tests that run the real pwsh skip
if ! command -v pwsh >/dev/null 2>&1; then
  echo "run-all: pwsh is not on PATH: the PowerShell tests that run the real pwsh are skipped" >&2
fi

ROOT="$(CDPATH='' cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
cd "$ROOT"
TOOLS="$ROOT/e2e-out/tools"

# The step being run; a failing command exits (set -e) and the trap names the step.
step=""
trap 'rc=$?; if [[ $rc -ne 0 && -n $step ]]; then echo "run-all: step failed: $step (exit $rc)" >&2; fi' EXIT
begin() {  # begin <step> <what it runs>
  step="$1"
  printf '\n==> %s: %s\n' "$1" "$2"
}

begin build "dotnet build CodeNinja.slnx -warnaserror"
dotnet build CodeNinja.slnx -warnaserror

begin test "dotnet test CodeNinja.slnx"
dotnet test CodeNinja.slnx

if [[ $no_tool -eq 1 ]]; then
  echo
  echo "run-all: --no-tool: the harness tests that need codeninja are skipped (no tool is packed or installed)"
  export E2E_SKIP_CODENINJA=1
else
  begin tool "pack and install codeninja into e2e-out/tools"
  # Emptied first so the install is always the current source (the package version is fixed at 0.1.0)
  rm -rf -- "$TOOLS"
  dotnet pack src/CodeNinja -c Release -o "$TOOLS/nupkg"
  cat > "$TOOLS/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="local" value="$TOOLS/nupkg" /></packageSources></configuration>
EOF
  dotnet tool install codeninja --tool-path "$TOOLS/bin" --configfile "$TOOLS/nuget.config"
  # The harness splits CODENINJA_CMD with shlex; quoting leaves an ordinary absolute path unchanged
  CODENINJA_CMD="$(python3 -c 'import shlex, sys; print(shlex.quote(sys.argv[1]))' "$TOOLS/bin/codeninja")"
  export CODENINJA_CMD
  unset E2E_SKIP_CODENINJA
fi

begin harness "python3 -m unittest discover -s tests/e2e/harness"
if [[ $no_tool -eq 1 ]]; then
  python3 -m unittest discover -s tests/e2e/harness
else
  # unittest reports on stderr: copy stderr to a log (stdout is left as is) and fail on any skip, since with the tool
  # installed every harness test must run
  harness_log="$ROOT/e2e-out/run-all-harness.log"
  { python3 -m unittest discover -s tests/e2e/harness 2>&1 1>&3 | tee "$harness_log" >&2; } 3>&1
  if grep -Eq '^OK \(.*skipped=' "$harness_log"; then
    echo "run-all: the harness skipped tests although the tool is installed (see $harness_log)" >&2
    exit 1
  fi
fi

if [[ $docker -eq 1 ]]; then
  begin docker "docker build -f tests/e2e/Dockerfile -t codeninja-e2e ."
  docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
fi

step=""
if [[ $no_tool -eq 1 ]]; then
  printf '\nrun-all: all steps passed (codeninja harness tests skipped: --no-tool)\n'
else
  printf '\nrun-all: all steps passed\n'
fi
