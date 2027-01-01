// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "inferencing/generative/genai_config.h"

#include "exception.h"
#include "inferencing/execution_provider.h"

#include <gtest/gtest.h>

#include <cstdint>
#include <filesystem>
#include <fstream>
#include <limits>
#include <string>

using namespace fl;

namespace {

/// Create a temporary directory for test files.
class GenAIConfigTest : public ::testing::Test {
 protected:
  void SetUp() override {
    test_dir_ = std::filesystem::temp_directory_path() / "genai_config_test";
    std::filesystem::create_directories(test_dir_);
  }

  void TearDown() override {
    std::filesystem::remove_all(test_dir_);
  }

  /// Write content to a file in the test directory and return the path.
  std::string WriteFile(const std::string& filename, const std::string& content) {
    auto path = test_dir_ / filename;
    std::ofstream f(path);
    f << content;
    f.close();
    return path.string();
  }

  std::filesystem::path test_dir_;
};

void ExpectConfigError(const std::string& path, const std::string& message_fragment) {
  try {
    (void)GenAIConfig::LoadFromFile(path);
    FAIL() << "Expected fl::Exception";
  } catch (const fl::Exception& e) {
    EXPECT_NE(std::string(e.what()).find(message_fragment), std::string::npos) << e.what();
  }
}

}  // anonymous namespace

// ========================================================================
// IsMultiModal
// ========================================================================

TEST_F(GenAIConfigTest, DeviceSelectionPreservesConfiguredOrdinalAndHardwareFilter) {
  const auto config = GenAIConfig::LoadFromFile(WriteFile("selection.json", R"({
    "model":{"decoder":{"session_options":{"provider_options":[
      {"cuda":{"device_id":"1"}},
      {"webgpu":{"device_filtering_options":{"hardware_vendor_id":4318}}},
      {"dml":{"enable_metacommands":"1"}}
    ]}}}
  })"));
  EXPECT_EQ(config.ProviderDeviceSelection("CUDAExecutionProvider").device_id, "1");
  EXPECT_FALSE(config.ProviderDeviceSelection("cuda").has_hardware_filter);
  EXPECT_TRUE(config.ProviderDeviceSelection("WebGpuExecutionProvider").has_hardware_filter);
  EXPECT_FALSE(config.ProviderDeviceSelection("dml").IsConstrained());
  EXPECT_FALSE(config.ProviderDeviceSelection("cpu").IsConstrained());
  EXPECT_FALSE(GenAIConfig{}.ProviderDeviceSelection("cuda").IsConstrained());
}

TEST(GenAIConfigModelTest, IsMultiModalTrueForKnownTypes) {
  GenAIConfig::OnnxModel model;

  model.type = "phi3v";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "whisper";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "parakeet_tdt";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "phi4mm";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "fara";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "qwen2_5_vl";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "qwen3_vl";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "qwen3_5";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "gemma4";
  EXPECT_TRUE(model.IsMultiModal());

  model.type = "mistral3";
  EXPECT_TRUE(model.IsMultiModal());
}

TEST(GenAIConfigModelTest, IsMultiModalFalseForOtherTypes) {
  GenAIConfig::OnnxModel model;

  model.type = "phi3";
  EXPECT_FALSE(model.IsMultiModal());

  model.type = "";
  EXPECT_FALSE(model.IsMultiModal());

  model.type = "gpt2";
  EXPECT_FALSE(model.IsMultiModal());
}

// ========================================================================
// DefaultProvider
// ========================================================================

TEST(GenAIConfigDefaultProviderTest, ReturnsFirstProviderKey) {
  GenAIConfig config;
  GenAIConfig::OnnxModel model;
  GenAIConfig::OnnxModel::Decoder decoder;
  GenAIConfig::OnnxModel::Decoder::SessionOptions opts;

  opts.provider_options.push_back({{"dml", "{}"}});
  opts.provider_options.push_back({{"cuda", "{}"}});

  decoder.session_options = std::move(opts);
  model.decoder = std::move(decoder);
  config.model = std::move(model);

  EXPECT_EQ(config.DefaultProvider(), "dml");
}

TEST(GenAIConfigDefaultProviderTest, EmptyWhenNoModel) {
  GenAIConfig config;
  EXPECT_EQ(config.DefaultProvider(), "");
  EXPECT_TRUE(config.DefaultProviderView().empty());
}

TEST(GenAIConfigDefaultProviderTest, BorrowsUnmodifiedProviderForTelemetryMapping) {
  GenAIConfig config;
  config.model.emplace();
  config.model->decoder.emplace();
  config.model->decoder->session_options.emplace();
  const std::string provider(1024 * 1024, 'x');
  config.model->decoder->session_options->provider_options.push_back({{provider, "{}"}});

  const auto& stored = config.model->decoder->session_options->provider_options.front().begin()->first;
  const auto view = config.DefaultProviderView();
  EXPECT_EQ(view.data(), stored.data());
  EXPECT_EQ(view.size(), stored.size());
  EXPECT_EQ(config.DefaultProvider(), provider);
  EXPECT_TRUE(EPUtils::EPtoTelemetryName(ExecutionProvider::kDefault, view).empty());
}

TEST(GenAIConfigDefaultProviderTest, EmptyWhenNoDecoder) {
  GenAIConfig config;
  config.model = GenAIConfig::OnnxModel{};
  EXPECT_EQ(config.DefaultProvider(), "");
}

TEST(GenAIConfigDefaultProviderTest, EmptyWhenNoSessionOptions) {
  GenAIConfig config;
  GenAIConfig::OnnxModel model;
  model.decoder = GenAIConfig::OnnxModel::Decoder{};
  config.model = std::move(model);
  EXPECT_EQ(config.DefaultProvider(), "");
}

TEST(GenAIConfigDefaultProviderTest, EmptyWhenProviderOptionsEmpty) {
  GenAIConfig config;
  GenAIConfig::OnnxModel model;
  GenAIConfig::OnnxModel::Decoder decoder;
  decoder.session_options = GenAIConfig::OnnxModel::Decoder::SessionOptions{};
  model.decoder = std::move(decoder);
  config.model = std::move(model);
  EXPECT_EQ(config.DefaultProvider(), "");
}

// ========================================================================
// LoadFromFile
// ========================================================================

TEST_F(GenAIConfigTest, LoadFullConfig) {
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "context_length": 4096,
      "type": "phi3",
      "prompt_templates": {
        "system": "<|system|>\n{system}<|end|>",
        "user": "<|user|>\n{user}<|end|>"
      },
      "decoder": {
        "session_options": {
          "provider_options": [
            {"dml": "default"}
          ]
        }
      }
    },
    "search": {
      "max_length": 2048
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);

  ASSERT_TRUE(config.model.has_value());
  EXPECT_EQ(config.model->context_length, 4096);
  EXPECT_EQ(config.model->type, "phi3");
  EXPECT_EQ(config.model->prompt_templates.size(), 2);
  EXPECT_EQ(config.model->prompt_templates.at("system"), "<|system|>\n{system}<|end|>");
  EXPECT_EQ(config.DefaultProvider(), "dml");

  ASSERT_TRUE(config.search.has_value());
  EXPECT_EQ(config.search->max_length, 2048);
  EXPECT_FALSE(config.search->do_sample.has_value());
  EXPECT_FALSE(config.model->decoder->sliding_window.has_value());
}

TEST_F(GenAIConfigTest, LoadDecoderSlidingWindow) {
  auto config = GenAIConfig::LoadFromFile(WriteFile("genai_config.json", R"({
    "model": {"decoder": {"sliding_window": {"window_size": 64, "pad_value": 0, "alignment": "left"}}}
  })"));
  ASSERT_TRUE(config.model->decoder->sliding_window.has_value());
  EXPECT_EQ(config.model->decoder->sliding_window->window_size, 64);
  EXPECT_TRUE(config.model->decoder->sliding_window->slide_inputs);

  config = GenAIConfig::LoadFromFile(WriteFile("genai_config.json", R"({
    "model": {"decoder": {"sliding_window": {"window_size": 64, "slide_inputs": false}}}
  })"));
  ASSERT_TRUE(config.model->decoder->sliding_window.has_value());
  EXPECT_FALSE(config.model->decoder->sliding_window->slide_inputs);

  // ORT GenAI reads the size as a number, so integral spellings count and other values are ignored.
  for (const auto& [size, expected] : std::vector<std::pair<std::string, int>>{
           {"64.0", 64}, {"6.4e1", 64}, {"64.5", 0}, {"-64", 0}, {"0", 0}, {"1e12", 0}}) {
    config = GenAIConfig::LoadFromFile(WriteFile(
        "genai_config.json", R"({"model": {"decoder": {"sliding_window": {"window_size": )" + size + "}}}}"));
    ASSERT_TRUE(config.model->decoder->sliding_window.has_value()) << size;
    EXPECT_EQ(config.model->decoder->sliding_window->window_size, expected) << size;
  }
}

TEST_F(GenAIConfigTest, LoadExplicitSamplingDefaults) {
  for (const bool do_sample : {false, true}) {
    auto path = WriteFile("genai_config.json",
                          std::string(R"({"search":{"do_sample":)") + (do_sample ? "true" : "false") + "}}");
    const auto config = GenAIConfig::LoadFromFile(path);
    ASSERT_TRUE(config.search.has_value());
    ASSERT_TRUE(config.search->do_sample.has_value());
    EXPECT_EQ(*config.search->do_sample, do_sample);
  }
}

TEST_F(GenAIConfigTest, RejectsNonBooleanSamplingDefault) {
  for (const auto* value : {"null", "0", R"("false")"}) {
    auto path = WriteFile("genai_config.json", std::string(R"({"search":{"do_sample":)") + value + "}}");
    ExpectConfigError(path, "search.do_sample must be a boolean");
  }
}

TEST_F(GenAIConfigTest, LoadMinimalConfig) {
  auto path = WriteFile("genai_config.json", R"({})");

  auto config = GenAIConfig::LoadFromFile(path);
  EXPECT_FALSE(config.model.has_value());
  EXPECT_FALSE(config.search.has_value());
}

TEST_F(GenAIConfigTest, LoadMissingOptionalFields) {
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "type": "gpt2"
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);
  ASSERT_TRUE(config.model.has_value());
  EXPECT_EQ(config.model->type, "gpt2");
  EXPECT_EQ(config.model->context_length, 0);
  EXPECT_TRUE(config.model->prompt_templates.empty());
  EXPECT_FALSE(config.model->decoder.has_value());
}

TEST_F(GenAIConfigTest, RejectsEngineWithoutDynamicBatching) {
  for (const auto& invalid_engine : {R"({})", R"({"dynamic-batching": {}})"}) {
    auto path = WriteFile("genai_config.json", std::string(R"({"engine": )") + invalid_engine + "}");
    ExpectConfigError(path, "genai_config.json engine must contain dynamic_batching");
  }
}

TEST_F(GenAIConfigTest, RejectsNonObjectEngineConfiguration) {
  for (const auto& invalid_engine : {"null", R"("dynamic_batching")", "[]"}) {
    auto path = WriteFile("genai_config.json", std::string(R"({"engine": )") + invalid_engine + "}");
    ExpectConfigError(path, "genai_config.json engine must be an object");
  }
}

TEST_F(GenAIConfigTest, RejectsNonObjectDynamicBatchingConfiguration) {
  for (const auto& invalid_batching : {"null", R"("enabled")", "[]"}) {
    auto path = WriteFile("genai_config.json",
                          std::string(R"({"engine": {"dynamic_batching": )") + invalid_batching + "}}");
    ExpectConfigError(path, "genai_config.json engine.dynamic_batching must be an object");
  }
}

TEST_F(GenAIConfigTest, ParsesDynamicEngineConfiguration) {
  auto path = WriteFile("genai_config.json", R"({
    "engine": {
      "dynamic_batching": {
        "max_batch_size": 8,
        "max_scheduled_tokens": 1024
      }
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);

  ASSERT_TRUE(config.engine.has_value());
  ASSERT_TRUE(config.engine->dynamic_batching.has_value());
  EXPECT_EQ(config.engine->dynamic_batching->max_batch_size, 8u);
  EXPECT_EQ(config.engine->dynamic_batching->max_scheduled_tokens, 1024u);
  EXPECT_EQ(config.GetChatBackendKind(), ChatBackendKind::kEngine);
  EXPECT_EQ(config.EngineMaxBatchSize(), 8u);
}

TEST_F(GenAIConfigTest, RejectsStaticEngineConfiguration) {
  auto path = WriteFile("genai_config.json", R"({
    "engine": {
      "static_batching": {
        "max_batch_size": 2
      }
    }
  })");

  ExpectConfigError(path, "genai_config.json engine.static_batching is not supported");
}

TEST_F(GenAIConfigTest, AppliesEngineDefaults) {
  auto dynamic_path = WriteFile("dynamic.json", R"({"engine": {"dynamic_batching": {}}})");

  auto dynamic_config = GenAIConfig::LoadFromFile(dynamic_path);

  EXPECT_EQ(dynamic_config.engine->dynamic_batching->max_batch_size, 16u);
  EXPECT_EQ(dynamic_config.engine->dynamic_batching->max_scheduled_tokens, 2048u);
}

TEST_F(GenAIConfigTest, RejectsInvalidEngineCapacity) {
  auto zero_path =
      WriteFile("zero.json", R"({"engine": {"dynamic_batching": {"max_batch_size": 0}}})");
  auto negative_path =
      WriteFile("negative.json", R"({"engine": {"dynamic_batching": {"max_batch_size": -1}}})");
  auto wrong_type_path =
      WriteFile("wrong_type.json", R"({"engine": {"dynamic_batching": {"max_scheduled_tokens": "bad"}}})");

  ExpectConfigError(zero_path, "genai_config.json engine.dynamic_batching.max_batch_size");
  ExpectConfigError(negative_path, "genai_config.json engine.dynamic_batching.max_batch_size");
  ExpectConfigError(wrong_type_path, "genai_config.json engine.dynamic_batching.max_scheduled_tokens");
}

TEST_F(GenAIConfigTest, ParsesUnsignedEngineCapacityBeyondInt64) {
  constexpr uint64_t kCapacity = static_cast<uint64_t>(std::numeric_limits<int64_t>::max()) + 1;
  auto path = WriteFile(
      "unsigned.json",
      R"({"engine": {"dynamic_batching": {"max_scheduled_tokens": 9223372036854775808}}})");

  if constexpr (std::numeric_limits<size_t>::max() >= kCapacity) {
    auto config = GenAIConfig::LoadFromFile(path);
    EXPECT_EQ(config.engine->dynamic_batching->max_scheduled_tokens, static_cast<size_t>(kCapacity));
  } else {
    ExpectConfigError(path, "genai_config.json engine.dynamic_batching.max_scheduled_tokens");
  }
}

TEST_F(GenAIConfigTest, LoadThrowsForMissingFile) {
  EXPECT_THROW(GenAIConfig::LoadFromFile("/nonexistent/path/genai_config.json"),
               fl::Exception);
}

TEST_F(GenAIConfigTest, LoadThrowsForInvalidJson) {
  auto path = WriteFile("genai_config.json", "not json at all {{{");
  EXPECT_THROW(GenAIConfig::LoadFromFile(path), fl::Exception);
}

TEST_F(GenAIConfigTest, IgnoresNonObjectProviderOptions) {
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "decoder": {
        "session_options": {
          "provider_options": ["not_an_object", 42]
        }
      }
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);
  ASSERT_TRUE(config.model.has_value());
  ASSERT_TRUE(config.model->decoder.has_value());
  ASSERT_TRUE(config.model->decoder->session_options.has_value());
  EXPECT_TRUE(config.model->decoder->session_options->provider_options.empty());
}

// ========================================================================
// hidden_size (embeddings)
// ========================================================================

TEST_F(GenAIConfigTest, HiddenSize_Present) {
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "type": "bge",
      "hidden_size": 1024
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);
  ASSERT_TRUE(config.hidden_size.has_value());
  EXPECT_EQ(*config.hidden_size, 1024);
}

TEST_F(GenAIConfigTest, HiddenSize_Absent) {
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "type": "bge"
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);
  EXPECT_FALSE(config.hidden_size.has_value());
}

TEST_F(GenAIConfigTest, HiddenSize_WrongType_Ignored) {
  // Parser uses is_number_integer() — non-integer values are silently ignored.
  auto path = WriteFile("genai_config.json", R"({
    "model": {
      "type": "bge",
      "hidden_size": "bad"
    }
  })");

  auto config = GenAIConfig::LoadFromFile(path);
  EXPECT_FALSE(config.hidden_size.has_value());
}
