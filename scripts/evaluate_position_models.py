#!/usr/bin/env python3
"""Deterministic synthetic accuracy evaluation for linear and piecewise cover models."""

from __future__ import annotations

import json
import math
import random
from typing import Sequence

Point = tuple[float, float]

OPENING_TRUTH: tuple[Point, ...] = (
    (0, 0), (8, 0), (16, 5), (30, 14), (45, 32), (60, 55), (78, 78), (90, 93), (100, 100)
)
CLOSING_TRUTH: tuple[Point, ...] = (
    (0, 100), (12, 82), (27, 55), (44, 27), (60, 27), (84, 9), (100, 0)
)
SAMPLE_COUNTS = (3, 5, 9, 11, 21)


def interpolate(curve: Sequence[Point], time_percent: float) -> float:
    coordinate = min(100.0, max(0.0, time_percent))
    for (left_time, left_position), (right_time, right_position) in zip(curve, curve[1:]):
        if coordinate <= right_time:
            fraction = (coordinate - left_time) / (right_time - left_time)
            return left_position + fraction * (right_position - left_position)
    return curve[-1][1]


def inverse_first(curve: Sequence[Point], position_percent: float) -> float:
    if position_percent == curve[0][1]:
        return curve[0][0]
    for (left_time, left_position), (right_time, right_position) in zip(curve, curve[1:]):
        if left_position == right_position:
            if position_percent == left_position:
                return left_time
            continue
        low, high = sorted((left_position, right_position))
        if low <= position_percent <= high:
            ratio = (position_percent - left_position) / (right_position - left_position)
            return left_time + ratio * (right_time - left_time)
    return curve[-1][0]


def sample_curve(truth: Sequence[Point], count: int, noise: Sequence[float] | None = None) -> tuple[Point, ...]:
    points = []
    for index in range(count):
        time_percent = index * 100.0 / (count - 1)
        position = interpolate(truth, time_percent)
        if noise is not None and index not in (0, count - 1):
            position += noise[index]
        points.append((time_percent, min(100.0, max(0.0, position))))
    return tuple(points)


def monotonic(curve: Sequence[Point], opening: bool) -> bool:
    values = [point[1] for point in curve]
    return all(a <= b for a, b in zip(values, values[1:])) if opening else all(
        a >= b for a, b in zip(values, values[1:])
    )


def metrics(errors: Sequence[float]) -> dict[str, float]:
    return {
        "max_abs_percent": max(errors),
        "mean_abs_percent": sum(errors) / len(errors),
        "rmse_percent": math.sqrt(sum(error * error for error in errors) / len(errors)),
    }


def forward_errors(
    approximation: Sequence[Point], truth: Sequence[Point], resolution: int = 10_000
) -> list[float]:
    return [
        abs(interpolate(approximation, index * 100.0 / resolution) - interpolate(truth, index * 100.0 / resolution))
        for index in range(resolution + 1)
    ]


def target_errors(approximation: Sequence[Point], truth: Sequence[Point]) -> list[float]:
    errors = []
    start, end = truth[0][1], truth[-1][1]
    for step in range(101):
        target = start + (end - start) * step / 100
        dispatch_coordinate = inverse_first(approximation, target)
        errors.append(abs(interpolate(truth, dispatch_coordinate) - target))
    return errors


def evaluate() -> dict[str, object]:
    directions = (("opening", OPENING_TRUTH), ("closing", CLOSING_TRUTH))
    output: dict[str, object] = {
        "synthetic_only": True,
        "ground_truth": {name: [[t, p] for t, p in truth] for name, truth in directions},
        "sample_counts": {},
    }

    for count in SAMPLE_COUNTS:
        forward_by_model: dict[str, list[float]] = {"linear": [], "piecewise_linear": []}
        target_by_model: dict[str, list[float]] = {"linear": [], "piecewise_linear": []}
        for name, truth in directions:
            sampled = sample_curve(truth, count)
            linear = ((0, 0), (100, 100)) if name == "opening" else ((0, 100), (100, 0))
            forward_by_model["linear"].extend(forward_errors(linear, truth))
            forward_by_model["piecewise_linear"].extend(forward_errors(sampled, truth))
            target_by_model["linear"].extend(target_errors(linear, truth))
            target_by_model["piecewise_linear"].extend(target_errors(sampled, truth))
        output["sample_counts"][str(count)] = {
            "forward": {key: metrics(values) for key, values in forward_by_model.items()},
            "target_position": {key: metrics(values) for key, values in target_by_model.items()},
            "curve_segment_comparisons_per_query_max": count - 1,
        }

    rng = random.Random(0x05D)
    noise = {"sigma_percent": 0.5, "draws": 1_000, "accepted_monotonic_draws": 0, "rejected_nonmonotonic_draws": 0}
    accepted_errors: list[float] = []
    for _ in range(noise["draws"]):
        draw_errors = []
        valid = True
        for name, truth in directions:
            sampled_count = 11
            offsets = [0.0] + [rng.gauss(0, noise["sigma_percent"]) for _ in range(sampled_count - 2)] + [0.0]
            curve = sample_curve(truth, sampled_count, offsets)
            if not monotonic(curve, name == "opening"):
                valid = False
                break
            draw_errors.extend(forward_errors(curve, truth, resolution=100))
        if valid:
            noise["accepted_monotonic_draws"] += 1
            accepted_errors.extend(draw_errors)
        else:
            noise["rejected_nonmonotonic_draws"] += 1
    noise["accepted_curve_error"] = metrics(accepted_errors) if accepted_errors else None
    output["measurement_noise"] = noise

    # A configured zero latency against a synthetic 400 ms startup and 200 ms
    # Stop delay produces a net 200 ms short run for a 20 second full traversal.
    target_error = []
    corrected_error = []
    for _, truth in directions:
        for step in range(1, 100):
            target_coordinate = step
            actual_coordinate = max(0.0, target_coordinate - 0.2 / 20 * 100)
            target_position = interpolate(truth, target_coordinate)
            target_error.append(abs(interpolate(truth, actual_coordinate) - target_position))
            corrected_error.append(abs(interpolate(truth, target_coordinate) - target_position))
    output["latency_mismatch"] = {
        "actual_start_delay_ms": 400,
        "actual_stop_delay_ms": 200,
        "configured_start_and_stop_delay_ms": 0,
        "uncompensated_target_error": metrics(target_error),
        "when_both_delays_are_configured_correctly": metrics(corrected_error),
    }

    # Synthetic 2% full-travel reversal lag demonstrates a mechanical state
    # error that static direction curves cannot infer from physical position.
    reversal_errors = []
    for _, truth in directions:
        for target_coordinate in range(3, 101):
            lagged = max(0, target_coordinate - 2)
            reversal_errors.append(abs(interpolate(truth, target_coordinate) - interpolate(truth, lagged)))
    output["direction_reversal_hysteresis"] = {
        "imposed_normalized_lag_percent": 2,
        "position_error": metrics(reversal_errors),
    }
    return output


if __name__ == "__main__":
    print(json.dumps(evaluate(), indent=2, sort_keys=True, allow_nan=False))
