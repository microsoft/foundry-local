// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "inferencing/session/types.h"
#include "inferencing/generative/chat/harmony_protocol.h"

#include <cstdint>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace fl {

class ToolCallPlan;

/// Request-scoped context for tool calling behavior.
/// Built from catalog metadata + request fields (tool_choice, response_format).
/// Flows through ChatSession → OnnxChatGenerator to control guidance and detection.
struct ToolCallContext {
  static constexpr std::string_view kAssistantTextPrefix = "MESSAGE\n";

  /// Whether the model supports tool calling, using explicit catalog metadata when present
  /// and otherwise the loaded model's rendered-template probe.
  bool supports_tool_calling = false;
  std::optional<HarmonyProtocol> harmony;

  /// The special token that marks the start of a tool call in generated text.
  /// Empty if the model does not advertise tool call tokens.
  std::string tool_call_start;

  /// The special token that marks the end of a tool call in generated text.
  std::string tool_call_end;

  /// Whether the model may produce plain text output (controlled by tool_choice).
  bool text_output = true;

  /// Whether the model may produce tool call output (controlled by tool_choice + tools presence).
  bool tool_output = false;

  bool parallel_tool_calls = true;

  /// Whether the model supports chain-of-thought reasoning (e.g., DeepSeek R1 Distilled).
  /// Structured tool guidance preserves the model's published reasoning boundaries.
  bool supports_reasoning = false;

  /// The special token that marks the start of reasoning/thinking output.
  /// Empty if the model does not advertise reasoning tokens.
  std::string reasoning_start;

  /// The special token that marks the end of reasoning/thinking output.
  std::string reasoning_end;

  /// Whether the model has known chain-of-thought marker tokens.
  bool HasReasoningTokens() const {
    return !reasoning_start.empty() && !reasoning_end.empty();
  }

  /// Exact token IDs for reasoning boundaries when each marker resolves authoritatively to one nonnegative ID.
  /// llguidance renders these as numeric `<[ID]>` terminals. Unresolved or multi-token markers remain literals.
  std::optional<int32_t> reasoning_start_token_id;
  std::optional<int32_t> reasoning_end_token_id;
  std::vector<int32_t> eos_token_ids;

  /// The raw tools JSON string for the chat template (passed to ApplyChatTemplate).
  std::string tools_json;

  /// Additional typed context values for the model's chat template, serialized as a JSON object.
  std::string template_kwargs_json;

  /// Whether the loaded template has proven that it consumes assistant reasoning_content and honors
  /// preserve_thinking. Qualified templates receive typed historical reasoning during projection.
  bool supports_reasoning_history = false;

  /// Kind of each named tool, snapshotted from the session's registry at the same moment
  /// `tools_json` was built. Generation resolves a produced call's name through this copy rather
  /// than through the session's registry, which another thread may change mid-turn.
  std::unordered_map<std::string, ToolKind> tool_kinds;
  std::unordered_map<std::string, std::string> custom_lark_grammars;
  std::optional<ForcedToolChoice> forced_tool;
  std::optional<RawEnvelopeDescriptor> raw_envelope;
  bool guidance_disabled = false;
  std::optional<bool> backend_supports_guidance;
  bool qualified_native_tool_calls = false;
  bool native_qwen_xml_tool_calls = false;
  bool native_tagged_json_tool_calls = false;
  std::vector<std::string> native_json_only_tools;
  bool native_tool_history = false;
  std::shared_ptr<const ToolCallPlan> tool_plan;
  std::optional<std::string> tool_body_grammar;
  bool native_json_retry = false;
  std::string automatic_retry_instruction;
  bool fenced_tool_call_output = false;

  const std::string& GeneratedToolCallStart() const {
    static const std::string fence = "```json";
    return fenced_tool_call_output ? fence : tool_call_start;
  }

  const std::string& GeneratedToolCallEnd() const {
    static const std::string fence = "```";
    return fenced_tool_call_output ? fence : tool_call_end;
  }

  void ConfigureForGuidedToolRetry() {
    text_output = false;
    tool_output = true;
    tool_body_grammar.reset();
  }

  const RawEnvelopeDescriptor* ActiveRawEnvelope() const {
    if (harmony) return nullptr;
    if (!tool_output || !raw_envelope.has_value() || !IsCustomTool(raw_envelope->tool_name)) {
      return nullptr;
    }

    if (!forced_tool.has_value()) {
      return text_output ? &*raw_envelope : nullptr;
    }

    if (forced_tool->kind != ToolKind::kCustom || forced_tool->name != raw_envelope->tool_name) {
      return nullptr;
    }

    return &*raw_envelope;
  }

  /// Whether this turn explicitly forces the custom tool whose raw envelope is active.
  bool HasForcedRawEnvelope() const {
    return forced_tool.has_value() && ActiveRawEnvelope() != nullptr;
  }

  /// The kind registered for `name` when this context was built. Names the context does not know
  /// resolve to kFunction, which leaves their arguments untouched.
  ToolKind KindOf(const std::string& name) const {
    auto it = tool_kinds.find(name);
    return it == tool_kinds.end() ? ToolKind::kFunction : it->second;
  }

  /// Whether the named tool takes a raw text payload rather than JSON arguments.
  bool IsCustomTool(const std::string& name) const { return KindOf(name) == ToolKind::kCustom; }

  /// Unframed custom text keeps JSON transport; native raw bodies require an admitted input grammar.
  bool UsesNativeRawBody(const std::string& name) const {
    return harmony && IsCustomTool(name) && custom_lark_grammars.find(name) != custom_lark_grammars.end();
  }

  std::unordered_set<std::string> NativeRawToolNames() const {
    std::unordered_set<std::string> names;
    for (const auto& entry : custom_lark_grammars) {
      if (UsesNativeRawBody(entry.first)) names.insert(entry.first);
    }
    return names;
  }

  GeneratedCallEncoding CallEncoding(const std::string& name, bool uses_raw_envelope) const {
    if (uses_raw_envelope) return GeneratedCallEncoding::kRawEnvelope;
    if (!harmony) return GeneratedCallEncoding::kStructured;
    return UsesNativeRawBody(name) ? GeneratedCallEncoding::kNativeRaw : GeneratedCallEncoding::kNativeJson;
  }

  /// User-specified guidance type from response_format (e.g., "lark_grammar", "json_schema").
  /// Empty means no explicit guidance — the generator may still apply auto-generated tool guidance.
  std::string guidance_type;

  /// User-specified guidance data (the LARK grammar string, JSON schema, etc.).
  std::string guidance_data;

  bool HasExplicitGuidance() const {
    return !guidance_type.empty() && !guidance_data.empty();
  }

  bool HasPartialExplicitGuidance() const {
    return guidance_type.empty() != guidance_data.empty();
  }

  bool HasAnyExplicitGuidance() const {
    return !guidance_type.empty() || !guidance_data.empty();
  }

  bool UsesAssistantTextFraming() const {
    return !harmony && tool_plan && text_output && tool_output && !UsesNativeQwenToolCalls() &&
           !HasAnyExplicitGuidance() && !ActiveRawEnvelope();
  }

  bool UsesNativeQwenToolCalls() const {
    return native_qwen_xml_tool_calls || native_tagged_json_tool_calls;
  }

  bool HasDistinctToolBoundaryTokens() const {
    return tool_call_start_token_id && tool_call_end_token_id && *tool_call_start_token_id >= 0 &&
           *tool_call_end_token_id >= 0 && tool_call_start_token_id != tool_call_end_token_id;
  }

  /// Whether any tools were provided in the request.
  bool HasTools() const { return !tools_json.empty(); }

  /// Whether two turns expose the same definitions to the model.
  ///
  /// Kinds are compared as well as the rendered JSON: a custom tool is normalized into a function-shaped schema
  /// before it reaches `tools_json`, so two tool sets can render byte-identical JSON and still differ in how the
  /// calls they produce must be read back.
  bool HasSameTools(const ToolCallContext& other) const {
    return tools_json == other.tools_json && tool_kinds == other.tool_kinds &&
           custom_lark_grammars == other.custom_lark_grammars && raw_envelope == other.raw_envelope &&
           guidance_disabled == other.guidance_disabled &&
           backend_supports_guidance == other.backend_supports_guidance &&
           native_tool_history == other.native_tool_history &&
           qualified_native_tool_calls == other.qualified_native_tool_calls &&
           native_qwen_xml_tool_calls == other.native_qwen_xml_tool_calls &&
           native_tagged_json_tool_calls == other.native_tagged_json_tool_calls &&
           native_json_only_tools == other.native_json_only_tools &&
           tool_body_grammar == other.tool_body_grammar &&
           automatic_retry_instruction == other.automatic_retry_instruction &&
           fenced_tool_call_output == other.fenced_tool_call_output;
  }

  /// Whether the model has known tool call marker tokens.
  bool HasToolCallTokens() const {
    return !tool_call_start.empty() && !tool_call_end.empty();
  }

  /// Exact token IDs for tool-call boundaries when each marker resolves authoritatively to one nonnegative ID.
  /// Start and end are resolved independently; unresolved or multi-token markers remain quoted literals.
  std::optional<int32_t> tool_call_start_token_id;
  std::optional<int32_t> tool_call_end_token_id;
};

}  // namespace fl
