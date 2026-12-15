#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

service_user="smartfriends-bridge"
install_root="/opt/smartfriends-bridge"
config_root="/etc/smartfriends-bridge"
state_root="/var/lib/smartfriends-bridge"
unit_path="/etc/systemd/system/smartfriends-bridge.service"

if [[ $# -eq 1 && -L "$1" ]]; then
  echo "Refusing an archive path that is a symbolic link." >&2
  exit 2
fi
if [[ $# -ne 1 || ! -f "$1" ]]; then
  echo "Usage: sudo $0 PATH_TO_smartfriends-bridge-*.tar.gz" >&2
  exit 2
fi
if [[ ${EUID} -ne 0 ]]; then
  echo "Run this installer as root (normally with sudo)." >&2
  exit 1
fi
archive="$(cd -- "$(dirname -- "$1")" && pwd)/$(basename -- "$1")"
archive_size="$(stat -c '%s' "$archive")"
if (( archive_size > 1073741824 )); then
  echo "Refusing an archive larger than 1 GiB." >&2
  exit 1
fi

entries="$(tar -tzf "$archive")"
entry_count=0
while IFS= read -r entry; do
  entry_count=$((entry_count + 1))
  if (( entry_count > 10000 )); then
    echo "Refusing an archive with more than 10000 entries." >&2
    exit 1
  fi
  case "$entry" in
    /*|../*|*/../*|*/..) echo "Unsafe archive path: $entry" >&2; exit 1 ;;
    smartfriends-bridge|smartfriends-bridge/*) ;;
    *) echo "Unexpected archive root: $entry" >&2; exit 1 ;;
  esac
done <<< "$entries"
if [[ -z "$entries" ]] || [[ "$(printf '%s\n' "$entries" | sort -u | wc -l)" -ne "$entry_count" ]]; then
  echo "The release archive is empty or contains duplicate paths." >&2
  exit 1
fi
verbose_entries="$(tar -tvzf "$archive")"
if awk 'substr($0, 1, 1) != "-" && substr($0, 1, 1) != "d" { found = 1 } END { exit !found }' <<< "$verbose_entries"; then
  echo "Only regular files and directories are allowed in release archives." >&2
  exit 1
fi
if awk 'substr($0, 1, 1) == "-" { if ($3 !~ /^[0-9]+$/) { bad = 1 } else { total += $3 } } END { if (bad || total > 1073741824) exit 0; exit 1 }' <<< "$verbose_entries"; then
  echo "Refusing an archive whose expanded file content exceeds 1 GiB or has invalid sizes." >&2
  exit 1
fi

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
if [[ -d "${script_dir}/native" ]]; then
  native_dir="${script_dir}/native"
else
  native_dir="$(cd -- "${script_dir}/../deploy/native" && pwd)"
fi
for helper in environment.example deviceMap.example.json smartfriends-bridge.service; do
  if [[ ! -f "${native_dir}/${helper}" ]]; then
    echo "Missing installer support file: ${native_dir}/${helper}" >&2
    exit 1
  fi
done

environment_path="${config_root}/environment"
if [[ -L "${environment_path}" ]]; then
  echo "${environment_path} must not be a symbolic link." >&2
  exit 1
fi
if [[ ! -f "${environment_path}" ]]; then
  echo "Create ${environment_path} from environment.example and set the SmartFriends credentials and REST API key before installing." >&2
  exit 1
fi
config_values=()
while IFS='=' read -r name value; do
  case "$name" in
    Rest__ApiKey|SmartFriends__Host|SmartFriends__Username|SmartFriends__Password)
      value="${value%$'\r'}"
      if [[ "$value" == \"*\" ]] && (( ${#value} >= 2 )); then value="${value:1:${#value}-2}"; fi
      if [[ "$value" == \'*\' ]] && (( ${#value} >= 2 )); then value="${value:1:${#value}-2}"; fi
      config_values+=("${name}=${value}")
      ;;
  esac
done < "${environment_path}"
read_config_value() {
  local key="$1" item result=""
  for item in "${config_values[@]}"; do
    if [[ "${item%%=*}" == "$key" ]]; then result="${item#*=}"; fi
  done
  printf '%s' "$result"
}
rest_key="$(read_config_value Rest__ApiKey)"
if (( ${#rest_key} < 32 )) || [[ -z "$(read_config_value SmartFriends__Host)" ]] \
  || [[ -z "$(read_config_value SmartFriends__Username)" ]] || [[ -z "$(read_config_value SmartFriends__Password)" ]]; then
  echo "Environment file must contain SmartFriends host, username, password and a REST API key of at least 32 bytes." >&2
  exit 1
fi

if [[ -L "${install_root}" || -L "${install_root}/releases" || -L "${config_root}" || -L "${state_root}" || -L "${unit_path}" ]]; then
  echo "Install, configuration and state roots must not be symbolic links." >&2
  exit 1
fi
old_target=""
if [[ -L "${install_root}/current" ]]; then
  old_target="$(readlink "${install_root}/current")"
  if [[ ! "${old_target}" =~ ^releases/[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]] \
    || [[ ! -d "${install_root}/${old_target}" ]] || [[ -L "${install_root}/${old_target}" ]]; then
    echo "${install_root}/current does not point to a valid versioned release; refusing to replace it." >&2
    exit 1
  fi
elif [[ -e "${install_root}/current" ]]; then
  echo "${install_root}/current exists and is not a symlink; refusing to replace it." >&2
  exit 1
fi
old_previous=""
if [[ -L "${install_root}/previous" ]]; then
  old_previous="$(readlink "${install_root}/previous")"
  if [[ ! "${old_previous}" =~ ^releases/[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]] \
    || [[ ! -d "${install_root}/${old_previous}" ]] || [[ -L "${install_root}/${old_previous}" ]]; then
    echo "${install_root}/previous does not point to a valid versioned release; refusing to replace it." >&2
    exit 1
  fi
elif [[ -e "${install_root}/previous" ]]; then
  echo "${install_root}/previous exists and is not a symlink; refusing to replace it." >&2
  exit 1
fi

mkdir -p "${install_root}/releases"
stage="$(mktemp -d "${install_root}/releases/.install.XXXXXX")"
trap 'rm -rf -- "${stage}"' EXIT
tar --no-same-owner --no-same-permissions -xzf "$archive" -C "$stage"
release_dir="${stage}/smartfriends-bridge"
version="$(cat "${release_dir}/VERSION")"
if [[ ! "${version}" =~ ^[0-9]+\.[0-9]+\.[0-9]+([.-][A-Za-z0-9.-]+)?$ ]] \
  || [[ ! -x "${release_dir}/SmartFriends.Host" ]] || [[ ! -s "${release_dir}/CA.pem" ]] \
  || [[ ! -s "${release_dir}/LICENSE" ]] || [[ ! -s "${release_dir}/THIRD_PARTY_NOTICES.md" ]]; then
  echo "The archive has no valid version or is missing required runtime and license files." >&2
  exit 1
fi
destination="${install_root}/releases/${version}"
if [[ -e "${destination}" ]]; then
  echo "Release ${version} already exists at ${destination}; refusing to overwrite it." >&2
  exit 1
fi

if ! getent group "${service_user}" >/dev/null; then
  groupadd --system "${service_user}"
fi
if ! id "${service_user}" >/dev/null 2>&1; then
  useradd --system --gid "${service_user}" --home-dir "${state_root}" --no-create-home --shell /usr/sbin/nologin "${service_user}"
fi
install -d -o root -g "${service_user}" -m 0750 "${config_root}"
install -d -o "${service_user}" -g "${service_user}" -m 0700 "${state_root}"
chown root:root "${environment_path}"
chmod 0600 "${environment_path}"
if [[ -L "${config_root}/deviceMap.json" ]]; then
  echo "${config_root}/deviceMap.json must not be a symbolic link." >&2
  exit 1
fi
if [[ ! -e "${config_root}/deviceMap.json" ]]; then
  install -o root -g "${service_user}" -m 0640 "${native_dir}/deviceMap.example.json" "${config_root}/deviceMap.json"
fi
if [[ ! -e "${unit_path}" ]]; then
  install -o root -g root -m 0644 "${native_dir}/smartfriends-bridge.service" "${unit_path}"
fi

mv "${release_dir}" "${destination}"
chown -R root:root "${destination}"
find "${destination}" -type d -exec chmod 0755 {} +
find "${destination}" -type f -exec chmod 0644 {} +
chmod 0755 "${destination}/SmartFriends.Host"
rmdir "${stage}"
systemctl daemon-reload
systemctl enable smartfriends-bridge.service
if [[ -n "${old_target}" ]]; then
  ln -s "${old_target}" "${install_root}/previous.new"
  mv -Tf "${install_root}/previous.new" "${install_root}/previous"
fi
ln -s "releases/${version}" "${install_root}/current.new"
mv -Tf "${install_root}/current.new" "${install_root}/current"

if ! systemctl restart smartfriends-bridge.service; then
  if [[ -n "${old_target}" ]]; then
    ln -s "${old_target}" "${install_root}/current.rollback"
    mv -Tf "${install_root}/current.rollback" "${install_root}/current"
  else
    rm -f "${install_root}/current"
  fi
  if [[ -n "${old_previous}" ]]; then
    ln -s "${old_previous}" "${install_root}/previous.rollback"
    mv -Tf "${install_root}/previous.rollback" "${install_root}/previous"
  elif [[ -L "${install_root}/previous" ]]; then
    rm -f "${install_root}/previous"
  fi
  systemctl daemon-reload
  systemctl restart smartfriends-bridge.service || true
  echo "Service restart failed; the previous release selection was restored." >&2
  exit 1
fi

echo "Installed SmartFriends Bridge ${version}. Existing configuration and position files were preserved."
