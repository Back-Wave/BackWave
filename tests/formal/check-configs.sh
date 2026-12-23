#!/usr/bin/env bash
# Model-checks one spec on each config beside it (and in mutants/) and compares
# the result with the config's first line, "\* expect: pass" or "\* expect: <rule>".
# A rule is an invariant name, or the one temporal property of the config.
# Checkpoints are off, so a run writes little to disk. Deadlock checking is off: each model states
# deadlock freedom as an invariant over its own waits-for graph.
# Usage: tests/formal/check-configs.sh <Spec.tla>                   the configs beside the spec
#        tests/formal/check-configs.sh <Spec.tla> --mutants         the planted breaks in mutants/
#        tests/formal/check-configs.sh <Spec.tla> --all             both
#        tests/formal/check-configs.sh <Spec.tla> --config <name>   one config
# Exits 0 only when every config ends as it expects. The seconds count from when the run takes the
# TLC lock. The TLC logs are deleted at the end, unless a config did not end as expected or
# KEEP_TLC_LOGS=1 is set.
set -euo pipefail

if [[ $# -lt 1 ]]; then
  echo "usage: $0 <Spec.tla> [--mutants | --all | --config <name>]" >&2
  exit 2
fi
spec="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
shift
here="$(dirname "$spec")"
tlc="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/tlc.sh"

case "$#:${1:-}" in
  0:) cfgs=("$here"/*.cfg) ;;
  1:--mutants) cfgs=("$here"/mutants/*.cfg) ;;
  1:--all) cfgs=("$here"/*.cfg "$here"/mutants/*.cfg) ;;
  2:--config)
    cfgs=()
    for c in "$here/$2" "$here/mutants/$2"; do
      [[ -f "$c" ]] && cfgs=("$c") && break
    done
    if [[ ${#cfgs[@]} -eq 0 ]]; then
      echo "no config $2 in $here or $here/mutants" >&2
      exit 2
    fi
    ;;
  *) echo "usage: $0 <Spec.tla> [--mutants | --all | --config <name>]" >&2; exit 2 ;;
esac

logs="$(mktemp -d "${TMPDIR:-/tmp}/$(basename "$spec" .tla).XXXXXX")"
mismatches=0
pid=""
cleanup() {
  [[ -z "$pid" ]] || kill "$pid" 2>/dev/null || true
  if [[ $mismatches -eq 0 && "${KEEP_TLC_LOGS:-}" != 1 ]]; then
    rm -rf "$logs"
  else
    echo "TLC output for each config: $logs"
  fi
}
trap cleanup EXIT
printf '%-56s %-24s %-24s %12s %6s\n' config expect got distinct secs
for cfg in "${cfgs[@]}"; do
  rel="${cfg#"$here"/}"
  expect="$(sed -n 's/^\\\* expect: *//p' "$cfg" | head -n 1)"
  log="$logs/${rel//\//_}.out"
  TLC_LOG="$log" "$tlc" "$spec" -config "$rel" -deadlock -checkpoint 0 &
  pid=$!
  # tlc.sh creates the log only once it holds the lock, so the clock skips the wait.
  while [[ ! -e "$log" ]] && kill -0 "$pid" 2>/dev/null; do sleep 1; done
  start=$SECONDS
  set +e
  wait "$pid"
  code=$?
  set -e
  pid=""
  secs=$((SECONDS - start))
  if [[ $code -eq 0 ]] && grep -q 'No error has been found' "$log"; then
    got=pass
  elif grep -q '^Error: Temporal properties were violated' "$log"; then
    # TLC does not name the temporal property; a config checks one.
    got="$(awk '/^PROPERT(Y|IES)/{p=1; next} p && NF{print $1; exit}' "$cfg")"
  elif [[ $code -eq 12 ]]; then
    got="$(sed -n 's/^Error: Invariant \(.*\) is violated\.$/\1/p' "$log" | head -n 1)"
  else
    got="error:$code"
  fi
  distinct="$(sed -n 's/.* \([0-9,]*\) distinct states found.*/\1/p' "$log" | tail -n 1)"
  mark=""
  if [[ -z "$expect" || -z "$got" || "$got" != "$expect" ]]; then
    mark="  MISMATCH"
    mismatches=$((mismatches + 1))
  fi
  printf '%-56s %-24s %-24s %12s %6s%s\n' "$rel" "$expect" "$got" "$distinct" "$secs" "$mark"
  if [[ -z "$got" || "$got" == error:* ]]; then
    tail -n 20 "$log" | sed 's/^/    | /'
  fi
done
if [[ $mismatches -gt 0 ]]; then
  echo "$mismatches config(s) did not end as expected." >&2
  exit 1
fi
