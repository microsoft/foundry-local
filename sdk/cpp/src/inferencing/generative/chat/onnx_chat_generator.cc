// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "inferencing/generative/chat/onnx_chat_generator.h"
#include "exception.h"
#include "items/audio_item.h"
#include "items/image_item.h"
#include "items/message_item.h"
#include "items/text_item.h"
#include "inferencing/generative/toolcalling/grammar.h"
#include "inferencing/session/request.h"
#include "utils.h"

#include <nlohmann/json.hpp>
#include <ort_genai.h>

#include <algorithm>
#include <cassert>

namespace fl {

namespace {

void CheckPrefillCancellation(const Request* request) {
  if (request && request->IsCancellationRequested()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_OPERATION_CANCELLED, "request cancelled during prefill");
  }
}

size_t CancellableChunkSize(const OgaGeneratorParams& params, const GenAIModelInstance& model) {
  const auto& config = model.GetGenAIConfig();
  if (model.IsMultiModal() || (config.model && config.model->decoder && config.model->decoder->has_sliding_window) ||
      params.GetSearchNumber("batch_size") != 1 || params.GetSearchNumber("num_beams") != 1) {
    return 0;
  }

  auto provider = model.EP();
  if (provider == ExecutionProvider::kDefault) {
    const auto configured = config.DefaultProviderView();
    provider = configured.empty() ? ExecutionProvider::kCPU : EPUtils::StringtoEP(configured);
  }
  switch (provider) {
    case ExecutionProvider::kCPU:
    case ExecutionProvider::kCUDA:
    case ExecutionProvider::kWebGPU:
    case ExecutionProvider::kTensorRT_RTX: {
      // Keep any smaller model-specific chunk size. The upper bound matches Foundry's default GenAI prefill size.
      constexpr double kMaxPrefillChunkSize = 2048;
      const double configured = params.GetSearchNumber("chunk_size");
      return static_cast<size_t>(std::clamp(configured, 0.0, kMaxPrefillChunkSize));
    }
    default:
      return 0;
  }
}

void AppendPrompt(OgaGenerator& generator, const OgaGeneratorParams& params, const GenAIModelInstance& model,
                  std::span<const int32_t> tokens, const Request* request, bool retained_context = false) {
  CheckPrefillCancellation(request);
  const size_t chunk_size = request ? CancellableChunkSize(params, model) : 0;
  if (chunk_size != 0 && tokens.size() > chunk_size) {
    // Keep all Generator operations on the inference thread. Some providers and input layouts only support a
    // single append, so slice only text decoder input with known continuous-decoding support.
    onnx_chat_generator_internal::PrefillInChunks(tokens, chunk_size, *request, [&](auto chunk) {
      generator.AppendTokens(chunk);
      if (retained_context && chunk.data() == tokens.data()) {
        model.GetLogger().Log(LogLevel::Verbose, "Appended first Generator prefill chunk to retained context");
      }
    });
  } else {
    auto sequences = OgaSequences::Create();
    sequences->Append(tokens.data(), tokens.size());
    generator.AppendTokenSequences(*sequences);
    CheckPrefillCancellation(request);
  }
}

}  // namespace

namespace onnx_chat_generator_internal {

void PrefillInChunks(std::span<const int32_t> tokens, size_t chunk_size, const Request& request,
                     const std::function<void(std::span<const int32_t>)>& append) {
  assert(chunk_size != 0);
  CheckPrefillCancellation(&request);
  while (!tokens.empty()) {
    const auto chunk = tokens.first(std::min(tokens.size(), chunk_size));
    append(chunk);
    CheckPrefillCancellation(&request);
    tokens = tokens.subspan(chunk.size());
  }
}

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
                                     int max_length,
                                     int max_output_tokens,
                                     ReasoningMarkers reasoning_markers,
                                     bool prompt_opens_reasoning,
                                     std::unique_ptr<OgaNamedTensors> named_tensors)
    : gen_params_(std::move(gen_params)),
      generator_(std::move(generator)),
      stream_(std::move(stream)),
      named_tensors_(std::move(named_tensors)),
      model_(model),
      prompt_token_count_(prompt_token_count),
      turn_start_token_count_(prompt_token_count),
      max_length_(max_length),
      max_output_tokens_(max_output_tokens),
      reasoning_markers_(std::move(reasoning_markers)),
      prompt_opens_reasoning_(prompt_opens_reasoning) {}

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
                                            const SearchOptions& options,
                                            const Request* request) {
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

  try {
    AppendPrompt(*generator_, *gen_params_, model, suffix, request, /*retained_context=*/true);
  } catch (const fl::Exception&) {
    throw;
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
    bool use_full_context,
    const Request* request) {
  CheckPrefillCancellation(request);
  const int input_token_count = static_cast<int>(prepared.prompt_token_count);
  auto gen_params = OgaGeneratorParams::Create(model.GetOgaModel());
  const int default_max_output_tokens = GetDefaultMaxOutputTokens(prepared.HasMedia());
  const int max_length =
      ApplySearchOptions(options, input_token_count, model.GetGenAIConfig(), *gen_params, model.EP(),
                         use_full_context, default_max_output_tokens);
  const int max_output_tokens = ResolveMaxOutputTokens(options, default_max_output_tokens);

  auto reasoning_markers = ResolveReasoningMarkers(tool_ctx, model);
  const bool prompt_opens_reasoning =
      fl::PromptOpensReasoning(prepared.token_ids, reasoning_markers, prepared.prompt);
  ApplyGuidanceOptions(tool_ctx, prompt_opens_reasoning, *gen_params);

  std::unique_ptr<OgaGenerator> generator;
  try {
    generator = OgaGenerator::Create(model.GetOgaModel(), *gen_params);
    if (prepared.HasMedia()) {
      CheckPrefillCancellation(request);
      generator->SetInputs(*prepared.media_tensors);
      CheckPrefillCancellation(request);
    } else {
      AppendPrompt(*generator, *gen_params, model, prepared.token_ids, request);
    }
  } catch (const fl::Exception&) {
    throw;
  } catch (const std::runtime_error& e) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, std::string("failed to create generator: ") + e.what());
  }

  auto stream = model.GetPreprocessor().CreateTokenizerStream();
  return std::unique_ptr<OnnxChatGenerator>(
      new OnnxChatGenerator(std::move(gen_params), std::move(generator), std::move(stream), model,
                            input_token_count, max_length, max_output_tokens, std::move(reasoning_markers),
                            prompt_opens_reasoning, std::move(prepared.media_tensors)));
}

}  // namespace fl
