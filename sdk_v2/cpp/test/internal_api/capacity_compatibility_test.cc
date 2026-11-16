#include "catalog/capacity_compatibility.h"
#include "inferencing/generative/capacity_routing.h"

#include <gtest/gtest.h>

#include <array>

using namespace fl;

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
  EXPECT_EQ(GetConfiguredTargetOptions(config).values.at("device_id"), "1");
}

TEST(GenAICapacityRoutingTest, KnownFitRespectsConfiguredDeviceInsteadOfFirstFit) {
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":1})");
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
  const auto config = ConfigWithTargetOptions("webgpu", R"({"device_id":"1","hardware_filter":"opaque"})");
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
  EXPECT_THROW(EvaluateGenAICapacity(config, {16}, targets, "cuda", false), fl::Exception);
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

TEST(GenAICapacityRoutingTest, CudaTuningDoesNotHideConfiguredKnownFitFromGate) {
  const auto config = ConfigWithTargetOptions("cuda", R"({"device_id":"1","enable_cuda_graph":"0"})");
  const std::array<ExecutionTarget, 2> targets{{
      {"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
      {"CUDAExecutionProvider", 1, "GPU", {24}, {{"device_id", "1"}}},
  }};
  for (const auto ep : {ExecutionProvider::kDefault, ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    const auto result = EvaluateGenAICapacity(config, {16}, targets, "CUDAExecutionProvider", false, ep);
    EXPECT_EQ(result.state, CompatibilityState::kFits);
    const auto selected = SelectKnownCapacityTarget(result);
    ASSERT_TRUE(selected.has_value());
    EXPECT_EQ(selected->device_id, 1u);
    EXPECT_THROW(ValidateGenAICapacityTarget(*selected, false), fl::Exception);
    const auto route = ResolveGenAIProviderRoute(config, ep, selected);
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
    const auto result = EvaluateGenAICapacity(config, {16}, targets, "CUDAExecutionProvider", false, ep);
    EXPECT_EQ(result.state, CompatibilityState::kUnknown);
    ASSERT_EQ(result.eligible_targets.size(), 1u);
    EXPECT_EQ(result.eligible_targets.front().device_id, 1u);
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
    const auto result = EvaluateGenAICapacity(config, {16}, targets, route.provider, false);
    EXPECT_EQ(result.state, !capacity ? CompatibilityState::kUnknown
                                     : *capacity >= 16 ? CompatibilityState::kFits
                                                       : CompatibilityState::kDoesNotFit);
    if (result.state != CompatibilityState::kDoesNotFit) {
      ASSERT_EQ(result.eligible_targets.size(), 1u);
      EXPECT_EQ(result.eligible_targets.front().device_id, 1u);
    }
  }
}