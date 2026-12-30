// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "inferencing/generative/chat/prepared_chat_prompt.h"
#include "inferencing/generative/chat/search_options.h"
#include "inferencing/session/types.h"

namespace fl {

struct Request;

struct PreparedImageTask {
  PreparedChatPrompt prompt;
  SearchOptions options;
};

PreparedImageTask PrepareIndependentImageTask(const Request& request,
                                             const KeyValuePairs& parameters,
                                             const std::vector<ToolDefinition>& tools,
                                             GenAIModelInstance& model);

}  // namespace fl
