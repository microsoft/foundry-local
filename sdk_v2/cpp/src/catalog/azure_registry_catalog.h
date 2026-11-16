// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "catalog/remote_model_catalog.h"
#include "catalog/azure_ml_registry_client.h"
#include "configuration.h"
#include "download/download_manager.h"

#include <span>
#include <unordered_map>

namespace fl {

class ModelLoadManager;

class AzureRegistryCatalog final : public RemoteModelCatalog {
 public:
  static constexpr const char* kRegistryProperty = "azure_registry.name";
  static KeyValuePairs NormalizeOptions(const KeyValuePairs& options);

  AzureRegistryCatalog(std::string registry, const Configuration& config, const IEpDetector& ep_detector,
                       ModelLoadManager& load_manager, ILogger& logger, ITelemetry& telemetry,
                       std::unique_ptr<AzureMlRegistryClient> client = nullptr,
                       std::string credential = "", bool cache_only = false);

  std::vector<Model*> ListModels() const override;
  Model* GetModel(const std::string& alias) const override;
  Model* GetModelVariant(const std::string& model_id) const override;
  Model* GetLatestVersion(const Model* model) const override;
  std::vector<Model*> GetCachedModels() const override;
  std::vector<Model*> GetLoadedModels() const override;

 protected:
  std::vector<ModelInfo> FetchModelInfos(const VariantPolicy& policy) const override;
  std::optional<std::vector<ModelInfo>> FetchLookupModelInfos(const VariantPolicy& policy) const override;
  std::vector<ModelInfo> FetchModelVersionInfos(const std::string& alias, const std::string& name,
                                               int max_versions, const VariantPolicy& policy) const override;
  std::vector<ModelInfo> FetchModelInfosByIds(const std::vector<std::string>& ids,
                                            const VariantPolicy& policy) const override;
  bool IsAuthoritativeSnapshot() const override { return true; }
  bool RefreshOnEveryAccess() const override { return false; }
  bool ShouldRethrowFetchErrors() const override { return true; }
  std::string GetModelPath(const ModelInfo& info, Query query) const override;
  bool RequiresCompletedCache() const override { return cache_only_; }
  void RefreshRetainedVariantCache(Model& model) const override;

 private:
  friend class AzureRegistryCatalogTestAccess;

  std::optional<ModelInfo> Adapt(const nlohmann::json& model) const;
  std::vector<ModelInfo> AdaptModels(const std::vector<nlohmann::json>& models) const;
  std::vector<Model*> RetainedVariants() const;
  std::vector<Model> CachedVariants(const std::string& alias, const VariantPolicy& policy) const;
  Model* GetModel(const std::string& alias, VariantPolicy policy) const;
  void PublishAliasPolicy(VariantPolicy& policy,
                          const std::function<void(const VariantPolicy&)>& publish) const;
  void RefreshCachedAlias(Model& model, VariantPolicy policy) const;
  void ReconcileCachedAlias(Model& model, const VariantPolicy& policy) const;
  void RememberLiveCapacityRequirements(std::span<const ModelInfo> infos) const;
  void ApplyLiveCapacityRequirement(ModelInfo& info) const;
  AzureMlRegistryClient& Client() const;

  std::string registry_;
  std::string cache_dir_;
  bool cache_only_;
  std::string credential_mode_;
  ILogger& logger_;
  ModelLoadManager& load_manager_;
  mutable std::mutex snapshot_mutex_;
  mutable std::unordered_map<std::string, std::optional<int64_t>> live_capacity_requirements_;
  mutable std::mutex client_mutex_;
  mutable std::unique_ptr<AzureMlRegistryClient> client_;
  std::unique_ptr<DownloadManager> downloader_;
  mutable std::mutex exact_models_mutex_;
  // Exact handles remain usable independently of latest-only listing reconciliation.
  mutable std::map<std::string, std::unique_ptr<Model>> exact_models_;
  mutable std::mutex alias_models_mutex_;
  // Cache-first alias containers remain independently owned from latest-only listings.
  mutable std::map<std::string, std::unique_ptr<Model>> alias_models_;
};

}  // namespace fl
