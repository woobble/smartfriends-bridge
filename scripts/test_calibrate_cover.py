import io
import json
import unittest

from calibrate_cover import CalibrationError, build_configuration


class CalibrationUtilityTests(unittest.TestCase):
    def test_normalizes_direction_specific_samples_and_preserves_a_flat_segment(self):
        measurements = io.StringIO(
            "Direction,ElapsedSeconds,OpeningHeightPercent\n"
            "Opening,0,0\n"
            "Opening,2.5,10\n"
            "Opening,5,10\n"
            "Opening,10,100\n"
            "Closing,0,100\n"
            "Closing,6,55\n"
            "Closing,12,0\n"
        )

        configuration = build_configuration(measurements, 10, 12)

        self.assertEqual(configuration["PositionModel"], "PiecewiseLinear")
        self.assertEqual(configuration["OpeningCurve"], [
            {"TimePercent": 0, "PositionPercent": 0},
            {"TimePercent": 25, "PositionPercent": 10},
            {"TimePercent": 50, "PositionPercent": 10},
            {"TimePercent": 100, "PositionPercent": 100},
        ])
        self.assertEqual(configuration["ClosingCurve"][1], {
            "TimePercent": 50, "PositionPercent": 55
        })

    def test_same_input_produces_reproducible_json(self):
        content = (
            "Direction,ElapsedSeconds,OpeningHeightPercent\n"
            "Opening,0,0\nOpening,5,20\nOpening,10,100\n"
            "Closing,0,100\nClosing,6,55\nClosing,12,0\n"
        )
        first = json.dumps(build_configuration(io.StringIO(content), 10, 12), sort_keys=True)
        second = json.dumps(build_configuration(io.StringIO(content), 10, 12), sort_keys=True)
        self.assertEqual(first, second)

    def test_rejects_duplicate_or_out_of_order_times(self):
        measurements = io.StringIO(
            "Direction,ElapsedSeconds,OpeningHeightPercent\n"
            "Opening,0,0\nOpening,5,50\nOpening,5,60\nOpening,10,100\n"
            "Closing,0,100\nClosing,12,0\n"
        )
        with self.assertRaisesRegex(CalibrationError, "strictly increasing"):
            build_configuration(measurements, 10, 12)

    def test_rejects_nonmonotonic_measurements_without_smoothing_them(self):
        measurements = io.StringIO(
            "Direction,ElapsedSeconds,OpeningHeightPercent\n"
            "Opening,0,0\nOpening,5,60\nOpening,8,55\nOpening,10,100\n"
            "Closing,0,100\nClosing,12,0\n"
        )
        with self.assertRaisesRegex(CalibrationError, "monotonic"):
            build_configuration(measurements, 10, 12)

    def test_requires_full_travel_endpoint_samples_for_both_directions(self):
        measurements = io.StringIO(
            "Direction,ElapsedSeconds,OpeningHeightPercent\n"
            "Opening,0,0\nOpening,10,100\nClosing,0,100\nClosing,10,0\n"
        )
        with self.assertRaisesRegex(CalibrationError, "last sample must be at 12"):
            build_configuration(measurements, 10, 12)


if __name__ == "__main__":
    unittest.main()
