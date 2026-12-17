#!/usr/bin/env python3
"""Regression tests for the deterministic mock Ollama planner."""
import unittest

import mock_ollama


class MockOllamaPlanTests(unittest.TestCase):
    def test_delegate_trigger_emits_parallel_calls(self):
        kind, payload, delay = mock_ollama._plan(
            [{"role": "user", "content": "wave 0: delegate __delegate_2__"}])

        self.assertEqual("tool_calls", kind)
        self.assertEqual(2, len(payload))
        self.assertEqual(0, delay)

    def test_delegate_trigger_is_consumed_despite_trailing_context_usage(self):
        messages = [
            {"role": "user", "content": "wave 0: delegate __delegate_2__"},
            {
                "role": "assistant",
                "content": "",
                "tool_calls": mock_ollama._delegate_calls(2),
            },
            {"role": "tool", "content": "childRunId=1"},
            {"role": "tool", "content": "childRunId=2"},
            {
                "role": "system",
                "content": "<context_usage>1k of 200k tokens used</context_usage>",
            },
        ]

        kind, payload, _ = mock_ollama._plan(messages)

        self.assertEqual("text", kind)
        self.assertIn("Done", payload)

    def test_new_delegate_user_turn_can_delegate_again(self):
        messages = [
            {"role": "user", "content": "wave 0: delegate __delegate_1__"},
            {
                "role": "assistant",
                "content": "",
                "tool_calls": mock_ollama._delegate_calls(1),
            },
            {"role": "tool", "content": "childRunId=1"},
            {"role": "assistant", "content": "Tool result processed. Done."},
            {"role": "user", "content": "wave 1: delegate __delegate_1__"},
        ]

        kind, payload, _ = mock_ollama._plan(messages)

        self.assertEqual("tool_calls", kind)
        self.assertEqual(1, len(payload))


if __name__ == "__main__":
    unittest.main()
