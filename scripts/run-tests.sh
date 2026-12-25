#!/usr/bin/env bash
# Parallel batch test runner. Spawns one `dotnet test` process per test project
# via xargs -P. Requires a prior `dotnet build` unless --build is passed.

set -euo pipefail

cd "$(dirname "$0")/.."

config="Debug"
framework=""
jobs=8
do_build=0
filter=""
project_pattern=""
settings="tests/frameflow.runsettings"
use_settings=1
use_blame=0
check_corpus=0
show_skips=0
keep_logs=0

usage() {
  cat <<'EOF'
Usage: scripts/run-tests.sh [options]

Options:
  --build                    Build FrameFlow.slnx first (-p:FrameFlowLocalFeedDisable=true)
  -c, --configuration <cfg>  Build/test configuration (Debug or Release; default: Debug)
  -f, --framework <tfm>      Target framework (default: net10.0)
  -j, --jobs <N>             Parallel test processes (default: 8)
  --project <regex>          Only run test csproj paths matching regex (before discovery)
  --filter <expr>            Pass --filter <expr> to dotnet test
  --settings <path>          Runsettings file (default: tests/frameflow.runsettings if present)
  --no-settings              Do not pass --settings to dotnet test
  --blame                    Add --blame-hang-timeout 5m --blame-crash
  --check-corpus             Fail if corpus sentinel tests (Release) or PassiveResourceUseTests
                             (Debug) did not pass expected counts
  --show-skips               Print per-assembly skip counts when skips > 0
  --keep-logs                Keep per-assembly failure logs directory printed on stdout
  -h, --help                 Show this help
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --build) do_build=1; shift ;;
    -c|--configuration) config="$2"; shift 2 ;;
    -f|--framework) framework="$2"; shift 2 ;;
    -j|--jobs) jobs="$2"; shift 2 ;;
    --project) project_pattern="$2"; shift 2 ;;
    --filter) filter="$2"; shift 2 ;;
    --settings) settings="$2"; use_settings=1; shift 2 ;;
    --no-settings) use_settings=0; shift ;;
    --blame) use_blame=1; shift ;;
    --check-corpus) check_corpus=1; shift ;;
    --show-skips) show_skips=1; shift ;;
    --keep-logs) keep_logs=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

if [ "$do_build" -eq 1 ]; then
  echo "==> dotnet build FrameFlow.slnx -c ${config}"
  dotnet build FrameFlow.slnx --configuration "$config" -p:FrameFlowLocalFeedDisable=true -nologo -clp:NoSummary -v:q
fi

# Collect candidate csprojs, applying --project before spawning msbuild evaluations.
candidates=()
for csproj in tests/*/*.csproj; do
  [ -e "$csproj" ] || continue
  if [ -n "$project_pattern" ] && ! printf '%s\n' "$csproj" | grep -qE "$project_pattern"; then
    continue
  fi
  candidates+=( "$csproj" )
done

if [ "${#candidates[@]}" -eq 0 ]; then
  echo "error: no test projects matched${project_pattern:+ pattern '$project_pattern'}." >&2
  exit 2
fi

# Evaluate IsTestProject and TargetFramework via MSBuild so support libraries are skipped
# and platform-specific TFMs (e.g. net10.0-windows10.0.18362.0) run cleanly.
entries=()
while read -r is_test tfm csproj; do
  csproj=$(printf '%s' "$csproj" | tr -d '\r')
  is_test=$(printf '%s' "$is_test" | tr -d '\r')
  tfm=$(printf '%s' "$tfm" | tr -d '\r')
  if [ "$is_test" = "false" ]; then
    echo "==> skipping ${csproj} (IsTestProject=false)"
  else
    entries+=( "${tfm}|${csproj}" )
  fi
done < <(
  printf '%s\n' "${candidates[@]}" \
    | xargs -P "$jobs" -I{} bash -c '
        props=$(dotnet msbuild "$1" -getProperty:IsTestProject,TargetFramework -p:Configuration="$3" ${2:+-p:TargetFramework="$2"} -nologo 2>/dev/null | tr -d "\r")
        is_test=$(printf "%s\n" "$props" | awk -F"\"" "/\"IsTestProject\"/{print \$4}" | tr "[:upper:]" "[:lower:]")
        tfm=$(printf "%s\n" "$props" | awk -F"\"" "/\"TargetFramework\"/{print \$4}")
        [ -z "$is_test" ] && is_test="unset"
        [ -z "$tfm" ] && tfm="${2:-net10.0}"
        printf "%s %s %s\n" "$is_test" "$tfm" "$1"
      ' _ {} "$framework" "$config" \
    | sort -k3
)

if [ "${#entries[@]}" -eq 0 ]; then
  echo "error: all matched projects have IsTestProject=false." >&2
  exit 2
fi

echo "==> running ${#entries[@]} test assemblies (${config}, ${framework:-per-project TFM}, -j ${jobs})"
start=$(date +%s)

find "${TMPDIR:-/tmp}" -maxdepth 1 -name "frameflow-tests.*" -type d -mtime +1 \
  -exec rm -rf {} + 2>/dev/null || true

logdir=$(mktemp -d "${TMPDIR:-/tmp}/frameflow-tests.XXXXXX")
export logdir config framework filter settings use_settings use_blame check_corpus

cleanup() {
  if [ -d "$logdir" ] && [ -z "$(ls -A "$logdir" 2>/dev/null)" ]; then
    rm -rf "$logdir"
  fi
}
trap cleanup EXIT
trap 'rm -rf "$logdir"' INT TERM HUP QUIT

# Ensure TRX directory exists per project when --check-corpus is enabled.
if [ "$check_corpus" -eq 1 ]; then
  rm -rf "$logdir/trx"
  mkdir -p "$logdir/trx"
fi

results=$(
  printf '%s\n' "${entries[@]}" \
    | xargs -P "$jobs" -I{} bash -c '
        entry="$1"
        tfm="${entry%%|*}"
        proj="${entry#*|}"
        args=( "$proj" -c "$config" -f "$tfm" --no-build --no-restore --nologo --verbosity quiet )
        if [ "$use_settings" -eq 1 ] && [ -f "$settings" ]; then
          args+=( --settings "$settings" )
        fi
        if [ -n "$filter" ]; then
          args+=( --filter "$filter" )
        fi
        if [ "$use_blame" -eq 1 ]; then
          args+=( --blame-hang-timeout 5m --blame-crash )
        fi
        slug=$(printf "%s" "$proj" | sed "s#^tests/##; s#[.]csproj\$##" | tr "/" "%")
        if [ "$check_corpus" -eq 1 ]; then
          args+=( --results-directory "$logdir/trx" --logger "trx;LogFileName=${slug}.trx" )
        fi
        out=$(dotnet test "${args[@]}" 2>&1)
        rc=$?
        out=$(printf "%s" "$out" | tr -d "\r")
        line=$(printf "%s\n" "$out" | awk "NF{l=\$0} END{print l}")

        if [ "$rc" -ne 0 ] \
           || ! printf "%s" "$line" | grep -qE "Failed:[[:space:]]+0([^0-9]|$)"; then
          printf "%s\n" "$out" > "$logdir/$slug.log"
        fi
        if printf "%s" "$line" | grep -qE "Failed:[[:space:]]+[0-9]+"; then
          printf "%s\n" "$line"
        else
          printf "NOSUMMARY (exit %s) - %s\n" "$rc" "$proj"
          printf "%s\n" "$out" | tail -15 >&2
        fi
        if [ "$rc" -ne 0 ] \
           && printf "%s" "$line" | grep -qE "Failed:[[:space:]]+0([^0-9]|$)"; then
          printf "UNEXPLAINEDEXIT (exit %s) - %s\n" "$rc" "$proj"
          printf "%s\n" "$out" | tail -15 >&2
        fi
        exit 0
      ' _ {} \
    | sort
)
printf '%s\n' "$results"

sum_field() {
  local total=0 n
  while read -r n; do total=$(( total + n )); done < <(
    printf '%s\n' "$results" | grep -oE "$1:[[:space:]]+[0-9]+" | grep -oE '[0-9]+'
  )
  echo "$total"
}
failed=$(sum_field Failed)
passed=$(sum_field Passed)
skipped=$(sum_field Skipped)

nosummary=$(printf '%s\n' "$results" | grep -c '^NOSUMMARY' || true)
unexplained=$(printf '%s\n' "$results" | grep -c '^UNEXPLAINEDEXIT' || true)
anomalies=$(( nosummary + unexplained ))

corpus_failed=0
if [ "$check_corpus" -eq 1 ]; then
  check_trx() {
    local slug="$1" prefix="$2" min="$3" label="$4"
    local trx="$logdir/trx/${slug}.trx"
    if [ ! -f "$trx" ]; then
      echo "::error::${label}: missing TRX ${trx}"
      corpus_failed=1
      return
    fi
    local cnt
    cnt=$(grep -cE "testName=\"${prefix}[^\"]*\"[^>]*outcome=\"Passed\"" "$trx" || true)
    if [ "${cnt:-0}" -lt "$min" ]; then
      echo "::error::${label} passed ${cnt:-0} of expected ${min}: gated tests did not run."
      corpus_failed=1
    else
      echo "==> corpus gate OK: ${label} (${cnt} passed)"
    fi
  }
  if [ "$config" = "Release" ]; then
    for entry in "${entries[@]}"; do
      proj="${entry#*|}"
      case "$proj" in
        *FrameFlow.Decoding.Tests.csproj) check_trx "FrameFlow.Decoding.Tests%FrameFlow.Decoding.Tests" "FrameFlow\.Decoding\.Tests\.DemuxSessionIntegrationTests\." 24 "DemuxSessionIntegrationTests" ;;
        *FrameFlow.Player.Tests.csproj) check_trx "FrameFlow.Player.Tests%FrameFlow.Player.Tests" "FrameFlow\.Player\.Tests\.MediaPassIntegrationTests\." 14 "MediaPassIntegrationTests" ;;
        *FrameFlow.Integration.Tests.csproj) check_trx "FrameFlow.Integration.Tests%FrameFlow.Integration.Tests" "FrameFlow\.Integration\.Tests\.VideoFormatAnnouncementTests\." 3 "VideoFormatAnnouncementTests" ;;
      esac
    done
  elif [ "$config" = "Debug" ]; then
    for entry in "${entries[@]}"; do
      proj="${entry#*|}"
      case "$proj" in
        *FrameFlow.Decoding.Tests.csproj) check_trx "FrameFlow.Decoding.Tests%FrameFlow.Decoding.Tests" "FrameFlow\.Decoding\.Tests\.PassiveResourceUseTests\." 3 "PassiveResourceUseTests" ;;
      esac
    done
  fi
fi

elapsed=$(( $(date +%s) - start ))
echo "==> ${passed} passed, ${failed} failed, ${skipped} skipped in ${elapsed}s"

if [ "$show_skips" -eq 1 ] && [ "$skipped" -gt 0 ]; then
  echo "--- assemblies with skips"
  printf '%s\n' "$results" | grep -E "Skipped:[[:space:]]+[1-9]" || true
fi

if [ "$failed" -gt 0 ] || [ "$anomalies" -gt 0 ]; then
  echo
  for log in "$logdir"/*.log; do
    [ -e "$log" ] || continue
    echo "--- $(basename "$log" .log)"
    grep -E "\[FAIL\]|Failed |Error Message:" "$log" | sed "s/^\[xUnit\.net [0-9:.]*\] *//; s/^ */    /" | head -40 || true
  done
  echo
  echo "    Full output: $logdir"
elif [ "$keep_logs" -eq 0 ]; then
  rm -rf "$logdir"
fi

if [ "$nosummary" -gt 0 ]; then
  echo "    ${nosummary} assembl(y|ies) produced no summary line - crashed, aborted, or failed to start."
fi
if [ "$unexplained" -gt 0 ]; then
  echo "    ${unexplained} assembl(y|ies) exited non-zero while reporting zero failed tests."
fi
if [ "$skipped" -gt 0 ] && [ "$show_skips" -eq 0 ]; then
  echo "    Skips are gated on FFmpeg (scripts/fetch-ffmpeg.cs) and the corpus (scripts/generate-test-corpus.cs)."
  echo "    Pass --show-skips to list assemblies with skips, or --check-corpus to enforce sentinel counts."
fi

[ "$failed" -eq 0 ] && [ "$anomalies" -eq 0 ] && [ "$corpus_failed" -eq 0 ]
