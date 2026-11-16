// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "inferencing/model_load_manager.h"

#include "catalog/local_model_scanner.h"
#include "ep_detection/ep_detector.h"
#include "exception.h"
#include "inferencing/generative/chat/onnx_chat_engine.h"
#include "inferencing/generative/genai_model_instance.h"
#include "internal_api/test_helpers.h"
#include "internal_api/test_model_cache.h"
#include "logger.h"
#include "util/path_safety.h"
#include "util/scope_guard.h"
#include "util/utf8_path.h"
#include "utils/temp_path.h"

#include <gtest/gtest.h>

#include <clocale>
#include <filesystem>
#include <fstream>
#include <string>
#include <utility>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace {

/// EP detector that reports GPU EPs as available.
class GpuEpDetector : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {
        {"CPU", {"CPUExecutionProvider"}},
        {"GPU", {"CUDAExecutionProvider"}},
    };
  }

  bool PrepareForModelLoad(std::string_view ep_name) override {
    prepared_ep = ep_name;
    return true;
  }

  std::string prepared_ep;
};

class WebGpuEpDetector : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {
        {"CPU", {"CPUExecutionProvider"}},
        {"GPU", {"WebGpuExecutionProvider"}},
    };
  }

  bool PrepareForModelLoad(std::string_view ep_name) override {
    prepared_ep = ep_name;
    return true;
  }

  std::string prepared_ep;
};

/// EP detector that reports CPU only.
class CpuOnlyDetector : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {{"CPU", {"CPUExecutionProvider"}}};
  }

  bool PrepareForModelLoad(std::string_view ep_name) override {
    prepared_ep = ep_name;
    return true;
  }

  std::string prepared_ep;
};

// Stops at preparation so tests do not create an actual GPU session.
class AmdGpuEpDetector : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {{"GPU", providers}};
  }

  bool PrepareForModelLoad(std::string_view ep_name) override {
    prepared_ep = ep_name;
    return false;
  }

  std::vector<std::string> providers{"AMDGPUExecutionProvider"};
  std::string prepared_ep;
};

/// Creates a minimal model directory with a dummy genai_config.json.
/// Cleans up on destruction.
class TempModelDir {
 public:
  explicit TempModelDir(const std::string& model_name,
                        const std::string& provider = "",
                        const std::string& model_type = "phi3")
      : root_(fl::test::TempPath::CreateTempDir("fl_model_load_" + model_name + "_")), path_(root_.string()) {
    // Write a minimal genai_config.json
    std::ofstream config(std::filesystem::path(path_) / "genai_config.json");
    if (provider.empty()) {
      config << R"({"model": {"type": ")" << model_type << R"("}})";
    } else {
      config << R"({"model":{"type":")" << model_type << R"(","decoder":{"session_options":{"provider_options":[{")"
             << provider << R"(":{}}]}}}})";
    }
  }

  TempModelDir(const TempModelDir&) = delete;
  TempModelDir& operator=(const TempModelDir&) = delete;

  const std::string& path() const { return path_; }

 private:
  fl::test::TempPath root_;
  std::string path_;
};

}  // namespace

// ---------------------------------------------------------------------------
// EP Guard Tests
// ---------------------------------------------------------------------------

TEST(ModelPathIdentityTest, MissingPathsNormalizeDotSegmentsAndTrailingSeparatorsWithoutMatchingOtherArtifacts) {
  auto root = fl::test::TempPath::CreateTempDir("fl_model_path_identity_");
  const auto model_path = root.path() / "missing model+%2F";
  const auto alternate = root.path() / "absent" / ".." / model_path.filename() / ".";
  ASSERT_FALSE(std::filesystem::exists(model_path));
  EXPECT_TRUE(fl::ModelPathsEqual(model_path.string(), alternate.string()));
  EXPECT_EQ(fl::NormalizeModelPath(alternate.string()), fl::NormalizeModelPath(model_path.string()));
  EXPECT_FALSE(fl::ModelPathsEqual(model_path.string(), (model_path / "child").string()));
  EXPECT_FALSE(fl::ModelPathsEqual(model_path.string(), (root.path() / "other-model").string()));
}

TEST(ModelPathIdentityTest, ReconciliationReceivesTheActualPreservedPath) {
  auto root = fl::test::TempPath::CreateTempDir("fl_preserved_path_");
  const auto model_path = root.path() / "Model";
  ASSERT_TRUE(std::filesystem::create_directory(model_path));
  const auto path = fl::PathToUtf8(model_path);
  CpuOnlyDetector ep;
  fl::test::NullLogger logger;
  fl::ModelLoadManager manager(ep, logger);
  auto reservation = manager.ReserveLoadedSelection("model:1", path);
  reservation->Commit();
  reservation.reset();

  std::string observed;
  manager.ReconcileLoadedSelections([&](const std::string& id, const std::string& candidate) {
    EXPECT_EQ(id, "model:1");
    observed = candidate;
    return fl::ModelPathsEqual(path, candidate);
  });
  EXPECT_EQ(observed, fl::NormalizeModelPath(path));
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", path));
#ifdef _WIN32
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", fl::PathToUtf8(root.path() / "model")));
#endif
}

class UnicodeCachedModelTest : public ::testing::TestWithParam<int> {};

TEST_P(UnicodeCachedModelTest, DiscoversAndLoadsModel) {
  constexpr const char8_t* kDirectoryNames[] = {u8"caf\u00e9", u8"\u6f22\U0001f600"};
  auto root = fl::test::TempPath::CreateTempDir("fl_unicode_model_");
  const auto cache = root.path() / kDirectoryNames[GetParam()] / "cache";
  const auto model_path = cache / "Microsoft" / kDirectoryNames[GetParam()] / "v3";
  std::filesystem::create_directories(model_path.parent_path());
  std::filesystem::copy(fl::test::GetTestDataPath("tiny-random-gpt2-fp32-1"), model_path,
                        std::filesystem::copy_options::recursive);
  std::ofstream(model_path / "inference_model.json") << R"({"Name":"unicode-model:1"})";

  fl::test::NullLogger logger;
  const auto models = fl::ScanLocalModels(fl::PathToUtf8(cache), logger);
  ASSERT_EQ(models.size(), 1u);
  ASSERT_TRUE(models.contains("unicode-model:1"));

  CpuOnlyDetector ep;
  fl::ModelLoadManager manager(ep, logger);
  const auto result = manager.LoadModel(models.at("unicode-model:1"), "unicode-model:1", fl::ExecutionProvider::kCPU);
  ASSERT_EQ(result.status, fl::ModelLoadManager::LoadStatus::kSuccess);
  EXPECT_NE(result.model, nullptr);

  EXPECT_EQ(models.at("unicode-model:1"), fl::PathToUtf8(model_path));

  bool removal_started = false;
  EXPECT_THROW(manager.RunWithUnloadedModelsInDirectory(fl::PathToUtf8(cache), [&] { removal_started = true; }),
               fl::Exception);
#ifdef _WIN32
  if (GetParam() == 0) {
    const auto alternate_cache = root.path() / u8"CAF\u00c9" / "cache";
    EXPECT_THROW(manager.RunWithUnloadedModelsInDirectory(fl::PathToUtf8(alternate_cache),
                                                          [&] { removal_started = true; }),
                 fl::Exception);
  }
#endif
  EXPECT_FALSE(removal_started);
  ASSERT_TRUE(manager.UnloadModel("unicode-model:1"));
  EXPECT_NO_THROW(manager.RunWithUnloadedModelsInDirectory(fl::PathToUtf8(cache), [&] { removal_started = true; }));
  EXPECT_TRUE(removal_started);
}

INSTANTIATE_TEST_SUITE_P(NonAsciiPaths, UnicodeCachedModelTest,
                         ::testing::Values(0, 1));

TEST(ModelLoadManagerTest, RejectsRemovalWhenDirectoryCannotBeResolved) {
  auto root = fl::test::TempPath::CreateTempDir("fl_unresolved_removal_");
  const auto loop = root.path() / "loop";
  std::error_code ec;
  std::filesystem::create_directory_symlink(loop, loop, ec);
#ifdef _WIN32
  if (ec.value() == ERROR_PRIVILEGE_NOT_HELD) {
    GTEST_SKIP() << "creating symbolic links requires an unavailable Windows privilege";
  }
#endif
  if (ec == std::errc::operation_not_supported || ec == std::errc::operation_not_permitted) {
    GTEST_SKIP() << "filesystem does not support creating symbolic links";
  }
  ASSERT_FALSE(ec) << ec.message();

  const auto model_path = root.path() / u8"caf\u00e9";
  std::filesystem::copy(fl::test::GetTestDataPath("tiny-random-gpt2-fp32-1"), model_path,
                        std::filesystem::copy_options::recursive);
  CpuOnlyDetector ep;
  fl::test::NullLogger logger;
  fl::ModelLoadManager manager(ep, logger);
  const auto result = manager.LoadModel(fl::PathToUtf8(model_path), "unresolved-model:1", fl::ExecutionProvider::kCPU);
  ASSERT_EQ(result.status, fl::ModelLoadManager::LoadStatus::kSuccess);
  EXPECT_FALSE(fl::TryIsPathWithinDirectory(model_path, loop).has_value());

  bool removal_started = false;
  EXPECT_THROW(manager.RunWithUnloadedModelsInDirectory(fl::PathToUtf8(loop), [&] { removal_started = true; }),
               fl::Exception);
  EXPECT_FALSE(removal_started);
  ASSERT_TRUE(manager.UnloadModel("unresolved-model:1"));
}

#ifdef _WIN32
TEST(ModelPathIdentityTest, MissingWindowsUnicodePathsOnlyFoldAsciiCase) {
  auto root = fl::test::TempPath::CreateTempDir("fl_unicode_identity_");
  const auto lower = root.path() / u8"caf\u00e9";
  const auto ascii_upper = root.path() / u8"CAF\u00e9";
  const auto upper = root.path() / u8"CAF\u00c9";
  EXPECT_TRUE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(ascii_upper)));
  EXPECT_FALSE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(upper)));
  EXPECT_FALSE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(root.path() / "cafe")));

  ASSERT_TRUE(std::filesystem::create_directory(lower));
  EXPECT_TRUE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(upper)));
}

TEST(ModelPathIdentityTest, ExistingWindowsUnicodeCaseVariantsRespectDirectorySensitivity) {
  auto root = fl::test::TempPath::CreateTempDir("fl_case_sensitive_unicode_");
  HANDLE directory = ::CreateFileW(root.path().c_str(), FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                                   FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                   FILE_FLAG_BACKUP_SEMANTICS, nullptr);
  ASSERT_NE(directory, INVALID_HANDLE_VALUE);
  fl::ScopeGuard close([&]() noexcept { ::CloseHandle(directory); });
  FILE_CASE_SENSITIVE_INFO info{FILE_CS_FLAG_CASE_SENSITIVE_DIR};
  const bool enabled = ::SetFileInformationByHandle(directory, FileCaseSensitiveInfo, &info, sizeof(info)) != FALSE;
  const auto error = enabled ? ERROR_SUCCESS : ::GetLastError();
  const bool unsupported = error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED;
  if (!enabled && (unsupported || error == ERROR_INVALID_PARAMETER)) {
    GTEST_SKIP() << "filesystem does not support case-sensitive directories";
  }
  ASSERT_TRUE(enabled) << "SetFileInformationByHandle failed: " << error;

  const auto lower = root.path() / u8"caf\u00e9";
  const auto upper = root.path() / u8"CAF\u00c9";
  ASSERT_TRUE(std::filesystem::create_directory(lower));
  ASSERT_TRUE(std::filesystem::create_directory(upper));
  EXPECT_FALSE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(upper)));
  ASSERT_TRUE(std::filesystem::remove(upper));
  EXPECT_FALSE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(upper)));
  ASSERT_TRUE(std::filesystem::remove(lower));
  EXPECT_FALSE(fl::ModelPathsEqual(fl::PathToUtf8(lower), fl::PathToUtf8(upper)));
}

TEST(ModelPathIdentityTest, CaseSensitivePathsKeepSeparateModelsAndPreservedSelections) {
  auto root = fl::test::TempPath::CreateTempDir("fl_case_sensitive_models_");
  HANDLE directory = ::CreateFileW(root.path().c_str(), FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                                   FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                   FILE_FLAG_BACKUP_SEMANTICS, nullptr);
  ASSERT_NE(directory, INVALID_HANDLE_VALUE);
  fl::ScopeGuard close([&]() noexcept { ::CloseHandle(directory); });
  FILE_CASE_SENSITIVE_INFO info{FILE_CS_FLAG_CASE_SENSITIVE_DIR};
  const bool enabled = ::SetFileInformationByHandle(directory, FileCaseSensitiveInfo, &info, sizeof(info)) != FALSE;
  const auto error = enabled ? ERROR_SUCCESS : ::GetLastError();
  if (!enabled && (error == ERROR_INVALID_FUNCTION || error == ERROR_NOT_SUPPORTED || error == ERROR_INVALID_PARAMETER)) {
    GTEST_SKIP() << "filesystem does not support case-sensitive directories";
  }
  ASSERT_TRUE(enabled) << "SetFileInformationByHandle failed: " << error;

  const auto upper_path = root.path() / "Model";
  const auto lower_path = root.path() / "model";
  for (const auto& path : {upper_path, lower_path}) {
    std::filesystem::copy(fl::test::GetTestDataPath("tiny-random-gpt2-fp32-1"), path,
                          std::filesystem::copy_options::recursive);
  }
  const auto upper = fl::PathToUtf8(upper_path);
  const auto lower = fl::PathToUtf8(lower_path);
  CpuOnlyDetector ep;
  fl::test::NullLogger logger;
  fl::ModelLoadManager manager(ep, logger);
  const auto first = manager.LoadModel(upper, "model:1", fl::ExecutionProvider::kCPU);
  const auto second = manager.LoadModel(lower, "model:1", fl::ExecutionProvider::kCPU);
  ASSERT_EQ(first.status, fl::ModelLoadManager::LoadStatus::kSuccess);
  ASSERT_EQ(second.status, fl::ModelLoadManager::LoadStatus::kSuccess);
  ASSERT_NE(first.model, second.model);
  EXPECT_EQ(manager.GetLoadedModel("model:1", upper), first.model);
  EXPECT_EQ(manager.GetLoadedModel("model:1", lower), second.model);
  EXPECT_EQ(manager.LoadModel(upper, "model:1", fl::ExecutionProvider::kCPU).model, first.model);

  auto first_reservation = manager.ReserveLoadedSelection("model:1", upper);
  auto second_reservation = manager.ReserveLoadedSelection("model:1", lower);
  first_reservation->Commit();
  second_reservation->Commit();
  first_reservation.reset();
  second_reservation.reset();
  int observations = 0;
  manager.ReconcileLoadedSelections([&](const std::string& id, const std::string& path) {
    ++observations;
    return manager.IsModelArtifactLoaded(id, path);
  });
  EXPECT_EQ(observations, 2);
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", upper));
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", lower));
  EXPECT_TRUE(manager.PreserveLoadedSelection("model:1", upper, false));
  EXPECT_FALSE(manager.HasPreservedLoadedSelection("model:1", upper));
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", lower));
  EXPECT_TRUE(manager.UnloadModel("model:1", upper));
  EXPECT_EQ(manager.GetLoadedModel("model:1", lower), second.model);
  EXPECT_TRUE(manager.UnloadModel("model:1", lower));
  std::filesystem::remove_all(upper_path);
  std::filesystem::remove_all(lower_path);
  EXPECT_FALSE(manager.PreserveLoadedSelection("model:1", upper, true));
  EXPECT_TRUE(manager.PreserveLoadedSelection("model:1", upper, false));
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", lower));
  EXPECT_FALSE(manager.HasPreservedLoadedSelection("model:1", upper));
}

TEST(ModelPathIdentityTest, PreservedUnicodePathSurvivesLegacyWindowsLocale) {
  const std::string original_locale = std::setlocale(LC_CTYPE, nullptr);
  struct RestoreLocale {
    std::string value;
    ~RestoreLocale() { std::setlocale(LC_CTYPE, value.c_str()); }
  } restore_locale{original_locale};
  ASSERT_NE(std::setlocale(LC_CTYPE, ".1252"), nullptr);

  auto root = fl::test::TempPath::CreateTempDir("fl_unicode_selection_");
  const auto model_path = fl::PathToUtf8(root.path() / u8"caf\u00e9");
  CpuOnlyDetector ep;
  fl::test::NullLogger logger;
  fl::ModelLoadManager manager(ep, logger);
  manager.PreserveLoadedSelection("model:1", model_path, true);

  std::string observed_path;
  manager.ReconcileLoadedSelections([&](const std::string&, const std::string& path) {
    observed_path = path;
    return true;
  });
  EXPECT_NE(observed_path.find("\xc3\xa9"), std::string::npos);
  EXPECT_TRUE(manager.HasPreservedLoadedSelection("model:1", model_path));
}

TEST(ModelPathIdentityTest, MissingWindowsExtendedDrivePathMatchesPlainPath) {
  auto root = fl::test::TempPath::CreateTempDir("fl_extended_model_path_");
  const auto model_path = root.path() / "removed-artifact";
  const auto extended = std::filesystem::path(L"\\\\?\\" + model_path.wstring());
  ASSERT_FALSE(std::filesystem::exists(model_path));
  EXPECT_TRUE(fl::ModelPathsEqual(model_path.string(), extended.string()));
  EXPECT_EQ(fl::NormalizeModelPath(model_path.string()), fl::NormalizeModelPath(extended.string()));
}
#endif

TEST(ModelLoadManagerTest, LoadWithCudaOverride_CudaNotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("test-cpu-model");
  fl::ModelLoadManager mgr(ep, logger);

  EXPECT_THROW({ mgr.LoadModel(dir.path(), "test-cpu-model", fl::ExecutionProvider::kCUDA); }, fl::Exception);
}

TEST(ModelLoadManagerTest, LoadWithCudaOverride_CudaNotAvailable_ErrorMessage) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("test-cpu-model");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "test-cpu-model", fl::ExecutionProvider::kCUDA);
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    std::string msg = e.what();
    EXPECT_NE(msg.find("CUDAExecutionProvider"), std::string::npos);
    EXPECT_NE(msg.find("DownloadAndRegisterEps"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadCudaGpuModel_CudaNotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("phi-4-mini-cuda-gpu");
  fl::ModelLoadManager mgr(ep, logger);

  EXPECT_THROW({ mgr.LoadModel(dir.path(), "phi-4-mini-cuda-gpu"); }, fl::Exception);
}

TEST(ModelLoadManagerTest, LoadCudaGpuModel_CudaNotAvailable_ErrorMessage) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("phi-4-mini-cuda-gpu");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "phi-4-mini-cuda-gpu");
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    std::string msg = e.what();
    EXPECT_NE(msg.find("CUDAExecutionProvider"), std::string::npos);
    EXPECT_NE(msg.find("DownloadAndRegisterEps"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadRuntimeIdWithCudaConfig_CudaNotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("alias-cuda-config", "cuda");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration");
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    EXPECT_NE(std::string(e.what()).find("CUDAExecutionProvider"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadRuntimeIdWithWebGpuConfig_WebGpuNotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("alias-webgpu-config", "WebGPU");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration");
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    EXPECT_NE(std::string(e.what()).find("WebGpuExecutionProvider"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadRuntimeIdWithCudaConfig_CudaAvailable_PreparesCuda) {
  GpuEpDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("alias-cuda-available", "cuda");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration");
  } catch (const fl::Exception& e) {
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }

  EXPECT_EQ(ep.prepared_ep, "CUDAExecutionProvider");
}

TEST(ModelLoadManagerTest, SharedProviderPreparationHandlesTypedCudaLoad) {
  GpuEpDetector ep;
  fl::StderrLogger logger;
  fl::ModelLoadManager mgr(ep, logger);

  mgr.PrepareProviderForModelLoad("CUDAExecutionProvider", "typed-model:1");

  EXPECT_EQ(ep.prepared_ep, "CUDAExecutionProvider");
}

TEST(ModelLoadManagerTest, LoadRuntimeIdWithCanonicalWinMlProvider_NotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("alias-amdgpu-config", "AMDGPUExecutionProvider");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration");
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    EXPECT_NE(std::string(e.what()).find("AMDGPUExecutionProvider"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadAmdGpuConfigAliases_NotAvailable_ThrowsBeforePreparation) {
  for (const auto provider : {"AMDGPU", "amdgpu", "AmDgPuExecutionProvider"}) {
    SCOPED_TRACE(provider);
    CpuOnlyDetector ep;
    fl::StderrLogger logger;
    TempModelDir dir("amdgpu-alias", provider);
    fl::ModelLoadManager mgr(ep, logger);
    try {
      mgr.LoadModel(dir.path(), "local/test-registration");
      FAIL() << "Expected EP guard failure";
    } catch (const fl::Exception& e) {
      EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
      EXPECT_NE(std::string(e.what()).find("AMDGPUExecutionProvider"), std::string::npos);
    }
    EXPECT_TRUE(ep.prepared_ep.empty());
  }
}

TEST(ModelLoadManagerTest, LoadAmdGpuOverride_NotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("amdgpu-override");
  fl::ModelLoadManager mgr(ep, logger);
  try {
    mgr.LoadModel(dir.path(), "local/test-registration", fl::ExecutionProvider::kAMDGPU);
    FAIL() << "Expected EP guard failure";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    EXPECT_NE(std::string(e.what()).find("AMDGPUExecutionProvider"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, LoadAmdGpuConfigOrOverride_PreparesCanonicalProvider) {
  for (const auto override_ep : {fl::ExecutionProvider::kDefault, fl::ExecutionProvider::kAMDGPU}) {
    AmdGpuEpDetector ep;
    fl::StderrLogger logger;
    TempModelDir dir("amdgpu-available",
                     override_ep == fl::ExecutionProvider::kDefault ? "AMDGPUExecutionProvider" : "cuda");
    fl::ModelLoadManager mgr(ep, logger);
    try {
      mgr.LoadModel(dir.path(), "local/test-registration", override_ep);
      FAIL() << "Expected injected preparation failure";
    } catch (const fl::Exception& e) {
      EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
      EXPECT_NE(std::string(e.what()).find("failed to prepare AMDGPUExecutionProvider"), std::string::npos);
    }
    EXPECT_EQ(ep.prepared_ep, "AMDGPUExecutionProvider");
  }
}

TEST(ModelLoadManagerTest, GenericGpuAutoSelectionDoesNotSelectAmdGpu) {
  AmdGpuEpDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("generic-gpu-amdgpu-only");
  fl::ModelLoadManager mgr(ep, logger);
  try {
    mgr.LoadModel(dir.path(), "model-generic-gpu:1");
  } catch (const fl::Exception& e) {
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }
  EXPECT_TRUE(ep.prepared_ep.empty());
}

TEST(ModelLoadManagerTest, GenericGpuTextModelAutoSelectionPrefersCudaThenWebGpu) {
  for (const bool cuda_available : {false, true}) {
    SCOPED_TRACE(cuda_available);
    AmdGpuEpDetector ep;
    if (cuda_available) {
      ep.providers.push_back("CUDAExecutionProvider");
    }
    ep.providers.push_back("WebGpuExecutionProvider");
    fl::StderrLogger logger;
    TempModelDir dir("generic-gpu-priority");
    fl::ModelLoadManager mgr(ep, logger);
    EXPECT_THROW(mgr.LoadModel(dir.path(), "model-generic-gpu:1"), fl::Exception);
    EXPECT_EQ(ep.prepared_ep, cuda_available ? "CUDAExecutionProvider" : "WebGpuExecutionProvider");
  }
}

TEST(ModelLoadManagerTest, GenericGpuMultimodalModelPrefersWebGpuEvenWithCudaAvailable) {
  for (const bool cuda_available : {false, true}) {
    SCOPED_TRACE(cuda_available);
    AmdGpuEpDetector ep;
    ep.providers.push_back("WebGpuExecutionProvider");
    if (cuda_available) {
      ep.providers.push_back("CUDAExecutionProvider");
    }
    fl::StderrLogger logger;
    TempModelDir dir("generic-gpu-priority", "webgpu", "phi3v");
    fl::ModelLoadManager mgr(ep, logger);
    EXPECT_THROW(mgr.LoadModel(dir.path(), "model-generic-gpu:1"), fl::Exception);
    EXPECT_EQ(ep.prepared_ep, "WebGpuExecutionProvider");
  }
}

TEST(ModelLoadManagerTest, LoadGenericGpuModel_ExplicitCudaOverride_StillSelectsCuda) {
  AmdGpuEpDetector ep;
  ep.providers = {"CUDAExecutionProvider", "WebGpuExecutionProvider"};
  fl::StderrLogger logger;
  TempModelDir dir("generic-gpu-explicit-cuda", "webgpu");
  fl::ModelLoadManager mgr(ep, logger);

  EXPECT_THROW(mgr.LoadModel(dir.path(), "model-generic-gpu:1", fl::ExecutionProvider::kCUDA), fl::Exception);
  EXPECT_EQ(ep.prepared_ep, "CUDAExecutionProvider");
}

TEST(ModelLoadManagerTest, LoadRuntimeIdWithFullDmlProviderName_DoesNotRequireDownloadableEp) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("alias-dml-config", "DmlExecutionProvider");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration");
  } catch (const fl::Exception& e) {
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }

  EXPECT_TRUE(ep.prepared_ep.empty());
}

TEST(ModelLoadManagerTest, LoadWithUnknownOverride_ThrowsInvalidArgument) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("unknown-override");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/test-registration", fl::ExecutionProvider::kUnknown);
    FAIL() << "Expected exception";
  } catch (const fl::Exception& e) {
    EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT);
  }
}

TEST(ModelLoadManagerTest, LoadWithCpuOverride_IgnoresCudaConfigAndModelId) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("explicit-cpu", "cuda");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "local/alias-cuda-gpu:0", fl::ExecutionProvider::kCPU);
  } catch (const fl::Exception& e) {
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }

  EXPECT_TRUE(ep.prepared_ep.empty());
}

TEST(ModelLoadManagerTest, LoadOpenVinoNpuModel_NotAvailable_Throws) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("phi-4-mini-openvino-npu");
  fl::ModelLoadManager mgr(ep, logger);

  EXPECT_THROW({ mgr.LoadModel(dir.path(), "phi-4-mini-openvino-npu"); }, fl::Exception);
}

TEST(ModelLoadManagerTest, LoadCpuModel_AlwaysSucceeds_NoEpGuard) {
  CpuOnlyDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("phi-4-mini-cpu");
  fl::ModelLoadManager mgr(ep, logger);

  // This will fail at GenAIModelInstance construction (no real model), not at EP guard.
  // If it threw INVALID_USAGE about EP, the guard is wrong for CPU models.
  try {
    mgr.LoadModel(dir.path(), "phi-4-mini-cpu");
    // If it somehow succeeds (unlikely without real model), that's fine
  } catch (const fl::Exception& e) {
    // Should NOT be an EP guard error
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }
}

TEST(ModelLoadManagerTest, LoadGenericGpuModel_OnlyCudaAvailable_DoesNotOverrideConfiguredProvider) {
  for (const auto provider : {"dml", "webgpu"}) {
    SCOPED_TRACE(provider);
    GpuEpDetector ep;
    fl::StderrLogger logger;
    TempModelDir dir("phi-4-mini-generic-gpu", provider, "phi3v");
    fl::ModelLoadManager mgr(ep, logger);

    try {
      mgr.LoadModel(dir.path(), "phi-4-mini-generic-gpu");
      FAIL() << "Expected exception";
    } catch (const fl::Exception& e) {
      if (std::string_view(provider) == "webgpu") {
        EXPECT_EQ(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
        EXPECT_NE(std::string(e.what()).find("WebGpuExecutionProvider"), std::string::npos);
      } else {
        EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
      }
    }

    EXPECT_TRUE(ep.prepared_ep.empty());
  }
}

TEST(ModelLoadManagerTest, LoadGenericGpuModel_WebGpuAvailable_AutoSelectsWebGpu) {
  WebGpuEpDetector ep;
  fl::StderrLogger logger;
  TempModelDir dir("phi-4-mini-generic-gpu");
  fl::ModelLoadManager mgr(ep, logger);

  try {
    mgr.LoadModel(dir.path(), "phi-4-mini-generic-gpu");
  } catch (const fl::Exception& e) {
    EXPECT_NE(e.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
  }

  EXPECT_EQ(ep.prepared_ep, "WebGpuExecutionProvider");
}

// ---------------------------------------------------------------------------
// Unload-with-live-sessions tests (real model load)
// ---------------------------------------------------------------------------

class ModelLoadManagerUnloadTest : public ::testing::Test {
 protected:
  void SetUp() override {
    model_path_ = fl::test::GetTestModelPath(fl::test::kTestChatModelAlias).string();
    ep_ = std::make_unique<fl::test::CpuOnlyEpDetector>();
    logger_ = std::make_unique<fl::StderrLogger>();
    mgr_ = std::make_unique<fl::ModelLoadManager>(*ep_, *logger_);

    auto result = mgr_->LoadModel(model_path_, fl::test::kTestChatModelAlias);
    ASSERT_EQ(result.status, fl::ModelLoadManager::LoadStatus::kSuccess)
        << "Failed to load test model from: " << model_path_;
    instance_ = result.model;
  }

  std::string model_path_;
  std::unique_ptr<fl::test::CpuOnlyEpDetector> ep_;
  std::unique_ptr<fl::StderrLogger> logger_;
  std::unique_ptr<fl::ModelLoadManager> mgr_;
  fl::GenAIModelInstance* instance_ = nullptr;
};

TEST_F(ModelLoadManagerUnloadTest, UnloadSucceedsWhenNoSessions) {
  ASSERT_EQ(instance_->SessionRefCount(), 0);
  EXPECT_TRUE(mgr_->UnloadModel(fl::test::kTestChatModelAlias));
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), nullptr);
}

TEST_F(ModelLoadManagerUnloadTest, UnloadThrowsWhenSessionsLive) {
  instance_->AcquireSession();
  instance_->AcquireSession();

  EXPECT_THROW(mgr_->UnloadModel(fl::test::kTestChatModelAlias), fl::Exception);
  // Model is still loaded.
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), instance_);

  instance_->ReleaseSession();
  instance_->ReleaseSession();
}

TEST_F(ModelLoadManagerUnloadTest, UnloadFailsWhenInUseAndSucceedsAfterSessionsReleased) {
  instance_->AcquireSession();
  EXPECT_THROW(mgr_->UnloadModel(fl::test::kTestChatModelAlias), fl::Exception);

  instance_->ReleaseSession();
  ASSERT_EQ(instance_->SessionRefCount(), 0);

  EXPECT_TRUE(mgr_->UnloadModel(fl::test::kTestChatModelAlias));
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), nullptr);
}

TEST_F(ModelLoadManagerUnloadTest, SameIdUsesCanonicalPathForIndependentLoadLookupAndUnload) {
  const auto equivalent_path = std::filesystem::path(model_path_) / ".";
  const auto copy = fl::test::TempPath::CreateTempDir();
  const auto different_path = copy.path() / "model";
  std::filesystem::copy(fl::test::GetTestDataPath("tiny-paged-attention"), different_path,
                        std::filesystem::copy_options::recursive);

  const auto idempotent = mgr_->LoadModel(equivalent_path.string(), fl::test::kTestChatModelAlias);
  EXPECT_EQ(idempotent.status, fl::ModelLoadManager::LoadStatus::kModelAlreadyLoaded);
  EXPECT_EQ(idempotent.model, instance_);

  const auto other = mgr_->LoadModel(different_path.string(), fl::test::kTestChatModelAlias);
  ASSERT_EQ(other.status, fl::ModelLoadManager::LoadStatus::kSuccess);
  EXPECT_NE(other.model, instance_);
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias, different_path.string()), other.model);
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias, equivalent_path.string()), instance_);
  EXPECT_THROW(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), fl::Exception);
  EXPECT_THROW(mgr_->UnloadModel(fl::test::kTestChatModelAlias), fl::Exception);

  {
    auto session = mgr_->AcquireSessionModel(fl::test::kTestChatModelAlias, different_path.string());
    EXPECT_EQ(other.model->SessionRefCount(), 1);
    EXPECT_EQ(instance_->SessionRefCount(), 0);
    EXPECT_TRUE(mgr_->UnloadModel(fl::test::kTestChatModelAlias, equivalent_path.string()));
    EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), other.model);
    EXPECT_THROW(mgr_->UnloadModel(fl::test::kTestChatModelAlias, different_path.string()), fl::Exception);
  }
  EXPECT_TRUE(mgr_->UnloadModel(fl::test::kTestChatModelAlias, different_path.string()));
  EXPECT_EQ(mgr_->GetLoadedModel(fl::test::kTestChatModelAlias), nullptr);
}

TEST(ModelLoadManagerTest, LoadedConfigSnapshotRequiresMatchingIdAndPathAndSurvivesUnload) {
  fl::test::FakeServiceBindings bindings;
  auto& manager = bindings.model_load_manager;
  const auto model_path = fl::test::GetTestDataPath("tiny-paged-attention");
  ASSERT_TRUE(std::filesystem::exists(model_path));
  ASSERT_EQ(manager.LoadModel(model_path.string(), "snapshot-model:1").status,
            fl::ModelLoadManager::LoadStatus::kSuccess);
  const auto equivalent_path = model_path / ".";
  const auto snapshot = manager.GetLoadedModelState("snapshot-model:1", equivalent_path.string());
  ASSERT_TRUE(snapshot.has_value());
  ASSERT_TRUE(snapshot->config.model.has_value());
  ASSERT_TRUE(snapshot->config.search.has_value());
  EXPECT_EQ(snapshot->config.model->context_length, 1024);
  EXPECT_EQ(snapshot->config.search->max_length, 128);
  EXPECT_EQ(snapshot->config.GetChatBackendKind(), fl::ChatBackendKind::kEngine);
  ASSERT_TRUE(snapshot->context_length.has_value());
  EXPECT_EQ(*snapshot->context_length, 1024u);
  EXPECT_EQ(snapshot->model_path, fl::NormalizeModelPath(model_path.string()));
  auto* instance = manager.GetLoadedModel("snapshot-model:1");
  ASSERT_NE(instance, nullptr);
  EXPECT_EQ(instance->SessionRefCount(), 0);
  const auto* engine = instance->GetChatEngine();
  ASSERT_NE(engine, nullptr);
  EXPECT_EQ(engine->MaxRequestLength(), 1024u);
  EXPECT_EQ(*snapshot->context_length, engine->MaxRequestLength());
  EXPECT_FALSE(manager.GetLoadedModelState("unknown-model:1", model_path.string()).has_value());
  EXPECT_FALSE(manager.GetLoadedModelState("snapshot-model:1", model_path.parent_path().string()).has_value());

  EXPECT_TRUE(manager.UnloadModel("snapshot-model:1"));
  EXPECT_FALSE(manager.GetLoadedModelState("snapshot-model:1", model_path.string()).has_value());
  EXPECT_EQ(snapshot->config.model->context_length, 1024);
  EXPECT_EQ(snapshot->config.search->max_length, 128);
  EXPECT_EQ(*snapshot->context_length, 1024u);
  EXPECT_EQ(snapshot->model_path, fl::NormalizeModelPath(model_path.string()));
}

TEST(ModelLoadManagerTest, SessionConstructionReferenceRejectsUnloadUntilAcquisitionCompletes) {
  fl::test::FakeServiceBindings bindings;
  auto& manager = bindings.model_load_manager;
  const auto path = fl::test::GetTestDataPath("tiny-paged-attention");
  ASSERT_EQ(manager.LoadModel(path.string(), "session-admission:1").status,
            fl::ModelLoadManager::LoadStatus::kSuccess);
  EXPECT_FALSE(manager.AcquireSessionModel("missing:1", path.string()));
  EXPECT_FALSE(manager.AcquireSessionModel("session-admission:1", (path / "other").string()));
  {
    auto admitted = manager.AcquireSessionModel("session-admission:1", path.string());
    ASSERT_TRUE(admitted);
    EXPECT_EQ(admitted->SessionRefCount(), 1);
    EXPECT_THROW(manager.UnloadModel("session-admission:1", path.string()), fl::Exception);
  }

  EXPECT_TRUE(manager.UnloadModel("session-admission:1", path.string()));
  EXPECT_FALSE(manager.AcquireSessionModel("session-admission:1", path.string()));
}
