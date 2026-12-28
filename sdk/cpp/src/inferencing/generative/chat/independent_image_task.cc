// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#include "inferencing/generative/chat/independent_image_task.h"

#include "exception.h"
#include "inferencing/generative/chat/media_input.h"
#include "inferencing/generative/genai_model_instance.h"
#include "inferencing/generative/toolcalling/tool_call_context.h"
#include "inferencing/session/request.h"

#include <algorithm>
#include <utility>

namespace fl {

PreparedImageTask PrepareIndependentImageTask(const Request& request,
                                             const KeyValuePairs& parameters,
                                             const std::vector<ToolDefinition>& tools,
                                             GenAIModelInstance& model) {
  const auto has_option = [&](const char* key) {
    const auto it = parameters.find(key);
    return it != parameters.end() && !it->second.empty();
  };
  if (!tools.empty() || request.forced_tool_choice || request.raw_envelope_descriptor ||
      has_option("guidance_type") || has_option("guidance_data") || has_option(kSystemPromptOption) ||
      has_option("chat_template_kwargs")) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "Independent image tasks do not support tools, structured output, system instructions, or chat templates");
  }

  auto options = SearchOptions::FromParameters(parameters);
  options.ValidatePenalties();
  if (options.do_sample.value_or(false) ||
      (options.temperature && *options.temperature != 0.0f && *options.temperature != 1.0f) ||
      (options.top_p && *options.top_p != 0.0f && *options.top_p != 1.0f) ||
      (options.top_k && *options.top_k != 0 && *options.top_k != 1) ||
      options.early_stopping.value_or(false) || !options.stop_sequences.empty() ||
      (options.tool_choice && *options.tool_choice != FOUNDRY_LOCAL_TOOL_CHOICE_NONE)) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "Independent image tasks require greedy decoding without custom stop sequences or tool choices");
  }

  const auto media = CollectMediaInput(request);
  if (request.items.size() != 1 || media.images.size() != 1 || !media.audios.empty()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "An image task requires one user message with one image and task");
  }

  auto prompt = PrepareMediaChatPrompt(media.messages, model, media.images, media.audios, {});
  options.do_sample = false;
  if (!options.max_output_tokens) {
    const int context_limit = GetModelMaxContextLength(model.GetGenAIConfig());
    const int capacity = prompt.decoder_budget ? prompt.decoder_budget->OutputCapacity(context_limit)
                                               : context_limit - static_cast<int>(prompt.prompt_token_count);
    options.max_output_tokens = std::min(GetDefaultMaxOutputTokens(true), capacity);
  }
  ResolveMaxOutputTokens(options);
  return {std::move(prompt), std::move(options)};
}

}  // namespace fl
