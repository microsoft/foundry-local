# -------------------------------------------------------------------------
# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.
# --------------------------------------------------------------------------
"""Unit tests for tolerant tool-call parsing in ChatClient.

These exercise response parsing without a loaded model or native binary.
"""

from __future__ import annotations

import json
from types import SimpleNamespace

import pytest

from openai.types.chat import ChatCompletion

from foundry_local_sdk.openai.chat_client import (
    ChatClient,
    _drop_malformed_tool_calls,
    _tool_call_is_valid,
)
from foundry_local_sdk.exception import FoundryLocalException


def _completion_with_tool_calls(tool_calls: list[dict]) -> dict:
    return {
        "id": "chatcmpl-x",
        "object": "chat.completion",
        "created": 0,
        "model": "smollm3-3b",
        "choices": [
            {
                "index": 0,
                "finish_reason": "tool_calls",
                "message": {
                    "role": "assistant",
                    "content": None,
                    "tool_calls": tool_calls,
                },
            }
        ],
    }


class TestToolCallValidation:
    """Tests for ``_tool_call_is_valid``."""

    def test_function_call_with_name_is_valid(self):
        assert _tool_call_is_valid(
            {"type": "function", "function": {"name": "f", "arguments": "{}"}}
        )

    def test_function_call_without_name_is_invalid(self):
        # Exactly what smollm3-3b emitted: no name, arguments == "null".
        assert not _tool_call_is_valid(
            {"type": "function", "function": {"arguments": "null"}}
        )

    def test_custom_call_is_valid(self):
        assert _tool_call_is_valid(
            {"type": "custom", "custom": {"name": "c", "input": "x"}}
        )

    def test_function_call_with_extra_custom_key_is_still_valid(self):
        # Dispatch on the explicit "type" discriminator: a valid function call must
        # not be dropped merely because it also carries an extra "custom" key.
        assert _tool_call_is_valid(
            {"type": "function", "custom": None,
             "function": {"name": "f", "arguments": "{}"}}
        )

    def test_missing_discriminator_is_invalid(self):
        assert not _tool_call_is_valid(
            {"function": {"name": "f", "arguments": "{}"}}
        )

    def test_unknown_discriminator_is_invalid(self):
        assert not _tool_call_is_valid(
            {"type": "mystery", "function": {"name": "f", "arguments": "{}"}}
        )

    def test_non_dict_is_invalid(self):
        assert not _tool_call_is_valid("nope")
        assert not _tool_call_is_valid(None)


class TestDropMalformedToolCalls:
    """Tests for ``_drop_malformed_tool_calls`` + downstream pydantic validation."""

    def test_drops_only_malformed_entry_and_keeps_valid(self):
        payload = _completion_with_tool_calls(
            [
                {"index": 0, "id": "a", "type": "function",
                 "function": {"name": "get_weather", "arguments": "{}"}},
                {"index": 1, "id": "b", "type": "function",
                 "function": {"arguments": "null"}},
            ]
        )

        _drop_malformed_tool_calls(payload)
        completion = ChatCompletion.model_validate(payload)  # must not raise

        tool_calls = completion.choices[0].message.tool_calls
        assert tool_calls is not None
        assert len(tool_calls) == 1
        assert tool_calls[0].function.name == "get_weather"

    def test_all_malformed_removes_tool_calls_entirely(self):
        payload = _completion_with_tool_calls(
            [{"index": 0, "id": "b", "type": "function", "function": {"arguments": "null"}}]
        )

        _drop_malformed_tool_calls(payload)
        completion = ChatCompletion.model_validate(payload)  # must not raise

        assert completion.choices[0].message.tool_calls is None

    def test_valid_response_is_untouched(self):
        payload = _completion_with_tool_calls(
            [{"index": 0, "id": "a", "type": "function",
              "function": {"name": "f", "arguments": "{}"}}]
        )
        expected = json.loads(json.dumps(payload))  # deep copy

        _drop_malformed_tool_calls(payload)

        assert payload == expected

class TestChatClientParsing:
    def test_complete_chat_filters_bad_calls(self):
        response = _completion_with_tool_calls([
            {"id": "a", "type": "function", "function": {"name": "f", "arguments": "{}"}},
            {"id": "b", "type": "function", "function": {"arguments": "null"}},
        ])
        core = SimpleNamespace(execute_command=lambda *args: SimpleNamespace(data=json.dumps(response), error=None))
        completion = ChatClient("model", core).complete_chat([{"role": "user", "content": "hi"}])
        assert [call.id for call in completion.choices[0].message.tool_calls] == ["a"]

    @pytest.mark.parametrize("response", ["not json", '{"choices": 42}', "{}"])
    def test_complete_chat_wraps_invalid_responses(self, response):
        core = SimpleNamespace(execute_command=lambda *args: SimpleNamespace(data=response, error=None))
        with pytest.raises(FoundryLocalException, match="Failed to parse"):
            ChatClient("model", core).complete_chat([{"role": "user", "content": "hi"}])

    def test_streaming_preserves_partial_calls(self):
        chunks = [
            {"delta": {"tool_calls": [
                {"index": 0, "id": "a", "type": "function", "function": {"name": "first", "arguments": ""}},
                {"index": 1, "id": "b", "type": "function", "function": {"name": "second", "arguments": ""}},
            ]}},
            {"delta": {"tool_calls": [
                {"index": 1, "function": {"arguments": '{"b":1}'}},
                {"index": 0, "function": {"arguments": '{"a":1}'}},
            ]}},
            {"message": {"tool_calls": [{"index": 0, "function": {"arguments": " "}}]}},
        ]

        def execute(command, request, callback):
            for chunk in chunks:
                text = chunk if isinstance(chunk, str) else json.dumps({
                    "id": "x", "object": "chat.completion.chunk", "created": 0, "model": "model",
                    "choices": [{"index": 0, "finish_reason": None, **chunk}],
                })
                callback(text)
            return SimpleNamespace(error=None)

        client = ChatClient("model", SimpleNamespace(execute_command_with_callback=execute))
        result = list(client.complete_streaming_chat([{"role": "user", "content": "hi"}]))
        assert [call.function.name for call in result[0].choices[0].delta.tool_calls] == ["first", "second"]
        assert [(call.index, call.function.arguments) for call in result[1].choices[0].delta.tool_calls] == [
            (1, '{"b":1}'), (0, '{"a":1}'),
        ]
        assert result[2].choices[0].delta.tool_calls[0].function.arguments == " "
        chunks[:] = ["not json"]
        with pytest.raises(FoundryLocalException, match="Failed to parse a streaming"):
            list(client.complete_streaming_chat([{"role": "user", "content": "hi"}]))
