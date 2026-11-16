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
                                                 ExecutionProvider ep = ExecutionProvider::kDefault) {
  const auto configured = GetConfiguredTargetOptions(config);
  if (configured.values.empty()) {
    return EvaluateProviderCapacity(true, requirements, targets, required_provider, generic_gpu);
  }

  const auto provider = ToLower(EPUtils::NormalizeRegistrationName(config.DefaultProvider()));
  if (!generic_gpu && provider != ToLower(EPUtils::NormalizeRegistrationName(std::string(required_provider)))) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
             "capacity routing cannot override a provider with configured target options");
  }

  const auto route = ResolveGenAIProviderRoute(config, ep);
  std::vector<ExecutionTarget> candidates;
  for (const auto& target : targets) {
    if (ToLower(EPUtils::NormalizeRegistrationName(target.provider)) != provider) {
      continue;
    }

    bool matches = true;
    for (const auto& [key, value] : route.options.values) {
      if (provider == "cudaexecutionprovider" && key == "enable_cuda_graph") {
        continue;
      }

      const auto option = target.options.find(key);
      if (option == target.options.end()) {
        return {CompatibilityState::kUnknown, CompatibilityReason::kUnknownCapacity, {}};
      }

      if (option->second != value) {
        matches = false;
      }
    }

    if (matches) {
      candidates.push_back(target);
    }
  }

  return EvaluateCapacity(true, requirements, candidates);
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