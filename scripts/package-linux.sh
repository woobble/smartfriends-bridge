#!/usr/bin/env bash
set -euo pipefail

repo_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
rid="${1:-}"
version="${2:-}"
output_dir="${3:-${repo_dir}/artifacts/goal03}"
if [[ "${output_dir}" != /* ]]; then output_dir="${repo_dir}/${output_dir}"; fi

case "${rid}" in
  linux-x64|linux-arm64) ;;
  *) echo "Usage: $0 linux-x64|linux-arm64 VERSION [OUTPUT_DIR]" >&2; exit 2 ;;
esac
if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]]; then
  echo "VERSION must be a semantic version such as 1.2.3 or 1.2.3-rc.1." >&2
  exit 2
fi

work_dir="${repo_dir}/.goal03-package-${rid}-$$"
publish_dir="${work_dir}/publish"
archive_root="${work_dir}/stage/smartfriends-bridge"
mkdir -p "${publish_dir}" "${archive_root}" "${output_dir}"
trap 'rm -rf -- "${work_dir}"' EXIT

cd "${repo_dir}"
./scripts/dotnet.sh publish source/SmartFriends.Host/SmartFriends.Host.csproj \
  --configuration Release \
  --runtime "${rid}" \
  --self-contained true \
  --output "/workspace/$(basename "${work_dir}")/publish" \
  -p:Version="${version}" \
  -p:ContinuousIntegrationBuild=true \
  -p:Deterministic=true \
  -p:UseAppHost=true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=None \
  -p:DebugSymbols=false

test -x "${publish_dir}/SmartFriends.Host"
test -s "${publish_dir}/CA.pem"
cp -a "${publish_dir}/." "${archive_root}/"
cp "${repo_dir}/LICENSE" "${archive_root}/LICENSE"
cp "${repo_dir}/THIRD_PARTY_NOTICES.md" "${archive_root}/THIRD_PARTY_NOTICES.md"
cp "${repo_dir}/README.md" "${archive_root}/README.md"
mkdir -p "${archive_root}/docs"
cp "${repo_dir}/docs/SMARTFRIENDS_PROTOCOL.md" "${archive_root}/docs/SMARTFRIENDS_PROTOCOL.md"
cp "${repo_dir}/docs/POSITION_CALIBRATION.md" "${archive_root}/docs/POSITION_CALIBRATION.md"
mkdir -p "${archive_root}/scripts"
cp "${repo_dir}/scripts/calibrate_cover.py" "${archive_root}/scripts/calibrate_cover.py"
chmod 0755 "${archive_root}/scripts/calibrate_cover.py"
cp "${repo_dir}/deploy/native/environment.example" "${archive_root}/environment.example"
cp "${repo_dir}/scripts/install-debian.sh" "${archive_root}/install-debian.sh"
chmod 0755 "${archive_root}/install-debian.sh"
cp -a "${repo_dir}/deploy/native" "${archive_root}/native"
cache_dir="${HOME}/.cache/smartfriends-bridge"
mkdir -p "${cache_dir}"
licenses_dir="${archive_root}/licenses"
mkdir -p "${licenses_dir}"
copy_nuget_notice() {
  local package="$1" package_version="$2" source_file="$3" archive_file="$4"
  local source_path="${cache_dir}/nuget/${package}/${package_version}/${source_file}"
  if [[ ! -s "${source_path}" ]]; then
    echo "Missing required NuGet license or notice file: ${source_path}" >&2
    exit 1
  fi
  cp "${source_path}" "${licenses_dir}/${archive_file}"
}
copy_nuget_notice microsoft.aspnetcore.mvc.newtonsoftjson 10.0.16 THIRD-PARTY-NOTICES.TXT Microsoft.AspNetCore.Mvc.NewtonsoftJson-THIRD-PARTY-NOTICES.txt
copy_nuget_notice microsoft.aspnetcore.jsonpatch 10.0.16 THIRD-PARTY-NOTICES.TXT Microsoft.AspNetCore.JsonPatch-THIRD-PARTY-NOTICES.txt
copy_nuget_notice mqttnet 5.2.0.1603 LICENSE MQTTnet-LICENSE.txt
copy_nuget_notice newtonsoft.json 13.0.4 LICENSE.md Newtonsoft.Json-LICENSE.md
copy_nuget_notice newtonsoft.json.bson 1.0.2 LICENSE.md Newtonsoft.Json.Bson-LICENSE.md
docker run --rm --user 0:0 \
  -e DOTNET_CLI_HOME=/cache/dotnet \
  -e NUGET_PACKAGES=/cache/nuget \
  -v "${cache_dir}:/cache" \
  -v "${repo_dir}:/workspace" \
  -w /workspace \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  bash -c 'cp /usr/share/dotnet/LICENSE.txt "$1" && cp /usr/share/dotnet/ThirdPartyNotices.txt "$2"' \
  -- "/workspace/$(basename "${work_dir}")/stage/smartfriends-bridge/DOTNET-LICENSE.txt" \
     "/workspace/$(basename "${work_dir}")/stage/smartfriends-bridge/DOTNET-THIRD-PARTY-NOTICES.txt"
printf '%s\n' "${version}" > "${archive_root}/VERSION"

archive_name="smartfriends-bridge-v${version}-${rid}.tar.gz"
source_date_epoch="${SOURCE_DATE_EPOCH:-0}"
if [[ ! "${source_date_epoch}" =~ ^[0-9]+$ ]]; then
  echo "SOURCE_DATE_EPOCH must be a non-negative integer." >&2
  exit 2
fi
tar --sort=name --mtime="@${source_date_epoch}" --owner=0 --group=0 --numeric-owner \
  -C "${work_dir}/stage" -cf "${work_dir}/archive.tar" smartfriends-bridge
gzip -n -9 -c "${work_dir}/archive.tar" > "${output_dir}/${archive_name}"
(cd "${output_dir}" && sha256sum "${archive_name}" > "${archive_name}.sha256")
echo "Created ${output_dir}/${archive_name}"
echo "SHA-256: $(awk '{print $1}' "${output_dir}/${archive_name}.sha256")"
