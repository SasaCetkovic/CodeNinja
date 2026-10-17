#!/usr/bin/env bash
# Runs, from the repository root and stopping at the first failing step, the warning-free build of CodeNinja.slnx,
# its xunit tests and the e2e harness self-tests (tests/e2e/harness). The fixture's own tests
# (tests/e2e/fixture/TextStats.slnx) are not run here; they run in the e2e image build (--docker). The harness tests
# that start codeninja use the tool packed from the current source into e2e-out/tools (gitignored; not /tmp: /tmp can
# be a small tmpfs and the install is ~700 MB). With --aot they run once more against the Native AOT binary published
# into e2e-out/aot (docs/native-aot.md). Works from any directory; see --help.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: tests/run-all.sh [--no-tool] [--aot] [--docker]

Runs from the repository root and stops at the first failing step:
  build    dotnet build CodeNinja.slnx -warnaserror
  test     dotnet test CodeNinja.slnx; without pwsh on PATH, the PowerShell tests that run the real pwsh are
           skipped, with a note on stderr (pwsh is not a prerequisite)
  tool     pack src/CodeNinja and install it into e2e-out/tools (emptied first; local package only)
  harness  python3 -m unittest discover -s tests/e2e/harness, with CODENINJA_CMD set to the installed tool;
           any skipped test fails this step (except with --no-tool)
  aot      publish src/CodeNinja with Native AOT for the host RID into e2e-out/aot (emptied first; the publish
           output goes to e2e-out/aot/publish.log), then run the harness again with CODENINJA_CMD set to the native
           binary; any IL warning other than TreeSitter's known MarshalArrayItem ones, or any skipped test, fails
           this step (only with --aot; needs a C toolchain, clang or gcc, to link; see docs/native-aot.md)
  docker   docker build -f tests/e2e/Dockerfile -t codeninja-e2e .   (only with --docker; this image build
           also runs the fixture's tests, tests/e2e/fixture/TextStats.slnx)

Options:
  --no-tool   skip the tool step; the harness tests that need codeninja are skipped (E2E_SKIP_CODENINJA=1)
              in the harness step (the aot step still runs them all against the native binary)
  --aot       also run the aot step; fails when neither clang nor gcc is on PATH
  --docker    also build the e2e image, tagged codeninja-e2e; fails when docker is not on PATH
  -h, --help  show this help
EOF
}

no_tool=0
aot=0
docker=0
for arg in "$@"; do
  case "$arg" in
    --no-tool) no_tool=1 ;;
    --aot) aot=1 ;;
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
if [[ $aot -eq 1 ]] && ! command -v clang >/dev/null 2>&1 && ! command -v gcc >/dev/null 2>&1; then
  echo "missing prerequisite: clang or gcc (--aot links the native binary)" >&2
  missing=1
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
AOT="$ROOT/e2e-out/aot"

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

# unittest reports on stderr: copy stderr to a log (stdout is left as is) and fail on any skip, since with codeninja
# available every harness test must run
harness_all() {  # harness_all <log> <what codeninja is>
  mkdir -p "$ROOT/e2e-out"
  { python3 -m unittest discover -s tests/e2e/harness 2>&1 1>&3 | tee "$1" >&2; } 3>&1
  if grep -Eq '^OK \(.*skipped=' "$1"; then
    echo "run-all: the harness skipped tests although $2 (see $1)" >&2
    exit 1
  fi
}

begin harness "python3 -m unittest discover -s tests/e2e/harness"
if [[ $no_tool -eq 1 ]]; then
  python3 -m unittest discover -s tests/e2e/harness
else
  harness_all "$ROOT/e2e-out/run-all-harness.log" "the tool is installed"
fi

if [[ $aot -eq 1 ]]; then
  begin aot "publish codeninja with Native AOT into e2e-out/aot and run the harness against it"
  # Emptied first so the binary is always the current source; the build's intermediate files stay in there too
  rm -rf -- "$AOT"
  mkdir -p "$AOT"
  aot_log="$AOT/publish.log"
  # TrimmerSingleWarn=false lists every trim and AOT warning by call site rather than one summary per assembly, so a new
  # one (a product call site, or a package bump) fails the step; only TreeSitter.DotNet's known MarshalArrayItem ones
  # may remain (docs/native-aot.md)
  dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -p:TrimmerSingleWarn=false \
    --artifacts-path "$AOT/build" -o "$AOT/bin" 2>&1 | tee "$aot_log"
  unexpected="$(grep "warning IL" "$aot_log" | grep -v MarshalArrayItem | sort -u || true)"
  if [[ -n $unexpected ]]; then
    echo "run-all: the Native AOT publish has IL warnings other than TreeSitter's MarshalArrayItem ones (see $aot_log):" >&2
    printf '%s\n' "$unexpected" >&2
    exit 1
  fi
  CODENINJA_CMD="$(python3 -c 'import shlex, sys; print(shlex.quote(sys.argv[1]))' "$AOT/bin/CodeNinja")"
  export CODENINJA_CMD
  unset E2E_SKIP_CODENINJA
  harness_all "$ROOT/e2e-out/run-all-aot-harness.log" "the native binary is published"
fi

if [[ $docker -eq 1 ]]; then
  begin docker "docker build -f tests/e2e/Dockerfile -t codeninja-e2e ."
  docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
fi

step=""
if [[ $no_tool -eq 1 && $aot -eq 1 ]]; then
  printf '\nrun-all: all steps passed (codeninja harness tests skipped in the harness step: --no-tool; run in the aot step)\n'
elif [[ $no_tool -eq 1 ]]; then
  printf '\nrun-all: all steps passed (codeninja harness tests skipped: --no-tool)\n'
else
  printf '\nrun-all: all steps passed\n'
fi
