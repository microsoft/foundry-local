// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <filesystem>
#include <map>
#include <cstddef>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace fl {

enum class ChatBackendKind {
  kGenerator,
  kEngine,
};

/// Represents the parsed contents of a genai_config.json file.
/// Maps the C# GenAIConfig / OnnxModel / OnnxDecoder types.
struct GenAIConfig {
  struct OnnxModel {
    int context_length = 0;
    std::string type;
    std::map<std::string, std::string> prompt_templates;

    struct Decoder {
      struct SessionOptions {
        /// Each element is a map of provider name → options.
        /// e.g. [{"cuda": {...}}, {"dml": {...}}]
        std::vector<std::map<std::string, std::string>> provider_options;
      };
      std::optional<SessionOptions> session_options;

      /// decoder.sliding_window. ORT GenAI pads each prompt to whole windows when slide_inputs is set,
      /// which is its default once the block exists.
      struct SlidingWindow {
        int window_size = 0;
        bool slide_inputs = true;
      };
      std::optional<SlidingWindow> sliding_window;
    };
    std::optional<Decoder> decoder;

    /// Returns true if the model type is multimodal (phi3v, whisper, parakeet_tdt, phi4mm, fara,
    /// qwen2_5_vl, qwen3_vl, qwen3_5, gemma4, mistral3).
    bool IsMultiModal() const;
  };

  struct Search {
    int max_length = 0;
    std::optional<bool> do_sample;
  };

  struct Engine {
    struct DynamicBatching {
      size_t max_batch_size = 16;
      size_t max_scheduled_tokens = 2048;
    };

    std::optional<DynamicBatching> dynamic_batching;
  };

  std::optional<OnnxModel> model;
  std::optional<Search> search;
  std::optional<Engine> engine;
  std::optional<int> hidden_size;  // embedding dimension from genai_config.json

  /// Returns the first provider key from decoder.session_options.provider_options,
  /// or empty string if not found.
  std::string DefaultProvider() const;

  /// Borrowed until the config is modified or destroyed; avoids owning copies during telemetry name mapping.
  std::string_view DefaultProviderView() const;

  struct DeviceSelection {
    std::optional<std::string> device_id;
    bool has_hardware_filter = false;
    bool IsConstrained() const { return device_id.has_value() || has_hardware_filter; }
  };

  DeviceSelection ProviderDeviceSelection(std::string_view provider) const;

  /// Selects the chat inference backend declared by the model artifact.
  ChatBackendKind GetChatBackendKind() const;

  /// Returns the configured Engine batch capacity, or nullopt for Generator models.
  std::optional<size_t> EngineMaxBatchSize() const;

  /// Load and parse a genai_config.json file. Throws fl::Exception on failure.
  static GenAIConfig LoadFromFile(const std::filesystem::path& path);
};

}  // namespace fl
