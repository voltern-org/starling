# SPDX-License-Identifier: Apache-2.0
import io
import unittest
from contextlib import redirect_stdout

from ci_timing import check_budgets


class TimeBudgetTests(unittest.TestCase):
    def check(self, seconds, history):
        stage = "Test (non-E2E)"
        summary = io.StringIO()
        annotations = io.StringIO()
        with redirect_stdout(annotations):
            failed = check_budgets(summary, {stage: seconds}, [{stage: s} for s in history])
        return failed, annotations.getvalue(), summary.getvalue()

    def test_tenth_success_still_calibrates_and_slow_history_cannot_raise_the_limit(self):
        failed, annotations, summary = self.check(121, [140] * 9)
        self.assertFalse(failed)
        self.assertIn("::warning::", annotations)
        self.assertIn("9/10", summary)

        failed, annotations, summary = self.check(121, [140] * 10)
        self.assertTrue(failed)
        self.assertIn("::error::", annotations)
        self.assertIn("120s", summary)

    def test_ninety_percent_through_the_exact_budget_warns_without_failing(self):
        for seconds in (107, 108, 120):
            with self.subTest(seconds=seconds):
                failed, annotations, _ = self.check(seconds, [120] * 10)
                self.assertFalse(failed)
                self.assertEqual("::warning::" in annotations, seconds >= 108)

    def test_fifteen_percent_over_the_median_warns_even_below_the_budget_warning(self):
        history = [70] * 5 + [90] * 4 + [180]
        failed, annotations, summary = self.check(92, history)
        self.assertFalse(failed)
        self.assertIn("::warning::", annotations)
        self.assertIn("+15%", summary)
        self.assertEqual(self.check(91, history)[1], "")
