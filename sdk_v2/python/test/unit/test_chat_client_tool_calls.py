# -------------------------------------------------------------------------
# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License.
# --------------------------------------------------------------------------
"""Unit tests for tolerant tool-call parsing in the SDK v2 ChatClient.

These exercise response parsing without a native session or loaded model.
"""
from __future__ import annotations

import json
import threading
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

    def test_function_call_with_extra_custom_key_is_still_valid(self):
        # Dispatch on the explicit "type" discriminator: a valid function call must
        # not be dropped merely because it also carries an extra "custom" key.
        assert _tool_call_is_valid(
            {"type": "function", "custom": None,
             "function": {"name": "f", "arguments": "{}"}}
        )

    def test_custom_call_is_valid(self):
        assert _tool_call_is_valid(
            {"type": "custom", "custom": {"name": "c", "input": "x"}}
        )

    def test_missing_discriminator_is_invalid(self):
        # No "type" — the discriminator is missing, so the entry is malformed.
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
    def test_complete_chat_filters_bad_calls_and_forwards_cancellation(self, monkeypatch):
        response = _completion_with_tool_calls([
            {"id": "a", "type": "function", "function": {"name": "f", "arguments": "{}"}},
            {"id": "b", "type": "function", "function": {"arguments": "null"}},
        ])
        client = ChatClient("model", object())
        event = threading.Event()
        seen = []

        def run(request, cancel_event):
            seen.append(cancel_event)
            return json.dumps(response)

        monkeypatch.setattr(client, "_run_native_request", run)
        completion = client.complete_chat([{"role": "user", "content": "hi"}], cancel_event=event)
        assert [call.id for call in completion.choices[0].message.tool_calls] == ["a"]
        assert seen == [event]

    @pytest.mark.parametrize("response", ["not json", '{"choices": 42}', "{}"])
    def test_complete_chat_wraps_invalid_responses(self, monkeypatch, response):
        client = ChatClient("model", object())
        monkeypatch.setattr(client, "_run_native_request", lambda request, cancel_event: response)
        with pytest.raises(FoundryLocalException, match="Failed to parse"):
            client.complete_chat([{"role": "user", "content": "hi"}])

    def test_native_error_is_not_wrapped(self, monkeypatch):
        client = ChatClient("model", object())
        error = FoundryLocalException("canceled", error_code=5)

        def run(request, cancel_event):
            raise error

        monkeypatch.setattr(client, "_run_native_request", run)
        with pytest.raises(FoundryLocalException) as exc:
            client.complete_chat([{"role": "user", "content": "hi"}])
        assert exc.value is error

    def test_streaming_preserves_partial_calls_and_cancellation(self, monkeypatch):
        import foundry_local_sdk.items as items
        import foundry_local_sdk.request as request_module
        import foundry_local_sdk.session as session_module

        event = threading.Event()
        seen = []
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

        class FakeRequest:
            def __enter__(self):
                return self

            def __exit__(self, *args):
                pass

            def add_item(self, item):
                pass

        class FakeSession:
            def __init__(self, model):
                pass

            def __enter__(self):
                return self

            def __exit__(self, *args):
                pass

            def set_streaming(self, value):
                assert value

            def process_streaming_request(self, request, *, cancel_event):
                seen.append(cancel_event)
                for chunk in chunks:
                    text = chunk if isinstance(chunk, str) else json.dumps({
                        "id": "x", "object": "chat.completion.chunk", "created": 0, "model": "model",
                        "choices": [{"index": 0, "finish_reason": None, **chunk}],
                    })
                    yield SimpleNamespace(text=text)

        monkeypatch.setattr(items, "TextItem", lambda *args: None)
        monkeypatch.setattr(request_module, "Request", FakeRequest)
        monkeypatch.setattr(session_module, "ChatSession", FakeSession)
        client = ChatClient("model", object())
        result = list(client.complete_streaming_chat([{"role": "user", "content": "hi"}], cancel_event=event))
        assert seen == [event]
        assert [call.function.name for call in result[0].choices[0].delta.tool_calls] == ["first", "second"]
        assert [(call.index, call.function.arguments) for call in result[1].choices[0].delta.tool_calls] == [
            (1, '{"b":1}'), (0, '{"a":1}'),
        ]
        assert result[2].choices[0].delta.tool_calls[0].function.arguments == " "
        chunks[:] = ["not json"]
        with pytest.raises(FoundryLocalException, match="Failed to parse a streaming"):
            list(client.complete_streaming_chat([{"role": "user", "content": "hi"}]))
