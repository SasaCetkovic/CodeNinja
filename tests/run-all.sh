#!/usr/bin/env bash
# Runs, from the repository root and stopping at the first failing step, the warning-free build of CodeNinja.slnx,
# its xunit tests, the offline outcome tests (tests/evals) and the e2e harness self-tests. The fixture's own tests
# (tests/e2e/fixture/TextStats.slnx) are not run here; they run in the e2e image build (--docker). The harness tests
# that start codeninja use the tool packed from the current source into e2e-out/tools (gitignored; not /tmp: /tmp can
# be a small tmpfs). With --aot they run once more against the Native AOT binary published
# into e2e-out/aot, whose CLI output must equal the tool's (docs/native-aot.md). Works from any directory; see --help.
set -euo pipefail

usage() {
  cat <<'EOF'
Usage: tests/run-all.sh [--no-tool] [--aot] [--docker]

Runs from the repository root and stops at the first failing step:
  build    dotnet build CodeNinja.slnx -warnaserror
  test     dotnet test CodeNinja.slnx; pwsh is required for the packaged and Native AOT harnesses.
           With --no-tool alone, tests that run the real pwsh are skipped if it is missing.
  evals    python3 -B -m unittest discover -s tests/evals -v (Python 3.11+ with SQLite). Uses the Debug build
           and a loopback fake provider, including with --no-tool; never runs live evaluations.
  gateway  run the in-memory isolation gateway tests (no Docker or network required)
  tool     pack src/CodeNinja and install it into e2e-out/tools (emptied first; local package only); fails unless
           the installed tool's CodeNinja.runtimeconfig.json turns reflection-based System.Text.Json off
  harness  python3 -m unittest discover -s tests/e2e/harness -v, with CODENINJA_CMD set to the installed tool; the
           report (one line per test) is copied to e2e-out/run-all-harness.log, and any skipped test fails this step
           (except with --no-tool)
  aot      publish src/CodeNinja with Native AOT for the host RID into e2e-out/aot (emptied first; the publish
           output goes to e2e-out/aot/publish.log), then run the harness again (report: e2e-out/run-all-aot-harness.log)
           with CODENINJA_CMD set to the native binary and, when the tool step ran, E2E_REFERENCE_CMD set to the tool,
           so test_cli.py requires the same exit code, stdout, stderr and written files from both for --version,
           --help, prompt list, profiles and profiles defaults, and the same exit code, stdout and operator log
           entries for its logging.file one-shot (with --no-tool, a note says nothing is compared). Fails unless the
           IL warnings are exactly TreeSitter's known IL3050 and IL2091 on MarshalArrayItem, on any other warning in
           the publish log (CS, NETSDK, MSB or NU: the publish builds Release without -warnaserror), when the output
           holds a managed CodeNinja.dll or CodeNinja.runtimeconfig.json or no executable CodeNinja, or on any skipped
           test (only with --aot; needs a C toolchain, clang or gcc, to link, and on Linux objcopy or llvm-objcopy
           to strip the symbols; see docs/native-aot.md)
  docker   docker build -f tests/e2e/Dockerfile -t codeninja-e2e .   (only with --docker; this image build
           also runs the fixture's tests, tests/e2e/fixture/TextStats.slnx)

Options:
  --no-tool   skip the tool step; the harness tests that need codeninja are skipped (E2E_SKIP_CODENINJA=1)
              in the harness step (the aot step still runs them all against the native binary, but has no tool
              to compare its CLI output with)
  --aot       also run the aot step; fails when neither clang nor gcc is on PATH, or on Linux when neither objcopy
              nor llvm-objcopy is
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

# Only the aot step sets it, to the tool it has just installed
unset E2E_REFERENCE_CMD

# Prerequisites, all checked before anything is built
missing=0
for cmd in dotnet python3 jq git bash rg; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "missing prerequisite: $cmd" >&2
    missing=1
  fi
done
if command -v python3 >/dev/null 2>&1 && ! python3 -c 'import sqlite3, sys; sys.exit(sys.version_info < (3, 11))'; then
  echo "missing prerequisite: python3 >= 3.11 with sqlite3 (offline evals)" >&2
  missing=1
fi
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
if [[ $aot -eq 1 && $(uname -s) == Linux ]] && ! command -v objcopy >/dev/null 2>&1 && ! command -v llvm-objcopy >/dev/null 2>&1; then
  echo "missing prerequisite: objcopy or llvm-objcopy (--aot on Linux strips the binary's symbols into CodeNinja.dbg)" >&2
  missing=1
fi
if [[ $docker -eq 1 ]] && ! command -v docker >/dev/null 2>&1; then
  echo "missing prerequisite: docker (--docker needs docker on PATH)" >&2
  missing=1
fi
# Both binary harnesses reject skips, including the test that invokes a real PowerShell.
if ! command -v pwsh >/dev/null 2>&1; then
  if [[ $no_tool -eq 0 || $aot -eq 1 ]]; then
    echo "missing prerequisite: pwsh (required by the packaged and Native AOT harnesses; use --no-tool alone to skip them)" >&2
    missing=1
  else
    echo "run-all: pwsh is not on PATH: the PowerShell tests that run the real pwsh are skipped" >&2
  fi
fi
if [[ $missing -ne 0 ]]; then
  exit 1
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

begin evals "python3 -B -m unittest discover -s tests/evals -v"
python3 -B -m unittest discover -s tests/evals -v

begin gateway "python3 -B -m unittest discover -s tests/isolation -v"
python3 -B -m unittest discover -s tests/isolation -v

if [[ $no_tool -eq 1 ]]; then
  echo
  echo "run-all: --no-tool: the harness tests that need codeninja are skipped (no tool is packed or installed)"
  export E2E_SKIP_CODENINJA=1
else
  begin tool "pack and install codeninja into e2e-out/tools"
  # Empty first so rebuilding the same version always installs the current source.
  rm -rf -- "$TOOLS"
  dotnet pack src/CodeNinja -c Release -o "$TOOLS/nupkg"
  cat > "$TOOLS/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="local" value="$TOOLS/nupkg" /></packageSources></configuration>
EOF
  dotnet tool install codeninja --tool-path "$TOOLS/bin" --configfile "$TOOLS/nuget.config"
  # The tool runs with reflection-based System.Text.Json off, as the native binary does (docs/native-aot.md)
  runtimeconfig=("$TOOLS"/bin/.store/codeninja/*/codeninja*/*/tools/net11.0/*/CodeNinja.runtimeconfig.json)
  reflection_switch='.runtimeOptions.configProperties["System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault"]'
  if [[ ${#runtimeconfig[@]} -ne 1 || ! -f ${runtimeconfig[0]} ]] ||
    [[ "$(jq "$reflection_switch" "${runtimeconfig[0]}")" != false ]]; then
    echo "run-all: the installed tool's CodeNinja.runtimeconfig.json does not set System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault to false (${runtimeconfig[*]})" >&2
    exit 1
  fi
  # The harness splits CODENINJA_CMD with shlex; quoting leaves an ordinary absolute path unchanged
  CODENINJA_CMD="$(python3 -c 'import shlex, sys; print(shlex.quote(sys.argv[1]))' "$TOOLS/bin/codeninja")"
  export CODENINJA_CMD
  unset E2E_SKIP_CODENINJA
fi

# unittest reports on stderr: copy stderr to a log (stdout is left as is), verbose so the log names each test that ran,
# and fail on any skip, since with codeninja available every harness test must run
harness_all() {  # harness_all <log> <what codeninja is>
  mkdir -p "$ROOT/e2e-out"
  { python3 -m unittest discover -s tests/e2e/harness -v 2>&1 1>&3 | tee "$1" >&2; } 3>&1
  if grep -Eq '^OK \(.*skipped=' "$1"; then
    echo "run-all: the harness skipped tests although $2 (see $1)" >&2
    exit 1
  fi
}

begin harness "python3 -m unittest discover -s tests/e2e/harness -v"
if [[ $no_tool -eq 1 ]]; then
  python3 -m unittest discover -s tests/e2e/harness -v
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
  # Exactly the known pair, so a new warning fails and so does a change to the pair, which the doc describes
  warnings="$(grep "warning IL" "$aot_log" | sort -u || true)"
  if [[ $(grep -c . <<<"$warnings") -ne 2 ]] ||
    [[ $(grep -c 'warning IL3050: TreeSitter\.Native\.MarshalArrayItem<T>' <<<"$warnings") -ne 1 ]] ||
    [[ $(grep -c 'warning IL2091: TreeSitter\.Native\.MarshalArrayItem<T>' <<<"$warnings") -ne 1 ]]; then
    echo "run-all: the Native AOT publish's IL warnings are not exactly TreeSitter's IL3050 and IL2091 on MarshalArrayItem (see $aot_log; when the set changes, update docs/native-aot.md#treesitter-warning):" >&2
    printf '%s\n' "${warnings:-(no IL warnings: did the AOT compiler run?)}" >&2
    exit 1
  fi
  # The publish builds Release without -warnaserror (it would turn the known IL pair into errors), so every other
  # warning family is denied here: a compiler (CS), SDK (NETSDK), MSBuild (MSB) or NuGet (NU) warning that shows up only
  # in the Release or AOT build must fail as it does in the Debug build step
  other_warnings="$(grep -E 'warning (CS|NETSDK|MSB|NU)[0-9]+' "$aot_log" | sort -u || true)"
  if [[ -n $other_warnings ]]; then
    echo "run-all: the Native AOT publish has warnings other than the known IL pair (see $aot_log):" >&2
    printf '%s\n' "$other_warnings" >&2
    exit 1
  fi
  # A native build: no managed entry assembly or runtimeconfig, and an executable binary
  for managed in "$AOT/bin/CodeNinja.dll" "$AOT/bin/CodeNinja.runtimeconfig.json"; do
    if [[ -e $managed ]]; then
      echo "run-all: $managed exists: the publish is not a Native AOT build" >&2
      exit 1
    fi
  done
  if [[ ! -f $AOT/bin/CodeNinja || ! -x $AOT/bin/CodeNinja ]]; then
    echo "run-all: $AOT/bin/CodeNinja is not an executable file: the publish produced no native binary" >&2
    exit 1
  fi
  # test_cli.py compares the binary's CLI output with the tool's
  if [[ $no_tool -eq 0 ]]; then
    E2E_REFERENCE_CMD="$CODENINJA_CMD"
    export E2E_REFERENCE_CMD
  else
    echo "run-all: --no-tool: no tool to compare with, so the binary's CLI output is not compared (E2E_REFERENCE_CMD unset)"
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
