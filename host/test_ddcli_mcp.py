"""Offline MCP adapter tests; no DD2 installation or Named Pipe required."""
import json
import queue
import unittest

from ddcli_mcp import GameSession


class FakePipe:
    def __init__(self, inbox):
        self.inbox = inbox
        self.writes = []
        self.closed = False

    def write(self, data):
        value = json.loads(data.decode("utf-8"))
        self.writes.append(value)
        self.inbox.put(("message", {
            "type": "state",
            "frontend_state": "main_menu",
            "available_actions": [{"action": "new_expedition"}],
        }))
        return len(data)

    def close(self):
        self.closed = True


class BridgeSessionTests(unittest.TestCase):
    def setUp(self):
        self.game = GameSession("fake-pipe", timeout=1.0)
        self.game.pipe = FakePipe(self.game.inbox)

    def test_state_request_uses_native_command(self):
        result = self.game._exchange("state")
        self.assertEqual(
            self.game.pipe.writes,
            [{"type": "command", "action": "state"}],
        )
        self.assertEqual(result["messages"][-1]["frontend_state"], "main_menu")

    def test_reserve_queries_keep_inn_ready_and_are_retry_safe(self):
        class ReservePipe(FakePipe):
            def write(self, data):
                command = json.loads(data.decode("utf-8"))
                self.writes.append(command)
                self.inbox.put(("message", {
                    "type": ("hero_inspection" if command["action"] == "inn_replacement_inspect"
                             else "inn_replacement_state"),
                    "frontend_state": "inn", "available": True,
                }))
                return len(data)

        self.game.snapshot = {"type": "ready", "frontend_state": "inn"}
        self.game.snapshot_sequence = 1
        self.game.sequence = 1
        self.game.pipe = ReservePipe(self.game.inbox)
        for action, args in (
            ("replacement", {}),
            ("inn_replacement_state", {}),
            ("inn_replacement_inspect", {"actor_guid": 73}),
        ):
            with self.subTest(action=action):
                result = self.game._exchange(action, args)
                self.assertEqual(result["response_kind"], "state_observed")
                self.assertTrue(result["retry_safe"])
                self.assertTrue(result["read_only_query"])
                self.assertEqual(result["frontend_transition"], "none")
                self.assertEqual(result["snapshot_sequence"], 1)
                self.assertFalse(result["snapshot_stale"])

    def test_recruit_waits_for_ready_after_roster_result(self):
        class RecruitPipe(FakePipe):
            def write(self, data):
                command = json.loads(data.decode("utf-8"))
                self.writes.append(command)
                self.inbox.put(("message", {
                    "type": "inn_replacement_result", "added_actor_guid": 82,
                    "slot": 2, "roster_confirmed": True,
                }))
                self.inbox.put(("message", {
                    "type": "ready", "frontend_state": "inn",
                    "replacement": {"seats": [{"slot": 2, "actor_guid": 82}]},
                    "available_actions": [{"action": "replacement"}],
                }))
                return len(data)
        self.game.pipe = RecruitPipe(self.game.inbox)
        result = self.game._exchange("inn_replacement_recruit", {"actor_guid": 0, "slot": 2})
        self.assertEqual(self.game.pipe.writes[-1], {
            "type": "command", "action": "inn_replacement_recruit",
            "actor_guid": 0, "slot": 2,
        })
        self.assertEqual([m["type"] for m in result["messages"]],
                         ["inn_replacement_result", "ready"])
        self.assertEqual(result["response_kind"], "ready_observed")
        self.assertFalse(result["retry_safe"])
        self.assertFalse(result["snapshot_stale"])
        self.assertEqual(self.game.snapshot["replacement"]["seats"][0]["actor_guid"], 82)

    def test_recruit_result_without_ready_is_not_retryable(self):
        class ResultOnlyPipe(FakePipe):
            def write(self, data):
                self.inbox.put(("message", {
                    "type": "inn_replacement_result", "added_actor_guid": 82,
                    "roster_confirmed": True,
                }))
                return len(data)

        self.game.timeout = 0.02
        self.game.pipe = ResultOnlyPipe(self.game.inbox)
        self.game.snapshot = {"type": "ready", "frontend_state": "inn"}
        result = self.game._exchange("inn_replacement_recruit", {"actor_guid": 82, "slot": 2})
        self.assertEqual(result["response_kind"], "unknown")
        self.assertFalse(result["retry_safe"])
        self.assertTrue(result["snapshot_stale"])
        self.assertEqual(result["messages"][0]["added_actor_guid"], 82)

    def test_rejected_recruit_is_not_retryable(self):
        class RejectPipe(FakePipe):
            def write(self, data):
                self.inbox.put(("message", {
                    "type": "error", "code": "command_rejected",
                    "message": "reserve candidate or vacant chair is no longer available",
                }))
                return len(data)

        self.game.pipe = RejectPipe(self.game.inbox)
        result = self.game._exchange("inn_replacement_recruit", {"actor_guid": 82, "slot": 2})
        self.assertEqual(result["response_kind"], "bridge_rejected")
        self.assertFalse(result["retry_safe"])
        self.assertTrue(result["snapshot_stale"])

    def test_store_read_only_queries_do_not_invalidate_ready(self):
        class QueryPipe(FakePipe):
            def write(self, data):
                value = json.loads(data.decode("utf-8"))
                self.writes.append(value)
                kind = {"map": "map_state", "equipment_state": "equipment_state",
                        "inspect_hero": "hero_inspection",
                        "inn_hire_inspect": "hero_inspection"}[value["action"]]
                self.inbox.put(("message", {"type": kind}))
                return len(data)

        self.game.snapshot = {"type": "ready", "frontend_state": "store"}
        self.game.sequence = self.game.snapshot_sequence = 548
        self.game.pipe = QueryPipe(self.game.inbox)
        for action in ("map", "equipment_state", "inspect_hero", "inn_hire_inspect"):
            with self.subTest(action=action):
                result = self.game._exchange(action)
                self.assertTrue(result["retry_safe"])
                self.assertTrue(result["read_only_query"])
                self.assertFalse(result["snapshot_stale"])
                self.assertEqual(result["snapshot_sequence"], 548)
                self.assertEqual(result["frontend_state"], "store")

    def test_store_queries_preserve_stale_until_live_state(self):
        class QueryPipe(FakePipe):
            def write(self, data):
                value = json.loads(data.decode("utf-8"))
                if value["action"] == "map":
                    msg = {"type": "map_state"}
                else:
                    msg = {"type": "state", "frontend_state": "store",
                           "items": [], "available_actions": [{"action": "leave"}]}
                self.inbox.put(("message", msg))
                return len(data)

        self.game.snapshot = {"type": "ready", "frontend_state": "store"}
        self.game.snapshot_stale = True
        self.game.pipe = QueryPipe(self.game.inbox)
        self.assertTrue(self.game._exchange("map")["snapshot_stale"])
        result = self.game._exchange("state")
        self.assertFalse(result["snapshot_stale"])
        self.assertEqual(result["frontend_state_source"], "fresh")
        self.assertEqual(self.game.snapshot["available_actions"], [{"action": "leave"}])

    def test_store_state_and_purchases_refresh_canonical_boundary(self):
        class StorePipe(FakePipe):
            def write(self, data):
                command = json.loads(data.decode("utf-8"))
                self.writes.append(command)
                qty = 1 if command["action"] == "store_state" else 0
                self.inbox.put(("message", {
                    "type": "store_state", "frontend_state": "store",
                    "items": [{"slot": 2, "qty": qty}] if qty else [],
                    "available_actions": ([{"action": "buy", "slot": 2}] if qty else [])
                                         + [{"action": "leave"}],
                }))
                return len(data)

        self.game.snapshot = {"type": "ready", "frontend_state": "store"}
        self.game.snapshot_stale = True
        self.game.pipe = StorePipe(self.game.inbox)
        result = self.game._exchange("store_state")
        self.assertTrue(result["retry_safe"])
        self.assertFalse(result["snapshot_stale"])
        self.assertEqual(result["frontend_state_source"], "fresh")
        result = self.game._exchange("buy", {"slot": 2})
        self.assertFalse(result["retry_safe"])
        self.assertFalse(result["snapshot_stale"])
        self.assertFalse(result["command_completion_confirmed"])
        self.assertEqual(self.game.snapshot["items"], [])
        self.assertEqual(self.game.snapshot["available_actions"], [{"action": "leave"}])

    def test_legacy_or_incomplete_store_state_does_not_clear_staleness(self):
        self.game.snapshot = {"type": "ready", "frontend_state": "store"}
        self.game.snapshot_stale = True
        for message in (
            {"type": "store_state", "items": [], "available_actions": []},
            {"type": "store_state", "frontend_state": "store"},
        ):
            self.game._record(message)
            self.assertTrue(self.game.snapshot_stale)
            self.assertEqual(self.game.snapshot["type"], "ready")

    def test_rejected_read_only_inspection_preserves_fresh_ready(self):
        class RejectPipe(FakePipe):
            def write(self, data):
                self.inbox.put(("message", {
                    "type": "error", "code": "command_rejected",
                    "message": "inspection not available here",
                }))
                return len(data)

        self.game.snapshot = {"type": "ready", "frontend_state": "store"}
        self.game.pipe = RejectPipe(self.game.inbox)
        result = self.game._exchange("inspect_hero", {"actor_guid": 12})
        self.assertTrue(result["retry_safe"])
        self.assertFalse(result["snapshot_stale"])
        self.assertFalse(result["refresh_succeeded"])

    def test_action_arguments_pass_through_unmodified(self):
        self.game._exchange("skill", {
            "performer_guid": 12, "skill_id": "Strike", "target_guid": 23,
        })
        self.assertEqual(self.game.pipe.writes[-1], {
            "type": "command", "action": "skill",
            "performer_guid": 12, "skill_id": "Strike", "target_guid": 23,
        })

    def test_cannot_override_command_envelope(self):
        with self.assertRaises(ValueError):
            self.game._exchange("state", {"type": "debug"})

    def test_event_cursor_and_history(self):
        self.game.inbox.put(("message", {
            "type": "event", "event": "actor_killed", "target_guid": 23,
        }))
        latest = self.game.events_since()
        self.assertEqual(len(latest["messages"]), 1)
        self.assertEqual(latest["latest_sequence"], 1)
        self.assertEqual(self.game.events_since(since=1)["messages"], [])

    def test_rejected_refresh_is_not_falsely_fresh(self):
        self.game.snapshot = {
            "type": "ready", "frontend_state": "inn",
            "available_actions": [{"action": "hire"}],
        }
        self.game.snapshot_sequence = 5

        class RejectingPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                self.inbox.put(("message", {
                    "type": "error", "code": "command_rejected",
                    "message": "no stable decision boundary is available",
                }))
                return len(data)

        self.game.pipe = RejectingPipe(self.game.inbox)
        result = self.game._exchange("state")
        self.assertFalse(result["refresh_succeeded"])
        self.assertEqual(result["frontend_state_source"], "last_observed")
        self.assertEqual(result["frontend_state"], "inn")
        self.assertEqual(result["error"]["code"], "command_rejected")
        cached = self.game.snapshot_status()
        self.assertEqual(cached["snapshot_sequence"], 5)
        self.assertFalse(cached["fresh_query"])
        self.assertEqual(cached["snapshot"]["available_actions"][0]["action"], "hire")

    def test_travelogue_query_does_not_replace_inn_ready(self):
        self.game.snapshot = {
            "type": "ready", "frontend_state": "inn",
            "available_actions": [{"action": "store"}, {"action": "travelogue"}],
        }
        self.game.snapshot_sequence = 2

        class TraveloguePipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                self.inbox.put(("message", {
                    "type": "inn_travelogue_state",
                    "inn_name": "The Inn", "journal": [],
                }))
                return len(data)

        self.game.pipe = TraveloguePipe(self.game.inbox)
        response = self.game._exchange("travelogue")
        self.assertEqual(response["messages"][0]["type"], "inn_travelogue_state")
        self.assertTrue(response["read_only_query"])
        self.assertEqual(response["frontend_transition"], "none")
        self.assertEqual(response["frontend_state"], "inn")
        self.assertEqual(response["frontend_state_source"], "last_observed")
        self.assertEqual(self.game.snapshot_status()["snapshot_sequence"], 2)
        self.assertEqual(
            self.game.snapshot_status()["snapshot"]["available_actions"][0]["action"],
            "store",
        )

    def test_inventory_query_keeps_last_ready(self):
        class InventoryPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                self.inbox.put(("message", {
                    "type": "inventory_state", "inventory_limit": 28,
                    "filled_slots": 27, "overfilled_count": 0,
                    "is_overfilled": False, "items": [],
                }))
                return len(data)

        self.game.snapshot = {
            "type": "ready", "frontend_state": "inventory",
            "available_actions": [{"action": "inventory"}],
        }
        self.game.snapshot_sequence = 2
        self.game.sequence = 2
        self.game.pipe = InventoryPipe(self.game.inbox)
        result = self.game._exchange("inventory")
        self.assertEqual(result["response_kind"], "state_observed")
        self.assertTrue(result["retry_safe"])
        self.assertEqual(result["frontend_state"], "inventory")
        self.assertEqual(result["frontend_state_source"], "last_observed")
        self.assertEqual(self.game.snapshot_sequence, 2)
        self.assertEqual(self.game.snapshot_status()["snapshot"]["type"], "ready")
        self.assertEqual(self.game.status()["frontend_state"], "inventory")

    def test_inventory_query_does_not_clear_stale_ready(self):
        class InventoryPipe(FakePipe):
            def write(self, data):
                self.inbox.put(("message", {
                    "type": "inventory_state", "inventory_limit": 28,
                    "filled_slots": 31, "overfilled_count": 3,
                    "is_overfilled": True,
                }))
                return len(data)

        self.game.snapshot = {
            "type": "ready", "frontend_state": "stagecoach_ready",
        }
        self.game.snapshot_stale = True
        self.game.snapshot_sequence = 3
        self.game.pipe = InventoryPipe(self.game.inbox)
        result = self.game._exchange("inventory")
        self.assertTrue(result["snapshot_stale"])
        self.assertEqual(self.game.snapshot_sequence, 3)
        self.assertEqual(result["frontend_state_source"], "last_observed")

    def test_timeout_after_side_effect_preserves_events_and_unknown_outcome(self):
        class UnconfirmedPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                self.inbox.put(("message", {
                    "type": "event", "event": "skill_used",
                    "skill_id": "pass_heal",
                }))
                # Native action may have executed; no READY follows.
                return len(data)

        self.game.pipe = UnconfirmedPipe(self.game.inbox)
        self.game.timeout = 0.01
        response = self.game._exchange("skill", {
            "performer_guid": 248,
            "skill_id": "pass_heal",
            "target_guid": 248,
        })
        self.assertEqual(response["response_kind"], "unknown")
        self.assertEqual(response["error"]["code"], "command_outcome_unknown")
        self.assertFalse(response["retry_safe"])
        self.assertFalse(response["command_completion_confirmed"])
        self.assertTrue(response["snapshot_stale"])
        self.assertEqual(response["latest_sequence"], 1)
        self.assertEqual(response["messages"][0]["event"], "skill_used")
        self.assertFalse(self.game.events_since(0)["history_gap"])
        self.assertEqual(self.game.status()["last_exchange"]["response_kind"], "unknown")

    def test_ready_after_action_restores_nonstale_boundary(self):
        self.game.snapshot = {
            "type": "ready", "frontend_state": "combat",
            "available_actions": [{"skill_id": "pass_heal"}],
        }
        self.game.snapshot_sequence = 7
        response = self.game._exchange("skill", {
            "performer_guid": 248,
            "skill_id": "pass_heal",
            "target_guid": 248,
        })
        self.assertEqual(response["response_kind"], "state_observed")
        self.assertFalse(response["command_completion_confirmed"])
        self.assertFalse(response["snapshot_stale"])
        self.assertEqual(response["frontend_state"], "main_menu")

    def test_snapshot_marked_stale_after_unconfirmed_command(self):
        class SilentPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                return len(data)

        self.game.snapshot = {
            "type": "ready", "frontend_state": "combat",
            "available_actions": [{"skill_id": "pass_heal"}],
        }
        self.game.snapshot_sequence = 7
        self.game.pipe = SilentPipe(self.game.inbox)
        self.game.timeout = 0.01
        response = self.game._exchange("skill", {
            "performer_guid": 248,
            "skill_id": "pass_heal",
            "target_guid": 248,
        })
        cached = self.game.snapshot_status()
        self.assertEqual(response["response_kind"], "unknown")
        self.assertTrue(cached["snapshot_stale"])
        self.assertEqual(cached["snapshot_sequence"], 7)
        self.assertEqual(cached["snapshot"]["frontend_state"], "combat")

    def test_write_failure_is_uncertain_not_retryable(self):
        class FailingPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                raise OSError("broken pipe during send")

        self.game.pipe = FailingPipe(self.game.inbox)
        self.game.snapshot = {"type": "ready", "frontend_state": "combat"}
        response = self.game._exchange("skill", {
            "performer_guid": 248,
            "skill_id": "pass_heal",
            "target_guid": 248,
        })
        self.assertEqual(response["response_kind"], "unknown")
        self.assertFalse(response["retry_safe"])
        self.assertTrue(response["snapshot_stale"])
        self.assertEqual(response["error"]["code"], "command_outcome_unknown")

    def test_bridge_rejection_is_not_transport_unknown(self):
        class RejectingPipe(FakePipe):
            def write(self, data):
                self.writes.append(json.loads(data.decode("utf-8")))
                self.inbox.put(("message", {
                    "type": "error",
                    "code": "unknown_action",
                    "message": "Unknown action",
                }))
                return len(data)

        self.game.pipe = RejectingPipe(self.game.inbox)
        response = self.game._exchange("not_an_action")
        self.assertEqual(response["response_kind"], "bridge_rejected")
        self.assertEqual(response["error"]["code"], "unknown_action")
        self.assertFalse(response["refresh_succeeded"])

    def test_read_only_refresh_preserves_boundary_staleness_until_state(self):
        class QueryPipe(FakePipe):
            def write(self, data):
                value = json.loads(data.decode("utf-8"))
                self.writes.append(value)
                if value["action"] == "travelogue":
                    self.inbox.put(("message", {
                        "type": "inn_travelogue_state",
                        "journal": [],
                    }))
                else:
                    self.inbox.put(("message", {
                        "type": "state", "frontend_state": "expedition_results",
                    }))
                return len(data)

        self.game.pipe = QueryPipe(self.game.inbox)
        self.game.snapshot_stale = True
        self.game.snapshot = {"type": "ready", "frontend_state": "combat"}
        self.game.snapshot_sequence = 4
        result = self.game._exchange("travelogue")
        self.assertEqual(result["response_kind"], "state_observed")
        self.assertTrue(result["snapshot_stale"])
        self.assertEqual(self.game.snapshot_sequence, 4)
        refreshed = self.game._exchange("state")
        self.assertFalse(refreshed["snapshot_stale"])
        self.assertEqual(refreshed["frontend_state"], "expedition_results")

    def test_disconnection_exposed(self):
        self.game.inbox.put(("disconnect", "broken pipe"))
        with self.assertRaises(RuntimeError):
            self.game.status()
        self.assertIsNone(self.game.pipe)


if __name__ == "__main__":
    unittest.main()
