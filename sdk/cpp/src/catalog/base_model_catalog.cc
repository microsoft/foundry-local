// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "catalog/base_model_catalog.h"

#include <foundry_local/foundry_local_c.h>

#include "exception.h"

#include <algorithm>
#include <atomic>
#include <fmt/format.h>
#include <map>
#include <unordered_map>
#include <unordered_set>

namespace fl {

// Retained alias handles share predicates whose lazy config caches may be mutated during concurrent selection.
struct BaseModelCatalog::VariantEligibilitySnapshot {
  explicit VariantEligibilitySnapshot(VariantEligibility predicate) : predicate(std::move(predicate)) {}

  bool IsEligible(const Model& variant) const {
    std::lock_guard<std::mutex> lock(mutex);
    return !predicate || predicate(variant);
  }

  VariantEligibility predicate;
  mutable std::mutex mutex;
};

BaseModelCatalog::VariantPolicy::VariantPolicy(VariantEligibility eligibility, VariantEligibility visibility,
                                             VariantEligibility admission)
    : eligibility([snapshot = std::make_shared<const VariantEligibilitySnapshot>(std::move(eligibility))](
                      const Model& variant) { return snapshot->IsEligible(variant); }),
      visibility(std::move(visibility)), admission(std::move(admission)) {}

BaseModelCatalog::BaseModelCatalog(std::string name, ILogger& logger)
    : BaseModelCatalog(std::move(name), CatalogType::kPublic, logger) {}
BaseModelCatalog::BaseModelCatalog(std::string name, CatalogType type, ILogger& logger)
    : name_(std::move(name)), type_(type), logger_(logger) {}
BaseModelCatalog::~BaseModelCatalog() = default;

void BaseModelCatalog::SelectDefaultVariant(Model& model,
                                          const VariantEligibility& is_eligible,
                                          const VariantEligibility& is_visible,
                                          bool preserve_explicit_selection) const {
  model.UpdateVariantVisibility(is_visible);
  if (type_ != CatalogType::kLocal) {
    model.SetDefaultVariantRefresh([this] { EnsurePopulated(); });
  }

  const bool selected_default = model.SelectDefaultVariant(
      [this, is_eligible](const Model& variant) {
        if (!is_eligible || is_eligible(variant)) {
          return true;
        }

        logger_.Log(LogLevel::Information,
                    fmt::format("Catalog '{}': skipping variant '{}' for default selection because "
                                "execution provider '{}' is unavailable or device capacity is incompatible.",
                                name_, variant.Id(), variant.Info().execution_provider));
        return false;
      },
      preserve_explicit_selection);

  if (!selected_default) {
    logger_.Log(LogLevel::Debug,
                fmt::format("Catalog '{}': preserving explicit or loaded variant '{}' for alias '{}'.",
                            name_, model.Id(), model.Alias()));
  } else if (model.HasEligibleDefaultVariant()) {
    logger_.Log(LogLevel::Information,
                fmt::format("Catalog '{}': selected default variant '{}' for alias '{}'.",
                            name_, model.Id(), model.Alias()));
  } else {
    logger_.Log(LogLevel::Information,
                fmt::format("Catalog '{}': no variant for alias '{}' has an available execution provider; "
                            "variants remain visible for inspection and explicit selection.",
                            name_, model.Alias()));
  }
}

void BaseModelCatalog::PopulateModels(std::vector<Model> variants, const VariantPolicy& policy) const {
  const auto& is_eligible = policy.eligibility;
  const auto& is_visible = policy.visibility;

  // Group variants by alias into Model containers.
  // Matches C# Catalog.UpdateModels() pattern:
  //   foreach (modelInfo) { find or create Model by alias, add variant }
  std::map<std::string, Model> alias_to_model;

  for (auto& v : variants) {
    const auto& info = v.Info();
    if (info.model_id.empty() || info.alias.empty() || info.name.empty()) {
      logger_.Log(LogLevel::Debug,
                  fmt::format("Skipping model with missing required fields: id='{}', name='{}', alias='{}'.",
                              info.model_id, info.name, info.alias));
      continue;  // skip invalid entries
    }

    std::string alias = info.alias;  // copy before potential move of v
    auto it = alias_to_model.find(alias);
    if (it != alias_to_model.end()) {
      it->second.AddVariant(std::move(v));
    } else {
      alias_to_model.emplace(std::move(alias), Model::MakeContainer(std::move(v)));
    }
  }

  // On refresh: merge new models into stable storage. Existing models keep their addresses.
  if (populated_) {
    std::unordered_map<std::string, Model*> existing_aliases;
    for (auto& stored : models_) {
      if (stored.active) {
        existing_aliases[stored.model->Alias()] = stored.model.get();
      }
    }

    if (IsAuthoritativeSnapshot()) {
      for (auto& stored : models_) {
        if (!stored.active) {
          continue;
        }

        const auto incoming = alias_to_model.find(stored.model->Alias());
        if (incoming == alias_to_model.end()) {
          if (!stored.model->TryDeactivateForRefresh()) {
            continue;
          }
          stored.active = false;
          existing_aliases.erase(stored.model->Alias());
          continue;
        }

        if (!stored.model->TryReconcileVariants(incoming->second)) {
          alias_to_model.erase(incoming);
          continue;
        }
        alias_to_model.erase(incoming);
      }
    } else {
      for (auto& [alias, incoming] : alias_to_model) {
        const auto existing = existing_aliases.find(alias);
        if (existing == existing_aliases.end()) {
          continue;
        }

        std::unordered_map<std::string, Model*> existing_variants;
        for (auto* variant : existing->second->Variants(/*include_hidden=*/true)) {
          existing_variants.emplace(variant->Id(), variant);
        }

        for (auto* variant : incoming.Variants(/*include_hidden=*/true)) {
          const auto known = existing_variants.find(variant->Id());
          if (known == existing_variants.end()) {
            existing->second->AddVariant(std::move(*variant));
          } else {
            known->second->UpdateCapacityRequirement(variant->CapacityInfoSnapshot());
            known->second->UpdateCachedState(variant->LocalPathSnapshot());
            existing_variants.erase(known);
          }
        }

        for (const auto& [id, variant] : existing_variants) {
          RefreshRetainedVariantCache(*variant);
        }
      }

      for (const auto& [alias, existing] : existing_aliases) {
        if (!alias_to_model.contains(alias)) {
          for (auto* variant : existing->Variants(/*include_hidden=*/true)) {
            RefreshRetainedVariantCache(*variant);
          }
        }
      }
    }

    for (auto& stored : models_) {
      if (stored.active) {
        SelectDefaultVariant(*stored.model, is_eligible, is_visible, /*preserve_explicit_selection=*/true);
      }
    }

    size_t new_count = 0;
    for (auto& [alias, model] : alias_to_model) {
      if (!existing_aliases.contains(alias)) {
        SelectDefaultVariant(model, is_eligible, is_visible);
        models_.push_back({std::make_unique<Model>(std::move(model)), true});
        ++new_count;
      }
    }

    if (new_count > 0) {
      logger_.Log(LogLevel::Information,
                  fmt::format("Catalog '{}' refresh: {} new model(s) added, {} total.",
                              name_, new_count, models_.size()));
    } else {
      logger_.Log(LogLevel::Debug,
                  fmt::format("Catalog '{}' refresh: no new models. {} total.",
                              name_, models_.size()));
    }
  } else {
    // Initial population: move all models into stable storage.
    models_.reserve(alias_to_model.size());
    for (auto& [alias, model] : alias_to_model) {
      SelectDefaultVariant(model, is_eligible, is_visible);
      models_.push_back({std::make_unique<Model>(std::move(model)), true});
    }

    logger_.Log(LogLevel::Debug,
                fmt::format("Catalog '{}' populated with {} model(s).", name_, models_.size()));
  }

  RebuildIndex();
  populated_ = true;
}

void BaseModelCatalog::IntegrateVariants(std::vector<Model> variants, VariantPolicy policy) const {
  std::lock_guard<std::mutex> lock(mutex_);

  if (variants.empty()) {
    return;
  }

  RefreshVariantPolicyLocked(policy);
  const auto& is_eligible = policy.eligibility;
  const auto& is_visible = policy.visibility;

  // Build a lookup of existing aliases -> containers so we can merge new
  // variants in O(1) per incoming variant.
  std::unordered_map<std::string, Model*> alias_to_existing;
  for (auto& stored : models_) {
    if (stored.active) {
      alias_to_existing[stored.model->Alias()] = stored.model.get();
    }
  }

  // Track existing model_ids in a single set so the dedup check is O(1) and
  // doesn't require walking each container's variants per incoming variant.
  std::unordered_set<std::string> existing_ids;
  for (auto& stored : models_) {
    if (!stored.active) {
      continue;
    }
    for (auto* v : stored.model->Variants(/*include_hidden=*/true)) {
      existing_ids.insert(v->Info().model_id);
    }
  }

  size_t added_variants = 0;
  size_t added_aliases = 0;

  // Collect-by-alias the variants that are actually new (not already known).
  std::map<std::string, std::vector<Model>> new_by_alias;
  for (auto& v : variants) {
    const auto& info = v.Info();
    if (info.model_id.empty() || info.alias.empty() || info.name.empty()) {
      logger_.Log(LogLevel::Debug,
                  fmt::format("IntegrateVariants: skipping model with missing required fields: "
                              "id='{}', name='{}', alias='{}'.",
                              info.model_id, info.name, info.alias));
      continue;
    }

    if (existing_ids.count(info.model_id) > 0) {
      continue;
    }

    existing_ids.insert(info.model_id);
    new_by_alias[info.alias].push_back(std::move(v));
  }

  for (auto& [alias, alias_variants] : new_by_alias) {
    auto it = alias_to_existing.find(alias);
    if (it != alias_to_existing.end()) {
      for (auto& v : alias_variants) {
        it->second->AddVariant(std::move(v));
        ++added_variants;
      }

      SelectDefaultVariant(*it->second, is_eligible, is_visible, /*preserve_explicit_selection=*/true);
    } else {
      // New alias: build a container and choose default after all variants are added.
      auto first = std::move(alias_variants.front());
      auto container = Model::MakeContainer(std::move(first));
      for (size_t i = 1; i < alias_variants.size(); ++i) {
        container.AddVariant(std::move(alias_variants[i]));
      }

      SelectDefaultVariant(container, is_eligible, is_visible);

      models_.push_back({std::make_unique<Model>(std::move(container)), true});
      ++added_aliases;
      added_variants += alias_variants.size();
    }
  }

  if (added_variants > 0 || added_aliases > 0) {
    logger_.Log(LogLevel::Information,
                fmt::format("Catalog '{}' integrated {} new variant(s) across {} new alias(es). "
                            "{} total alias container(s).",
                            name_, added_variants, added_aliases, models_.size()));
    RebuildIndex();
    policy.generation = ++policy_generation_;
    published_policy_ = std::move(policy);
  }
}

void BaseModelCatalog::RebuildIndex() const {
  auto new_index = std::make_shared<ModelIndex>();

  for (auto& stored : models_) {
    if (!stored.active) {
      continue;
    }

    auto& m = stored.model;
    new_index->alias_index[m->Alias()] = m.get();

    for (auto* variant : m->Variants(/*include_hidden=*/true)) {
      const auto& info = variant->Info();

      if (!new_index->id_index.contains(info.model_id)) {
        new_index->id_index[info.model_id] = variant;
      }

      if (!new_index->name_index.contains(info.name)) {
        new_index->name_index[info.name] = m.get();
      }
    }
  }

  // Readers holding the previous shared_ptr keep that snapshot alive.
#if defined(_MSC_VER)
#pragma warning(push)
#pragma warning(disable : 4996)
#elif defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wdeprecated-declarations"
#endif
  std::atomic_store_explicit(&index_, std::shared_ptr<const ModelIndex>(std::move(new_index)),
                             std::memory_order_release);
#if defined(_MSC_VER)
#pragma warning(pop)
#elif defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic pop
#endif
}

std::shared_ptr<const BaseModelCatalog::ModelIndex> BaseModelCatalog::GetIndex() const {
#if defined(_MSC_VER)
#pragma warning(push)
#pragma warning(disable : 4996)
#elif defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wdeprecated-declarations"
#endif
  auto index = std::atomic_load_explicit(&index_, std::memory_order_acquire);
#if defined(_MSC_VER)
#pragma warning(pop)
#elif defined(__GNUC__) || defined(__clang__)
#pragma GCC diagnostic pop
#endif
  return index;
}

void BaseModelCatalog::InvalidateCache() {
  // Reset the refresh timer so the next query triggers a re-fetch.
  // This is called after EP registration changes — the catalog needs to
  // re-query with updated device/EP filters.
  std::lock_guard<std::mutex> lock(mutex_);
  next_refresh_at_ = std::chrono::steady_clock::time_point{};
  ++policy_generation_;
  published_policy_.reset();
}

std::optional<BaseModelCatalog::VariantPolicy> BaseModelCatalog::EnsurePopulated(bool allow_refresh) const {
  // Catalog access is never performance-critical: always take the lock so the
  // populated_/next_refresh_at_ check and the populate/refresh below are a single
  // critical section. (No fast path — races on next_refresh_at_ and populated_ are
  // not worth the complexity to optimise.)
  std::lock_guard<std::mutex> lock(mutex_);
  return EnsurePopulatedLocked(allow_refresh);
}

BaseModelCatalog::VariantPolicy BaseModelCatalog::CaptureVariantPolicy(bool allow_refresh) const {
  std::lock_guard<std::mutex> lock(mutex_);
  auto refreshed = EnsurePopulatedLocked(allow_refresh);
  auto policy = refreshed ? std::move(*refreshed) : MakeVariantPolicy();
  policy.generation = policy_generation_;
  return policy;
}

void BaseModelCatalog::RefreshVariantPolicyLocked(VariantPolicy& policy) const {
  if (policy.generation != policy_generation_) {
    policy = published_policy_ ? *published_policy_ : MakeVariantPolicy();
    policy.generation = policy_generation_;
  }
}

void BaseModelCatalog::PublishVariantPolicy(
    VariantPolicy& policy, const std::function<void(const VariantPolicy&)>& publish) const {
  std::lock_guard<std::mutex> lock(mutex_);
  RefreshVariantPolicyLocked(policy);
  publish(policy);
  policy.generation = ++policy_generation_;
  published_policy_ = policy;
}

std::optional<BaseModelCatalog::VariantPolicy> BaseModelCatalog::EnsurePopulatedLocked(
    bool allow_refresh, const VariantPolicy* operation_policy) const {
  const bool needs_refresh = RefreshOnEveryAccess() || next_refresh_at_ == std::chrono::steady_clock::time_point{} ||
                             (allow_refresh && (lookup_only_ || std::chrono::steady_clock::now() >= next_refresh_at_));

  if (populated_ && !needs_refresh) {
    return std::nullopt;
  }

  if (populated_) {
    logger_.Log(LogLevel::Information,
                fmt::format("Catalog '{}' refreshing (cache expired).", name_));
  }

  auto policy = operation_policy ? *operation_policy : MakeVariantPolicy();
  auto cached = !allow_refresh ? FetchLookupModels(policy) : std::nullopt;
  const bool lookup_only = cached.has_value();
  auto variants = cached ? std::move(*cached) : FetchModels(policy);
  PopulateModels(std::move(variants), policy);
  policy.generation = ++policy_generation_;
  published_policy_ = policy;
  lookup_only_ = lookup_only;
  next_refresh_at_ = std::chrono::steady_clock::now() + kCacheDuration;
  return policy;
}

std::vector<Model*> BaseModelCatalog::ListModels() const {
  std::lock_guard<std::mutex> lock(mutex_);
  auto refreshed = EnsurePopulatedLocked(/*allow_refresh=*/true);
  auto policy = refreshed ? std::move(*refreshed) : MakeVariantPolicy();
  return ListModelsLocked(policy, refreshed.has_value());
}

std::vector<Model*> BaseModelCatalog::ListModels(VariantPolicy& policy) const {
  std::lock_guard<std::mutex> lock(mutex_);
  RefreshVariantPolicyLocked(policy);
  auto refreshed = EnsurePopulatedLocked(/*allow_refresh=*/true, &policy);
  if (refreshed) {
    policy = std::move(*refreshed);
  }

  return ListModelsLocked(policy, refreshed.has_value());
}

std::vector<Model*> BaseModelCatalog::ListModelsLocked(VariantPolicy& policy, bool refreshed) const {
  std::vector<Model*> result;
  result.reserve(models_.size());
  for (auto& stored : models_) {
    if (stored.active) {
      if (!refreshed) {
        SelectDefaultVariant(*stored.model, policy.eligibility, policy.visibility, /*preserve_explicit_selection=*/true);
      }

      const auto variants = stored.model->Variants();
      if (variants.empty()) {
        continue;
      }

      result.push_back(stored.model.get());
    }
  }

  policy.generation = ++policy_generation_;
  published_policy_ = policy;
  return result;
}

std::optional<ModelInfo> BaseModelCatalog::FindIndexedModelInfo(const std::string& model_id) const {
  const auto index = GetIndex();
  if (!index) return std::nullopt;
  const auto found = index->id_index.find(model_id);
  return found == index->id_index.end() ? std::nullopt
                                      : std::optional<ModelInfo>(found->second->CapacityInfoSnapshot());
}

Model* BaseModelCatalog::GetModel(const std::string& alias) const {
  EnsurePopulated();

  auto idx = GetIndex();
  auto alias_it = idx->alias_index.find(alias);
  if (alias_it != idx->alias_index.end()) {
    if (alias_it->second->HasEligibleDefaultVariant()) {
      return alias_it->second;
    }

    logger_.Log(LogLevel::Information,
                fmt::format("GetModel: '{}' has no variant with an available execution provider.", alias));
    return nullptr;
  }

  logger_.Log(LogLevel::Information,
              fmt::format("GetModel: '{}' not found in the catalog.", alias));

  return nullptr;
}

Model* BaseModelCatalog::GetModelVariant(const std::string& model_id) const {
  auto refreshed = EnsurePopulated();

  auto idx = GetIndex();
  auto id_it = idx->id_index.find(model_id);
  if (id_it != idx->id_index.end()) {
    return id_it->second;
  }

  // Not in cached indices — try a direct catalog lookup. Only attempt this when
  // the input looks like a Model Id (Name + ":" + Version). Plain names and
  // aliases would not succeed via FetchModelsByIds and just cost a network call.
  // Mirrors C# BaseModelCatalog.GetModelInfoAsync direct-fetch fallback.
  if (model_id.find(':') != std::string::npos) {
    logger_.Log(LogLevel::Information,
                fmt::format("GetModelVariant: '{}' not in cache, fetching from catalog source.",
                            model_id));

    auto policy = refreshed ? std::move(*refreshed) : CaptureVariantPolicy();
    std::vector<Model> fetched;
    try {
      fetched = FetchModelsByIds({model_id}, policy);
    } catch (const std::exception& ex) {
      if (ShouldRethrowFetchErrors()) throw;
      logger_.Log(LogLevel::Warning,
                  fmt::format("GetModelVariant: direct fetch for '{}' failed — {}",
                              model_id, ex.what()));
      return nullptr;
    } catch (...) {
      if (ShouldRethrowFetchErrors()) throw;
      logger_.Log(LogLevel::Warning,
                  fmt::format("GetModelVariant: direct fetch for '{}' failed — unknown error",
                              model_id));
      return nullptr;
    }

    if (!fetched.empty()) {
      IntegrateVariants(std::move(fetched), std::move(policy));

      // Look up again from the refreshed index.
      idx = GetIndex();
      auto id_it2 = idx->id_index.find(model_id);
      if (id_it2 != idx->id_index.end()) {
        return id_it2->second;
      }
    }
  }

  logger_.Log(LogLevel::Information,
              fmt::format("GetModelVariant: '{}' not found in the catalog.", model_id));

  return nullptr;
}

Model* BaseModelCatalog::GetLatestVersion(const Model* model) const {
  if (!model) {
    return nullptr;
  }

  EnsurePopulated();

  auto idx = GetIndex();
  auto alias_it = idx->alias_index.find(std::string(model->Info().alias));
  if (alias_it != idx->alias_index.end()) {
    auto variants = alias_it->second->Variants();
    const auto latest = std::find_if(variants.begin(), variants.end(), [&](const auto* variant) {
      return variant->Info().name == model->Info().name;
    });
    if (latest != variants.end()) {
      return *latest;
    }
  }

  return nullptr;
}

std::vector<Model*> BaseModelCatalog::GetCachedModels() const {
  EnsurePopulated();

  std::lock_guard<std::mutex> lock(mutex_);
  std::vector<Model*> result;
  std::unordered_set<std::string> seen_ids;
  for (auto& stored : models_) {
    if (!stored.active) {
      continue;
    }

    for (auto* variant : stored.model->Variants(/*include_hidden=*/true)) {
      if (variant->IsCached() && seen_ids.insert(variant->Id()).second) {
        result.push_back(variant);
      }
    }
  }

  for (auto& container : version_query_models_) {
    for (auto* variant : container->Variants(/*include_hidden=*/true)) {
      if (variant->IsCached() && seen_ids.insert(variant->Id()).second) {
        result.push_back(variant);
      }
    }
  }

  return result;
}

std::vector<Model*> BaseModelCatalog::GetLoadedModels() const {
  EnsurePopulated();

  std::lock_guard<std::mutex> lock(mutex_);
  std::vector<Model*> result;
  std::unordered_set<std::string> seen_ids;
  for (auto& stored : models_) {
    if (!stored.active) {
      continue;
    }

    for (auto* variant : stored.model->Variants(/*include_hidden=*/true)) {
      if (variant->IsLoaded() && seen_ids.insert(variant->Id()).second) {
        result.push_back(variant);
      }
    }
  }

  for (auto& container : version_query_models_) {
    for (auto* variant : container->Variants(/*include_hidden=*/true)) {
      if (variant->IsLoaded() && seen_ids.insert(variant->Id()).second) {
        result.push_back(variant);
      }
    }
  }

  return result;
}

Model* BaseModelCatalog::AppendActiveModel(Model model) {
  EnsurePopulated();
  std::lock_guard<std::mutex> lock(mutex_);
  auto container = std::make_unique<Model>(Model::MakeContainer(std::move(model)));
  auto policy = MakeVariantPolicy();
  SelectDefaultVariant(*container, policy.eligibility, policy.visibility);
  auto* result = container.get();
  models_.push_back({std::move(container), true});
  RebuildIndex();
  return result;
}

bool BaseModelCatalog::RetireModel(const std::string& alias_or_model_id) {
  EnsurePopulated();
  std::lock_guard<std::mutex> lock(mutex_);
  for (auto& stored : models_) {
    if (!stored.active) {
      continue;
    }

    bool matches = stored.model->Alias() == alias_or_model_id;
    for (auto* variant : stored.model->Variants(/*include_hidden=*/true)) {
      matches = matches || variant->Id() == alias_or_model_id;
    }

    if (matches) {
      stored.active = false;
      stored.model->Deactivate();
      RebuildIndex();
      return true;
    }
  }

  return false;
}

bool BaseModelCatalog::CommitUnregister(Model* model, const std::string& alias_or_model_id) {
  std::lock_guard<std::mutex> lock(mutex_);
  for (auto& stored : models_) {
    if (!stored.active || stored.model.get() != model) {
      continue;
    }

    if (stored.model->Alias() == alias_or_model_id) {
      stored.active = false;
      stored.model->Deactivate();
    } else if (!stored.model->RetireVariant(alias_or_model_id)) {
      stored.active = false;
    }

    RebuildIndex();
    return true;
  }

  return false;
}

std::vector<Model*> BaseModelCatalog::GetModelVersions(const std::string& model_alias,
                                                       const std::string& variant_name,
                                                       int max_versions) {
  if (model_alias.empty()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "GetModelVersions requires a non-empty model_alias.");
  }

  // Make sure the regular "latest only" catalog is populated first so the
  // existing alias set is available for logging/validation.
  auto refreshed = EnsurePopulated();

  const auto policy = refreshed ? std::move(*refreshed) : MakeVariantPolicy();
  std::vector<Model> fetched;
  try {
    fetched = FetchModelVersions(model_alias, variant_name, max_versions, policy);
  } catch (const std::exception& ex) {
    if (ShouldRethrowFetchErrors()) throw;
    logger_.Log(LogLevel::Warning,
                fmt::format("GetModelVersions: fetch for alias '{}' failed — {}",
                            model_alias, ex.what()));
    return {};
  } catch (...) {
    if (ShouldRethrowFetchErrors()) throw;
    logger_.Log(LogLevel::Warning,
                fmt::format("GetModelVersions: fetch for alias '{}' failed — unknown error",
                            model_alias));
    return {};
  }

  if (fetched.empty()) {
    return {};
  }

  std::vector<Model*> result;
  auto idx = GetIndex();

  {
    std::lock_guard<std::mutex> lock(mutex_);

    // Build a container Model for this alias, mirroring the structure used by
    // PopulateModels / IntegrateVariants. AddVariant maintains best-first order.
    auto container = Model::MakeContainer(std::move(fetched.front()));
    for (size_t i = 1; i < fetched.size(); ++i) {
      container.AddVariant(std::move(fetched[i]));
    }

    SelectDefaultVariant(container, policy.eligibility, policy.visibility);
    version_query_models_.push_back(std::make_unique<Model>(std::move(container)));

    // Return variant pointers from the container (like Model_GetVariantsImpl).
    auto variants = version_query_models_.back()->Variants();
    result.reserve(variants.size());
    for (auto* v : variants) {
      if (!variant_name.empty() && v->Info().name != variant_name) {
        continue;
      }

      result.push_back(v);
    }
  }

  if (result.empty()) {
    // Source returned nothing — log when the alias was unknown.
    auto alias_it = idx->alias_index.find(model_alias);
    if (alias_it == idx->alias_index.end()) {
      logger_.Log(LogLevel::Information,
                  fmt::format("GetModelVersions: alias '{}' not found in catalog.", model_alias));
    }
  }

  return result;
}

}  // namespace fl
