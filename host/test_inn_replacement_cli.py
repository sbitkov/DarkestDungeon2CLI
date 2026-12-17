"""Offline text command parser tests, without a Windows named pipe."""
import contextlib
import io
import sys
import types
import unittest
from unittest.mock import patch

# Host has a Windows console import, unused in these pure parser tests.
if sys.platform != "win32":
    sys.modules.setdefault("msvcrt", types.ModuleType("msvcrt"))

from host import read_command, _print_inn_replacement


class InnReplacementCliTests(unittest.TestCase):
    def setUp(self):
        self.replacement = {
            "available": True,
            "seats": [{"slot": 0, "actor_guid": 15, "vacant": False},
                      {"slot": 2, "actor_guid": 0, "vacant": True}],
            "candidates": [{"actor_guid": 82, "actor_name": "Candidate"}],
            "available_actions": [
                {"action": "replacement"},
                {"action": "inn_replacement_inspect", "actor_guid": 82},
                {"action": "inn_replacement_recruit", "actor_guid": 82, "slot": 2},
            ],
        }
        self.session = {"frontend_snapshot": {
            "frontend_state": "inn", "replacement": self.replacement,
            "available_actions": self.replacement["available_actions"],
        }}

    def command(self, *inputs):
        with patch("builtins.input", side_effect=inputs), contextlib.redirect_stdout(io.StringIO()):
            return read_command(self.session)

    def test_refresh(self):
        self.assertEqual(self.command("replacement"),
                         {"type": "command", "action": "replacement"})

    def test_live_inn_state(self):
        self.assertEqual(self.command("state"), {"type": "command", "action": "state"})

    def test_live_store_state(self):
        self.session["frontend_snapshot"] = {"frontend_state": "store"}
        self.assertEqual(self.command("state"), {"type": "command", "action": "state"})

    def test_inspect_valid_candidate(self):
        self.assertEqual(self.command("inspect_replacement 82"),
                         {"type": "command", "action": "inn_replacement_inspect", "actor_guid": 82})

    def test_recruit_valid_chair(self):
        self.assertEqual(self.command("recruit 82 2"),
                         {"type": "command", "action": "inn_replacement_recruit", "actor_guid": 82, "slot": 2})

    def test_wrong_candidate_and_occupied_chair_rejected(self):
        self.assertEqual(self.command("inspect_replacement 15", "recruit 12 2", "recruit 82 0", "replacement"),
                         {"type": "command", "action": "replacement"})

    def test_random_only_when_advertised(self):
        self.assertEqual(self.command("recruit_random 2", "replacement"),
                         {"type": "command", "action": "replacement"})
        self.replacement["available_actions"].append(
            {"action": "inn_replacement_recruit", "actor_guid": 0, "slot": 2})
        self.assertEqual(self.command("recruit_random 2"),
                         {"type": "command", "action": "inn_replacement_recruit", "actor_guid": 0, "slot": 2})

    def test_print_exposes_only_offered_combinations(self):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            _print_inn_replacement(self.replacement)
        self.assertIn("slot 2: empty", output.getvalue())
        self.assertIn("recruit 82 2", output.getvalue())
        self.assertNotIn("recruit 82 0", output.getvalue())
        self.assertNotIn("recruit_random", output.getvalue())


if __name__ == "__main__":
    unittest.main()
