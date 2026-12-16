# SmartFriends protocol capabilities and diagnostics

## Evidence boundary

The bridge implements a local newline-delimited JSON protocol over TLS. The protocol is not publicly specified. Findings below distinguish what this source tree implements from user-facing Smart Friends features and third-party reports. No live gateway or physical remote was accessed for this goal.

The vendor installation manual documents app-level standard, on/off, and roller-shutter scenes. It says that a scene can include devices from different rooms and apply a configured state to each device when triggered. This establishes that scenes exist in the Smart Friends product, but does not document a gateway API command, payload, device membership representation, atomicity, radio timing, or per-device stop behavior. See the [Smart Friends installation manual, section 5](https://content.paulmann.com/assets/50066.pdf#page=14).

The public [GimpArm bridge repository](https://github.com/GimpArm/smartfriends-bridge), [ioBroker SmartFriends adapter](https://github.com/Black-Thunder/ioBroker.smartfriends), and [LoPablo's reverse-engineered SmartFriends API](https://github.com/LoPablo/smartFriendsApi/tree/TypeScriptHAP) are useful source references. In the LoPablo `TypeScriptHAP` branch, the command factory has an individual `setDeviceValue(deviceID, value)` class; it has no implemented group/scene command. Its commented `executeDeviceCmd`, device mutation, and switching-sequence command sketches are marked TODO. This is corroborating negative evidence about available public implementations, not proof that no firmware version has such a feature. The ioBroker adapter README describes a direct local gateway connection and credits earlier API reverse engineering. Public community logs also show `newDeviceValue` gateway updates with a value, target, counter, and value timestamp; these observations do not identify whether an update came from an app, another client, a remote, a rule, or a physical sensor. The posted logs can contain personal identifiers, so do not copy them into diagnostic reports.

## Implemented command inventory

This inventory describes command classes present in this repository at the Goal 05c baseline. “Response” is the implementation’s response matcher or observed use, not a guarantee of motor execution.

| Wire command | Parameters | Response / behavior in this bridge | Scope |
| --- | --- | --- | --- |
| `helo` | `username` | Waits for a response containing `salt`; used before authentication. | Session establishment |
| `login` | `username`, `digest`, `cSymbol`, `shcVersion`, `shApiVersion` | Waits for `sessionID`; gateway metadata is parsed into `GatewayInfo`. | Session establishment |
| `logout` | Session ID | Matches `responseMessage: success` with an empty response. | Session teardown |
| `getAllNewInfos` | `timestamp`, compatibility version, language version, session ID | Matches a positive `currentTimestamp`; refresh applies compatibility definitions, rooms, device information, and values. | Discovery and incremental refresh |
| `getCompatibilityConfiguration` | Session ID | Matches a response containing `newCompatibilityConfiguration`; the command class exists, but the normal refresh path reads the compatible definitions from `getAllNewInfos`. | Compatibility data |
| `keepalive` | Session ID | One-way; no response matcher is used. | Connection maintenance |
| `setDeviceValue` | One `deviceID` and one value; numeric, string, or HSV value forms | One-way write. The actuator scheduler reports local queue/write outcome. There is no command identifier or physical completion acknowledgment in this command implementation. | Individual device control |
| `objectAction` | One `id`, action, and properties | The only declared action is `getImage`; matches a response containing `image`. | Image retrieval |

The API request/response path serializes calls behind a request semaphore and correlates by each command class’s response predicate; these request messages do not carry a bridge-generated request ID. Actuator writes use a separate client write semaphore and the Goal 05b scheduler, but still identify exactly one subdevice in `setDeviceValue`.

`GetAllNewInfos` refresh fields currently consumed by `Session` are `currentTimestamp`, `newCompatibilityConfiguration.compatibleRadioStandards`, `newRoomInfos`, `newDeviceInfos`, and `newDeviceValues`. The public `NewInfoResult` model now maps the last two arrays to distinct JSON properties. Device records have `deviceID` and `masterDeviceID`; the bridge groups subdevices under a `DeviceMaster` for entity construction. This hierarchy is not treated as an actuator group and creates no multi-device command.

## Incoming messages and feedback

The client parses `newDeviceValue` as a value update and raises `DeviceUpdated`. The typed value contains `counter`, `deviceID`, `MasterDeviceID`, `value`, and `valueTimestamp`. Other response fields are ignored by this model. `newDeviceInfo`, `newSwitchingSequenceInfo`, and `newSwitchingSequenceStatus` are currently logged; sequence notifications include a sequence ID and next activation time or status, but are not exposed as actionable scene objects. Other parsed messages are sent to the general message event. Malformed JSON is rejected by the reader.

The event shape has no documented origin/source, bridge command ID, radio acknowledgment, physical position sensor flag, or movement completion flag. The bridge therefore cannot distinguish an expected command echo from a command sent by a second API client or a physical remote with protocol evidence alone. The Goal 05a/05b timed-cover handler uses timestamps/counters to reject stale updates and uses recent expected values and active movement direction as echo heuristics. Any other recognized Up/Down/Stop value makes the position uncertain; this is conservative state handling, not reliable remote detection. A hardware endstop stopping a motor is not known to produce a gateway event.

A completed TCP/TLS write is only a software transport event. `setDeviceValue` has no response matcher, so this bridge has no confirmed gateway-acceptance, radio-transmission, or physical movement timestamp. The independent LoPablo implementation maps response code `1` to its pending request response and response code `2` to update handling. That is evidence of protocol response/update classes in that implementation, but it does not establish that a `setDeviceValue` response is radio acknowledgment. `currentTimestamp`, `counter`, and `valueTimestamp` are retained or used to order state updates, but this code does not establish that they are radio or physical timestamps. Goal 05b's write-completion-based timing remains the best evidenced local timing reference.

## Capability matrix

| Capability | Classification | Evidence and consequence |
| --- | --- | --- |
| Individual device value writes | Confirmed in code | `setDeviceValue` carries one subdevice ID and one value; existing command routing and scheduler continue to handle it. |
| Device master/subdevice hierarchy | Confirmed in code | `masterDeviceID` organizes related SmartFriends values in the bridge. It is not group membership. |
| Smart Friends app scenes, including roller-shutter scenes | Supported by vendor documentation; not physically validated here | The manual documents scene types, per-device states, cross-room selection, and manual/automated activation. It does not expose a bridge API. |
| One API command that operates multiple motors | Unverified and unsupported by this bridge | No command class, payload, identifier model, or fixture in this repository establishes it. No group command was invented. |
| Invoking app scenes through the local API | Unverified and unsupported by this bridge | Scene UI support does not establish a scene execution command or scene IDs in `GetAllNewInfos`. |
| Atomic, simultaneous, or sequential group radio execution | Unverified | API dispatch timing cannot establish radio behavior. The vendor manual’s “at the same time” is user-facing scene behavior, not a wire-level timing guarantee. |
| External remote or app command detection | Unverified | `newDeviceValue` carries no source field in the implemented model. Existing cover handling marks ambiguous values uncertain; it does not claim to identify their origin. |
| Gateway command acceptance or radio acknowledgment | Unsupported by current command path | Actuator `setDeviceValue` is one-way. Successful write completion does not prove gateway or radio execution. |
| Physical movement or endpoint confirmation | Unsupported for timed unidirectional covers | No physical motion sensor or sensor-confirmed endpoint event is established. Position confidence remains Estimated under timed tracking. |
| Switching-sequence notifications | Present but semantically unresolved | The client observes sequence info/status messages, but no linkage to app scenes or multi-device actuation is established. |

Because group semantics are not established, ordinary Home Assistant groups must continue using individual commands through the Goal 05b scheduler. Do not equate dispatch spacing or dispatch concurrency with radio-level simultaneity.

## Optional read-only diagnostics

Protocol metadata capture is disabled by default. Enable it temporarily with:

```text
Diagnostics__ProtocolEnabled=true
```

Then query the authenticated, read-only endpoint:

```bash
curl -H "Authorization: Bearer ${REST_API_KEY}" \
  http://127.0.0.1:5001/diagnostics/protocol
```

`GET /diagnostics/protocol` remains available with `Rest:ReadOnly=true`. The in-memory ring is limited to 256 parsed incoming messages; older records are dropped and the snapshot reports the discarded count. It records UTC receive time, response code, a sanitized message type, up to 32 safe response field paths (including shallow metadata shapes), value JSON type/category, and a short pseudonymous alias for `deviceID`. The alias uses a random process key and changes after restart.

Raw payloads, arbitrary values, device names, session data, credentials, and raw numeric IDs are not recorded or returned. Only the exact words `up`, `down`, `stop`, `open`, `close`, `closed`, and `stopped` may appear as a string value category; other values are redacted. Diagnostics are volatile, do not send commands, and do not classify a message as physical or sensor-confirmed. The output is useful for comparing message arrival times and shapes; it cannot establish a group API or command origin by itself.

The endpoint is authenticated by the existing REST bearer middleware and is read-only. Responses use `Cache-Control: no-store`. Leave diagnostics disabled when they are not needed. Store or share an exported snapshot only after reviewing it, even though dynamic identifiers and values are redacted.

## Manual production investigation procedure

This procedure is for a later operator-led validation window. It was not run for Goal 05c. Start with passive observation and do not test against a gateway until the operator has separately approved the test and confirmed that actuators can move safely.

1. Back up `deviceMap.json`, `positions.json`, and the protected environment file. Record the deployed version and current per-cover strategies and delays.
2. Keep the existing per-cover configuration and individual scheduler behavior. Do not configure speculative group IDs or scene endpoints.
3. If protocol observations are necessary, set `Diagnostics__ProtocolEnabled=true`, restart during an approved window, and query `/diagnostics/protocol` with the existing REST bearer key. Do not expose the endpoint outside the trusted network.
4. First observe the gateway without operating any cover. Record the snapshot time, visible message types, response codes, field names, and whether aliases appear. Save the JSON privately and inspect before sharing.
5. In a separate approved step, issue one normal bridge-generated individual movement to a safely chosen cover. Record the bridge request and observed physical start/stop times separately from diagnostic receive times and scheduler write timestamps. Verify its message sequence and any `newDeviceValue` update.
6. With the cover stopped and the system monitored, operate one physical remote channel. Compare new diagnostic events with the physical action. Record only whether an event appeared, its message type, response code, value category, alias, and arrival time. Do not infer the remote source solely from temporal correlation.
7. If safe and explicitly approved, operate the physical remote's group function. Compare per-device aliases and arrival timing with the observed motion. This can test event observability, but cannot prove a native API group command.
8. Check existing gateway `GetAllNewInfos` metadata for scene/group-related field names through the sanitized diagnostic output. No scene IDs or raw data are exposed by this endpoint; inspecting the existing authenticated `/raw` response is a separate, more sensitive operation and must remain local, private, and manually redacted before sharing.
9. A scene/group capability may be tested only if a documented or captured existing application request establishes its exact command and payload. Begin with a read-only or harmless scene if one is available. Do not guess payloads, flood the gateway, or retry after an ambiguous actuator write.
10. If a credible native group operation is found, validate membership, endpoint opening/closing, per-cover independent movement state, individual manual Stop, and session loss before considering an implementation. Intermediate group movements still require independent Stop deadlines for each cover.
11. Compare estimated positions with physically observed positions and confirm the REST/MQTT confidence remains `estimated` or `uncertain` as appropriate. Confirm persisted state after a controlled restart; no movement command should replay.
12. Disable diagnostics, restore or edit the backed-up environment and cover configuration as intended, verify the expected fingerprint/migration behavior, and recheck all covers before normal automation resumes.

## Compatibility and rollback

Diagnostics are opt-in, volatile, and do not affect MQTT, command scheduling, cover configuration fingerprints, or persisted position estimates. The `NewInfoResult` JSON mapping correction separates `newDeviceValues` from `newDeviceInfos`; the active `Session` refresh path already reads these arrays directly from `Message.Response`.

To roll back diagnostics, set `Diagnostics__ProtocolEnabled=false` or remove the `Diagnostics` section and restart. This clears the in-memory ring. To roll back the Goal 05c code, deploy the previous signed Goal 05b artifact using the existing installation rollback procedure; no database or position file migration is required. Do not use any experimental scene or group operation because none was added by this goal.
