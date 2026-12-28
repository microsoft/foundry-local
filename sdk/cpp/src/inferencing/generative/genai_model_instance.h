// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "inferencing/execution_provider.h"
#include "inferencing/generative/genai_config.h"
#include "inferencing/generative/chat/harmony_protocol.h"
#include "inferencing/generative/preprocessor.h"
#include "logger.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

// Forward declarations for ORT GenAI types (defined in ort_genai.h)
struct OgaModel;

namespace fl {

class OnnxChatEngine;

enum class ChatTurnMode {
  kConversational,
  kIndependentImageTask,
};

// Capabilities proven from rendered chat-template probes for the loaded model package.
// Probe failures and ambiguous projections leave the corresponding capability disabled.
struct ModelCapabilities {
  bool supports_tool_calling = false;
  bool native_qwen_xml_tool_calls = false;
  bool native_tagged_json_tool_calls = false;
  bool positional_tool_results = false;
  bool supports_reasoning_history = false;
  bool supports_preserve_thinking = false;
  bool supports_reasoning_controls = false;
  std::optional<HarmonyProtocol> harmony = std::nullopt;
};

namespace model_capabilities_internal {

// Admission to strict Harmony qualification, not proof of token/template safety.
bool IsHarmonyTemplateCandidate(std::string_view model_type, std::string_view rendered_probe) noexcept;

ModelCapabilities ResolveRenderedProbes(std::string_view model_type,
                                        std::string_view tool_call_projection,
                                        std::string_view tool_result_projection,
                                        std::string_view tool_call_start = {},
                                        std::string_view tool_call_end = {},
                                        std::string_view reasoning_projection = {},
                                        std::string_view no_preserve_reasoning_projection = {},
                                        std::string_view reasoning_start = {},
                                        std::string_view reasoning_end = {}) noexcept;

}  // namespace model_capabilities_internal

/// A model that has been loaded into the ORT GenAI runtime.
/// Owns the OgaModel and its preprocessing resources.
/// Non-copyable, non-movable. Owned by ModelLoadManager via std::unique_ptr.
class GenAIModelInstance {
 public:
  ~GenAIModelInstance();
  GenAIModelInstance(const GenAIModelInstance&) = delete;
  GenAIModelInstance& operator=(const GenAIModelInstance&) = delete;
  GenAIModelInstance(GenAIModelInstance&&) = delete;
  GenAIModelInstance& operator=(GenAIModelInstance&&) = delete;

  const std::string& ModelId() const { return model_id_; }
  const std::string& ModelPath() const { return model_path_; }
  const GenAIConfig& GetGenAIConfig() const { return genai_config_; }
  ILogger& GetLogger() const { return logger_; }
  ExecutionProvider EP() const { return ep_; }
  bool IsMultiModal() const;
  ChatTurnMode GetChatTurnMode() const {
    return genai_config_.IsFlorence2() ? ChatTurnMode::kIndependentImageTask : ChatTurnMode::kConversational;
  }
  bool SupportsResponseContinuation() const { return GetChatTurnMode() == ChatTurnMode::kConversational; }
  const std::string& ModelType() const { return model_type_; }
  bool SupportsToolCalling() const { return capabilities_.supports_tool_calling; }
  bool HasNativeQwenXmlToolCalls() const { return capabilities_.native_qwen_xml_tool_calls; }
  bool HasNativeTaggedJsonToolCalls() const { return capabilities_.native_tagged_json_tool_calls; }
  bool HasPositionalToolResults() const { return capabilities_.positional_tool_results; }
  bool SupportsReasoningHistory() const { return capabilities_.supports_reasoning_history; }
  bool SupportsPreserveThinking() const { return capabilities_.supports_preserve_thinking; }
  bool SupportsReasoningControls() const { return capabilities_.supports_reasoning_controls; }
  const std::optional<HarmonyProtocol>& GetHarmonyProtocol() const { return capabilities_.harmony; }

  /// Cached tag token IDs and decoded strings for tool/reasoning detection.
  /// Populated once on first access using OGA tokenizer APIs.
  struct TagInfo {
    std::optional<int32_t> bot_id;
    std::optional<int32_t> eot_id;
    std::optional<int32_t> bor_id;
    std::optional<int32_t> eor_id;
    std::string bot_str;
    std::string eot_str;
    std::string bor_str;
    std::string eor_str;
  };
  const TagInfo& GetTagInfo();

  /// Token IDs `text` encodes to with this model's tokenizer, or an empty sequence when it cannot be encoded.
  /// Encoding is best-effort by design: a marker the tokenizer cannot represent leaves callers matching decoded
  /// text instead of token IDs, which is the same fallback a model that publishes no marker IDs already uses.
  std::vector<int32_t> EncodeText(const std::string& text);

  /// Access the underlying OGA objects.
  OgaModel& GetOgaModel();
  Preprocessor& GetPreprocessor();
  OnnxChatEngine* GetChatEngine() { return chat_engine_.get(); }

  /// Get the last-activity timestamp.
  std::chrono::steady_clock::time_point LastActivity() const { return last_activity_; }

  /// Live-session reference counting. Sessions call AcquireSession() on construction and
  /// ReleaseSession() on destruction; ModelLoadManager::UnloadModel refuses to unload
  /// while the count is > 0 to prevent use-after-free of the OGA objects.
  void AcquireSession() { session_ref_count_.fetch_add(1, std::memory_order_acq_rel); }
  void ReleaseSession() { session_ref_count_.fetch_sub(1, std::memory_order_acq_rel); }
  int SessionRefCount() const { return session_ref_count_.load(std::memory_order_acquire); }

 private:
  friend class ModelLoadManager;

  GenAIModelInstance(std::string model_id,
                     std::string effective_model_path,
                     GenAIConfig genai_config,
                     ExecutionProvider resolved_ep,
                     ILogger& logger);

  std::string model_id_;
  std::string model_path_;
  GenAIConfig genai_config_;
  ExecutionProvider ep_;
  ILogger& logger_;
  std::unique_ptr<OgaModel> oga_model_;
  std::string model_type_;
  std::unique_ptr<Preprocessor> preprocessor_;
  ModelCapabilities capabilities_;
  std::unique_ptr<OnnxChatEngine> chat_engine_;
  TagInfo tag_info_;
  std::once_flag tag_info_init_flag_;
  std::chrono::steady_clock::time_point last_activity_;
  mutable std::atomic<int> session_ref_count_{0};
};

}  // namespace fl
