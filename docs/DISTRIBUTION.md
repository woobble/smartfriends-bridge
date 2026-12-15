# Linux and Docker distribution

## Native Debian 13 archives

The archives are self-contained for `linux-x64` and `linux-arm64`; Debian does not need a separately installed .NET runtime. Each archive contains the single-file apphost, required adjacent configuration and CA files, version metadata, GPL license, .NET runtime notices, NuGet license files, environment and device-map examples, systemd unit, and installer. It contains no production configuration, credentials or device mappings. A self-contained release includes its own .NET runtime, so rebuild and install a new archive to receive .NET security updates.

Build with the repository's official .NET 10 SDK Docker wrapper. `linux-arm64` can be cross-published from an AMD64 builder:

```bash
./scripts/package-linux.sh linux-x64 1.2.3
./scripts/package-linux.sh linux-arm64 1.2.3
sha256sum -c artifacts/goal03/smartfriends-bridge-v1.2.3-linux-x64.tar.gz.sha256
sha256sum -c artifacts/goal03/smartfriends-bridge-v1.2.3-linux-arm64.tar.gz.sha256
```

Set `SOURCE_DATE_EPOCH` to the source commit timestamp when producing repeatable archive metadata. The archive contents and gzip stream are sorted and timestamp-normalized.

### Install and operate

Verify the archive against the adjacent checksum, then extract it so the bundled installer and configuration example are available:

```bash
sha256sum --check smartfriends-bridge-v1.2.3-linux-x64.tar.gz.sha256
mkdir -p /tmp/smartfriends-bridge-install
tar -xzf smartfriends-bridge-v1.2.3-linux-x64.tar.gz -C /tmp/smartfriends-bridge-install
sudo install -d -o root -g root -m 0750 /etc/smartfriends-bridge
sudo install -o root -g root -m 0600 \
  /tmp/smartfriends-bridge-install/smartfriends-bridge/environment.example \
  /etc/smartfriends-bridge/environment
sudoedit /etc/smartfriends-bridge/environment
```

Set the SmartFriends host, username, password and a random `Rest__ApiKey` of at least 32 bytes. Keep MQTT disabled until its broker, ACL, TLS and `deviceMap.json` are configured. Then install the verified archive:

```bash
sudo /tmp/smartfriends-bridge-install/smartfriends-bridge/install-debian.sh \
  "$PWD/smartfriends-bridge-v1.2.3-linux-x64.tar.gz"
```

The installer refuses missing credentials or an API key shorter than 32 bytes, oversized archives, unsafe paths, links, special files, duplicate entries and version collisions. It creates the `smartfriends-bridge` system user, a systemd unit, protected config/state directories and an immutable version directory under `/opt`. It preserves existing configuration, cover state and releases. It stores the previous `current` target in `/opt/smartfriends-bridge/previous` before switching and restores the current and previous links if service restart fails. It refuses to overwrite an existing version directory or an existing environment/device map.

Set up `deviceMap.json` and optional `typeTemplate.json` in `/etc/smartfriends-bridge/`; keep cover position files in `/var/lib/smartfriends-bridge/`. The service runs as the dedicated non-root user, restarts after process failure, stops gracefully on SIGTERM, and has systemd filesystem/kernel hardening enabled.

The native example binds REST to `127.0.0.1:5001`. For remote clients, use a TLS reverse proxy on a trusted network; configure the proxy and bridge according to its access restrictions rather than exposing the plain HTTP listener.

Useful commands:

```bash
sudo systemctl status smartfriends-bridge
sudo journalctl -u smartfriends-bridge -f
curl http://127.0.0.1:5001/health/live
curl -i http://127.0.0.1:5001/health/ready
```

`/health/live` means the process is responding. `/health/ready` returns 503 while SmartFriends is unavailable or while an enabled MQTT broker is disconnected.

### Backup, update and rollback

Before an update, back up configuration and state, then install the new version archive. The installer atomically switches `current`, retains the prior release link and restarts the service. It never replaces `/etc/smartfriends-bridge/environment`, `deviceMap.json`, `typeTemplate.json`, or `/var/lib/smartfriends-bridge/positions.json`.

```bash
sudo systemctl stop smartfriends-bridge
sudo tar -C /etc -czf /root/smartfriends-config-backup.tar.gz smartfriends-bridge
sudo tar -C /var/lib -czf /root/smartfriends-state-backup.tar.gz smartfriends-bridge
sudo systemctl start smartfriends-bridge
```

To roll back, point `current` at the preserved `previous` target and restart:

```bash
sudo sh -c 'ln -sfn "$(readlink /opt/smartfriends-bridge/previous)" /opt/smartfriends-bridge/current.rollback && mv -Tf /opt/smartfriends-bridge/current.rollback /opt/smartfriends-bridge/current'
sudo systemctl restart smartfriends-bridge
```

Keep the database-free position file and the original config backups until REST, MQTT, Home Assistant discovery and cover estimates are verified.

## Docker and Compose

The Dockerfile uses official .NET 10 SDK and ASP.NET images in a multi-stage build. The final image contains only the framework-dependent application and ASP.NET runtime, runs as UID 1654, exposes port 8080, drops Linux capabilities in Compose, and uses a liveness healthcheck. BuildKit can build both AMD64 and ARM64 without running foreign-architecture application code:

```bash
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  --file source/SmartFriends.Host/Dockerfile \
  --tag smartfriends-bridge:validation \
  --output type=oci,dest=/tmp/smartfriends-bridge.oci.tar \
  source
```

This command validates cross-build output; it does not publish an image. Runtime smoke testing an ARM64 image requires native ARM64 hardware or configured emulation. The included Compose file uses named `smartfriends-config` and `smartfriends-data` volumes, which preserve file ownership under rootless Docker.

```bash
cp deploy/.env.example deploy/.env
chmod 0600 deploy/.env
${EDITOR:-vi} deploy/.env
docker compose --file deploy/docker-compose.yml up --build --detach
docker compose --file deploy/docker-compose.yml ps
```

Fill the SmartFriends host, account and password, and a generated REST key. The default published port binds to `127.0.0.1`; set `BRIDGE_BIND_ADDRESS` to a private interface address only when another trusted host must connect. Use a TLS reverse proxy for remote REST clients. There is no dependency or restart loop tied to MQTT or SmartFriends availability; the bridge retries upstream connections while remaining live. Compose stops retrying after five consecutive process failures.

To install a device map into the config volume, copy it into the running container's temporary directory and then install it into the protected config volume as root:

```bash
docker compose --file deploy/docker-compose.yml cp ./deviceMap.json smartfriends-bridge:/tmp/deviceMap.json
docker compose --file deploy/docker-compose.yml exec --user 0:0 smartfriends-bridge \
  install -m 0644 /tmp/deviceMap.json /etc/smartfriends-bridge/deviceMap.json
docker compose --file deploy/docker-compose.yml restart smartfriends-bridge
```

Use the same copy-and-install process for `typeTemplate.json` and private CA files; set the corresponding `*_CA_PATH` variable in `.env`, then recreate the container. Named volumes survive image replacement. For an update, select a specific image tag in `.env`, pull/build it, then run `docker compose up -d`; rollback by restoring the previous tag and repeating the command. Do not mount writable config files from a public or shared host directory.

Home Assistant can reach the bridge on its private interface or through a reverse proxy. `host.docker.internal` is mapped to the Docker host for SmartFriends and MQTT connections; set `SMARTFRIENDS_HOST` and `MQTT_SERVER` to the correct reachable hostnames for your network.
