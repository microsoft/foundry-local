// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "catalog/remote_model_catalog.h"

#include "catalog/azure_catalog_client.h"
#include "catalog/capacity_compatibility.h"
#include "inferencing/execution_provider.h"
#include "inferencing/generative/genai_config.h"
#include "version.h"

#include <algorithm>
#include <filesystem>
#include <fmt/format.h>
#include <unordered_map>
#include <unordered_set>

namespace fl {
namespace {

const char* HostOS() {
#if defined(_WIN32)
  return "windows";
#elif defined(__APPLE__)
  return "macos";
#elif defined(__ANDROID__)
  return "android";
#else
  return "linux";
#endif
}

const char* HostArchitecture() {
#if defined(_M_ARM64) || defined(__aarch64__)
  return "arm64";
#elif defined(_M_X64) || defined(__x86_64__)
  return "x64";
#else
  return "unsupported";
#endif
}

}  // namespace

struct RemoteModelCatalog::CompatibilitySnapshot final : IEpDetector {
  CompatibilitySnapshot(std::vector<ExecutionTarget> execution_targets,
                        std::optional<std::map<std::string, std::vector<std::string>>> device_types,
                        bool unknown_host)
      : targets(std::move(execution_targets)), devices(device_types.value_or(DeviceTypes(targets))),
        providers(Providers(targets)), unknown_host(unknown_host) {}

  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override { return devices; }
  std::vector<ExecutionTarget> GetExecutionTargets() const override { return targets; }

  static std::map<std::string, std::vector<std::string>> DeviceTypes(const std::vector<ExecutionTarget>& targets) {
    std::map<std::string, std::vector<std::string>> devices;
    for (const auto& target : targets) {
      auto& providers = devices[target.device_type];
      if (std::find(providers.begin(), providers.end(), target.provider) == providers.end()) {
        providers.push_back(target.provider);
      }
    }

    // Match local EpDetector discovery: ORT may omit its built-in CPU provider from execution targets.
    devices.try_emplace("CPU", std::vector<std::string>{"CPUExecutionProvider"});
    return devices;
  }

  static std::unordered_set<std::string> Providers(const std::vector<ExecutionTarget>& targets) {
    std::unordered_set<std::string> providers;
    for (const auto& target : targets) {
      providers.insert(ToLower(EPUtils::NormalizeRegistrationName(target.provider)));
    }

    return providers;
  }

  const std::vector<ExecutionTarget> targets;
  const std::map<std::string, std::vector<std::string>> devices;
  const std::unordered_set<std::string> providers;
  const bool unknown_host;
  mutable std::mutex mutex;
  mutable std::unordered_map<std::string, std::optional<GenAIConfig>> configured_models;
};

class RemoteModelCatalog::Devices final {
 public:
  explicit Devices(const IEpDetector& local) : local_(local) {}

  std::shared_ptr<const CompatibilitySnapshot> Capture(bool include_device_types) const {
    std::lock_guard lock(mutex_);
    auto targets = ExecutionTargetsLocked();
    auto devices = hosted_;
    if (!devices && include_device_types) {
      devices = local_.GetAvailableDevicesToEPs();
    }

    const bool unknown_host = hosted_ && hosted_->empty() && execution_targets_.empty();
    return std::make_shared<const CompatibilitySnapshot>(std::move(targets), std::move(devices), unknown_host);
  }

  bool Set(std::map<std::string, std::vector<std::string>> devices,
           std::vector<ExecutionTarget> execution_targets) {
    std::lock_guard lock(mutex_);
    if (hosted_ && *hosted_ == devices && execution_targets_ == execution_targets) {
      return false;
    }

    hosted_ = std::move(devices);
    execution_targets_ = std::move(execution_targets);
    return true;
  }

 private:
  std::vector<ExecutionTarget> ExecutionTargetsLocked() const {
    if (!hosted_) {
      return local_.GetExecutionTargets();
    }

    auto targets = execution_targets_;
    for (const auto& [type, providers] : *hosted_) {
      for (const auto& provider : providers) {
        if (std::none_of(targets.begin(), targets.end(), [&](const auto& target) {
              return ToLower(EPUtils::NormalizeRegistrationName(target.provider)) ==
                     ToLower(EPUtils::NormalizeRegistrationName(provider));
            })) {
          targets.push_back({provider, 0, type, {}});
        }
      }
    }

    return targets;
  }

  const IEpDetector& local_;
  mutable std::mutex mutex_;
  std::optional<std::map<std::string, std::vector<std::string>>> hosted_;
  std::vector<ExecutionTarget> execution_targets_;
};

RemoteModelCatalog::RemoteModelCatalog(std::string name, CatalogType type, ModelFactory factory,
                                       const IEpDetector& ep_detector, ILogger& logger)
    : BaseModelCatalog(std::move(name), type, logger),
      devices_(std::make_unique<Devices>(ep_detector)), factory_(std::move(factory)), logger_(logger) {}

RemoteModelCatalog::~RemoteModelCatalog() = default;

void RemoteModelCatalog::SetRuntimeDevices(std::map<std::string, std::vector<std::string>> devices,
                                          std::vector<ExecutionTarget> execution_targets) {
  if (devices_->Set(std::move(devices), std::move(execution_targets))) {
    InvalidateCache();
  }
}

bool RemoteModelCatalog::IsModelCompatible(const ModelInfo& info) const {
  const auto* minimum = info.GetPropertyStr(FOUNDRY_LOCAL_MODEL_PROP_MIN_FL_VERSION_STR);
  if (minimum && !minimum->empty() && !IsFoundryLocalVersionCompatible(FOUNDRY_LOCAL_VERSION, *minimum)) return false;
  const auto* os = info.GetPropertyStr("os");
  const auto* architecture = info.GetPropertyStr("architecture");
  return (!os || *os == HostOS()) && (!architecture || *architecture == HostArchitecture());
}

std::vector<Model> RemoteModelCatalog::CreateModels(const std::vector<ModelInfo>& infos, Query query,
                                                   const VariantPolicy& policy) const {
  std::vector<Model> models;
  models.reserve(infos.size());
  const bool needs_eligibility = GetType() == CatalogType::kAzureRegistry &&
                                (query == Query::Listing || query == Query::History);
  const auto* eligible = needs_eligibility
      ? (query == Query::Listing ? &policy.admission : &policy.eligibility) : nullptr;
  const auto* visible = query == Query::History ? &policy.visibility : nullptr;
  for (const auto& info : infos) {
    if (!IsModelCompatible(info)) continue;

    auto path = GetModelPath(info, query);
    if (RequiresCompletedCache() && path.empty()) continue;
    auto model = factory_(info, std::move(path));
    if (eligible && *eligible && !(*eligible)(model)) continue;
    if (visible && *visible && !(*visible)(model)) continue;
    models.push_back(std::move(model));
  }
  return models;
}

std::vector<Model> RemoteModelCatalog::FetchModels(const VariantPolicy& policy) const {
  auto models = CreateModels(FetchModelInfos(policy), Query::Listing, policy);
  if (GetType() == CatalogType::kAzureRegistry) {
    std::map<std::string, int> latest;
    for (const auto& model : models) latest[model.Info().name] = std::max(latest[model.Info().name], model.Info().version);
    std::erase_if(models, [&](const Model& model) { return model.Info().version < latest.at(model.Info().name); });
  }
  return models;
}

std::optional<std::vector<Model>> RemoteModelCatalog::FetchLookupModels(const VariantPolicy& policy) const {
  const auto infos = FetchLookupModelInfos(policy);
  return infos ? std::optional(CreateModels(*infos, Query::Lookup, policy)) : std::nullopt;
}

std::vector<Model> RemoteModelCatalog::FetchModelsByIds(const std::vector<std::string>& ids,
                                                       const VariantPolicy& policy) const {
  return CreateModels(FetchModelInfosByIds(ids, policy), Query::Exact, policy);
}

std::vector<Model> RemoteModelCatalog::FetchModelVersions(const std::string& alias, const std::string& name,
                                                         int max_versions, const VariantPolicy& policy) const {
  auto models = CreateModels(FetchModelVersionInfos(alias, name, max_versions, policy), Query::History, policy);
  if (GetType() == CatalogType::kAzureRegistry) {
    std::sort(models.begin(), models.end(), Model::CompareBestFirst);
    std::map<std::string, int> counts;
    if (max_versions > 0) {
      std::erase_if(models, [&](const Model& model) { return ++counts[model.Info().name] > max_versions; });
    }
  }
  return models;
}

BaseModelCatalog::VariantPolicy RemoteModelCatalog::MakeVariantPolicy() const {
  const auto snapshot = devices_->Capture(GetType() == CatalogType::kAzureRegistry);
  VariantPolicy policy{MakeCompatibilityPredicate(snapshot, false), MakeCompatibilityPredicate(snapshot, true),
                       MakeCompatibilityPredicate(snapshot, false, false)};
  policy.devices = snapshot;
  return policy;
}

GenAIConfig RemoteModelCatalog::ReadConfiguredModel(const std::string& path) const {
  return GenAIConfig::LoadFromFile((std::filesystem::path(path) / "genai_config.json").string());
}

BaseModelCatalog::VariantEligibility RemoteModelCatalog::MakeCompatibilityPredicate(
    std::shared_ptr<const CompatibilitySnapshot> snapshot, bool capacity_only, bool check_capacity) const {
  return [this, snapshot = std::move(snapshot), capacity_only, check_capacity](const Model& variant) {
    const auto& info = variant.Info();
    if (!capacity_only && !IsModelCompatible(info)) {
      return false;
    }

    if (snapshot->unknown_host) {
      return true;
    }

    ModelCapacityRequirements requirements{variant.MinimumVramBytes()};

    if (capacity_only && (info.device_type != DeviceType::kGPU || !requirements.minimum_vram_bytes)) {
      return true;
    }

    const bool generic_gpu = info.model_id.find("generic-gpu") != std::string::npos;
    bool is_multimodal = HasNonTextModalities(info);
    auto provider = info.execution_provider;
    const GenAIConfig* configured_model = nullptr;
    if (info.device_type == DeviceType::kGPU || provider.empty()) {
      const auto path = variant.LocalPathSnapshot();
      if (!path.empty()) {
        std::lock_guard lock(snapshot->mutex);
        auto [entry, inserted] = snapshot->configured_models.try_emplace(path);
        if (inserted) {
          try {
            entry->second = ReadConfiguredModel(path);
          } catch (const std::exception& ex) {
            logger_.Log(LogLevel::Warning, fmt::format("Cannot determine execution provider for model '{}': {}",
                                                      info.model_id, ex.what()));
          }
        }

        if (entry->second) {
          configured_model = &*entry->second;
          is_multimodal = is_multimodal || (configured_model->model && configured_model->model->IsMultiModal());
          const auto configured_provider = configured_model->DefaultProvider();
          if (provider.empty() || !configured_provider.empty()) {
            provider = configured_provider;
          }
        } else if (provider.empty() && !generic_gpu) {
          return capacity_only;
        }
      }
    }

    if (provider.empty()) {
      provider = EPUtils::RequiredEpForModelId(info.model_id);
    }

    provider = ToLower(EPUtils::NormalizeRegistrationName(provider));

    bool promoted = false;
    if (generic_gpu) {
      if (!is_multimodal && snapshot->providers.contains("cudaexecutionprovider")) {
        provider = "cudaexecutionprovider";
        promoted = true;
      } else if (snapshot->providers.contains("webgpuexecutionprovider")) {
        provider = "webgpuexecutionprovider";
        promoted = true;
      }
    }

    const auto meets_capacity = [&] {
      return !check_capacity ||
             EvaluateProviderCapacity(info.device_type == DeviceType::kGPU, requirements,
                                      ConfiguredCapacityTargets(snapshot->targets,
                                                                promoted ? nullptr : configured_model,
                                                                requirements.minimum_vram_bytes),
                                      provider, false, is_multimodal)
                     .state != CompatibilityState::kDoesNotFit;
    };

    if (!capacity_only && GetType() == CatalogType::kAzureRegistry) {
      const auto device = snapshot->devices.find(DeviceTypeToString(info.device_type));
      if (device == snapshot->devices.end()) {
        return false;
      }

      return std::any_of(device->second.begin(), device->second.end(), [&](const std::string& ep) {
               const auto available = ToLower(EPUtils::NormalizeRegistrationName(ep));
               return available == provider;
             }) && meets_capacity();
    }

    return (capacity_only || provider.empty() || provider == "cpuexecutionprovider" ||
            snapshot->providers.contains(provider)) &&
           meets_capacity();
  };
}

}  // namespace fl
