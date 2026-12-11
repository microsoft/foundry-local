// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
//
// Tests for BaseModelCatalog's lookup methods after variant grouping:
//   - ListModels: returns Model containers (one per alias group)
//   - GetModel: by name/alias (returns Model container)
//   - GetModelVariant: by model_id (returns specific variant)
//   - GetCachedModels / GetLoadedModels
//   - Variant grouping behavior
//
#include "catalog/base_model_catalog.h"
#include "internal_api/test_helpers.h"
#include "internal_api/test_model_cache.h"
#include "logger.h"
#include "model.h"
#include "model_info.h"

#include <gtest/gtest.h>

#include <string>
#include <unordered_set>
#include <vector>

using namespace fl;

static Model MakeModel(const std::string& model_id, const std::string& name,
                       int version, const std::string& alias,
                       const std::string& local_path);

// ========================================================================
// Concrete test catalog — returns canned models from FetchModels()
// ========================================================================

class TestCatalog : public BaseModelCatalog {
 public:
  explicit TestCatalog(ILogger& logger) : BaseModelCatalog("test-catalog", logger) {}

  void AddModel(Model model) {
    models_.push_back(std::move(model));
  }

 protected:
  std::vector<Model> FetchModels(const VariantPolicy&) const override {
    return std::move(models_);
  }

 private:
  mutable std::vector<Model> models_;
};

class CopyCountingTestCatalog : public TestCatalog {
 public:
  explicit CopyCountingTestCatalog(ILogger& logger) : TestCatalog(logger) {}

  size_t EligibilityCopies() const { return eligibility_copies_; }
  size_t EligibilityCacheMisses() const { return eligibility_cache_misses_; }

 protected:
  VariantPolicy MakeVariantPolicy() const override {
    return {CopyCountingEligibility(eligibility_copies_, eligibility_cache_misses_), {}, {}};
  }

 private:
  struct CopyCountingEligibility {
    CopyCountingEligibility(size_t& copies, size_t& cache_misses) : copies_(copies), cache_misses_(cache_misses) {}
    CopyCountingEligibility(const CopyCountingEligibility& other)
        : copies_(other.copies_), cache_misses_(other.cache_misses_), checked_ids_(other.checked_ids_) {
      ++copies_;
    }

    CopyCountingEligibility(CopyCountingEligibility&&) = default;

    bool operator()(const Model& model) {
      if (checked_ids_.insert(model.Id()).second) {
        ++cache_misses_;
      }

      return true;
    }

    size_t& copies_;
    size_t& cache_misses_;
    std::unordered_set<std::string> checked_ids_;
  };

  mutable size_t eligibility_copies_ = 0;
  mutable size_t eligibility_cache_misses_ = 0;
};

class QueryingTestCatalog : public BaseModelCatalog {
 public:
  explicit QueryingTestCatalog(ILogger& logger) : BaseModelCatalog("querying-test-catalog", logger) {}

  void AddModel(Model model) {
    models_.push_back(std::move(model));
  }

  void SetVersionFetchResults(std::vector<Model> models) {
    version_fetch_results_ = std::move(models);
  }

  void SetIdFetchResults(std::vector<Model> models) {
    id_fetch_results_ = std::move(models);
  }

 protected:
  std::vector<Model> FetchModels(const VariantPolicy&) const override {
    return std::move(models_);
  }

  std::vector<Model> FetchModelVersions(const std::string& model_alias,
                                        const std::string& model_name,
                                        int, const VariantPolicy&) const override {
    std::vector<Model> result;
    for (const auto& model : version_fetch_results_) {
      const auto& info = model.Info();
      if (info.alias != model_alias) {
        continue;
      }

      if (!model_name.empty() && info.name != model_name) {
        continue;
      }

      result.push_back(MakeModel(info.model_id, info.name, info.version, info.alias, model.LocalPath()));
    }

    return result;
  }

  std::vector<Model> FetchModelsByIds(const std::vector<std::string>& model_ids, const VariantPolicy&) const override {
    std::unordered_set<std::string> requested(model_ids.begin(), model_ids.end());
    std::vector<Model> result;
    for (const auto& model : id_fetch_results_) {
      const auto& info = model.Info();
      if (!requested.contains(info.model_id)) {
        continue;
      }

      result.push_back(MakeModel(info.model_id, info.name, info.version, info.alias, model.LocalPath()));
    }

    return result;
  }

 private:
  mutable std::vector<Model> models_;
  mutable std::vector<Model> version_fetch_results_;
  mutable std::vector<Model> id_fetch_results_;
};

// Helper: create a Model from basic fields.
static Model MakeModel(const std::string& model_id, const std::string& name,
                       int version, const std::string& alias,
                       const std::string& local_path = {}) {
  static fl::test::FakeServiceBindings svc;
  ModelInfo info;
  info.model_id = model_id;
  info.name = name;
  info.version = version;
  info.alias = alias;
  return Model::FromModelInfo(std::move(info), local_path,
                              svc.download_manager, svc.model_load_manager);
}

// ========================================================================
// Test fixture
// ========================================================================

class BaseModelCatalogTest : public ::testing::Test {
 protected:
  StderrLogger logger_;
};

// ========================================================================
// GetName
// ========================================================================

TEST_F(BaseModelCatalogTest, GetName_ReturnsNameFromConstruction) {
  TestCatalog catalog(logger_);
  EXPECT_EQ(catalog.GetName(), "test-catalog");
}

TEST_F(BaseModelCatalogTest, LookupAndFallbackSharePolicyCapturedBeforeFetch) {
  class LookupContextCatalog : public TestCatalog {
   public:
    using TestCatalog::TestCatalog;

   protected:
    VariantPolicy MakeVariantPolicy() const override {
      auto policy = TestCatalog::MakeVariantPolicy();
      policy.generation = ++policy_captures_;
      return policy;
    }

    std::optional<std::vector<Model>> FetchLookupModels(const VariantPolicy& policy) const override {
      EXPECT_EQ(policy_captures_, 1u);
      EXPECT_EQ(policy.generation, policy_captures_);
      lookup_policy_ = &policy;
      return std::nullopt;
    }

    std::vector<Model> FetchModels(const VariantPolicy& policy) const override {
      EXPECT_EQ(&policy, lookup_policy_);
      EXPECT_EQ(policy_captures_, 1u);
      return TestCatalog::FetchModels(policy);
    }

   private:
    mutable uint64_t policy_captures_ = 0;
    mutable const VariantPolicy* lookup_policy_ = nullptr;
  };

  LookupContextCatalog catalog(logger_);
  catalog.AddModel(MakeModel("lookup-context:1", "lookup-context", 1, "lookup-context"));
  ASSERT_NE(catalog.GetModel("lookup-context"), nullptr);
}

TEST_F(BaseModelCatalogTest, SameIdRefreshUpdatesCapacityRequirementAndRetainsBorrowedMetadata) {
  test::FakeServiceBindings services;
  TestCatalog catalog(logger_);
  auto info = MakeModel("refresh-gpu:1", "refresh", 1, "refresh").Info();
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 8;
  auto publish = [&](int64_t requirement) {
    auto incoming = Model::FromModelInfo(info, "", services.download_manager, services.model_load_manager);
    auto corrected = info;
    corrected.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = requirement;
    incoming.UpdateCapacityRequirement(corrected);
    catalog.AddModel(std::move(incoming));
    catalog.InvalidateCache();
    return catalog.GetModel("refresh");
  };

  auto* group = publish(8);
  auto* leaf = catalog.GetModelVariant(info.model_id);
  ASSERT_NE(group, nullptr);
  ASSERT_NE(leaf, nullptr);
  const auto& original = leaf->Info();
  const auto* original_id = original.model_id.c_str();
  for (const int64_t requirement : {16, 4}) {
    EXPECT_EQ(publish(requirement), group);
    EXPECT_EQ(catalog.GetModelVariant(info.model_id), leaf);
    EXPECT_EQ(leaf->CapacityInfoSnapshot().GetPropertyWithDefault(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT, int64_t{-1}),
              requirement);
    EXPECT_EQ(leaf->Info().GetPropertyWithDefault(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT, int64_t{-1}), 8);
    EXPECT_EQ(original.GetPropertyWithDefault(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT, int64_t{-1}), 8);
    EXPECT_STREQ(original_id, "refresh-gpu:1");
  }
}

TEST_F(BaseModelCatalogTest, DefaultSelectionSharesEligibilityWithoutCopyingItsSnapshotAcrossAliases) {
  CopyCountingTestCatalog catalog(logger_);
  for (const auto& alias : {"first", "second", "third"}) {
    catalog.AddModel(MakeModel(std::string(alias) + ":1", alias, 1, alias));
  }

  EXPECT_EQ(catalog.ListModels().size(), 3u);
  EXPECT_EQ(catalog.EligibilityCopies(), 0u);
  EXPECT_EQ(catalog.EligibilityCacheMisses(), 3u);
  for (const auto& alias : {"first", "second", "third"}) {
    auto* model = catalog.GetModel(alias);
    ASSERT_NE(model, nullptr);
    EXPECT_EQ(model->Id(), std::string(alias) + ":1");
    EXPECT_EQ(model->CaptureExecutionModel().Id(), std::string(alias) + ":1");
  }

  EXPECT_EQ(catalog.EligibilityCopies(), 0u);
  EXPECT_EQ(catalog.EligibilityCacheMisses(), 3u);
}

TEST_F(BaseModelCatalogTest, GetLoadedModelsReturnsNonSelectedLeafVariants) {
  fl::test::FakeServiceBindings bindings;
  TestCatalog catalog(logger_);
  const auto path = fl::test::GetTestDataPath("tiny-random-gpt2-fp32-1").string();
  for (const int version : {2, 1}) {
    ModelInfo info;
    info.model_id = "loaded-family:" + std::to_string(version);
    info.name = "loaded-family";
    info.version = version;
    info.alias = "loaded-family";
    catalog.AddModel(Model::FromModelInfo(std::move(info), path, bindings.download_manager,
                                          bindings.model_load_manager));
  }

  auto* group = catalog.GetModel("loaded-family");
  auto* loaded = catalog.GetModelVariant("loaded-family:1");
  ASSERT_NE(group, nullptr);
  ASSERT_NE(loaded, nullptr);
  ASSERT_EQ(group->Info().model_id, "loaded-family:2");
  EXPECT_TRUE(catalog.GetLoadedModels().empty());

  loaded->Load(ExecutionProvider::kCPU);
  ASSERT_TRUE(loaded->IsLoaded());
  ASSERT_FALSE(group->IsLoaded());

  auto listed = catalog.GetLoadedModels();
  ASSERT_EQ(listed.size(), 1u);
  EXPECT_EQ(listed.front(), loaded);
  EXPECT_EQ(listed.front()->Variants().size(), 1u);
  EXPECT_EQ(group->Info().model_id, "loaded-family:2");

  auto* selected = catalog.GetModelVariant("loaded-family:2");
  ASSERT_NE(selected, nullptr);
  selected->Load(ExecutionProvider::kCPU);
  listed = catalog.GetLoadedModels();
  ASSERT_EQ(listed.size(), 2u);
  EXPECT_EQ(listed[0], selected);
  EXPECT_EQ(listed[1], loaded);
  selected->Unload();

  group->SelectVariant(*loaded);
  listed = catalog.GetLoadedModels();
  ASSERT_EQ(listed.size(), 1u);
  EXPECT_EQ(listed.front(), loaded);

  loaded->Unload();
  EXPECT_TRUE(catalog.GetLoadedModels().empty());
}

// ========================================================================
// GetModel
// ========================================================================

TEST_F(BaseModelCatalogTest, GetModel_ByName_ReturnsNullptr) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  // GetModel only matches by alias, not by name.
  EXPECT_EQ(catalog.GetModel("phi-3-mini"), nullptr);
}

TEST_F(BaseModelCatalogTest, GetModel_ByAlias) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  Model* m = catalog.GetModel("phi-3");
  ASSERT_NE(m, nullptr);
  EXPECT_EQ(m->Info().model_id, "phi-3-mini:1");
}

TEST_F(BaseModelCatalogTest, GetModel_Nonexistent_ReturnsNullptr) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  EXPECT_EQ(catalog.GetModel("nonexistent"), nullptr);
}

TEST_F(BaseModelCatalogTest, GetModel_EmptyCatalog_ReturnsNullptr) {
  TestCatalog catalog(logger_);

  EXPECT_EQ(catalog.GetModel("anything"), nullptr);
}

// ========================================================================
// GetModelVariant
// ========================================================================

TEST_F(BaseModelCatalogTest, GetModelVariant_ById) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  Model* m = catalog.GetModelVariant("phi-3-mini:1");
  ASSERT_NE(m, nullptr);
  EXPECT_EQ(m->Info().model_id, "phi-3-mini:1");
}

TEST_F(BaseModelCatalogTest, GetModelVariant_Nonexistent_ReturnsNullptr) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  EXPECT_EQ(catalog.GetModelVariant("nonexistent"), nullptr);
}

// ========================================================================
// GetModel — variants accessible via container
// ========================================================================

TEST_F(BaseModelCatalogTest, GetModel_VariantsAccessible) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));

  Model* container = catalog.GetModel("phi-3");
  ASSERT_NE(container, nullptr);
  EXPECT_EQ(container->Variants().size(), 2u);
}

TEST_F(BaseModelCatalogTest, GetModel_NotFound_ReturnsNullptr) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  EXPECT_EQ(catalog.GetModel("nonexistent-alias"), nullptr);
}

TEST_F(BaseModelCatalogTest, GetModel_EmptyString_ReturnsNullptr) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));

  EXPECT_EQ(catalog.GetModel(""), nullptr);
}

// ========================================================================
// ListModels — returns grouped Model containers
// ========================================================================

TEST_F(BaseModelCatalogTest, ListModels_ReturnsGroupedByAlias) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("a:1", "a", 1, "a"));
  catalog.AddModel(MakeModel("b:1", "b", 1, "b"));

  auto list = catalog.ListModels();
  EXPECT_EQ(list.size(), 2u);
}

TEST_F(BaseModelCatalogTest, ListModels_VariantsGroupedIntoSingleModel) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));

  // Two variants with same alias → one Model container
  auto list = catalog.ListModels();
  EXPECT_EQ(list.size(), 1u);
  EXPECT_EQ(list[0]->Alias(), "phi-3");

  // The Model container has 2 variants
  const auto& variants = list[0]->Variants();
  EXPECT_EQ(variants.size(), 2u);
}

TEST_F(BaseModelCatalogTest, ListModels_MultipleAliasGroups) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));
  catalog.AddModel(MakeModel("llama:1", "llama", 1, "llama"));

  // 2 alias groups: phi-3 (2 variants) and llama (1 variant)
  auto list = catalog.ListModels();
  EXPECT_EQ(list.size(), 2u);
}

// ========================================================================
// BuildFromVariants — models with missing fields are skipped
// ========================================================================

TEST_F(BaseModelCatalogTest, GetModel_SkipsInvalidEntries) {
  // Model with empty model_id should be skipped during grouping
  ModelInfo invalid_info;
  invalid_info.model_id = "";  // missing
  invalid_info.name = "bad";
  invalid_info.alias = "bad-alias";

  TestCatalog catalog(logger_);
  fl::test::FakeServiceBindings svc;
  catalog.AddModel(Model::FromModelInfo(invalid_info, "",
                                        svc.download_manager, svc.model_load_manager));
  catalog.AddModel(MakeModel("good:1", "good", 1, "good-alias"));

  // Invalid model is skipped during grouping — only the valid model is listed
  auto list = catalog.ListModels();
  EXPECT_EQ(list.size(), 1u);

  // Only the valid model is findable by id/alias
  EXPECT_NE(catalog.GetModelVariant("good:1"), nullptr);
  EXPECT_EQ(catalog.GetModel("bad"), nullptr);
}

// ========================================================================
// Variant grouping — cached variant preference
// ========================================================================

TEST_F(BaseModelCatalogTest, GroupedModel_PrefersCachedVariant) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3:1", "phi-3", 1, "phi-3"));                           // not cached
  catalog.AddModel(MakeModel("phi-3:2", "phi-3", 2, "phi-3", "/path/to/cached/model"));  // cached

  auto* m = catalog.GetModel("phi-3");
  ASSERT_NE(m, nullptr);

  // The selected variant should be the cached one (phi-3:2)
  EXPECT_TRUE(m->IsCached());
  EXPECT_EQ(m->Info().model_id, "phi-3:2");
}

TEST_F(BaseModelCatalogTest, GetCachedModelsReturnsEveryCachedLeafInCatalogVariantOrder) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("alpha:1", "alpha", 1, "alpha", "/cache/alpha-1"));
  catalog.AddModel(MakeModel("alpha:3", "alpha", 3, "alpha"));
  catalog.AddModel(MakeModel("alpha:2", "alpha", 2, "alpha", "/cache/alpha-2"));
  catalog.AddModel(MakeModel("beta:1", "beta", 1, "beta", "/cache/beta-1"));

  auto cached = catalog.GetCachedModels();

  ASSERT_EQ(cached.size(), 3u);
  EXPECT_EQ(cached[0]->Info().model_id, "alpha:2");
  EXPECT_EQ(cached[1]->Info().model_id, "alpha:1");
  EXPECT_EQ(cached[2]->Info().model_id, "beta:1");

  for (auto* variant : cached) {
    EXPECT_FALSE(variant->IsContainer());
    EXPECT_TRUE(variant->IsCached());
    EXPECT_EQ(variant->Variants().size(), 1u);
    EXPECT_EQ(variant, catalog.GetModelVariant(variant->Info().model_id));
  }
}

TEST_F(BaseModelCatalogTest, GetModelVariant_ById_ReturnsVariantNotContainer) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));

  // Looking up by id returns the specific variant
  Model* v1 = catalog.GetModelVariant("phi-3-mini:1");
  ASSERT_NE(v1, nullptr);
  EXPECT_EQ(v1->Info().model_id, "phi-3-mini:1");

  Model* v2 = catalog.GetModelVariant("phi-3-mini:2");
  ASSERT_NE(v2, nullptr);
  EXPECT_EQ(v2->Info().model_id, "phi-3-mini:2");

  // Looking up by alias returns the Model container (delegates to selected variant)
  Model* container = catalog.GetModel("phi-3");
  ASSERT_NE(container, nullptr);
  EXPECT_EQ(container->Variants().size(), 2u);
}

TEST_F(BaseModelCatalogTest, GetModelVersionsDoesNotIntegrateFetchedVariants) {
  QueryingTestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));

  std::vector<Model> version_results;
  version_results.push_back(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.SetVersionFetchResults(std::move(version_results));

  auto versions = catalog.GetModelVersions("phi-3", "", 0);
  ASSERT_EQ(versions.size(), 1u);
  EXPECT_EQ(versions[0]->Info().model_id, "phi-3-mini:1");

  auto* container = catalog.GetModel("phi-3");
  ASSERT_NE(container, nullptr);
  EXPECT_EQ(container->Variants().size(), 1u)
      << "GetModelVersions should not add fetched versions to the catalog's main indices.";
}

TEST_F(BaseModelCatalogTest, GetModelVersionsCrossAliasPointersRemainValid) {
  QueryingTestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.AddModel(MakeModel("llama:1", "llama", 1, "llama"));

  // Seed version results for both aliases.
  std::vector<Model> phi3_versions;
  phi3_versions.push_back(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  phi3_versions.push_back(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));
  catalog.SetVersionFetchResults(std::move(phi3_versions));

  // First query: phi-3
  auto phi3_result = catalog.GetModelVersions("phi-3", "", 0);
  ASSERT_EQ(phi3_result.size(), 2u);
  Model* phi3_ptr = phi3_result[0];

  // Second query: llama — must not invalidate phi3_ptr.
  std::vector<Model> llama_versions;
  llama_versions.push_back(MakeModel("llama:1", "llama", 1, "llama"));
  llama_versions.push_back(MakeModel("llama:2", "llama", 2, "llama"));
  catalog.SetVersionFetchResults(std::move(llama_versions));

  auto llama_result = catalog.GetModelVersions("llama", "", 0);
  ASSERT_EQ(llama_result.size(), 2u);

  // phi3_ptr must still be alive and accessible.
  EXPECT_EQ(phi3_ptr->Info().alias, "phi-3")
      << "Querying a different alias should not invalidate pointers from a prior GetModelVersions call.";
}

TEST_F(BaseModelCatalogTest, GetLatestVersionReturnsBestVariantWithSameName) {
  TestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("family-generic-gpu:1", "family-generic-gpu", 1, "family"));
  catalog.AddModel(MakeModel("family-generic-cpu:1", "family-generic-cpu", 1, "family"));
  catalog.AddModel(MakeModel("family-generic-cpu:3", "family-generic-cpu", 3, "family"));

  auto* supplied = catalog.GetModelVariant("family-generic-cpu:1");
  ASSERT_NE(supplied, nullptr);

  auto* latest = catalog.GetLatestVersion(supplied);
  ASSERT_NE(latest, nullptr);
  EXPECT_EQ(latest->Info().model_id, "family-generic-cpu:3");
  EXPECT_EQ(latest->Info().name, supplied->Info().name);
}

TEST_F(BaseModelCatalogTest, GetModelVariantIdIntegratesFetchedVariant) {
  QueryingTestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini:2", "phi-3-mini", 2, "phi-3"));

  std::vector<Model> id_results;
  id_results.push_back(MakeModel("phi-3-mini:1", "phi-3-mini", 1, "phi-3"));
  catalog.SetIdFetchResults(std::move(id_results));

  auto* fetched = catalog.GetModelVariant("phi-3-mini:1");
  ASSERT_NE(fetched, nullptr);
  EXPECT_EQ(fetched->Info().model_id, "phi-3-mini:1");

  auto* container = catalog.GetModel("phi-3");
  ASSERT_NE(container, nullptr);
  EXPECT_EQ(container->Variants().size(), 2u)
      << "ID-based fetches should still integrate so download-specific lookups persist in the catalog.";
}

TEST_F(BaseModelCatalogTest, GetModelVariantIdIntegrationPreservesPriorityOrdering) {
  QueryingTestCatalog catalog(logger_);
  catalog.AddModel(MakeModel("phi-3-mini-generic-cpu:1", "phi-3-mini", 1, "phi-3"));

  std::vector<Model> id_results;
  id_results.push_back(MakeModel("phi-3-mini-npu:1", "phi-3-mini", 1, "phi-3"));
  catalog.SetIdFetchResults(std::move(id_results));

  auto* fetched = catalog.GetModelVariant("phi-3-mini-npu:1");
  ASSERT_NE(fetched, nullptr);

  auto* container = catalog.GetModel("phi-3");
  ASSERT_NE(container, nullptr);
  auto variants = container->Variants();
  ASSERT_EQ(variants.size(), 2u);
  EXPECT_EQ(variants.front()->Info().model_id, "phi-3-mini-npu:1")
      << "Integrated variants should be re-sorted so higher-priority devices stay first.";
}
