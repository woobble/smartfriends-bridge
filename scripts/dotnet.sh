#!/usr/bin/env bash
set -euo pipefail

repo_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cache_dir="${HOME}/.cache/smartfriends-bridge"
mkdir -p "${cache_dir}"

docker run --rm \
  --user 0:0 \
  -e DOTNET_CLI_HOME=/cache/dotnet \
  -e NUGET_PACKAGES=/cache/nuget \
  -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  -e DOTNET_NOLOGO=1 \
  -v "${cache_dir}:/cache" \
  -v "${repo_dir}:/workspace" \
  -w /workspace \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet "$@"
