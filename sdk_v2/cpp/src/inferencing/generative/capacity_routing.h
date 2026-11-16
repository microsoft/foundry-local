#pragma once

#include "catalog/capacity_compatibility.h"
#include "exception.h"
#include "inferencing/generative/genai_config.h"

#include <nlohmann/json.hpp>

#include <map>
#include <string>

namespace fl {

struct ConfiguredTargetOptions {
  std::map<std::string, std::string> values;
};

inline void to_json(nlohmann::json& json, const ConfiguredTargetOptions& options) {
  json = options.values;
}

inline void from_json(const nlohmann::json& json, ConfiguredTargetOptions& options) {
  if (!json.is_object()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "configured provider options must be an object");
  }

  options.values.clear();
  for (const auto& [key, value] : json.items()) {
    if (!value.is_primitive() || value.is_null()) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "configured provider options must contain scalar values");
    }

    options.values.emplace(key, value.is_string() ? value.get<std::string>() : value.dump());
  }
}

inline ConfiguredTargetOptions GetConfiguredTargetOptions(const GenAIConfig& config) {
  ConfiguredTargetOptions options;
  if (!config.model || !config.model->decoder || !config.model->decoder->session_options) {
    return options;
  }

  const auto provider = ToLower(EPUtils::NormalizeRegistrationName(config.DefaultProvider()));
  try {
    for (const auto& entry : config.model->decoder->session_options->provider_options) {
      for (const auto& [name, serialized] : entry) {
        if (ToLower(EPUtils::NormalizeRegistrationName(name)) == provider) {
          const auto configured = nlohmann::json::parse(serialized).get<ConfiguredTargetOptions>();
          options.values.insert(configured.values.begin(), configured.values.end());
        }
      }
    }
  } catch (const nlohmann::json::exception&) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "invalid configured provider options for capacity routing");
  }

  return options;
}

struct GenAIProviderRoute {
  std::string provider;
  bool clear_providers;
  ConfiguredTargetOptions options;
};

inline GenAIProviderRoute ResolveGenAIProviderRoute(const GenAIConfig& config, ExecutionProvider ep,
                                                   const std::optional<ExecutionTarget>& target = std::nullopt) {
  GenAIProviderRoute route{ep == ExecutionProvider::kDefault ? config.DefaultProvider()
                                                          : std::string(EPUtils::EPtoGenAI(ep)),
                          ep != ExecutionProvider::kDefault, {}};
  if (ToLower(EPUtils::NormalizeRegistrationName(route.provider)) ==
      ToLower(EPUtils::NormalizeRegistrationName(config.DefaultProvider()))) {
    route.options = GetConfiguredTargetOptions(config);
  }

  if (target) {
    route.options.values.insert(target->options.begin(), target->options.end());
  }

  if (ep == ExecutionProvider::kCUDA) {
    route.options.values["enable_cuda_graph"] = "0";
  }

  return route;
}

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

inline void ValidateGenAICapacityTarget(const ExecutionTarget& target, bool is_multimodal) {
  if (is_multimodal) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
             "capacity-enabled multimodal routing is not supported by GenAI 0.19: "
             "independent component sessions cannot be routed together");
  }

  if (ToLower(EPUtils::NormalizeRegistrationName(target.provider)) == "cudaexecutionprovider") {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
             "capacity-enabled CUDA routing is not supported by GenAI 0.19: "
             "the CUDA stream device is process-wide");
  }
}

}  // namespace fl