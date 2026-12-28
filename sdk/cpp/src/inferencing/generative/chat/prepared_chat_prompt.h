// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "inferencing/generative/chat/chat_template.h"
#include "inferencing/generative/chat/harmony_protocol.h"

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

struct OgaNamedTensors;

namespace fl {

struct AudioItem;
class GenAIModelInstance;
struct ImageItem;
struct MessageItem;
struct ToolCallContext;

/// Fully rendered and tokenized model input. Constructing this value performs no generation or conversation mutation.
struct PreparedChatPrompt {
  PreparedChatPrompt();
  ~PreparedChatPrompt();
  PreparedChatPrompt(PreparedChatPrompt&&) noexcept;
  PreparedChatPrompt& operator=(PreparedChatPrompt&&) noexcept;

  PreparedChatPrompt(const PreparedChatPrompt&) = delete;
  PreparedChatPrompt& operator=(const PreparedChatPrompt&) = delete;

  std::string prompt;
  std::vector<int32_t> token_ids;
  std::unique_ptr<OgaNamedTensors> media_tensors;
  int64_t prompt_token_count = 0;
  std::optional<int> decoder_seed_tokens;
  std::optional<HarmonyContinuation> harmony_continuation;

  bool HasMedia() const noexcept {
    return media_tensors != nullptr;
  }
};

PreparedChatPrompt PrepareTextChatPrompt(const chat_internal::PreparedChatMessages& messages,
                                         GenAIModelInstance& model,
                                         const ToolCallContext& tool_ctx);

PreparedChatPrompt PrepareMediaChatPrompt(const std::vector<MessageItem>& messages,
                                          GenAIModelInstance& model,
                                          const std::vector<const ImageItem*>& images,
                                          const std::vector<const AudioItem*>& audios,
                                          const ToolCallContext& tool_ctx);

}  // namespace fl
