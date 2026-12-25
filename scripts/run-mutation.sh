#!/usr/bin/env bash
# On-demand Stryker.NET mutation testing runner for FrameFlow pure-core targets.
#
# Configs live under stryker/*.json (outside test projects, per Stryker guidance).
# Reports are written under StrykerOutput/<target> (gitignored).

set -euo pipefail

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$repo_root"

target="all"
since=""
config="Release"
concurrency=""
output_root="StrykerOutput"
dry_run=0
mutate_override=""

usage() {
  cat <<'EOF'
Usage: scripts/run-mutation.sh [options]

Options:
  --target <name>          Target config under stryker/<name>.json, or "all" (default: all)
                           Available: graph, media-core, decoding-core, playback-core, player-core
  --mutate <glob>          Override mutate glob passed to dotnet stryker (e.g. "Core/PassRange.cs")
  --since <ref>            Diff-scope mutation testing to changes since git ref (e.g. origin/main)
  -c, --configuration <c>  Build configuration passed to MSBuild (default: Release)
  --concurrency <N>        Override Stryker concurrency
  --output <dir>           Output root directory (default: StrykerOutput)
  --dry-run                Print commands without running dotnet stryker
  -h, --help               Show this help
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --target) target="$2"; shift 2 ;;
    --mutate) mutate_override="$2"; shift 2 ;;
    --since) since="$2"; shift 2 ;;
    -c|--configuration) config="$2"; shift 2 ;;
    --concurrency) concurrency="$2"; shift 2 ;;
    --output) output_root="$2"; shift 2 ;;
    --dry-run) dry_run=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

test_project_for() {
  case "$1" in
    graph) echo "tests/FrameFlow.Graph.Tests" ;;
    media-core) echo "tests/FrameFlow.Media.Tests" ;;
    decoding-core) echo "tests/FrameFlow.Decoding.Tests" ;;
    playback-core) echo "tests/FrameFlow.Playback.Tests" ;;
    player-core) echo "tests/FrameFlow.Player.Tests" ;;
    *) echo "error: unknown mutation target '$1'" >&2; exit 2 ;;
  esac
}

if [ "$target" = "all" ]; then
  targets=( graph media-core decoding-core playback-core player-core )
else
  targets=( "$target" )
fi

if [ "$dry_run" -eq 0 ]; then
  echo "==> dotnet tool restore"
  dotnet tool restore
fi

overall_rc=0
for t in "${targets[@]}"; do
  cfg="${repo_root}/stryker/${t}.json"
  if [ ! -f "$cfg" ]; then
    echo "error: missing config ${cfg}" >&2
    exit 2
  fi
  test_dir="${repo_root}/$(test_project_for "$t")"
  out_dir="${repo_root}/${output_root}/${t}"
  mkdir -p "$out_dir"

  cmd=( dotnet stryker -f "$cfg" -O "$out_dir" --configuration "$config" )
  if [ -n "$mutate_override" ]; then
    cmd+=( --mutate "$mutate_override" )
  fi
  if [ -n "$since" ]; then
    cmd+=( --since "$since" )
  fi
  if [ -n "$concurrency" ]; then
    cmd+=( --concurrency "$concurrency" )
  fi

  echo "==> [${t}] (cd ${test_dir}) ${cmd[*]}"
  if [ "$dry_run" -eq 1 ]; then
    continue
  fi

  # FrameFlowLocalFeedDisable prevents Stryker builds from overwriting ~/.nuget/local-feed.
  if (cd "$test_dir" && FrameFlowLocalFeedDisable=true "${cmd[@]}"); then
    echo "==> [${t}] report: ${out_dir}"
  else
    echo "==> [${t}] failed (see ${out_dir})" >&2
    overall_rc=1
  fi
done

exit "$overall_rc"
