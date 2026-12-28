// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "inferencing/generative/chat/onnx_chat_generator.h"
#include "exception.h"
#include "items/audio_item.h"
#include "items/image_item.h"
#include "items/message_item.h"
#include "items/text_item.h"
#include "inferencing/generative/toolcalling/grammar.h"
#include "utils.h"

#include <nlohmann/json.hpp>
#include <ort_genai.h>

#include <algorithm>

namespace fl {

namespace onnx_chat_generator_internal {

TurnTermination ClassifyTurnTermination(bool cancelled,
                                        bool eos_matched,
                                        int generated_tokens,
                                        int max_output_tokens,
                                        int token_count,
                                        int max_length,
                                        bool done) {
  if (cancelled) {
    return {.finish_reason = std::nullopt,
            .cause = BackendTerminationCause::kCancellation};
  }

  if (eos_matched) {
    return {.finish_reason = FOUNDRY_LOCAL_FINISH_STOP,
            .cause = BackendTerminationCause::kNaturalEnd};
  }

  if (generated_tokens >= max_output_tokens) {
    return {.finish_reason = FOUNDRY_LOCAL_FINISH_LENGTH,
            .cause = BackendTerminationCause::kOutputTokenLimit};
  }

  if (token_count >= max_length) {
    return {.finish_reason = FOUNDRY_LOCAL_FINISH_LENGTH,
            .cause = BackendTerminationCause::kSessionTokenLimit};
  }

  if (done) {
    return {.finish_reason = std::nullopt,
            .cause = BackendTerminationCause::kFailure};
  }

  return {};
}

bool ContentTokenAccounting::RecordToken(bool is_eos) {
  last_token_is_eos_ = is_eos;
  if (!is_eos) ++content_tokens_;
  return !is_eos;
}

ChatTurnUsage ContentTokenAccounting::GetUsage(int prompt_tokens, int max_output_tokens, int sequence_length,
                                              int max_length, bool done, bool cancelled,
                                              std::optional<int32_t> last_token) const {
  const bool eos_matched = !cancelled && last_token_is_eos_;
  // An EOS in the reserved slot after the content cap is forced, not a natural stop.
  const auto termination = ClassifyTurnTermination(cancelled, eos_matched && content_tokens_ < max_output_tokens,
                                                   content_tokens_, max_output_tokens, sequence_length,
                                                   max_length, done);
  return {prompt_tokens, content_tokens_, termination.finish_reason, termination.cause, 0,
          eos_matched ? last_token : std::nullopt};
}

}  // namespace onnx_chat_generator_internal

ReasoningMarkers ResolveReasoningMarkers(const ToolCallContext& tool_ctx, GenAIModelInstance& model) {
  const auto& tag_info = model.GetTagInfo();

  ReasoningMarkers markers;
  markers.start = tool_ctx.reasoning_start.empty() ? tag_info.bor_str : tool_ctx.reasoning_start;
  markers.end = tool_ctx.reasoning_end.empty() ? tag_info.eor_str : tool_ctx.reasoning_end;

  // A request may override the marker strings. The published IDs describe the model's own markers, so they are
  // reused only when they decode to exactly the marker in effect; anything else is encoded with the model's
  // tokenizer, which also covers overrides that are several tokens long.
  auto encode = [&model](const std::string& text) { return model.EncodeText(text); };
  const PublishedMarker published_start{tag_info.bor_id, tag_info.bor_str};
  markers.start_token_is_published = UsesPublishedToken(markers.start, published_start);
  markers.start_token_ids = ResolveMarkerTokenIds(markers.start, published_start, encode);
  markers.end_token_ids = ResolveMarkerTokenIds(markers.end, {tag_info.eor_id, tag_info.eor_str}, encode);

  return markers;
}

OnnxChatGenerator::~OnnxChatGenerator() = default;

// ---------------------------------------------------------------------------
// Private constructor
// ---------------------------------------------------------------------------

OnnxChatGenerator::OnnxChatGenerator(std::unique_ptr<OgaGeneratorParams> gen_params,
                                     std::unique_ptr<OgaGenerator> generator,
                                     std::unique_ptr<OgaTokenizerStream> stream,
                                     GenAIModelInstance& model,
                                     int prompt_token_count,
                                     int decoder_input_token_count,
                                     int max_length,
                                     int max_output_tokens,
                                     bool reserve_terminal_token,
                                     ReasoningMarkers reasoning_markers,
                                     bool prompt_opens_reasoning,
                                     std::unique_ptr<OgaNamedTensors> named_tensors)
    : gen_params_(std::move(gen_params)),
      generator_(std::move(generator)),
      stream_(std::move(stream)),
      named_tensors_(std::move(named_tensors)),
      model_(model),
      prompt_token_count_(prompt_token_count),
      turn_start_token_count_(decoder_input_token_count),
      max_length_(max_length),
      max_output_tokens_(max_output_tokens),
      reasoning_markers_(std::move(reasoning_markers)),
      prompt_opens_reasoning_(prompt_opens_reasoning) {
  if (reserve_terminal_token) content_accounting_.emplace();
}

// ---------------------------------------------------------------------------
// ChatGenerator interface
// ---------------------------------------------------------------------------

bool OnnxChatGenerator::IsDone() const {
  if (cancelled_) {
    return true;
  }

  // OgaGenerator::IsDone() is non-const in the ORT GenAI API, so we need const_cast.
  // This is safe because IsDone only reads state.
  auto* gen = const_cast<OgaGenerator*>(generator_.get());
  return gen->IsDone() || gen->IsSessionTerminated();
}

void OnnxChatGenerator::GenerateNextToken() {
  if (cancelled_) {
    current_token_.reset();
    return;
  }

  current_token_.reset();

  try {
    generator_->GenerateNextToken();

    // GetNextTokens returns the batch of next tokens; chat generation always uses batch size 1.
    const auto next_tokens = generator_->GetNextTokens();
    if (!next_tokens.empty()) {
      current_token_ = next_tokens[0];
      last_generated_token_ = current_token_;
      if (content_accounting_) {
        const auto& eos = model_.GetPreprocessor().GetEosTokenIds();
        if (!content_accounting_->RecordToken(std::ranges::find(eos, *current_token_) != eos.end())) {
          current_token_.reset();
        }
      }
    }
  } catch (const std::runtime_error& e) {
    // If cancelled while generating, the OGA engine throws when the session is terminated.
    // This is expected — not an error.
    if (cancelled_) {
      return;
    }

    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, std::string("token generation failed: ") + e.what());
  }
}

std::string OnnxChatGenerator::Decode() {
  if (cancelled_ || !current_token_.has_value()) {
    return "";
  }

  const auto token_id = *current_token_;
  current_token_.reset();

  // Fast path: if this token matches a known tag ID, return the pre-decoded string.
  // Decode is always single-stream for normal tokens.
  const auto& tag_info = model_.GetTagInfo();

  if (tag_info.bot_id.has_value() && token_id == *tag_info.bot_id) {
    stream_->Decode(token_id);
    return tag_info.bot_str;
  }
  if (tag_info.eot_id.has_value() && token_id == *tag_info.eot_id) {
    stream_->Decode(token_id);
    return tag_info.eot_str;
  }
  if (tag_info.bor_id.has_value() && token_id == *tag_info.bor_id) {
    stream_->Decode(token_id);
    return tag_info.bor_str;
  }
  if (tag_info.eor_id.has_value() && token_id == *tag_info.eor_id) {
    stream_->Decode(token_id);
    return tag_info.eor_str;
  }

  // Single decode for all non-tag tokens.
  const char* token_text = stream_->Decode(token_id);
  return token_text ? std::string(token_text) : "";
}

std::optional<int32_t> OnnxChatGenerator::CurrentTokenId() const {
  return current_token_;
}

int OnnxChatGenerator::TokenCount() const {
  return static_cast<int>(generator_->GetSequenceCount(0));
}

int OnnxChatGenerator::PromptTokenCount() const {
  return prompt_token_count_;
}

std::optional<ChatTurnUsage> OnnxChatGenerator::GetTurnUsage() const {
  const int token_count = TokenCount();
  if (content_accounting_) {
    return content_accounting_->GetUsage(prompt_token_count_, max_output_tokens_, token_count, max_length_,
                                         IsDone(), cancelled_, last_generated_token_);
  }

  const int generated_tokens = token_count - turn_start_token_count_;
  bool eos_matched = false;
  if (!cancelled_ && last_generated_token_.has_value()) {
    const auto& eos_token_ids = model_.GetPreprocessor().GetEosTokenIds();
    eos_matched = std::ranges::find(eos_token_ids, *last_generated_token_) != eos_token_ids.end();
  }

  const auto termination = onnx_chat_generator_internal::ClassifyTurnTermination(
      cancelled_, eos_matched, generated_tokens, max_output_tokens_, token_count, max_length_, IsDone());

  return ChatTurnUsage{
      prompt_token_count_,
      generated_tokens,
      termination.finish_reason,
      termination.cause,
      0,
      eos_matched ? last_generated_token_ : std::nullopt,
  };
}

void OnnxChatGenerator::Cancel() {
  cancelled_ = true;

  // Use the ORT GenAI engine-level termination to interrupt mid-compute
  // (e.g. during a long prefill), not just between token boundaries.
  try {
    generator_->SetRuntimeOption("terminate_session", "1");
  } catch (...) {
    // SetRuntimeOption may not be supported by all ORT GenAI builds
  }
}

// ---------------------------------------------------------------------------
// Continuous decoding: append new messages / rewind
// ---------------------------------------------------------------------------

int OnnxChatGenerator::AppendMessages(const std::vector<TranscriptMessage>& new_messages,
                                      const std::vector<TranscriptMessage>& full_messages,
                                      GenAIModelInstance& model,
                                      const ToolCallContext& tool_ctx,
                                      const SearchOptions& options) {
  return AppendMessages(new_messages,
                        chat_internal::PrepareChatMessages(full_messages, model.HasPositionalToolResults()),
                        model, tool_ctx, options);
}

int OnnxChatGenerator::AppendMessages(const std::vector<TranscriptMessage>& new_messages,
                                      const chat_internal::PreparedChatMessages& full_messages,
                                      GenAIModelInstance& model,
                                      const ToolCallContext& tool_ctx,
                                      const SearchOptions& options) {
  auto prepared = PrepareTextChatPrompt(full_messages, model, tool_ctx);
  return AppendPreparedPrompt(new_messages, prepared, model, tool_ctx, options);
}

int OnnxChatGenerator::AppendPreparedPrompt(const std::vector<TranscriptMessage>& new_messages,
                                            const PreparedChatPrompt& prepared,
                                            GenAIModelInstance& model,
                                            const ToolCallContext&,
                                            const SearchOptions& options) {
  if (new_messages.empty() || prepared.token_ids.empty()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, "new_messages and full_messages must not be empty");
  }

  // Render and tokenize the authoritative full transcript once. Generated text is not guaranteed to round-trip
  // through decode/encode to the same token IDs, so resident state is reusable only when it is an exact prefix.
  const std::span<const int32_t> full_prompt(prepared.token_ids);
  const std::span<const int32_t> resident(generator_->GetSequenceData(0), generator_->GetSequenceCount(0));
  const auto suffix_start = chat_internal::FindUnmatchedPromptSuffix(resident, full_prompt);
  if (!suffix_start.has_value()) {
    throw RetainedPromptMismatchError();
  }

  const auto suffix = full_prompt.subspan(*suffix_start);
  if (suffix.empty()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL,
             "chat template produced no new tokens for a non-empty Generator continuation");
  }

  const int max_output_tokens = ResolveMaxOutputTokens(options);
  ValidateGeneratorRequestBudget(prepared.prompt_token_count, max_output_tokens,
                                 GetModelMaxContextLength(model.GetGenAIConfig()));

  auto suffix_sequences = OgaSequences::Create();
  suffix_sequences->Append(suffix.data(), suffix.size());

  try {
    generator_->AppendTokenSequences(*suffix_sequences);
  } catch (const std::runtime_error& e) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, std::string("failed to append token sequences: ") + e.what());
  }

  // Re-probe: the appended segment ends with this turn's assistant generation prefix, so it — not the original
  // prompt — determines whether generation resumes inside a template-opened reasoning block.
  prompt_opens_reasoning_ = fl::PromptOpensReasoning(full_prompt, reasoning_markers_, prepared.prompt);
  prompt_token_count_ = static_cast<int>(prepared.prompt_token_count);
  turn_start_token_count_ = TokenCount();
  max_output_tokens_ = max_output_tokens;
  ResetTurnState();

  return static_cast<int>(suffix.size());
}

void OnnxChatGenerator::RewindTo(int token_count) {
  try {
    generator_->RewindTo(token_count);
    ResetTurnState();
  } catch (const std::runtime_error& e) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, std::string("failed to rewind generator: ") + e.what());
  }
}

void OnnxChatGenerator::ResetTurnState() {
  current_token_.reset();
  last_generated_token_.reset();
  if (content_accounting_) content_accounting_.emplace();
}

// ---------------------------------------------------------------------------
// Media helpers
// ---------------------------------------------------------------------------

std::string OnnxChatGenerator::TransformMessagesForMedia(const std::vector<MessageItem>& messages) {
  // Find the index of the last user message so we can rewrite only that one
  // into structured content, preserving the positions of text and media.
  // Other messages are emitted in plain `{"role","content"}` form so the chat
  // template renders them the same way it does for text-only requests.
  size_t last_user_idx = messages.size();
  for (size_t i = messages.size(); i-- > 0;) {
    if (messages[i].role == FOUNDRY_LOCAL_ROLE_USER) {
      last_user_idx = i;
      break;
    }
  }

  nlohmann::json arr = nlohmann::json::array();
  for (size_t i = 0; i < messages.size(); ++i) {
    const auto& msg = messages[i];
    nlohmann::json entry;
    entry["role"] = Utils::RoleToString(msg.role);

    if (i == last_user_idx) {
      auto content = nlohmann::json::array();
      for (const auto& part : msg.content) {
        if (!part.view) {
          continue;
        }
        if (part.view->type == FOUNDRY_LOCAL_ITEM_IMAGE) {
          content.push_back(nlohmann::json{{"type", "image"}});
        } else if (part.view->type == FOUNDRY_LOCAL_ITEM_AUDIO) {
          content.push_back(nlohmann::json{{"type", "audio"}});
        } else if (part.view->type == FOUNDRY_LOCAL_ITEM_TEXT) {
          const auto& text = static_cast<const TextItem&>(*part.view);
          if (text.text_type != FOUNDRY_LOCAL_TEXT_ITEM_TYPE_REASONING) {
            content.push_back(nlohmann::json{{"type", "text"}, {"text", text.text}});
          }
        }
      }

      entry["content"] = std::move(content);
    } else {
      for (const auto& part : msg.content) {
        if (part.view &&
            (part.view->type == FOUNDRY_LOCAL_ITEM_IMAGE || part.view->type == FOUNDRY_LOCAL_ITEM_AUDIO)) {
          FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
                   "media input must belong to the final user message");
        }
      }
      // Non-final message: render visible text parts only via the canonical helper.
      entry["content"] = RenderMessageForPrompt(msg);
    }

    arr.push_back(std::move(entry));
  }

  return arr.dump();
}

// ---------------------------------------------------------------------------
// Factory
// ---------------------------------------------------------------------------

std::unique_ptr<OnnxChatGenerator> OnnxChatGenerator::Create(const std::vector<TranscriptMessage>& messages,
                                                             const SearchOptions& options,
                                                             GenAIModelInstance& model,
                                                             const ToolCallContext& tool_ctx,
                                                             bool use_full_context) {
  return Create(chat_internal::PrepareChatMessages(messages, model.HasPositionalToolResults()),
                options, model, tool_ctx, use_full_context);
}

std::unique_ptr<OnnxChatGenerator> OnnxChatGenerator::Create(
    const chat_internal::PreparedChatMessages& messages,
    const SearchOptions& options,
    GenAIModelInstance& model,
    const ToolCallContext& tool_ctx,
    bool use_full_context) {
  return CreatePrepared(PrepareTextChatPrompt(messages, model, tool_ctx), options, model, tool_ctx,
                        use_full_context);
}

std::unique_ptr<OnnxChatGenerator> OnnxChatGenerator::CreateWithMedia(
    const std::vector<MessageItem>& messages,
    const SearchOptions& options,
    GenAIModelInstance& model,
    const std::vector<const ImageItem*>& images,
    const std::vector<const AudioItem*>& audios,
    const ToolCallContext& tool_ctx,
    bool use_full_context) {
  return CreatePrepared(PrepareMediaChatPrompt(messages, model, images, audios, tool_ctx), options, model, tool_ctx,
                        use_full_context);
}

std::unique_ptr<OnnxChatGenerator> OnnxChatGenerator::CreatePrepared(
    PreparedChatPrompt prepared,
    const SearchOptions& options,
    GenAIModelInstance& model,
    const ToolCallContext& tool_ctx,
    bool use_full_context) {
  const int input_token_count = static_cast<int>(prepared.prompt_token_count);
  const bool florence = model.GetGenAIConfig().IsFlorence2();
  const auto decoder_budget = prepared.decoder_budget.value_or(DecoderTokenBudget{input_token_count, 0});
  auto gen_params = OgaGeneratorParams::Create(model.GetOgaModel());
  const int default_max_output_tokens = GetDefaultMaxOutputTokens(prepared.HasMedia());
  const int max_output_tokens = ResolveMaxOutputTokens(options, default_max_output_tokens);
  const int max_length =
      ApplySearchOptions(options, decoder_budget.InputOverhead(), model.GetGenAIConfig(), *gen_params,
                         model.EP(), use_full_context && !prepared.decoder_budget, default_max_output_tokens);

  auto reasoning_markers = florence ? ReasoningMarkers{} : ResolveReasoningMarkers(tool_ctx, model);
  const bool prompt_opens_reasoning =
      fl::PromptOpensReasoning(prepared.token_ids, reasoning_markers, prepared.prompt);
  ApplyGuidanceOptions(tool_ctx, prompt_opens_reasoning, *gen_params);

  std::unique_ptr<OgaGenerator> generator;
  try {
    generator = OgaGenerator::Create(model.GetOgaModel(), *gen_params);
    if (prepared.HasMedia()) {
      generator->SetInputs(*prepared.media_tensors);
    } else {
      auto sequences = OgaSequences::Create();
      sequences->Append(prepared.token_ids.data(), prepared.token_ids.size());
      generator->AppendTokenSequences(*sequences);
    }
  } catch (const std::runtime_error& e) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, std::string("failed to create generator: ") + e.what());
  }

  auto& preprocessor = model.GetPreprocessor();
  auto stream = florence ? preprocessor.CreateMediaTokenizerStream() : preprocessor.CreateTokenizerStream();
  return std::unique_ptr<OnnxChatGenerator>(
      new OnnxChatGenerator(std::move(gen_params), std::move(generator), std::move(stream), model,
                            input_token_count, decoder_budget.input_tokens, max_length, max_output_tokens,
                            decoder_budget.reserved_tokens > 0,
                            std::move(reasoning_markers), prompt_opens_reasoning, std::move(prepared.media_tensors)));
}

}  // namespace fl
