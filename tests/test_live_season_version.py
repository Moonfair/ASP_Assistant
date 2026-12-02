import importlib.util
from pathlib import Path
import unittest


spec = importlib.util.spec_from_file_location("fetch_spdatabase", Path(__file__).resolve().parents[1] / "data/fetch_spdatabase.py")
fetcher = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fetcher)


class LiveSeasonVersionTests(unittest.TestCase):
    def setUp(self):
        self.versions = {
            "future": {"activityId": "act", "startTime": 30, "endTime": 40},
            "old": {"activityId": "act", "startTime": 10, "endTime": 19},
            "other": {"activityId": "other", "startTime": 10, "endTime": 40},
            "hotfix": {"activityId": "act", "startTime": 20, "endTime": 29},
        }

    def test_uses_effective_window_not_table_order_or_newest_key(self):
        self.assertEqual("old", fetcher.active_version(self.versions, "act", 19))
        self.assertEqual("hotfix", fetcher.active_version(self.versions, "act", 20))

    def test_does_not_silently_generate_outdated_or_ambiguous_data(self):
        with self.assertRaises(ValueError):
            fetcher.active_version(self.versions, "act", 41)
        self.versions["old"]["endTime"] = 20
        with self.assertRaises(ValueError):
            fetcher.active_version(self.versions, "act", 20)
