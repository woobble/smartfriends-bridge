# Security model

SmartFriends Bridge runs on a trusted home or building network. It controls actuators, so limit network reachability and broker permissions to the smallest set of systems that need access.

## REST

All REST routes except `/health/live` and `/health/ready` require an `Authorization: Bearer <key>` header. The key must contain at least 32 UTF-8 bytes and must be configured as `Rest:ApiKey` or `Rest__ApiKey`. Keys in query strings are not accepted. The key is compared without an early-exit string comparison and is never logged. `/raw` is protected by the same middleware as device state and control routes.

`GET /diagnostics/protocol` uses the same bearer authentication and remains available in `Rest:ReadOnly=true` mode. Its in-memory history is disabled by default; when enabled, it contains only bounded message metadata, filtered response field names, short-lived pseudonymous device aliases, and a small allowlist of movement words. It never includes raw payloads, device names, session identifiers, or arbitrary values. Responses disable caching. See [SMARTFRIENDS_PROTOCOL.md](SMARTFRIENDS_PROTOCOL.md).

New installations should set a generated key, keep `Rest:AllowLegacyGetCommands=false`, and use POST for controls:

```http
POST /set/6726/position
Authorization: Bearer <secret>
Content-Type: application/json

{"value":"50"}
```

Set `Rest:ReadOnly=true` to reject POST, PUT, PATCH, DELETE and every legacy GET control. Set `Rest:Enabled=false` to return 404 for API routes. Health responses contain only `{"status":"live"}` or `{"ready":true|false}`; readiness reports whether configured upstream services are currently available.

The native service example binds to loopback. To allow remote clients, put a TLS reverse proxy in front of it and keep the bridge listener private; if you change `ASPNETCORE_URLS`, bind only to a trusted interface. Docker Compose binds the published port to loopback by default. Do not expose the API directly to the Internet. Bearer keys sent over plain HTTP can be observed by a network attacker.

## TLS and certificates

SmartFriends connections always use TLS 1.2 or later supported by the platform and validate the certificate chain, expiration and configured host name. The bundled `source/SmartFriends.Api/CA.pem` is a private SmartFriends trust root, self-issued as `enexoma-root2`, with a validity period ending in 2036. Its SHA-256 fingerprint is `E115BEFDD2F09ABA64A609E96A4C8A637D7C3B4B113EEFC03549EF608F76D5C1`.

`SmartFriends:CertificateAuthorityPath` can point at an operator-provided CA certificate. `SmartFriends:ServerCertificateSha256` optionally pins the leaf certificate in addition to normal chain and hostname checks. A pin is not a replacement for chain validation. Record the new certificate fingerprint through a trusted channel and update the pin before rotating a pinned certificate. Never trust a certificate solely because it was first observed on the network.

MQTT TLS uses standard platform chain, validity and hostname checks. A private broker CA can be set with `Mqtt:CertificateAuthorityPath`; `Mqtt:ServerCertificateSha256` can add a leaf-certificate pin. Plain MQTT remains available when `Mqtt:UseSsl=false` is explicitly selected for a trusted network. There is no option that disables certificate verification.

The SmartFriends root has no online revocation service configured in the protocol, so certificate revocation checks are not performed. Chain trust, hostname and expiration checks remain enabled. Validate the bundled root and the actual box certificate against supported hardware and firmware before deployment; that hardware test is a Goal 04 prerequisite.

## MQTT permissions and command safety

Only IDs listed in `deviceMap.json` receive command subscriptions. Mapping types, classes and SmartFriends subdevice names must be safe single-level MQTT topic components. Topic structure and payload size/encoding are checked, analog values are checked against declared minimum, maximum and step, HSV components are bounded, keyword commands must match advertised capabilities, and cover targets are limited to finite values from 0 to 100. Configuration and state files have size limits; persisted positions are atomically replaced and private to the service account.

Use separate broker accounts for the bridge and Home Assistant. For a Mosquitto `acl_file`, replace `smartfriends2mqtt` if `Mqtt:BaseTopic` differs:

```text
user smartfriends-bridge
topic read homeassistant/status
topic write smartfriends2mqtt/#
topic write homeassistant/+/+/+/config

user homeassistant
topic read smartfriends2mqtt/#
topic read homeassistant/#
topic write homeassistant/status
topic write smartfriends2mqtt/+/set
topic write smartfriends2mqtt/+/+/set
```

The bridge publishes retained discovery, state, attributes and availability, but does not publish credentials. Do not grant unrelated clients write access to actuator command topics.

MQTT 5 retains the retained bit on live command delivery, so the bridge can reject retained actuator commands. MQTT 3.1/3.1.1 cannot make that distinction. For those versions, actuator command subscriptions are therefore disabled by default. `Mqtt:AllowMqtt311ActuatorCommands=true` is a compatibility opt-in that can allow a retained live command to move a device; keep it disabled unless the broker has a policy or plugin that can reject retained writes on actuator topics. Standard Mosquitto ACL rules authorize topics but do not distinguish retained from non-retained publications.

## Credentials, logs and configuration

Keep SmartFriends, REST and MQTT secrets in environment variables or a protected environment file. Do not commit credentials, `deviceMap.json`, installation identifiers or production settings. Use a private config directory and a separate state directory. On native installs the environment file is root-readable only; systemd reads it before starting the unprivileged service. On Docker Compose, protect the `.env` file with mode `0600`.

Protocol commands and incoming device values are not written to logs. Avoid enabling verbose network logging in a reverse proxy or broker if it records authorization headers or actuator payloads. Legacy GET controls carry command values in URL paths and can appear in access logs, which is why the compatibility option is disabled by default.

## Health and availability

`/health/live` is process liveness. `/health/ready` returns 503 while SmartFriends is disconnected or while an enabled MQTT broker is disconnected. Both are intentionally anonymous and contain no hostnames, IDs, credentials or raw protocol data. Docker's healthcheck probes liveness; use readiness for a local load balancer or monitoring check that should track upstream availability.
