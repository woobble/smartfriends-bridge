# Timed cover position calibration

## Position definition

Use the same physical definition for every reading:

- **0%** is the fully closed hardware endpoint.
- **100%** is the fully open hardware endpoint.
- An intermediate value is the visible opening height divided by the full visible opening span, expressed as a percentage.

Measure visible opening height, not daylight, transparency, or light transmission. A section where the motor runs while the visible opening does not change is represented by repeated `PositionPercent` values at different `TimePercent` values. That is a flat curve segment.

## Measurement procedure

Calibrate one cover at a time, in both directions. Keep its normal load and physical endstop protection in place. Do not mix movement of a second cover into the recording.

1. Record the cover, direction, load, date, and measurement conditions in a local worksheet. Record private device identifiers only in the operator's own files.
2. With the cover at the closed endpoint, make one uninterrupted full opening run. Record the SmartFriends command transmission time, the first visible motor movement time, and the time the cover reaches the open endpoint. Repeat from the open endpoint for a full closing run.
3. Use the interval from first physical movement to the opposite endpoint as the physical full-travel duration. Record command-to-motion startup delay separately. Do not add startup delay to the curve duration.
4. For Stop latency, on a separate partial run record Stop transmission and the time visible movement ends. Record the difference separately as `StopDelayMilliseconds`; do not fold it into the physical curve duration.
5. Use a fixed camera with a visible clock or timestamped video. From each uninterrupted run, extract about 9–11 elapsed-time / visible-height samples per direction, including both endpoints. Add samples close together around winding transitions and flat sections.
6. Convert each elapsed movement time to `TimePercent = elapsed physical movement seconds / full physical travel seconds * 100`. Measure each height as a percentage of the total visible opening span. Keep opening and closing samples separate.
7. Repeat the runs and compare corresponding normalized samples. Use representative repeated measurements and record their spread. If samples reverse direction because of measurement noise, check or repeat the measurements; do not silently smooth or force the curve to be monotonic.
8. Use separate startup and Stop latency settings for the delay from bridge transmission to physical movement and the delay from Stop transmission to physical motion ending. These are estimates and can vary with radio load.

`OpenDurationSeconds` and `CloseDurationSeconds` are the physical durations used to normalize each direction. `OpenStartDelayMilliseconds`, `CloseStartDelayMilliseconds`, and `StopDelayMilliseconds` are separate command-to-physical-motion timing assumptions. The scheduler's configured command spacing affects dispatch timing, not a curve's normalized physical travel coordinate.

## Offline CSV utility

The standard-library Python utility reads a local CSV and emits JSON. It never writes to `deviceMap.json`, moves a motor, changes samples, or needs a third-party Python package. Preserve the source measurement file unchanged.

The CSV header is:

```csv
Direction,ElapsedSeconds,OpeningHeightPercent
```

Rows for each direction must remain in strictly increasing elapsed-time order. `Direction` is `Opening` or `Closing`. Provide both endpoint samples for each direction. Flat height segments are retained. The utility rejects duplicate or out-of-order times, endpoint mismatches, out-of-range values, non-finite numbers, and nonmonotonic measurements instead of correcting them.

Synthetic input (not measured motor data):

```csv
Direction,ElapsedSeconds,OpeningHeightPercent
Opening,0,0
Opening,5,20
Opening,10,100
Closing,0,100
Closing,6,55
Closing,12,0
```

Generate a fragment for `PositionTracking` with:

```sh
python3 scripts/calibrate_cover.py measurements.csv \
  --open-duration-seconds 10 \
  --close-duration-seconds 12
```

Expected output for that synthetic input:

```json
{
  "OpenDurationSeconds": 10.0,
  "CloseDurationSeconds": 12.0,
  "PositionModel": "PiecewiseLinear",
  "OpeningCurve": [
    { "TimePercent": 0.0, "PositionPercent": 0.0 },
    { "TimePercent": 50.0, "PositionPercent": 20.0 },
    { "TimePercent": 100.0, "PositionPercent": 100.0 }
  ],
  "ClosingCurve": [
    { "TimePercent": 0.0, "PositionPercent": 100.0 },
    { "TimePercent": 50.0, "PositionPercent": 55.0 },
    { "TimePercent": 100.0, "PositionPercent": 0.0 }
  ]
}
```

To save the fragment separately, add `--output position-calibration.json`; the output path must differ from the input path. Review the JSON and manually copy the settings into the intended timed cover mapping after backing up configuration and state files.

For a reproducible model-only comparison against synthetic nonlinear curves, run `python3 scripts/evaluate_position_models.py`. The output includes forward and target-position errors for 3, 5, 9, 11, and 21 calibration points, seeded measurement noise, injected latency mismatch, a synthetic reversal lag, and the maximum segment comparisons per model lookup. These values illustrate approximation behavior only; they are not physical accuracy measurements for any motor.

## Model and ambiguity semantics

Opening and closing curves are independently monotonic piecewise-linear mappings from normalized motor travel time to visible position. Time must start at 0 and end at 100. Opening position starts at 0 and ends at 100; closing starts at 100 and ends at 0. Curves may have different point counts and irregular spacing. At most 101 points are accepted per direction.

The bridge maps elapsed physical travel time forward through the selected direction's curve. For an intermediate target it inverts the same direction's curve. It selects the first coordinate that reaches a target plateau. If a motor is stopped within a plateau during a normal timed movement, the known travel coordinate is retained and persisted, so a later movement in the same direction can resume from that coordinate. A manual correction identifies a physical position but cannot identify which point within a plateau the motor occupies. The bridge preserves that ambiguity; it allows intermediate movement only when the requested direction has a unique inverse coordinate. Otherwise, it withholds that movement and reports that endpoint referencing or a position outside the plateau is needed.

An explicitly reached endpoint maps to the start or end travel coordinate for a subsequent movement. A direction reversal maps the current visible position through the new direction's curve. If that inverse is flat, the new coordinate is ambiguous and intermediate positioning is withheld. Direction-specific static curves cannot represent every mechanical slack or hysteresis state after an arbitrary reversal. The position remains an estimate; there is no sensor feedback in this model.

HardwareEndstop endpoint operation remains a full-travel observation of configured duration plus that direction's startup delay and `EndstopMarginSeconds`. A known starting coordinate can provide intermediate estimates during that observation, but it does not shorten the observation or cause a normal Stop transmission. Hardware endstops must be known to operate independently and safely. `TimedStop` continues to use scheduled Stops for endpoints and intermediate targets.

## Configuration change, migration, and rollback

Linear remains the default. An omitted or explicit `PositionModel: "Linear"` preserves existing positioning behavior and the legacy fingerprint. A `PiecewiseLinear` fingerprint covers the model and both curve point sequences. Changing the model or any point marks the stored estimate uncertain at startup because an old percentage cannot be assumed to have the same calibration meaning. Nonlinear state adds an optional normalized travel coordinate and direction to the existing version 1 position record; older records without those fields remain valid. Interrupted movement is still restored as uncertain and no command is replayed.

Before changing a cover, stop its control service and back up `deviceMap.json` and `positions.json`. Configure and validate one cover first. On restart after a fingerprint change, check the physical cover and either use a supported endpoint reference operation or enter a manual correction after viewing the cover. A manual correction on a plateau still cannot establish a unique travel coordinate. Validate both directions and representative intermediate points before extending the configuration to other covers.

To roll back, restore the previous `deviceMap.json` or remove `PositionModel`, `OpeningCurve`, and `ClosingCurve` to select Linear. The fingerprint changes back, so the estimate becomes uncertain again. Check/correct or reference the cover before subsequent intermediate positioning. Retain the position-file backup until the rollback is verified.

## Manual production acceptance procedure

This procedure is for a later operator-run validation; it is not part of automated tests.

1. Back up `deviceMap.json` and `positions.json`. Verify the motor's independent endstops and record the per-cover full travel durations and latency assumptions.
2. Select one cover and confirm the bridge reports `PositionModel: PiecewiseLinear`, the expected direction-specific curve, and an estimated confidence. Do not interpret command echoes as physical feedback.
3. At a known endpoint, run an endpoint reference. Confirm physical travel to the endpoint, the absence of an automatic Stop for `HardwareEndstop`, and the estimated endpoint state after the full observation window.
4. Check the physical visible opening against the reported estimate at several calibrated curve knots and between knots, in opening and closing directions. Include any flat/slack regions.
5. Exercise intermediate-to-intermediate movement, same-direction target changes, a direction reversal, and a manual Stop. Confirm the scheduled Stop occurs for `TimedStop` or intermediate movements, and that reported position remains estimated/uncertain rather than sensor-confirmed.
6. Correct the position on a calibrated plateau. Confirm the diagnostic reports coordinate ambiguity and that an unsupported intermediate request is withheld. Reference at an endpoint, then verify intermediate requests work again.
7. Restart the bridge after a stationary stop and confirm the saved coordinate is restored only when the fingerprint matches. Restart during movement only in a controlled test; verify the bridge marks the prior movement uncertain and sends no replay command.
8. Review logs, REST snapshots, MQTT attributes, and position persistence for the selected model, direction, target coordinate, confidence, and any Stop lateness. Do not use a command echo as confirmation of actual movement.
9. After the single-cover check, extend to other covers individually using each cover's own durations, latency, and curves. Confirm concurrent moves remain independent.
10. If the measured result is unacceptable, stop the service, restore backed-up configuration and state, restart, and recheck position before control.
