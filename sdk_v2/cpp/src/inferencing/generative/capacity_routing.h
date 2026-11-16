#pragma once

#include "catalog/capacity_compatibility.h"
#include "inferencing/generative/genai_config.h"

#include <string>

namespace fl {

inline CompatibilityResult EvaluateGenAICapacity(const GenAIConfig& config,
                                                 const ModelCapacityRequirements& requirements,
                                                 std::span<const ExecutionTarget> targets,
                                                 std::string_view required_provider, bool generic_gpu,
                                                 ExecutionProvider ep = ExecutionProvider::kDefault,
                                                 bool is_multimodal = false) {
  const auto configured_provider = config.DefaultProvider();
  const bool use_configured_route = ep == ExecutionProvider::kDefault;
  const bool allow_provider_selection = use_configured_route && generic_gpu &&
                                       !config.ProviderDeviceSelection(configured_provider).IsConstrained();
  const auto provider = use_configured_route
                            ? (configured_provider.empty() ? std::string(required_provider) : configured_provider)
                            : std::string(EPUtils::EPtoGenAI(ep));
  const auto candidates =
      ConfiguredCapacityTargets(targets, use_configured_route ? &config : nullptr, requirements.minimum_vram_bytes);
  return EvaluateProviderCapacity(ep != ExecutionProvider::kCPU, requirements, candidates, provider,
                                  allow_provider_selection, is_multimodal);
}

}  // namespace fl