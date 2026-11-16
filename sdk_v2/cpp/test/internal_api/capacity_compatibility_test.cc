#include "catalog/capacity_compatibility.h"
#include "inferencing/generative/capacity_routing.h"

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
  auto& options = config.model.emplace().decoder.emplace().session_options.emplace().provider_options;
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
  EXPECT_EQ(EvaluateCapacity(true, {32}, ConfiguredCapacityTargets(unidentified)).state, CompatibilityState::kUnknown);
}

TEST(CapacityCompatibilityTest, NonTextModalitiesRecognizeInputAndOutputMetadata) {
  ModelInfo info;
  EXPECT_FALSE(HasNonTextModalities(info));
  info.string_properties[FOUNDRY_LOCAL_MODEL_PROP_INPUT_MODALITIES_STR] = " Text, ";
  EXPECT_FALSE(HasNonTextModalities(info));
  info.string_properties[FOUNDRY_LOCAL_MODEL_PROP_OUTPUT_MODALITIES_STR] = "text, Audio";
  EXPECT_TRUE(HasNonTextModalities(info));
  info.string_properties.clear();
  info.string_properties[FOUNDRY_LOCAL_MODEL_PROP_INPUT_MODALITIES_STR] = "text, image";
  EXPECT_TRUE(HasNonTextModalities(info));
}

TEST(CapacityCompatibilityTest, TotalVramBoundaryAndUnknowns) {
  const std::array<DeviceCapacity, 1> small{{{8}}}, exact{{{16}}}, unknown{{{std::nullopt}}}, zero{{{0}}};
  EXPECT_FALSE(MeetsCapacityRequirements(true, {16}, small));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {16}, exact));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {16}, unknown));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {}, zero));
  EXPECT_FALSE(MeetsCapacityRequirements(true, {16}, zero));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {0}, zero));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {16}, {}));
  EXPECT_TRUE(MeetsCapacityRequirements(false, {16}, small));
}

TEST(CapacityCompatibilityTest, RequiresOneFittingDeviceNotAggregatedMemory) {
  const std::array<DeviceCapacity, 2> small{{{8}, {8}}}, fitting{{{8}, {16}}}, unknown{{{8}, {std::nullopt}}};
  EXPECT_FALSE(MeetsCapacityRequirements(true, {16}, small));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {16}, fitting));
  EXPECT_TRUE(MeetsCapacityRequirements(true, {16}, unknown));
}

TEST(CapacityCompatibilityTest, DistinguishesUnknownAndRetainsFittingDeviceIdentity) {
  const std::array<ExecutionTarget, 3> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}},
      {"CUDAExecutionProvider", 1, "GPU", {24}},
      {"CUDAExecutionProvider", 2, "GPU", {}},
  }};
  const auto result = EvaluateCapacity(true, {16}, targets);
  EXPECT_EQ(result.state, CompatibilityState::kFits);
  EXPECT_EQ(result.reason, CompatibilityReason::kSufficientCapacity);
  ASSERT_EQ(result.eligible_targets.size(), 2u);
  EXPECT_EQ(result.eligible_targets.front().device_id, 1u);
  EXPECT_EQ(EvaluateCapacity(true, {32}, targets).state, CompatibilityState::kUnknown);
  EXPECT_EQ(EvaluateCapacity(true, {32}, std::span(targets).first(2)).state, CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateCapacity(true, {}, targets).reason, CompatibilityReason::kMissingRequirement);
}

TEST(CapacityCompatibilityTest, GenericGpuEvaluatesProvidersTogetherAndPrefersKnownFit) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}},
      {"WebGpuExecutionProvider", 7, "GPU", {24}},
  }};
  const auto result = EvaluateProviderCapacity(true, {16}, targets, {}, true);
  ASSERT_EQ(result.state, CompatibilityState::kFits);
  ASSERT_EQ(result.eligible_targets.size(), 1u);
  EXPECT_EQ(result.eligible_targets.front().provider, "WebGpuExecutionProvider");
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "cuda").state, CompatibilityState::kDoesNotFit);
}

TEST(CapacityCompatibilityTest, UnknownProviderCapacityDoesNotSelectFirstDevice) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CustomExecutionProvider", 7, "GPU", {}, {{"device_id", "0"}}},
      {"CustomExecutionProvider", 9, "GPU", {}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateProviderCapacity(true, {16}, targets, "CustomExecutionProvider");
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
}

TEST(CapacityCompatibilityTest, MultimodalGenericGpuDoesNotUseCudaCapacityForDefaultWebGpuRoute) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {24}},
      {"WebGpuExecutionProvider", 1, "GPU", {8}},
  }};
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "webgpu", true, true).state,
            CompatibilityState::kDoesNotFit);
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, targets, "cuda").state, CompatibilityState::kFits);
  EXPECT_EQ(EvaluateProviderCapacity(true, {16}, std::span(targets).first(1), "cuda", true, true).state,
            CompatibilityState::kFits);
}

TEST(CapacityCompatibilityTest, KnownCapacitySelectsFittingTargetAndInsufficientCapacitySelectsNone) {
  const std::array<ExecutionTarget, 2> targets{{
      {"WebGpuExecutionProvider", 7, "GPU", {8}},
      {"WebGpuExecutionProvider", 9, "GPU", {24}},
  }};
  const auto selected = SelectKnownCapacityTarget(EvaluateProviderCapacity(true, {16}, targets, "webgpu"));
  ASSERT_TRUE(selected.has_value());
  EXPECT_EQ(selected->device_id, 9u);
  EXPECT_FALSE(SelectKnownCapacityTarget(EvaluateProviderCapacity(true, {32}, targets, "webgpu")).has_value());
}

namespace {

GenAIConfig ConfigWithTargetOptions(std::string provider, std::string options) {
  GenAIConfig config;
  config.model.emplace().decoder.emplace().session_options.emplace().provider_options.push_back(
      {{std::move(provider), std::move(options)}});
  return config;
}

}  // namespace

TEST(GenAICapacityRoutingTest, UnknownProviderPreservesExplicitNonFirstGpu) {
  const auto config = ConfigWithTargetOptions("CustomExecutionProvider", R"({"device_id":"1"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CustomExecutionProvider", 7, "GPU", {}, {{"device_id", "0"}}},
      {"CustomExecutionProvider", 9, "GPU", {}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "CustomExecutionProvider", false);
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  ASSERT_EQ(result.eligible_targets.size(), 1u);
  EXPECT_EQ(result.eligible_targets.front().device_id, 9u);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
  EXPECT_EQ(config.ProviderDeviceSelection("CustomExecutionProvider").device_id, "1");
}

TEST(GenAICapacityRoutingTest, KnownFitRespectsConfiguredDeviceInsteadOfFirstFit) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":"1"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"WebGpuExecutionProvider", 7, "GPU", {32}, {{"device_id", "0"}}},
      {"WebGpuExecutionProvider", 9, "GPU", {24}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "WebGpuExecutionProvider", true);
  const auto selected = SelectKnownCapacityTarget(result);
  ASSERT_TRUE(selected.has_value());
  EXPECT_EQ(selected->device_id, 9u);
  EXPECT_EQ(selected->options.at("device_id"), "1");
}

TEST(GenAICapacityRoutingTest, NumericConfiguredDeviceLeavesCapacityUnknownWithoutProviderPromotion) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":1})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {32}},
      {"WebGpuExecutionProvider", 9, "GPU", {8}, {{"device_id", "1"}}},
  }};
  EXPECT_FALSE(config.ProviderDeviceSelection("webgpu").device_id.has_value());
  EXPECT_TRUE(config.ProviderDeviceSelection("webgpu").IsConstrained());
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "webgpu", true);
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
}

TEST(GenAICapacityRoutingTest, ConfiguredUndersizedDeviceCannotBeReplacedByUnrelatedFit) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":"1"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"WebGpuExecutionProvider", 7, "GPU", {32}, {{"device_id", "0"}}},
      {"WebGpuExecutionProvider", 9, "GPU", {8}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "WebGpuExecutionProvider", true);
  EXPECT_EQ(result.state, CompatibilityState::kDoesNotFit);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
}

TEST(GenAICapacityRoutingTest, UnverifiableHardwareFilterPreservesConfiguration) {
  const auto config = ConfigWithTargetOptions(
      "webgpu", R"({"device_id":"1","device_filtering_options":{"hardware_device_id":9}})");
  const std::array<ExecutionTarget, 1> targets{{
      {"WebGpuExecutionProvider", 9, "GPU", {24}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "webgpu", false);
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
}

TEST(GenAICapacityRoutingTest, ConfiguredTargetCannotSwitchProvidersEvenForGenericGpu) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":"1"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 7, "GPU", {32}, {{"device_id", "1"}}},
      {"WebGpuExecutionProvider", 9, "GPU", {24}, {{"device_id", "1"}}},
  }};
  const auto selected = SelectKnownCapacityTarget(EvaluateGenAICapacity(config, {16}, targets, "webgpu", true));
  ASSERT_TRUE(selected.has_value());
  EXPECT_EQ(selected->provider, "WebGpuExecutionProvider");
  const auto configured = SelectKnownCapacityTarget(EvaluateGenAICapacity(config, {16}, targets, "cuda", false));
  ASSERT_TRUE(configured.has_value());
  EXPECT_EQ(configured->provider, "WebGpuExecutionProvider");
  const auto overridden = SelectKnownCapacityTarget(
      EvaluateGenAICapacity(config, {16}, targets, "webgpu", true, ExecutionProvider::kCUDA));
  ASSERT_TRUE(overridden.has_value());
  EXPECT_EQ(overridden->provider, "CUDAExecutionProvider");
}

TEST(GenAICapacityRoutingTest, CudaTuningPreservesConfiguredFitButProviderOnlyOverrideRemainsUnknown) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1","enable_cuda_graph":"0"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 1, "GPU", {24}, {{"device_id", "1"}}},
  }};
  for (const auto ep : {ExecutionProvider::kDefault, ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    const auto result = EvaluateGenAICapacity(config, {16}, targets, "CUDAExecutionProvider", false, ep);
    EXPECT_EQ(result.state, ep == ExecutionProvider::kDefault ? CompatibilityState::kFits
                                : CompatibilityState::kUnknown);
    const auto selected = SelectKnownCapacityTarget(result);
    if (ep == ExecutionProvider::kDefault) {
      ASSERT_TRUE(selected.has_value());
      EXPECT_EQ(selected->device_id, 1u);
    } else {
      EXPECT_FALSE(selected.has_value());
    }
  }
}

TEST(GenAICapacityRoutingTest, UnknownCudaCapacityDoesNotSelectDeviceForDefaultOrProviderOnlyOverride) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1","enable_cuda_graph":"0"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 1, "GPU", {}, {{"device_id", "1"}}},
  }};
  for (const auto ep : {ExecutionProvider::kDefault, ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    const auto result = EvaluateGenAICapacity(config, {16}, targets, "CUDAExecutionProvider", false, ep);
    EXPECT_EQ(result.state, CompatibilityState::kUnknown);
    EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
    const auto configured =
      ConfiguredCapacityTargets(targets, ep == ExecutionProvider::kDefault ? &config : nullptr, 16);
    ASSERT_EQ(configured.size(), ep == ExecutionProvider::kDefault ? 1u : 2u);
    EXPECT_EQ(configured.back().device_id, 1u);
  }

  EXPECT_EQ(config.ProviderDeviceSelection("cuda").device_id, "1");
}

TEST(GenAICapacityRoutingTest, MultimodalConfiguredCudaFitIsAdmittedWithoutDeviceRetargeting) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 1, "GPU", {24}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateGenAICapacity(config, {16}, targets, "cuda", true, ExecutionProvider::kDefault, true);
  EXPECT_EQ(result.state, CompatibilityState::kFits);
  const auto selected = SelectKnownCapacityTarget(result);
  ASSERT_TRUE(selected.has_value());
  EXPECT_EQ(selected->device_id, 1u);
  EXPECT_EQ(config.ProviderDeviceSelection("cuda").device_id, "1");
}

TEST(GenAICapacityRoutingTest, ConfiguredDmlDeviceUsesRoutingIdentityForKnownAndUnknownCapacity) {
  for (const auto capacity : {std::optional<uint64_t>{24}, std::optional<uint64_t>{8}, std::optional<uint64_t>{}}) {
    const auto config = ConfigWithTargetOptions("dml", R"({"device_id":"1"})");
    const std::array<ExecutionTarget, 2> targets{{
        {"DmlExecutionProvider", 0, "GPU", {32}, {{"device_id", "0"}}},
        {"DmlExecutionProvider", 1, "GPU", {capacity}, {{"device_id", "1"}}},
    }};
    EXPECT_TRUE(EPUtils::RequiredEpForConfigProvider(config.DefaultProvider()).empty());
    const auto result = EvaluateGenAICapacity(config, {16}, targets, {}, false);
    EXPECT_EQ(result.state, !capacity ? CompatibilityState::kUnknown
                                     : *capacity >= 16 ? CompatibilityState::kFits
                                                       : CompatibilityState::kDoesNotFit);
    if (result.state != CompatibilityState::kDoesNotFit) {
      ASSERT_EQ(result.eligible_targets.size(), 1u);
      EXPECT_EQ(result.eligible_targets.front().device_id, 1u);
    }
  }
}