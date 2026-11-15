#include "catalog/capacity_compatibility.h"

#include <gtest/gtest.h>

#include <array>

using namespace fl;

TEST(CapacityCompatibilityTest, ConfiguredTargetsDoNotInventDeviceSelection) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 99, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 99, "GPU", {24}, {{"device_id", "1"}}},
  }};
  EXPECT_EQ(EvaluateCapacity(true, {16}, ConfiguredCapacityTargets(targets)).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(true, {32}, ConfiguredCapacityTargets(targets, nullptr, 32)).state,
            CompatibilityState::kDoesNotFit);
  GenAIConfig config;
  config.model.emplace();
  config.model->decoder.emplace();
  config.model->decoder->session_options.emplace();
  auto& options = config.model->decoder->session_options->provider_options;
  options.push_back({{"cuda", R"({"device_id":"0"})"}});
  EXPECT_EQ(EvaluateCapacity(true, {16}, ConfiguredCapacityTargets(targets, &config)).state,
            CompatibilityState::kDoesNotFit);
  options.front()["cuda"] = R"({"device_id":"1"})";
  const auto configured = ConfiguredCapacityTargets(targets, &config);
  ASSERT_EQ(configured.size(), 1u);
  EXPECT_EQ(configured.front().options.at("device_id"), "1");
  EXPECT_EQ(EvaluateCapacity(true, {16}, configured).state, CompatibilityState::kFits);
  options.front()["cuda"] = R"({"device_filtering_options":{"hardware_device_id":99}})";
  EXPECT_EQ(EvaluateCapacity(true, {32}, ConfiguredCapacityTargets(targets, &config)).state,
            CompatibilityState::kUnknown);
  options.front()["cuda"] = R"({"device_id":"7"})";
  EXPECT_EQ(EvaluateCapacity(true, {16}, ConfiguredCapacityTargets(targets, &config)).state,
            CompatibilityState::kUnknown);
  const std::array<ExecutionTarget, 2> unidentified{{
      {"WebGpuExecutionProvider", 99, "GPU", {8}},
      {"WebGpuExecutionProvider", 99, "GPU", {24}},
  }};
  EXPECT_EQ(EvaluateCapacity(true, {32}, ConfiguredCapacityTargets(unidentified)).state,
            CompatibilityState::kUnknown);
}

TEST(CapacityCompatibilityTest, TotalVramBoundaryAndUnknowns) {
  const std::array<ExecutionTarget, 1> small{{{"cuda", 0, "GPU", {8}}}},
      exact{{{"cuda", 0, "GPU", {16}}}}, unknown{{{"cuda", 0, "GPU", {}}}}, zero{{{"cuda", 0, "GPU", {0}}}};
  EXPECT_EQ(EvaluateCapacity(true, {16}, small).state, CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateCapacity(true, {16}, exact).state, CompatibilityState::kFits);
  EXPECT_EQ(EvaluateCapacity(true, {16}, unknown).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(true, {}, zero).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(true, {16}, zero).state, CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateCapacity(true, {0}, zero).state, CompatibilityState::kFits);
  EXPECT_EQ(EvaluateCapacity(true, {16}, {}).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(false, {16}, small).state, CompatibilityState::kUnknown);
}

TEST(CapacityCompatibilityTest, RequiresOneFittingDeviceNotAggregatedMemory) {
  std::array<ExecutionTarget, 2> targets{{{"cuda", 0, "GPU", {8}}, {"cuda", 1, "GPU", {8}}}};
  EXPECT_EQ(EvaluateCapacity(true, {16}, targets).state, CompatibilityState::kDoesNotFit);
  targets[1].capacity.total_vram_bytes = 16;
  EXPECT_EQ(EvaluateCapacity(true, {16}, targets).state, CompatibilityState::kFits);
  targets[1].capacity.total_vram_bytes.reset();
  EXPECT_EQ(EvaluateCapacity(true, {16}, targets).state, CompatibilityState::kUnknown);
}

TEST(CapacityCompatibilityTest, DistinguishesUnknownAndRetainsFittingDeviceIdentity) {
  const std::array<ExecutionTarget, 3> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}},
      {"CUDAExecutionProvider", 1, "GPU", {24}},
      {"CUDAExecutionProvider", 2, "GPU", {}},
  }};
  const auto result = EvaluateCapacity(true, {16}, targets);
  EXPECT_EQ(result.state, CompatibilityState::kFits);
  ASSERT_TRUE(result.preferred_target);
  EXPECT_EQ(result.preferred_target->device_id, 1u);
  EXPECT_EQ(EvaluateCapacity(true, {32}, targets).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(true, {32}, std::span(targets).first(2)).state, CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateCapacity(true, {}, targets).state, CompatibilityState::kUnknown);
}

TEST(CapacityCompatibilityTest, GenericGpuEvaluatesProvidersTogetherAndPrefersKnownFit) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}},
      {"WebGpuExecutionProvider", 7, "GPU", {24}},
  }};
  const auto result = EvaluateProviderCapacity(true, {16}, targets, {}, true);
  ASSERT_EQ(result.state, CompatibilityState::kFits);
  ASSERT_TRUE(result.preferred_target);
  EXPECT_EQ(result.preferred_target->provider, "WebGpuExecutionProvider");
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "cuda").state, CompatibilityState::kDoesNotFit);
}

TEST(CapacityCompatibilityTest, MultimodalGenericGpuDoesNotUseCudaCapacityForDefaultWebGpuRoute) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {24}},
      {"WebGpuExecutionProvider", 1, "GPU", {8}},
  }};
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "webgpu", true, true).state,
            CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "cuda").state, CompatibilityState::kFits);
  const auto fallback = EvaluateProviderCapacity(true, {16}, std::span(targets).first(1), "cuda", true, true);
  EXPECT_EQ(fallback.state, CompatibilityState::kFits);
}