#!/usr/bin/env python3
"""Normalize operator-measured cover samples into PiecewiseLinear JSON."""

from __future__ import annotations

import argparse
import csv
import json
import math
import sys
from pathlib import Path
from typing import TextIO

MAX_POINTS = 101
REQUIRED_COLUMNS = ("Direction", "ElapsedSeconds", "OpeningHeightPercent")


class CalibrationError(ValueError):
    pass


def build_configuration(
    source: TextIO,
    open_duration_seconds: float,
    close_duration_seconds: float,
) -> dict[str, object]:
    durations = {
        "opening": validate_duration(open_duration_seconds, "open"),
        "closing": validate_duration(close_duration_seconds, "close"),
    }
    reader = csv.DictReader(source)
    if reader.fieldnames is None or any(column not in reader.fieldnames for column in REQUIRED_COLUMNS):
        raise CalibrationError(
            "CSV header must contain Direction, ElapsedSeconds, and OpeningHeightPercent."
        )

    samples: dict[str, list[tuple[float, float]]] = {"opening": [], "closing": []}
    for row_number, row in enumerate(reader, start=2):
        direction = (row.get("Direction") or "").strip().lower()
        if direction not in samples:
            raise CalibrationError(f"row {row_number}: Direction must be Opening or Closing.")
        elapsed = parse_finite(row.get("ElapsedSeconds"), f"row {row_number} ElapsedSeconds")
        height = parse_finite(row.get("OpeningHeightPercent"), f"row {row_number} OpeningHeightPercent")
        duration = durations[direction]
        if elapsed < 0 or elapsed > duration:
            raise CalibrationError(
                f"row {row_number}: ElapsedSeconds must be between 0 and the {direction} duration ({duration:g})."
            )
        if height < 0 or height > 100:
            raise CalibrationError(f"row {row_number}: OpeningHeightPercent must be between 0 and 100.")
        samples[direction].append((elapsed, height))

    curves: dict[str, list[dict[str, float]]] = {}
    for direction, key in (("opening", "OpeningCurve"), ("closing", "ClosingCurve")):
        curves[key] = normalize_curve(samples[direction], durations[direction], direction)

    return {
        "OpenDurationSeconds": durations["opening"],
        "CloseDurationSeconds": durations["closing"],
        "PositionModel": "PiecewiseLinear",
        **curves,
    }


def normalize_curve(
    samples: list[tuple[float, float]], duration: float, direction: str
) -> list[dict[str, float]]:
    if len(samples) < 2:
        raise CalibrationError(f"{direction} requires at least two measured samples.")
    if len(samples) > MAX_POINTS:
        raise CalibrationError(f"{direction} supports at most {MAX_POINTS} measured samples.")

    start_height, end_height = (0.0, 100.0) if direction == "opening" else (100.0, 0.0)
    if samples[0][0] != 0 or samples[0][1] != start_height:
        raise CalibrationError(
            f"{direction} first sample must be at 0 seconds and {start_height:g}% opening."
        )
    if samples[-1][0] != duration or samples[-1][1] != end_height:
        raise CalibrationError(
            f"{direction} last sample must be at {duration:g} seconds and {end_height:g}% opening."
        )

    curve: list[dict[str, float]] = []
    previous_elapsed = -math.inf
    previous_height = start_height
    for index, (elapsed, height) in enumerate(samples):
        if elapsed <= previous_elapsed:
            raise CalibrationError(
                f"{direction} sample times must be strictly increasing in the input; row {index + 1} is duplicated or out of order."
            )
        if direction == "opening" and height < previous_height:
            raise CalibrationError(f"opening heights must be monotonic; sample {index + 1} moves downward.")
        if direction == "closing" and height > previous_height:
            raise CalibrationError(f"closing heights must be monotonic; sample {index + 1} moves upward.")

        time_percent = min(100.0, max(0.0, elapsed / duration * 100.0))
        curve.append(
            {
                "TimePercent": time_percent,
                "PositionPercent": height,
            }
        )
        previous_elapsed = elapsed
        previous_height = height

    return curve


def validate_duration(value: float, label: str) -> float:
    if not math.isfinite(value) or value <= 0 or value > 3600:
        raise CalibrationError(f"{label} duration must be finite and greater than 0 and at most 3600 seconds.")
    return value


def parse_finite(value: str | None, label: str) -> float:
    try:
        parsed = float(value or "")
    except ValueError as error:
        raise CalibrationError(f"{label} must be a finite number.") from error
    if not math.isfinite(parsed):
        raise CalibrationError(f"{label} must be a finite number.")
    return parsed


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("measurements", type=Path, help="read-only CSV measurement file")
    parser.add_argument("--open-duration-seconds", required=True, type=float)
    parser.add_argument("--close-duration-seconds", required=True, type=float)
    parser.add_argument("--output", type=Path, help="optional JSON output file; never overwrites the input")
    args = parser.parse_args()

    if args.output is not None and args.output.resolve() == args.measurements.resolve():
        parser.error("--output must be a separate file; the source measurement data is never modified.")

    try:
        with args.measurements.open("r", encoding="utf-8-sig", newline="") as source:
            configuration = build_configuration(
                source, args.open_duration_seconds, args.close_duration_seconds
            )
        rendered = json.dumps(configuration, indent=2, allow_nan=False) + "\n"
        if args.output is None:
            sys.stdout.write(rendered)
        else:
            args.output.write_text(rendered, encoding="utf-8")
    except (OSError, CalibrationError) as error:
        print(f"calibration error: {error}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
