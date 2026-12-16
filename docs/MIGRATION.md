# Migration from the original bridge

This procedure preserves Home Assistant discovery identities and timed-cover position estimates while moving an existing native or container installation to the hardened configuration.

## Before stopping the old service

1. Record the current SmartFriends host, username, MQTT broker, `Mqtt:BaseTopic`, REST consumers and service paths.
2. Back up `appsettings.json`, the environment/config directory, `deviceMap.json`, `typeTemplate.json`, and the persistent `positions.json` plus `mqtt-state-topics.json` if present.
3. Keep each `deviceMap.json` `Id`, `Type`, `Class`, `BaseTopic` and Home Assistant discovery prefix unchanged. The unique IDs include `sf_<Id>`; preserving those values preserves Home Assistant entities.
4. Stop the old bridge before copying files so state files are not copied during an atomic update.

## New directory layout

The hardened native deployment separates:

| Data | Destination |
| --- | --- |
| Binaries and bundled public CA | `/opt/smartfriends-bridge/releases/<version>/` |
| Current and rollback release links | `/opt/smartfriends-bridge/current`, `/opt/smartfriends-bridge/previous` |
| Environment file, `deviceMap.json`, `typeTemplate.json`, optional private CA | `/etc/smartfriends-bridge/` |
| `positions.json`, MQTT retained-topic manifest | `/var/lib/smartfriends-bridge/` |

Copy the old `deviceMap.json` and `typeTemplate.json` into `/etc/smartfriends-bridge/`. Copy `positions.json` and `mqtt-state-topics.json` from the old `Mqtt:DataPath` into `/var/lib/smartfriends-bridge/`. Do not edit the cover IDs or position records during the copy. If the old service used another state format, keep the backup; never replace an unreadable new-format position file with an empty file.

### Timed cover endpoint strategy

Existing timed cover entries can omit `EndpointStrategy`; they continue to use `TimedStop`, and the legacy configuration fingerprint is retained when the timing values are unchanged. To opt in a cover with independently verified hardware endstops, add `"EndpointStrategy": "HardwareEndstop"` to that cover's `PositionTracking`. Back up `deviceMap.json` and `positions.json` first. The strategy change invalidates that cover's saved estimate and last calibration timestamp because the endpoint completion method changes. After startup, reference an endpoint or manually correct the position after checking the cover before requesting intermediate positions.

To roll back, restore the backup or remove `EndpointStrategy` to return to `TimedStop`. That strategy change marks the estimate uncertain again. Recheck or recalibrate the cover before using intermediate position control. Interrupted movements are restored as uncertain and are never replayed after restart. A manual Stop remains available after reconnect.

### Nonlinear position calibration

Timed covers continue to default to the legacy `Linear` model. Switching to `PositionModel: "PiecewiseLinear"`, changing either direction's curve, or switching back to `Linear` changes the effective configuration fingerprint and marks the prior position uncertain at startup. Existing version 1 `positions.json` records remain readable; optional normalized travel coordinates are present only for newer state. Back up `deviceMap.json` and `positions.json`, check/correct or reference the cover after changing its model, and verify both directions before enabling other covers. See [POSITION_CALIBRATION.md](POSITION_CALIBRATION.md) for the offline CSV generator, full measurement workflow, plateau handling, acceptance procedure, and rollback steps.

### Command spacing and latency settings

`SmartFriends:MinimumCommandIntervalMilliseconds` defaults to `0`, so adding the scheduler does not add a radio spacing delay. Test a nonzero value with representative one-cover and group operations before using it broadly; `2000` ms is an experimental evaluation value, not a validated default. Set it with `SmartFriends__MinimumCommandIntervalMilliseconds` when using environment configuration.

Timed cover entries may add `OpenStartDelayMilliseconds`, `CloseStartDelayMilliseconds`, and `StopDelayMilliseconds`. Omitted or zero values preserve the existing configuration fingerprint. A nonzero per-cover latency change invalidates that cover's saved estimate because the relationship between transmitted commands and estimated physical motion changed. The global command interval does not invalidate estimates: movement clocks use the actual write-completion timestamp after queue and write-semaphore waits.

For rollback, restore the previous `deviceMap.json` or remove the per-cover latency fields, restore the prior global interval (or set it to `0`), and restart. If a changed nonzero per-cover delay alters the fingerprint, recheck and correct or recalibrate the estimate before intermediate movement. Pending actuator commands are discarded on disconnect and are not replayed after restart.

Configure the environment file with the existing SmartFriends account, host, API key and broker settings. The old hardcoded example MQTT password must not be reused. Set a new random `Rest__ApiKey` of at least 32 bytes and update Home Assistant or other REST clients to send it in an Authorization header. Keep the REST listener private or behind a TLS reverse proxy.

## REST control migration

Authenticated GET routes for reading state remain available. GET-based actuator commands now return 405 by default. Change REST controls to POST with an Authorization header and body, for example:

```http
POST /set/6726/position
Authorization: Bearer <REST_API_KEY>
Content-Type: application/json

{"value":"50"}
```

For a short migration window, `Rest__AllowLegacyGetCommands=true` keeps old controls working, but calls must still include the Authorization header. URL tokens can enter proxy access logs and browser history, so disable the option again after clients are updated. `Rest__ReadOnly=true` rejects every state-changing route.

## Verify before switching over

1. Confirm `Rest__ApiKey`, `SmartFriends__Host`, `SmartFriends__Username` and `SmartFriends__Password` are present.
2. Keep `Mqtt__BaseTopic` and Home Assistant mapping IDs unchanged. Set `Mqtt__ConfigurationPath=/etc/smartfriends-bridge` and `Mqtt__DataPath=/var/lib/smartfriends-bridge`.
3. Prefer MQTT 5. MQTT 3.1/3.1.1 actuator subscriptions are disabled by default; enabling `Mqtt__AllowMqtt311ActuatorCommands` reintroduces retained-command ambiguity.
4. Start the new service and verify `/health/live`, `/health/ready`, SmartFriends authentication, retained discovery and representative state reads.
5. Before requesting a timed intermediate position, check the physical cover and confirm the preserved estimate. A missing or invalid estimate remains unknown/uncertain; correct it only after physically checking the cover.
6. Keep the previous binary release and backups until REST clients, Home Assistant entity IDs, MQTT state, and cover estimates are verified.

Do not run both bridge versions against the same broker at once: their client IDs are generated independently, but both can publish and control the same mapped devices.
