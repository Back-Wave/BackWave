#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
version="${BACKWAVE_PACKAGE_VERSION:-0.0.0-packagecheck}"
work="${1:-$(mktemp -d)}"
mkdir -p "$work"
work="$(cd "$work" && pwd)"
feed="$work/feed"
rm -rf "$feed" "$work/packages"
mkdir -p "$feed"

entries=(BackWave.Hosting BackWave.Pro BackWave.Pro.Dashboard)

for proj in "$repo"/src/*/*.csproj; do
  dotnet pack "$proj" -c Release -o "$feed" -p:MinVerVersionOverride="$version" -nologo -v:q
done

failed=0
# NuGet takes an id and version already in the global packages folder over the feed, and every run
# packs the same version.
export NUGET_PACKAGES="$work/packages"
for package in "${entries[@]}"; do
  agents=false
  [[ $package == BackWave.Pro* ]] && agents=true
  consumer="$work/consumer-$package"
  rm -rf "$consumer"
  mkdir -p "$consumer"
  cp "$here"/*.cs "$here"/*.csproj "$consumer"/
  cat >"$consumer/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="BackWave*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF
  props=(-p:EntryPackage="$package" -p:BackWavePackageVersion="$version" -p:WithAgents="$agents")

  if dotnet build "$consumer" -c Release -nologo "${props[@]}" >"$consumer/build.log" 2>&1; then
    if dotnet "$consumer/bin/Release/net10.0/BackWave.PackageConsumer.dll"; then
      echo "PASS $package: the generator ran in a consumer that installs only $package"
    else
      echo "FAIL $package: a consumer that installs only $package fails at run time" >&2
      failed=1
    fi
  else
    grep -E 'error' "$consumer/build.log" | sort -u >&2 || true
    echo "FAIL $package: a consumer that installs only $package does not build" >&2
    failed=1
  fi

  if [[ $agents == true ]]; then
    if dotnet build "$consumer" -c Release -nologo "${props[@]}" -p:ImpureRoute=true >"$consumer/impure.log" 2>&1; then
      echo "FAIL $package: an impure route built in a consumer that installs only $package" >&2
      failed=1
    elif ! grep -q 'error BW0027' "$consumer/impure.log"; then
      grep -E 'error' "$consumer/impure.log" | sort -u >&2 || true
      echo "FAIL $package: the impure route did not report BW0027" >&2
      failed=1
    else
      echo "PASS $package: an impure route reports BW0027 in a consumer that installs only $package"
    fi
  fi
done
exit "$failed"
