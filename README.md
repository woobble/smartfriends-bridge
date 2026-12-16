# SmartFriends Bridge

## Description
This project is a simple bridge for the Smart Friends Box and devices (Schellenberg, ABUS, Paulmann, Steinel). There is a REST API and an MQTT client.

Tests have been carried out on on the Smart Friends Box but it probably also works on the Schellenberg SH1-Box.

The project targets .NET 10. Run it in the official .NET 10 container image, or use the self-contained Linux archives, which do not need a separately installed .NET runtime.

## Development

The repository includes `scripts/dotnet.sh`, which runs the official .NET 10 SDK image with the repository mounted at `/workspace` and reuses `$HOME/.cache/smartfriends-bridge` for SDK and NuGet caches. Docker is the only host dependency required for this workflow.

```bash
./scripts/dotnet.sh restore source/SmartFriends.slnx
./scripts/dotnet.sh build source/SmartFriends.slnx --configuration Release --no-restore
./scripts/dotnet.sh test source/SmartFriends.slnx --configuration Release
./scripts/dotnet.sh list source/SmartFriends.slnx package --vulnerable --include-transitive
./scripts/dotnet.sh format source/SmartFriends.slnx --verify-no-changes --no-restore
```

The integration tests start an in-process MQTT broker and a local TLS SmartFriends protocol server. They do not connect to a SmartFriends Box, Home Assistant, or a production broker.

A device **must** be supported by the Smart Friends Box to be controllable. So if you paired a Zigbee or Z-Wave device and do not see it in the Smart Friends app, then is unlikely you be able to control it with this bridge even though you will see the device listed.

## Installing

Native Debian 13 and Docker Compose deployment instructions are in [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md). Existing native installations should follow [docs/MIGRATION.md](docs/MIGRATION.md) before upgrading. The legacy Home Assistant add-on may need its add-on configuration updated to provide the required REST key and SmartFriends credentials.

## How to use the bridge?

### MQTT or REST?
First decide if using MQTT or REST API.

MQTT will integrate into the [Home Assistant MQTT Integration](https://www.home-assistant.io/integrations/mqtt). The devices you setup and map will automatically be discovered by the integration creating devices and entities. It also takes advantage of the push notifications from the Smart Friends Box and relays them to the MQTT broker which informs Home Assistant. It is a more powerful interface but requires that you have configured a broker and the MQTT integration, along with some device mappings because the Smart Friends Box does not give enough information to accurately guess the what kind of device or how to control it in Home Assistant.

REST API is a more simple passive system. You must manually configure entities in Home Assistant to query the service along with polling for changes. This means there is usually a few seonc delay between manually operating a device and seeing its state change in Home Assistant.

### Configuration

Set SmartFriends credentials and the REST API key through your service environment or an untracked secret file. Do not commit credentials in `appsettings.json`.

```text
SmartFriends__Host=smartfriends.local
SmartFriends__Username=<SmartFriends account>
SmartFriends__Password=<SmartFriends password>
Rest__Enabled=true
Rest__ApiKey=<random secret with at least 32 bytes>
Rest__ReadOnly=false
Diagnostics__ProtocolEnabled=false
Mqtt__Enabled=false
Mqtt__ConfigurationPath=/etc/smartfriends-bridge
Mqtt__DataPath=/var/lib/smartfriends-bridge
```

Generate a REST key with `openssl rand -hex 32`. `Rest:ApiKey` is required while REST is enabled. Set `Rest:ReadOnly=true` to keep authenticated GET access while disabling all controls, or `Rest:Enabled=false` to turn off REST routes. `/health/live` and `/health/ready` remain anonymous and expose only a liveness or readiness boolean.

The connection and retry settings below are optional. Defaults are shown:

| Section | Setting | Default | Description |
| --- | --- | --- | --- |
| `SmartFriends` | `ConnectionTimeoutSeconds` | `10` | TCP/TLS connection and login timeout. |
| `SmartFriends` | `ResponseTimeoutMilliseconds` | `5000` | Maximum wait for a SmartFriends command response. |
| `SmartFriends` | `RefreshIntervalSeconds` | `5` | Interval between incremental device refreshes. |
| `SmartFriends` | `ReconnectMinimumSeconds` | `1` | Minimum reconnect delay, with jitter. |
| `SmartFriends` | `ReconnectMaximumSeconds` | `60` | Maximum reconnect delay. |
| `Mqtt` | `ConnectionTimeoutSeconds` | `10` | Maximum time allowed for an MQTT connection attempt. |
| `Mqtt` | `ReconnectMinimumSeconds` | `1` | Minimum reconnect delay, with jitter. |
| `Mqtt` | `ReconnectMaximumSeconds` | `60` | Maximum reconnect delay. |
| `Mqtt` | `ConfigurationPath` | `DataPath` when omitted | Read-only location of `deviceMap.json` and `typeTemplate.json`. |
| `Mqtt` | `DataPath` | `data` | Persistent location for the MQTT state manifest and cover positions. |
| `Mqtt` | `CertificateAuthorityPath` | system trust | Optional broker CA certificate when TLS is enabled. |
| `Mqtt` | `ServerCertificateSha256` | unset | Optional leaf-certificate SHA-256 pin, in addition to normal chain and hostname validation. |
| `Mqtt` | `AllowMqtt311ActuatorCommands` | `false` | Opt in to MQTT 3.1/3.1.1 actuator subscriptions despite their retained-command ambiguity. |
| `SmartFriends` | `CertificateAuthorityPath` | bundled `CA.pem` | Optional manufacturer or operator CA certificate. |
| `SmartFriends` | `ServerCertificateSha256` | unset | Optional leaf-certificate SHA-256 pin, in addition to chain and hostname validation. |
| `SmartFriends` | `MinimumCommandIntervalMilliseconds` | `0` | Minimum spacing between actuator write starts; supported range is 0–60,000 ms. |

Reconnect delays increase exponentially up to the configured maximum and include jitter. Connection timeouts are clamped to one second through five minutes; command response timeouts are capped at five minutes; refresh and reconnect intervals are clamped to one second through one hour. MQTT connection failures do not prevent the REST host from starting. The SmartFriends session and MQTT connection recover independently.

### MQTT availability and synchronization

The retained availability topic is `{BaseTopic}/bridge/state`. Its payload is `online` only after the SmartFriends session is authenticated, the MQTT broker is connected, and initial discovery and state synchronization succeeds. It becomes `offline` when the SmartFriends session is unavailable or during graceful shutdown. MQTT publishes a retained Last Will with payload `offline` at QoS 1 for an abrupt bridge or network failure.

Initial startup, MQTT reconnect, successful SmartFriends reconnect, and a `homeassistant/status` birth message with payload `online` trigger a full synchronization. It publishes retained discovery configurations, device attributes, and every known mapped device and subdevice value at QoS 1. Unknown values clear any retained value for that topic; they are not published as fabricated values. A source outage is represented separately by bridge availability. The bridge keeps a local `mqtt-state-topics.json` manifest in `DataPath` so a later authoritative sync can remove retained values for subdevice topics that disappeared while the process was stopped.

The bridge subscribes only to command topics for devices in `deviceMap.json`, plus `homeassistant/status`. It rejects malformed, out-of-map and retained actuator commands, and it does not accept commands while either service is disconnected. MQTT 5 preserves the retained flag for live publications, allowing those commands to be rejected. MQTT 3.1 and 3.1.1 cannot distinguish a live retained command from a fresh command, so actuator subscriptions are disabled by default for those protocol versions. Setting `Mqtt:AllowMqtt311ActuatorCommands=true` restores them with that risk; use MQTT 5 where possible.

Discovery, attributes, device states, availability, and the Last Will use retained QoS 1 publications. Command subscriptions request QoS 1. Native Session setter calls return after transmission. Timed cover commands may return once accepted into the local bounded scheduler; their REST snapshot and MQTT attributes report `command_dispatch_state` as `queued` until transmission is confirmed. A transmitted command is only a software transport result. SmartFriends does not confirm that a motor physically moved or reached its target.

### Actuator command scheduling and timing

All `SetDeviceValue` actuator writes, including native covers and timed covers, pass through one per-session scheduler. It serializes actuator writes across covers while their motors can move concurrently. Authentication, refresh, and keepalive requests stay on their existing protocol paths and are not held behind the actuator queue. Those requests still share the Client write semaphore, so an already in-flight protocol write can delay the next actuator write; it cannot be preempted safely. The movement clock starts at the Client write-completion timestamp after that semaphore is acquired, never at MQTT/REST receipt or queue admission.

`SmartFriends:MinimumCommandIntervalMilliseconds` defaults to `0` for compatibility and accepts `0` through `60000`. Zero adds no idle delay. A positive value enforces that minimum between actuator write starts, including Stops; priority selects the first eligible slot but does not bypass spacing. Manual and safety Stops have highest priority, deadline-sensitive scheduled Stops follow, and normal movement commands follow them. Stops can move ahead of queued Up/Down commands, but cannot interrupt a write already in progress. Deadline ties are ordered by enqueue sequence. After a bounded run of deadline Stops, one eligible movement is dispatched to prevent normal movement starvation; explicit safety Stops keep priority. A Stop that cannot meet its requested deadline is dispatched at the next eligible slot and its actual write-start lateness is recorded.

The queue holds at most 256 commands. Normal movement admission is capped at 224, leaving 32 slots for Stops. Queued movement commands expire after 30 seconds; Stop commands do not expire. Superseding a cover command, issuing Manual Stop, disconnecting the SmartFriends session, or shutting down cancels its pending movement. No actuator command is replayed after reconnect or restart. If the Stop reserve is exhausted, admission fails explicitly and timed-cover state becomes uncertain; the bridge does not silently drop it. The scheduler records command IDs, device, type, generation, priority, queue depth/wait, write-semaphore wait, write duration, configured spacing, outcome, and Stop deadline lateness in structured logs. The latest timing values are also exposed in timed-cover REST snapshots and MQTT attributes.

`PositionTracking` accepts three optional per-cover delays, all defaulting to zero:

| Setting | Meaning |
| --- | --- |
| `OpenStartDelayMilliseconds` | Estimated time from successful Up write completion until opening physically begins. |
| `CloseStartDelayMilliseconds` | Estimated time from successful Down write completion until closing physically begins. |
| `StopDelayMilliseconds` | Estimated time from successful Stop write completion until physical motion ends. |

Each accepts 0 through 60,000 ms and applies only to timed covers. These delays are latency estimates, not measured motor feedback, and are separate from physical full-travel durations. Before estimated physical start, position stays at its last supported value. For a timed intermediate move, the bridge requests Stop at estimated physical start plus required travel minus `StopDelayMilliseconds`; a very short request is dispatched as soon as possible after its movement command. Late Stops are dispatched as soon as safely eligible and the final estimate uses the actual write-completion timestamp plus the configured Stop delay. If the outcome or timing is ambiguous, position becomes uncertain rather than being set to the requested target.

For `HardwareEndstop`, startup delay extends the full-travel observation period. The normal endpoint path still does not send Stop. Manual Stop and exceptional safety Stops remain available. Native cover/awning feedback is unchanged and is not passed through timed estimation. The SmartFriends software command echo is not evidence of physical movement.

The global spacing is deliberately `0` by default. An initial production experiment may evaluate about `2000` ms, but no interval is universally suitable for the radio protocol. Calibrate per motor using independently timed full open/close runs under normal load; estimate startup and Stop latency by observing physical motion with an external clock while collecting bridge write timestamps. Do not use SmartFriends command values or MQTT echoes as physical feedback. Compare several single-cover and group runs, then tune the interval and per-cover delays. No motor or radio-latency improvement is claimed from the synthetic software tests.

SmartFriends TLS validates the configured trust chain, certificate validity and `SmartFriends:Host` name against the bundled CA unless another CA file is configured. MQTT TLS uses standard chain, expiration and hostname validation; an explicitly configured private CA or certificate pin supplements validation. There is no insecure TLS bypass. Plain MQTT remains available when `Mqtt:UseSsl=false` is deliberately selected for a trusted network.

For the full security model, REST migration policy, MQTT ACL example and certificate rotation guidance, see [docs/SECURITY.md](docs/SECURITY.md).

Protocol behavior and the optional authenticated, read-only protocol observation endpoint are described in [docs/SMARTFRIENDS_PROTOCOL.md](docs/SMARTFRIENDS_PROTOCOL.md). Diagnostics are disabled by default and do not return raw messages, values, names, credentials or device identifiers.

### Native and timed cover tracking

Cover tracking is selected per `deviceMap.json` entry. Existing entries that omit `PositionTracking` keep native behavior: the bridge publishes SmartFriends position feedback and applies the existing native position inversion. This is the right mode for bidirectional motors with genuine position feedback. Timed tracking is opt-in and must only be enabled for a motor whose position is estimated from measured travel time.

Add a `PositionTracking` object to each timed cover mapping. The durations below are examples only; measure opening and closing times independently for every motor.

```json
[
  {
    "Id": 6726,
    "Type": "cover",
    "Class": "shutter",
    "PositionTracking": {
      "Mode": "Timed",
      "OpenDurationSeconds": 24.5,
      "CloseDurationSeconds": 22.8,
      "EndstopMarginSeconds": 1.0,
      "UpdateIntervalMilliseconds": 500,
      "EndpointStrategy": "TimedStop"
    }
  }
]
```

`OpenDurationSeconds` and `CloseDurationSeconds` are required, finite values greater than zero and at most one hour. `EndstopMarginSeconds` defaults to 1 second and is limited to 0 through 60 seconds. `UpdateIntervalMilliseconds` defaults to 500 and is limited to 100 through 60,000 milliseconds. `EndpointStrategy` accepts `TimedStop` or `HardwareEndstop`; it defaults to `TimedStop` for existing configurations. The bridge validates the required `Up`, `Down`, and `Stop` commands from the SmartFriends device definition. A missing command or invalid configuration is reported as a diagnostic; the bridge does not infer timed mode from missing position feedback.

`TimedStop` preserves the earlier behavior: the bridge calculates endpoint travel from the current estimate, adds the margin, and sends a scheduled Stop. Intermediate positions always use timed movement and a scheduled Stop, under either strategy.

`HardwareEndstop` is opt-in for motors whose independent hardware endstops are known to work reliably. Every full open or close command uses `Up` or `Down` and observes the configured full directional travel time plus the margin, starting after the bridge successfully transmits the command through the SmartFriends session. Normal endpoint completion sends no automatic Stop. A new endpoint request is sent even when the stored estimate already says 0% or 100%, so it can reference the motor again. This strategy is suitable only when the motor itself will stop safely at both endpoints; do not assume every motor has suitable endstops.

For example, a unidirectional Schellenberg roller shutter with tested independent endstops can be configured as follows. Measure and replace these example durations for the installed motor and load:

```json
[
  {
    "Id": 6726,
    "Type": "cover",
    "Class": "shutter",
    "PositionTracking": {
      "Mode": "Timed",
      "OpenDurationSeconds": 17.77,
      "CloseDurationSeconds": 17.72,
      "EndstopMarginSeconds": 1.0,
      "UpdateIntervalMilliseconds": 500,
      "EndpointStrategy": "HardwareEndstop",
      "OpenStartDelayMilliseconds": 0,
      "CloseStartDelayMilliseconds": 0,
      "StopDelayMilliseconds": 0
    }
  }
]
```

Measure a motor by timing a full open run and a full close run separately, from an observed hardware endstop to the opposite endstop. Use several runs under normal load and choose representative durations. Keep the motor's physical endstop protection enabled. A successful SmartFriends command transmission does not prove that the motor moved or reached an endpoint.

#### Position models and calibration

Timed covers use `PositionModel: "Linear"` by default. This preserves existing estimates and configuration fingerprints. To opt in to nonlinear positioning, select `PiecewiseLinear` and provide an `OpeningCurve` and a `ClosingCurve`. Each curve maps normalized physical motor travel time to visible opening height. Opening coordinates run from `(0, 0)` to `(100, 100)`; closing coordinates run from `(0, 100)` to `(100, 0)`. Curves can use different point counts and irregular time spacing. Position values must be monotonic, but flat segments are valid. The bridge rejects malformed points rather than sorting or correcting them; each curve accepts 2 through 101 points.

The following calibration values are synthetic examples only, not measured motor data:

```json
{
  "PositionTracking": {
    "Mode": "Timed",
    "EndpointStrategy": "HardwareEndstop",
    "OpenDurationSeconds": 17.77,
    "CloseDurationSeconds": 17.72,
    "PositionModel": "PiecewiseLinear",
    "OpeningCurve": [
      { "TimePercent": 0, "PositionPercent": 0 },
      { "TimePercent": 25, "PositionPercent": 7 },
      { "TimePercent": 50, "PositionPercent": 32 },
      { "TimePercent": 75, "PositionPercent": 68 },
      { "TimePercent": 100, "PositionPercent": 100 }
    ],
    "ClosingCurve": [
      { "TimePercent": 0, "PositionPercent": 100 },
      { "TimePercent": 25, "PositionPercent": 76 },
      { "TimePercent": 50, "PositionPercent": 48 },
      { "TimePercent": 75, "PositionPercent": 19 },
      { "TimePercent": 100, "PositionPercent": 0 }
    ]
  }
}
```

Forward estimates interpolate between neighboring points without extrapolation. Intermediate targets use the inverse curve for the commanded direction. A target on a flat segment is timed to the first coordinate that reaches that visible opening. While a movement is active, the bridge retains its known travel coordinate, including on a plateau. It persists that coordinate for a normally stopped movement so a later same-direction request can resume accurately. A manual correction on a plateau or a direction reversal whose new curve has multiple inverse coordinates remains ambiguous; an intermediate command in that direction is withheld and the diagnostic explains the ambiguity. Endpoint reference movements remain available. On a direction reversal, the bridge maps the current physical estimate through the new direction's curve; a static pair of curves cannot model every motor's mechanical hysteresis.

Nonlinear model settings and both curves are included in the timed cover configuration fingerprint. Changing the model or any point marks the previous position estimate uncertain on startup; stored percentages are not silently reinterpreted. The optional persisted travel coordinate is used only when its configuration fingerprint still matches. Legacy state files remain readable. See [docs/POSITION_CALIBRATION.md](docs/POSITION_CALIBRATION.md) for the calibration procedure, CSV utility, migration, and acceptance checks.

For `HardwareEndstop`, intermediate estimates use the selected curve and command transmission timing, but the endpoint observation remains the full configured travel duration plus startup delay and margin. Normal endpoint completion still sends no Stop. All model outputs are estimates, never sensor-confirmed positions. Native covers and awnings continue to use native SmartFriends feedback without virtual position modelling.

`HardwareEndstop` does not send an endpoint Stop when its observation timer expires, but the timer still determines when the bridge publishes an estimated endpoint. Radio delays between SmartFriends acknowledging a request and the motor beginning to move can make that estimate early; set the margin from observed behavior and retain working physical endstops as the safety mechanism.

The `position_confidence` MQTT attribute and REST `confidence` field distinguish these cases:

| Value | Meaning |
| --- | --- |
| `unknown` | No usable position estimate is available. |
| `estimated` | Position is calculated from elapsed physical movement time using the selected Linear or PiecewiseLinear curve, or is set to the requested endpoint after its observation period. This is not sensor confirmation. |
| `manually_corrected` | An operator set the position after checking the physical cover. |
| `uncertain` | An interruption, ambiguous command result, or calibration change means the stored estimate may be stale. |

For an unknown estimate, the bridge clears the retained virtual position value and publishes `None` on the MQTT state topic, which Home Assistant treats as an unknown state.

The bridge uses Home Assistant coordinates internally: 0 is closed and 100 is open. It preserves fractional position while estimating motion and publishes one decimal place. Timed cover MQTT discovery uses virtual topics so the native position template and its inversion cannot alter the estimate:

| Purpose | Topic |
| --- | --- |
| Estimated position | `{BaseTopic}/sf_{id}/timed/position` |
| Motion state | `{BaseTopic}/sf_{id}/timed/state` |
| Confidence and diagnostics | `{BaseTopic}/sf_{id}/timed/attributes` |
| Open, close, and stop commands | `{BaseTopic}/sf_{id}/rollingShutter/set` |
| Set position | `{BaseTopic}/sf_{id}/position/set` |

Timed covers retain the existing discovery identity and device identifier. Mapping parameters for safe presentation fields such as `name`, `icon`, `entity_category`, and `entity_picture` are applied. Parameters that change command topics, position topics, payloads, or position templates are ignored for timed covers so the estimate remains in Home Assistant coordinates. Native mappings still use the full existing template and override behavior.

The REST API exposes authenticated `GET /covers` and `GET /covers/{id}` snapshots, including the selected position model, active curve direction, estimated normalized travel coordinate, target coordinate, ambiguity flag, and calibration fingerprint. Authenticated `POST /set/{id}/{kind?}` accepts a JSON body such as `{"value":"up"}` and controls timed covers, including `up`, `down`, `stop`, and `position` commands. `POST /covers/{id}/position/{position}` records a manual correction without moving the motor; first stop and physically check the cover, then enter its observed position. `POST /covers/{id}/calibrate/open` or `/covers/{id}/calibrate/closed` explicitly runs the motor toward that endpoint with the selected endpoint strategy. The calibration timestamp records completion of the timed observation (and, for `TimedStop`, Stop transmission); it is not sensor-confirmed endpoint feedback.

Timed positions and travel-configuration fingerprints are stored atomically in `positions.json` under `Mqtt:DataPath`. Stationary estimates are restored after restart. An interrupted or uncertain operation is restored as uncertain and is never extrapolated across downtime or replayed. Omitting `EndpointStrategy` continues to use `TimedStop` and retains the legacy fingerprint when other timing settings are unchanged. Changing between `TimedStop` and `HardwareEndstop` invalidates the prior estimate and calibration timestamp because endpoint timing and completion semantics differ. Correct the position after checking the cover or run an explicit endpoint calibration before requesting an intermediate position.

When `PositionModel` is omitted or set to `Linear`, the original timed position fingerprint remains unchanged. Switching to `PiecewiseLinear` or changing either curve invalidates the saved estimate because the relationship between stored percentages and elapsed motor travel has changed. The position file remains version 1 and older records without optional travel-coordinate fields are valid. A matching nonlinear fingerprint allows restoration of a stationary travel coordinate, which is needed to resume from a flat segment. Restore and rollback details are in [docs/POSITION_CALIBRATION.md](docs/POSITION_CALIBRATION.md).

For migration, back up `deviceMap.json` and `positions.json`, then add `"EndpointStrategy": "HardwareEndstop"` only to covers whose endstops have been verified. On first startup, changed strategy fingerprints mark those covers uncertain; send an open or close reference command, or correct the position after checking it. To roll back, restore the backup or remove the property (which selects `TimedStop`); the strategy change invalidates the estimate again, so recheck or recalibrate before using intermediate positions.

The scheduler is independent of MQTT connectivity, so a broker outage does not cancel an in-progress movement or observation. If the SmartFriends session disconnects during motion, the bridge marks the position uncertain and cancels the local completion operation. It does not resume motion or replay commands when connectivity returns. For `HardwareEndstop`, a motor may continue moving after the bridge loses its connection; its own endstops must stop it safely. Manual Stop remains available, including after an estimated endpoint state, and shutdown still sends a best-effort Stop for active movement.

Timed positions are estimates and can drift due to motor latency, missed radio commands, nonlinear travel, load or temperature changes, physical remote-control actions, and network interruptions. SmartFriends may report command values without revealing when or how far a motor moved. A recent value matching a command sent by the bridge can be indistinguishable from a physical remote action and may not be detected as a separate movement. Recheck and correct the position when the estimate no longer matches the cover. Do not treat time-based estimation as a safety mechanism or as a replacement for motor endstops.

**Extra API parameters**:
In order to find these values, simply open the Smart Friends App and go to the information page as illustrated:

![alt](https://raw.githubusercontent.com/GimpArm/hassio-addons/main/images/doc00.jpg)

### Collect devices ID's
Device ID's **are important**, they will be used to interact with the device itself.

After starting up in a browser go to:
```http://homeassistant:5001/list```

And you will see an output like this:

```json
[
  {
    "id": 13103,
    "name": "Blinds Dining",
    "room": "Dining Room",
    "gatewayDevice": "SmartFriendsBox",
    "kind": "RollingShutter",
    "manufacturer": "Alfred Schellenberg GmbH",
    "state": "Stop",
    "devices": {
      "rollingShutter": {
        "Id": 2973,
        "description": "SchellenbergBlind",
        "commands": {
          "Stop": 0,
          "Up": 1,
          "Down": 2
        },
        "currentValue": "Stop"
      },
      "position": {
        "Id": 3555,
        "description": "SchellenbergPosition_Blind",
        "max": 100,
        "min": 0,
        "precision": 0,
        "step": 1,
        "currentValue": 0
      },
      "stepper": {
        "Id": 14246,
        "description": "SchellenbergBlind.Steps",
        "commands": {
          "Up": 1,
          "Down": 2
        }
      },
      "default": {
        "Id": 4144,
        "description": "SchellenbergRssi",
        "currentValue": "SignalHigh"
      }
    }
  },
  {
    "id": 1323,
    "name": "Light",
    "room": "LivingRoom",
    "gatewayDevice": "SmartFriendsBox",
    "kind": "switchActuator",
    "manufacturer": "Zigbee Switch Device",
    "state": "Off",
    "devices": {
      "switchActuator": {
        "Id": 14246,
        "description": "Zigbee Switch Device",
        "commands": {
          "Off": 0,
          "On": 1,
          "Toggle": 2
        }
      }
    }
  },
  ...
  ...
]
```

# Using REST API
The service exposes a bearer-authenticated REST API. Send `Authorization: Bearer <REST_API_KEY>` on every API request. State-changing operations use POST with a JSON body. Legacy GET controls return 405 unless `Rest:AllowLegacyGetCommands=true` is explicitly enabled; that compatibility setting is discouraged because URL paths can be retained in proxy and client logs. See [docs/MIGRATION.md](docs/MIGRATION.md).

## Examples: calling the REST API directly

Set `REST_API_KEY` in your environment to the value configured as `Rest:ApiKey`:

```bash
curl -H "Authorization: Bearer ${REST_API_KEY}" \
  http://127.0.0.1:5001/get/13103/position

curl -X POST -H "Authorization: Bearer ${REST_API_KEY}" \
  -H 'Content-Type: application/json' \
  -d '{"value":"up"}' \
  http://127.0.0.1:5001/set/13103/rollingShutter

curl -X POST -H "Authorization: Bearer ${REST_API_KEY}" \
  -H 'Content-Type: application/json' \
  -d '{"value":"50"}' \
  http://127.0.0.1:5001/set/13103/position
```

Other devices can be controlled by using a command or setting a numeric value. Simple devices like a Zigbee switch can be controlled with:

- Turn device on: `POST /set/1323` with body `{"value":"on"}`.
- Turn device off: `POST /set/1323` with body `{"value":"off"}`.
- Read state:
  ```text
  http://127.0.0.1:5001/get/1323
  ```

---

## Home Assistant RESTful Sensor

This is an example of integrating to Home Assistant using the [RESTful Sensor](https://www.home-assistant.io/integrations/sensor.rest/).
The MQTT approach will yield better results but REST is still an option for people who do not want to use it.

### A) Cover (rolling shutter) using REST sensor + rest_command + template cover

This example creates three parts:

1. A **REST sensor** to poll the current shutter position
2. **REST commands** for up/down/stop/set-position
3. A **Template Cover** that binds (1) and (2) into a real `cover.*` entity

```yaml
# Add this to Home Assistant secrets.yaml:
# rest_api_authorization: "Bearer <REST_API_KEY>"

# 1) Read current position (polling)
rest:
  - resource: "http://127.0.0.1:5001/get/10433/position"
    headers:
      Authorization: !secret rest_api_authorization
    scan_interval: 5
    sensor:
      - name: "Shutter Position Office"
        unique_id: "shutter_position_office"
        unit_of_measurement: "%"
        value_template: "{{ 100 - (value_json.currentValue | int(0)) }}"

# 2) Control endpoints
rest_command:
  shutter_up:
    url: "http://127.0.0.1:5001/set/{{ device_id }}/rollingShutter"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"up"}'

  shutter_down:
    url: "http://127.0.0.1:5001/set/{{ device_id }}/rollingShutter"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"down"}'

  shutter_stop:
    url: "http://127.0.0.1:5001/set/{{ device_id }}/rollingShutter"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"stop"}'

  shutter_set_position:
    # Invert for devices that are opposite of Home Assistant
    url: "http://127.0.0.1:5001/set/{{ device_id }}/position"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"{{ 100 - position }}"}'

# 3) The cover entity
cover:
  - platform: template
    covers:
      shutter_office:
        friendly_name: "Shutter - Office"
        device_class: shutter
        position_template: "{{ states('sensor.shutter_position_office') | int(0) }}"
        open_cover:
          service: rest_command.shutter_up
          data:
            device_id: 10433
        close_cover:
          service: rest_command.shutter_down
          data:
            device_id: 10433
        stop_cover:
          service: rest_command.shutter_stop
          data:
            device_id: 10433
        set_cover_position:
          service: rest_command.shutter_set_position
          data:
            device_id: 10433
            position: "{{ position }}"
```

---

### B) Switch using REST sensor + rest_command + template switch

Example configuration:

```yaml
# 1) Read state
rest:
  - resource: "http://127.0.0.1:5001/get/14106"
    headers:
      Authorization: !secret rest_api_authorization
    scan_interval: 5
    sensor:
      - name: "Office Light Raw State"
        unique_id: "office_light_raw_state"
        value_template: "{{ value_json.state }}"  # "On" or "Off"

# 2) Control endpoints
rest_command:
  device_on:
    url: "http://127.0.0.1:5001/set/{{ device_id }}"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"on"}'
  device_off:
    url: "http://127.0.0.1:5001/set/{{ device_id }}"
    method: POST
    headers:
      Authorization: !secret rest_api_authorization
      Content-Type: application/json
    payload: '{"value":"off"}'

# 3) The switch entity
switch:
  - platform: template
    switches:
      office_light:
        friendly_name: "Office Light"
        # Convert the REST sensor string ("On"/"Off") into a boolean
        value_template: "{{ states('sensor.office_light_raw_state') | lower == 'on' }}"
        turn_on:
          service: rest_command.device_on
          data:
            device_id: 14106
        turn_off:
          service: rest_command.device_off
          data:
            device_id: 14106
```

---

### Notes

- This REST approach is **polling-based**, so state updates can lag by your `scan_interval`.


# Using MQTT

## DeviceMap

DeviceMap is a map of the Smart Friends Id to the HASSIO type/class with optional device specific overrides.

On start up `deviceMap.json` is loaded from `Mqtt:ConfigurationPath` (or `Mqtt:DataPath` for legacy configurations). A missing file leaves MQTT device commands disabled until a mapping is supplied; the bridge does not create or rewrite this configuration file. Persistent cover positions and the retained-topic manifest are stored separately under `Mqtt:DataPath`.

If there is no entry in the deviceMap.json file for a device then it will not be available over MQTT. This is required because mapping a device from the information the Smart Friends Box makes available to a HASSIO device cannot currently be done automatically.

### DeviceMap object definition
```yaml
{
  "Id": number, #-------> (required) The ´id´ from the above print out.
  "Type": string, #-----> (required) The HASSIO device type to be presented as.
  "Class": string, #----> (optional) The HASSIO device class, not all device types have classes.
  "Parameters": { #------> (optional) Key value override HASSIO settings and TypeTemplate for specific operation of the devices. See HASSIO MQTT device type specific documentation.
    "hassio_key1": value1,
    "hassio_key2": value2
  }
}
```


### Variables

There are currently 2 variables that can be useful for making templates that apply to all devices of a specific type.

- `{baseTopic}` is simply the value from the setting `BaseTopic` so the templates can remain generic.
- `{deviceId}` the MQTT unique ID for the device, currently it is in the form `"sf_" + DeviceMap.Id`.


### Examples

####  Schellenberg Rolladen
```json
{
  "Id": 13103,
  "Type": "cover",
  "Class": "shutter"
}
```

#### Zigbee Switch
*Set the icon to a lightbulb.*
```json
{
  "Id": 1323,
  "Type": "switch",
  "Parameters": {
    "icon": "hass:lightbulb"
  }
}
```

#### Zigbee Contact Door Sensor
```json
{
  "Id": 206,
  "Type": "binary_sensor",
  "Class": "door"
}
```


## TypeTemplates

TypeTemplates define templates to apply to all devices types/classes to override the basic default behavior. See https://www.home-assistant.io/docs/mqtt/discovery/

On start up `typeTemplate.json` is loaded from `Mqtt:ConfigurationPath` (or `Mqtt:DataPath` for legacy configurations). If it is absent, built-in defaults are used in memory and the bridge does not create or rewrite a configuration file.

TypeTemplates are optional but for proper control of most devices it is probably required. I include the example for the Schellenberg Rolladen because that is all I own. For proper HASSIO integration you will need to do some trial and error and read the [MQTT Discovery documentation](https://www.home-assistant.io/docs/mqtt/discovery/).

*For very basic devices like a Zigbee switch or Zigbee door/window sensor that only needs to read the state information and/or send a single sub device command no template is needed.*

### TypeTemplate object definition
```yaml
{
  "Type": string, #-------> (required) Device type to apply the template to.
  "Class": string, #------> (optional) Some device types have a class which you can use be even more specific about when to apply the template.
  "Parameters": { #-------> (required) Key value override HASSIO settings for specific operation of the devices. See HASSIO MQTT device type specific documentation.
    "hassio_key1": value1,
    "hassio_key2": value2
  }
}
```

### Variables

There are currently 2 variables that can be useful for making templates that apply to all devices of a specific type.

- `{baseTopic}` is simply the value from the setting `BaseTopic` so the templates can remain generic.
- `{deviceId}` the MQTT unique ID for the device, currently it is in the form `"sf_" + DeviceMap.Id`.

### Examples

#### Schellenberg Rolladen
```json
{
  "Type": "cover",
  "Class": "shutter",
  "Parameters": {
    "command_topic": "{baseTopic}/{deviceId}/rollingShutter/set",
    "position_topic": "{baseTopic}/{deviceId}/position",
    "position_template": "{{ 100 - value | int }}",
    "set_position_topic": "{baseTopic}/{deviceId}/position/set",
    "set_position_template": "{{ 100 - position }}",
    "state_stopped": "Stop",
    "state_opening": "Up",
    "state_closing": "Down",
    "payload_stop": "Stop",
    "payload_open": "Up",
    "payload_close": "Down"
  }
},
```
## Acknowledgments
Special thanks to [LoPablo](https://github.com/LoPablo) for their work on figuring out how the Schellenberg/SmartFriends API functions.
