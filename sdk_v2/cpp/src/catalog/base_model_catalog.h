// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "catalog.h"
#include "logger.h"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <unordered_map>
#include <vector>

namespace fl {

class IEpDetector;

/// BaseModelCatalog: holds model collection, indices, and lookup logic.
/// Derived classes implement FetchModels() to provide models from their specific source.
/// The base class owns caching, indexing, and thread-safe refresh.
///
/// Model ownership: The catalog owns all Model instances via unique_ptr in models_.
/// These pointers are stable for the lifetime of the catalog — external code can hold
/// raw Model* pointers safely. Indices (id_index, alias_index, name_index) are rebuilt
/// on refresh but always point into the stable models_ storage. GetModelVersions uses
/// separate append-only storage (version_query_models_) — its results are query-only
/// and not integrated into the main indices, but all returned pointers remain valid
/// for the catalog's lifetime.
///
/// Maps to C# BaseModelCatalog<TModelInfo>.
class BaseModelCatalog : public ICatalog {
 public:
  BaseModelCatalog(std::string name, ILogger& logger);
  ~BaseModelCatalog() override;

  const std::string& GetName() const override { return name_; }
  CatalogType GetType() const override { return type_; }

  // ICatalog implementations — query/lookup layer
  /// Inventory includes aliases with no eligible default so their variants remain inspectable by ID.
  std::vector<Model*> ListModels() const override;
  /// Returns null when an alias has no variant with an available execution provider.
  Model* GetModel(const std::string& alias) const override;
  Model* GetModelVariant(const std::string& model_id) const override;
  Model* GetLatestVersion(const Model* model) const override;
  std::vector<Model*> GetCachedModels() const override;
  std::vector<Model*> GetLoadedModels() const override;
  std::vector<Model*> GetModelVersions(const std::string& model_alias,
                                       const std::string& variant_name,
                                       int max_versions = 0) override;
  void InvalidateCache() override;

 protected:
  BaseModelCatalog(std::string name, CatalogType type, ILogger& logger);

  /// Append a newly registered active model. Inactive tombstones are never revived.
  Model* AppendActiveModel(Model model);

  /// Read already-indexed immutable metadata without fetching or exposing a refresh-owned model handle.
  std::optional<ModelInfo> FindIndexedModelInfo(const std::string& model_id) const;

  /// Remove a model from catalog lookup while retaining its storage for pointer safety.
  bool RetireModel(const std::string& alias_or_model_id);

  /// Commit an unregister operation against the exact container whose lifecycle lock is held.
  bool CommitUnregister(Model* model, const std::string& alias_or_model_id);

  /// Derived classes implement this to fetch model variants from their source.
  /// Returns the full variant list. Base class handles caching and indexing.
  /// Maps to C# FetchModelInfoAsync.
  virtual std::vector<Model> FetchModels() const = 0;

  virtual std::optional<std::vector<Model>> FetchLookupModels() const { return std::nullopt; }

  /// Derived classes implement this to fetch all versions of a model from the
  /// underlying catalog source, bypassing the "latest only" filter.
  /// Returns the variants for the given alias. AddVariant inserts them in
  /// priority order automatically, matching the model list output ordering.
  /// Default implementation returns `{}` (no remote source — local-only catalogs).
  /// Maps to C# `BaseModelCatalog.GetModelVersionsAsync` -> derived overrides.
  virtual std::vector<Model> FetchModelVersions(
      const std::string& /*model_alias*/,
      const std::string& /*model_name*/,
      int /*max_versions*/) const {
    return {};
  }

  /// Derived classes implement this to look up specific model versions by ID
  /// from the underlying catalog source (e.g., older versions not in the
  /// latest catalog). Empty list if `model_ids` is empty.
  /// Default implementation returns `{}`.
  /// Maps to C# `BaseModelCatalog.FetchLocalModelsAsync`.
  virtual std::vector<Model> FetchModelsByIds(const std::vector<std::string>& /*model_ids*/) const {
    return {};
  }

  /// Authoritative catalogs reconcile removals and replacements from every fetched snapshot.
  virtual bool IsAuthoritativeSnapshot() const { return false; }

  virtual bool RefreshOnEveryAccess() const { return IsAuthoritativeSnapshot(); }

  /// Reconcile a retained ID absent from metadata against the cache inventory collected by FetchModels().
  /// Called under the catalog mutex; the default leaves source-specific cache state unchanged.
  virtual void RefreshRetainedVariantCache(Model&) const {}

  /// Each selection pass uses one provider snapshot; an empty predicate makes every variant eligible.
  using VariantEligibility = std::function<bool(const Model&)>;
  virtual VariantEligibility MakeVariantEligibility() const { return {}; }
  virtual VariantEligibility MakeVariantVisibility() const { return {}; }
  virtual std::pair<VariantEligibility, VariantEligibility> MakeVariantPredicates() const {
    return {MakeVariantEligibility(), MakeVariantVisibility()};
  }

  struct VariantPolicy {
    VariantPolicy(VariantEligibility eligibility, VariantEligibility visibility, VariantEligibility admission = {});

    VariantEligibility eligibility;
    VariantEligibility visibility;
    VariantEligibility admission;
    std::shared_ptr<const IEpDetector> devices;
    uint64_t generation = 0;
  };

  virtual VariantPolicy MakeVariantPolicy() const { return {MakeVariantEligibility(), MakeVariantVisibility(), {}}; }

  virtual std::vector<Model> FetchModels(const VariantPolicy&) const { return FetchModels(); }
  virtual std::vector<Model> FetchModelsByIds(const std::vector<std::string>& ids, const VariantPolicy&) const {
    return FetchModelsByIds(ids);
  }
  virtual std::vector<Model> FetchModelVersions(const std::string& alias, const std::string& name, int max_versions,
                                               const VariantPolicy&) const {
    return FetchModelVersions(alias, name, max_versions);
  }

  virtual bool ShouldRethrowFetchErrors() const { return false; }

 private:
  /// Lookup indices into the stable models_ storage.
  /// Rebuilt on refresh. Does not own any Model instances.
  struct ModelIndex {
    std::unordered_map<std::string, Model*> id_index;     // model_id -> Model* (specific variant)
    std::unordered_map<std::string, Model*> alias_index;  // alias -> Model* (grouped container)
    std::unordered_map<std::string, Model*> name_index;   // name -> latest version Model*
  };

  struct StoredModel {
    std::unique_ptr<Model> model;
    bool active = true;
  };

  /// Stable append-only storage. Inactive models are tombstones retained for pointer safety.
  mutable std::vector<StoredModel> models_;

  /// Atomically replaced after each index rebuild so readers always observe a complete snapshot.
  /// The free functions avoid atomic<shared_ptr> availability and alignment differences across standard libraries.
  mutable std::shared_ptr<const ModelIndex> index_;

  /// Atomically grab the current index snapshot. Callers hold the returned shared_ptr
  /// for the duration of their lookup, keeping the index alive if a refresh swaps it out.
  std::shared_ptr<const ModelIndex> GetIndex() const;

  mutable bool populated_ = false;
  mutable bool lookup_only_ = false;
  mutable std::mutex mutex_;
  mutable std::optional<VariantPolicy> published_policy_;
  mutable uint64_t policy_generation_ = 0;
  mutable std::chrono::steady_clock::time_point next_refresh_at_{};

  static constexpr std::chrono::hours kCacheDuration{4};

  std::optional<VariantPolicy> EnsurePopulatedLocked(bool allow_refresh, const VariantPolicy* policy = nullptr) const;
  void RefreshVariantPolicyLocked(VariantPolicy& policy) const;
  std::vector<Model*> ListModelsLocked(VariantPolicy& policy, bool refreshed) const;

  /// Populate or refresh the catalog (under lock). Groups variants, builds indices.
  void PopulateModels(std::vector<Model> variants, const VariantPolicy& policy) const;

  struct VariantEligibilitySnapshot;

  void SelectDefaultVariant(Model& model, const VariantEligibility& is_eligible,
                            const VariantEligibility& is_visible,
                            bool preserve_explicit_selection = false) const;

  /// Merge new variants into the catalog's stable storage. For an
  /// existing alias container, appends any variants whose model_id isn't already
  /// present. For new aliases, creates a new container. Rebuilds the lookup
  /// index when the model set actually changed.
  void IntegrateVariants(std::vector<Model> variants, VariantPolicy policy) const;

  /// Build lookup indices from the current models_ collection.
  /// Builds a complete new ModelIndex locally, then atomically swaps it into index_.
  void RebuildIndex() const;

 protected:
  /// Thread-safe access: ensures catalog is populated, refreshes if allowed and stale.
  std::optional<VariantPolicy> EnsurePopulated(bool allow_refresh = false) const;
  VariantPolicy CaptureVariantPolicy(bool allow_refresh = false) const;
  /// Validate and publish under the catalog mutex; callbacks may take derived locks, never the reverse.
  void PublishVariantPolicy(VariantPolicy& policy,
                            const std::function<void(const VariantPolicy&)>& publish) const;
  std::vector<Model*> ListModels(VariantPolicy& policy) const;

 private:
  /// Append-only storage for GetModelVersions query results. Each call appends a new
  /// container, so all previously returned Model* pointers remain valid for the catalog's
  /// lifetime. These models are intentionally not integrated into the main lookup indices.
  /// Each entry is a container Model (created via MakeContainer) whose variants are the
  /// individual version results — mirroring the structure used by the main models_ list.
  mutable std::vector<std::unique_ptr<Model>> version_query_models_;

  std::string name_;
  CatalogType type_;
  ILogger& logger_;
};

}  // namespace fl
