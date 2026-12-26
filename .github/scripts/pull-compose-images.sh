#!/usr/bin/env bash
# Pulls the image of each named docker-compose.yml service. When a registry refuses, it tries the
# service's x-image-mirrors entries in order and tags the mirror image with the compose image name.
# CI's db-tests job calls it before `docker compose up --pull never`. Needs bash 4.4 or later.
# Usage: .github/scripts/pull-compose-images.sh <service>...
set -uo pipefail

config=$(docker compose config --format json) || exit 1

pull_service() {
  local service=$1 image platform round source out
  image=$(jq -r --arg s "$service" '.services[$s].image' <<<"$config")
  platform=$(jq -r --arg s "$service" '.services[$s].platform // empty' <<<"$config")
  local -a sources=("$image")
  mapfile -t -O 1 sources < <(jq -r --arg s "$service" '."x-image-mirrors"[$s] // [] | .[]' <<<"$config")

  for round in 1 2 3; do
    for source in "${sources[@]}"; do
      if out=$(docker pull -q ${platform:+--platform "$platform"} "$source" 2>&1); then
        [ "$source" = "$image" ] || docker tag "$source" "$image" || return 1
        echo "$service: pulled $image from ${source%%/*}, $(docker image inspect -f '{{join .RepoDigests " "}}' "$source")"
        return 0
      fi
      echo "::warning::$service: registry ${source%%/*} refused $source (round $round): $(tail -n 1 <<<"$out")"
    done
    [ "$round" = 3 ] || sleep $((round * 20))
  done
  echo "::error::$service: no registry served $image or its mirrors"
  return 1
}

pids=()
for service in "$@"; do
  pull_service "$service" &
  pids+=($!)
done
rc=0
for pid in "${pids[@]}"; do
  wait "$pid" || rc=1
done
exit $rc
