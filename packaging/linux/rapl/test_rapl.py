"""Deterministic tests with no access to sysfs or systemd."""

from pathlib import Path
import runpy
import unittest

sampler = runpy.run_path(str(Path(__file__).with_name("aoostar-rapl.py")))
average = sampler["average"]
SECOND = sampler["SECOND"]


class PackagePowerTests(unittest.TestCase):
    def test_uses_elapsed_time_instead_of_nominal_interval(self):
        self.assertEqual(average(59_592_079_668, 59_616_677_822, 65_532_610_987, 1_999_957_821), 12_299)

    def test_rollover_and_counter_reset(self):
        self.assertEqual(average(95_000_000, 2_000_000, 100_000_000, SECOND), 7_000)
        self.assertIsNone(average(9_000_000, 0, 100_000_000, SECOND))

    def test_short_intervals_and_suspend_gaps_are_skipped(self):
        for elapsed in (0, SECOND - 1, 3 * SECOND + 1):
            with self.subTest(elapsed=elapsed):
                self.assertIsNone(average(0, 123, 1000, elapsed))

    def test_rejects_invalid_counters_and_impossible_power(self):
        for old, new, limit in ((-1, 0, 10), (0, 101, 100), (101, 0, 100), (0, 2_000_000_000, 5_000_000_000)):
            with self.subTest(old=old, new=new):
                self.assertIsNone(average(old, new, limit, SECOND))

    def test_zero_is_a_valid_average(self):
        self.assertEqual(average(123, 123, 1000, SECOND), 0)


if __name__ == "__main__":
    unittest.main()
