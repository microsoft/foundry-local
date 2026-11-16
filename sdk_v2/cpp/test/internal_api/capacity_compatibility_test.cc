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

TEST(CapacityCompatibilityTest, UnknownProviderCapacityDoesNotSelectFirstDevice) {
  const std::array<ExecutionTarget, 2> targets{{
      {"CustomExecutionProvider", 7, "GPU", {}, {{"device_id", "0"}}},
      {"CustomExecutionProvider", 9, "GPU", {}, {{"device_id", "1"}}},
  }};
  const auto result = EvaluateProviderCapacity(true, {16}, targets, "CustomExecutionProvider");
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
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
  EXPECT_FALSE(result.preferred_target.has_value());
  const auto configured = ConfiguredCapacityTargets(targets, &config, 16);
  ASSERT_EQ(configured.size(), 1u);
  EXPECT_EQ(configured.front().device_id, 9u);
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
  EXPECT_EQ(GetConfiguredTargetOptions(config).values.at("device_id"), "1");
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

TEST(GenAICapacityRoutingTest, NumericConfiguredDeviceLeavesAmbiguousCapacityUnknown) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":1})");
  const std::array<ExecutionTarget, 2> targets{{
      {"WebGpuExecutionProvider", 7, "GPU", {32}, {{"device_id", "0"}}},
      {"WebGpuExecutionProvider", 9, "GPU", {24}, {{"device_id", "1"}}},
  }};
  EXPECT_FALSE(config.ProviderDeviceSelection("webgpu").device_id.has_value());
  const auto configured = ConfiguredCapacityTargets(targets, &config, 16);
  ASSERT_EQ(configured.size(), 2u);
  for (const auto& target : configured) {
    EXPECT_FALSE(target.capacity.total_vram_bytes.has_value());
  }

  const auto result = EvaluateGenAICapacity(config, {16}, targets, "webgpu", true);
  EXPECT_EQ(result.state, CompatibilityState::kUnknown);
  EXPECT_FALSE(result.preferred_target.has_value());
  EXPECT_FALSE(SelectKnownCapacityTarget(result).has_value());
  EXPECT_EQ(GetConfiguredTargetOptions(config).values.at("device_id"), "1");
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
  const auto configured = EvaluateGenAICapacity(config, {16}, targets, "cuda", false);
  ASSERT_EQ(configured.state, CompatibilityState::kFits);
  ASSERT_TRUE(configured.preferred_target.has_value());
  EXPECT_EQ(configured.preferred_target->provider, "WebGpuExecutionProvider");

  const auto overridden = EvaluateGenAICapacity(config, {16}, targets, "webgpu", true, ExecutionProvider::kCUDA);
  ASSERT_EQ(overridden.state, CompatibilityState::kFits);
  ASSERT_TRUE(overridden.preferred_target.has_value());
  EXPECT_EQ(overridden.preferred_target->provider, "CUDAExecutionProvider");
}

TEST(GenAICapacityRoutingTest, CudaRoutingIsGatedEvenForOneDeviceAndAcrossRepeatedSelections) {
  for (const auto* ordinal : {"0", "1", "0"}) {
    SCOPED_TRACE(ordinal);
    const ExecutionTarget target{"CUDAExecutionProvider", 99, "GPU", {24}, {{"device_id", ordinal}}};
    EXPECT_THROW(ValidateGenAICapacityTarget(target, false), fl::Exception);
  }
}

TEST(GenAICapacityRoutingTest, MultimodalRoutingIsGatedEvenWithoutTargetOptions) {
  for (const auto* provider : {"CUDAExecutionProvider", "WebGpuExecutionProvider", "CustomExecutionProvider"}) {
    SCOPED_TRACE(provider);
    const ExecutionTarget target{provider, 99, "GPU", {24}};
    EXPECT_THROW(ValidateGenAICapacityTarget(target, true), fl::Exception);
  }
}

TEST(GenAICapacityRoutingTest, TextOnlyNonCudaRoutingRemainsSupported) {
  const ExecutionTarget target{"WebGpuExecutionProvider", 99, "GPU", {24}, {{"device_id", "1"}}};
  EXPECT_NO_THROW(ValidateGenAICapacityTarget(target, false));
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
      EXPECT_THROW(ValidateGenAICapacityTarget(*selected, false), fl::Exception);
    } else {
      EXPECT_FALSE(selected.has_value());
      EXPECT_FALSE(result.preferred_target.has_value());
    }

    const auto route = ResolveGenAIProviderRoute(config, ep);
    EXPECT_EQ(route.options.values, GetConfiguredTargetOptions(config).values);
  }
}

TEST(GenAICapacityRoutingTest, UnknownCudaCapacityRetainsConfiguredDeviceAndTuningForDefaultAndExplicitOverride) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1","enable_cuda_graph":"0"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 1, "GPU", {}, {{"device_id", "1"}}},
  }};
  for (const auto ep : {ExecutionProvider::kDefault, ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    const auto configured = ConfiguredCapacityTargets(targets, ep == ExecutionProvider::kDefault ? &config : nullptr, 16);
    ASSERT_EQ(configured.size(), ep == ExecutionProvider::kDefault ? 1u : 2u);
    EXPECT_EQ(configured.back().device_id, 1u);
    EXPECT_EQ(configured.back().options.at("device_id"), "1");
    const auto result = EvaluateGenAICapacity(config, {16}, targets, "CUDAExecutionProvider", false, ep);
    EXPECT_EQ(result.state, CompatibilityState::kUnknown);
    EXPECT_FALSE(result.preferred_target.has_value());
    const auto selected = SelectKnownCapacityTarget(result);
    EXPECT_FALSE(selected.has_value());
    const auto route = ResolveGenAIProviderRoute(config, ep, selected);
    EXPECT_EQ(route.options.values, GetConfiguredTargetOptions(config).values);
    EXPECT_EQ(route.clear_providers, ep != ExecutionProvider::kDefault);
  }

  EXPECT_EQ(GetConfiguredTargetOptions(config).values.at("device_id"), "1");
}

TEST(GenAICapacityRoutingTest, FinalProviderRouteKeepsConfiguredOptionsOverDetectorDefaults) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1","enable_cuda_graph":"1"})");
  const ExecutionTarget target{"CUDAExecutionProvider", 1, "GPU", {24},
                               {{"device_id", "0"}, {"enable_cuda_graph", "1"}}};
  const auto route = ResolveGenAIProviderRoute(config, ExecutionProvider::kCUDA, target);
  EXPECT_EQ(route.provider, "cuda");
  EXPECT_EQ(route.options.values.at("device_id"), "1");
  EXPECT_EQ(route.options.values.at("enable_cuda_graph"), "0");
  EXPECT_EQ(GetConfiguredTargetOptions(config).values.at("enable_cuda_graph"), "1");
}

TEST(GenAICapacityRoutingTest, ConfiguredDmlDeviceUsesRoutingIdentityForKnownAndUnknownCapacity) {
  for (const auto capacity : {std::optional<uint64_t>{24}, std::optional<uint64_t>{8}, std::optional<uint64_t>{}}) {
    const auto config = ConfigWithTargetOptions("dml", R"({"device_id":"1"})");
    const std::array<ExecutionTarget, 2> targets{{
        {"DmlExecutionProvider", 0, "GPU", {32}, {{"device_id", "0"}}},
        {"DmlExecutionProvider", 1, "GPU", {capacity}, {{"device_id", "1"}}},
    }};
    const auto route = ResolveGenAIProviderRoute(config, ExecutionProvider::kDefault);
    EXPECT_TRUE(EPUtils::RequiredEpForConfigProvider(route.provider).empty());
    const auto configured = ConfiguredCapacityTargets(targets, &config, 16);
    ASSERT_EQ(configured.size(), 1u);
    EXPECT_EQ(configured.front().device_id, 1u);
    EXPECT_EQ(configured.front().options.at("device_id"), "1");
    const auto result = EvaluateGenAICapacity(config, {16}, targets, route.provider, false);
    EXPECT_EQ(result.state, !capacity ? CompatibilityState::kUnknown
                                     : *capacity >= 16 ? CompatibilityState::kFits
                                                       : CompatibilityState::kDoesNotFit);
    if (capacity && *capacity >= 16) {
      ASSERT_TRUE(result.preferred_target.has_value());
      EXPECT_EQ(result.preferred_target->device_id, 1u);
    } else {
      EXPECT_FALSE(result.preferred_target.has_value());
    }
  }
}