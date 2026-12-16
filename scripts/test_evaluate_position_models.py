import unittest

from evaluate_position_models import evaluate


class SyntheticPositionEvaluationTests(unittest.TestCase):
    def test_evaluation_is_deterministic_and_piecewise_samples_improve_this_ground_truth(self):
        result = evaluate()
        self.assertEqual(result, evaluate())

        self.assertTrue(result["synthetic_only"])
        self.assertEqual(set(result["sample_counts"]), {"3", "5", "9", "11", "21"})
        self.assertLess(
            result["sample_counts"]["11"]["forward"]["piecewise_linear"]["mean_abs_percent"],
            result["sample_counts"]["11"]["forward"]["linear"]["mean_abs_percent"],
        )
        self.assertEqual(result["measurement_noise"]["draws"], 1_000)
        self.assertEqual(
            result["measurement_noise"]["accepted_monotonic_draws"]
            + result["measurement_noise"]["rejected_nonmonotonic_draws"],
            1_000,
        )
        self.assertEqual(
            result["latency_mismatch"]["when_both_delays_are_configured_correctly"]["max_abs_percent"],
            0,
        )


if __name__ == "__main__":
    unittest.main()
