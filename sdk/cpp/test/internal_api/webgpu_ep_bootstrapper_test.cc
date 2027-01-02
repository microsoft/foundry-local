// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "ep_detection/webgpu_ep_bootstrapper.h"

#include "ep_detection/ep_bundle_installer.h"
#include "ep_detection/ep_detector.h"
#include "internal_api/ep_bundle_test_helpers.h"
#include "internal_api/test_helpers.h"
#include "logger.h"
#include "util/scope_guard.h"
#include "util/utf8_path.h"
#include "utils.h"
#include "utils/scoped_environment_variable.h"
#include "utils/temp_path.h"

#include <foundry_local/foundry_local_cpp.h>
#include <gtest/gtest.h>
#include <onnxruntime_c_api.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#undef GetEnvironmentVariable
#undef SetEnvironmentVariable
#endif

namespace fl {

namespace {

constexpr const char* kOverrideEnv = "FOUNDRY_LOCAL_WEBGPU_EP_LIBRARY";
constexpr const char* kScopedEnvironmentVariableTestEnv = "FOUNDRY_LOCAL_SCOPED_ENVIRONMENT_VARIABLE_TEST";
constexpr const char* kLockFileName = "webgpu-ep.lock";

using test::AsBytes;
using test::FakeDownloads;
using test::FindGenerationWithPrefix;
using test::HashOf;
using test::ReadFile;

EpBundleManifest MakeRawManifest(const std::string& bundle_id, const std::string& url) {
  const auto payload = AsBytes(bundle_id + "-provider");

  EpBundleManifest manifest;
  manifest.bundle_id = bundle_id;
  manifest.provider_relative_path = "provider.so";
  manifest.artifacts = {EpBundleArtifact{.id = "provider",
                                         .url = url,
                                         .is_archive = false,
                                         .archive_sha256 = "",
                                         .extracted_files = {},
                                         .ignored_archive_paths = {},
                                         .archive_max_bytes = 0,
                                         .raw_relative_path = "provider.so",
                                         .raw_sha256 = HashOf(payload),
                                         .raw_max_bytes = 1024}};
  return manifest;
}

struct BuiltInEpInventory {
  OrtApi api = *OrtGetApiBase()->GetApi(ORT_API_VERSION);
  const char* name = "WebGpuExecutionProvider";
  OrtHardwareDeviceType type = OrtHardwareDeviceType_GPU;
  size_t count = 1;
  bool query_fails = false;
  const OrtEpDevice* device = reinterpret_cast<const OrtEpDevice*>(this);

  BuiltInEpInventory() {
    api.GetEpDevices = [](const OrtEnv* env, const OrtEpDevice* const** devices, size_t* count) noexcept -> OrtStatus* {
      const auto& inventory = *reinterpret_cast<const BuiltInEpInventory*>(env);
      if (inventory.query_fails) {
        return inventory.api.CreateStatus(ORT_FAIL, "device query failed");
      }

      *devices = &inventory.device;
      *count = inventory.count;
      return nullptr;
    };
    api.EpDevice_EpName = [](const OrtEpDevice* device) noexcept {
      return reinterpret_cast<const BuiltInEpInventory*>(device)->name;
    };
    api.EpDevice_Device = [](const OrtEpDevice* device) noexcept {
      return reinterpret_cast<const OrtHardwareDevice*>(device);
    };
    api.HardwareDevice_Type = [](const OrtHardwareDevice* device) noexcept {
      return reinterpret_cast<const BuiltInEpInventory*>(device)->type;
    };
  }

  OrtEnv& Env() { return *reinterpret_cast<OrtEnv*>(this); }
};

#ifdef _WIN32
// Mirrors GenAI's qwen3.5 replay path (#1381): an env-level CopyTensors initializes the WebGPU plugin's data transfer
// on the registration the manager owns. Also returns how many WebGPU EP devices the shared OrtEnv lists per hardware
// device so callers can detect the same plugin being registered more than once.
size_t CopyThroughSharedWebGpuEnvironment() {
  const OrtApi& api = *OrtGetApiBase()->GetApi(ORT_API_VERSION);
  const auto check = [&api](OrtStatus* status) {
    if (status != nullptr) {
      const std::string message = api.GetErrorMessage(status);
      api.ReleaseStatus(status);
      ADD_FAILURE() << message;
      return false;
    }

    return true;
  };

  OrtEnv* env = nullptr;
  if (!check(api.CreateEnv(ORT_LOGGING_LEVEL_WARNING, "webgpu-lifecycle-test", &env))) {
    return 0;
  }

  ScopeGuard release_env([&]() noexcept { api.ReleaseEnv(env); });
  const OrtEpDevice* const* devices = nullptr;
  size_t device_count = 0;
  if (!check(api.GetEpDevices(env, &devices, &device_count))) {
    return 0;
  }

  const OrtEpDevice* webgpu = nullptr;
  std::vector<const OrtHardwareDevice*> hardware;
  size_t max_per_hardware = 0;
  for (size_t i = 0; i < device_count; ++i) {
    if (std::string_view(api.EpDevice_EpName(devices[i])) != "WebGpuExecutionProvider") {
      continue;
    }

    webgpu = webgpu != nullptr ? webgpu : devices[i];
    hardware.push_back(api.EpDevice_Device(devices[i]));
    max_per_hardware = std::max<size_t>(max_per_hardware, std::count(hardware.begin(), hardware.end(), hardware.back()));
  }

  if (webgpu == nullptr) {
    ADD_FAILURE() << "WebGPU EP device is not registered";
    return 0;
  }

  OrtAllocator* gpu_allocator = nullptr;
  OrtAllocator* cpu_allocator = nullptr;
  const OrtMemoryInfo* gpu_memory = api.EpDevice_MemoryInfo(webgpu, OrtDeviceMemoryType_DEFAULT);
  if (gpu_memory == nullptr || !check(api.GetSharedAllocator(env, gpu_memory, &gpu_allocator)) ||
      gpu_allocator == nullptr || !check(api.GetAllocatorWithDefaultOptions(&cpu_allocator))) {
    ADD_FAILURE() << "WebGPU shared allocator is unavailable";
    return max_per_hardware;
  }

  const int64_t shape[] = {4};
  OrtValue* cpu_value = nullptr;
  OrtValue* gpu_value = nullptr;
  ScopeGuard release_values([&]() noexcept {
    api.ReleaseValue(gpu_value);
    api.ReleaseValue(cpu_value);
  });
  if (check(api.CreateTensorAsOrtValue(cpu_allocator, shape, 1, ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &cpu_value)) &&
      check(api.CreateTensorAsOrtValue(gpu_allocator, shape, 1, ONNX_TENSOR_ELEMENT_DATA_TYPE_FLOAT, &gpu_value))) {
    float* data = nullptr;
    if (check(api.GetTensorMutableData(cpu_value, reinterpret_cast<void**>(&data)))) {
      std::fill(data, data + 4, 1.0f);
      const OrtValue* sources[] = {cpu_value};
      OrtValue* destinations[] = {gpu_value};
      check(api.CopyTensors(env, sources, destinations, nullptr, 1));
    }
  }

  return max_per_hardware;
}
#endif

}  // namespace

#ifdef _WIN32
TEST(WebGpuManagerLifecycleTest, ReleasesAndRecreatesAfterModelLoad) {
  const auto provider_path = Utils::GetPathEnv(kOverrideEnv);
  if (!provider_path || provider_path->empty()) {
    GTEST_SKIP() << "Set FOUNDRY_LOCAL_WEBGPU_EP_LIBRARY to a local WebGPU provider to run this test";
  }

  ASSERT_TRUE(std::filesystem::is_regular_file(PathFromUtf8(*provider_path))) << *provider_path;
  const auto model_path = PathFromUtf8(FOUNDRY_LOCAL_TEST_DATA_DIR) / "tiny-random-gpt2-fp32-1";
  ASSERT_TRUE(std::filesystem::exists(model_path / "genai_config.json"));

  static std::atomic<uint64_t> sequence{0};
  const auto scratch = PathFromUtf8(FOUNDRY_LOCAL_TEST_SCRATCH_DIR);
  ASSERT_TRUE(scratch.is_absolute());
  std::filesystem::create_directories(scratch);
  ASSERT_FALSE(std::filesystem::is_symlink(scratch));
  std::filesystem::path root;
  do {
    root = scratch / ("webgpu-lifecycle-" + std::to_string(test::CurrentPid()) + "-" +
                      std::to_string(sequence.fetch_add(1)));
  } while (!std::filesystem::create_directory(root));

  ScopeGuard cleanup([&]() noexcept {
    std::error_code error;
    std::filesystem::remove_all(root, error);
  });

  for (const bool unload_before_release : {false, true}) {
    SCOPED_TRACE(unload_before_release ? "explicit unload" : "manager unload");
    const auto cycle_dir = root / (unload_before_release ? "explicit" : "manager");
    foundry_local::Configuration config("webgpu-lifecycle-test");
    config.SetAppDataDir(PathToUtf8(cycle_dir / "app"))
        .SetModelCacheDir(PathToUtf8(cycle_dir / "models"))
        .SetDisableNonessentialTelemetry(true);
    foundry_local::Manager manager(std::move(config));
    manager.DownloadAndRegisterEps({"WebGpuExecutionProvider"});
    const auto eps = manager.GetDiscoverableEps();
    ASSERT_TRUE(std::any_of(eps.begin(), eps.end(), [](const auto& ep) {
      return ep.name == "WebGpuExecutionProvider" && ep.is_registered;
    }));

    foundry_local::ModelInfo metadata;
    metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "chat-completion")
        .SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_DEVICE_TYPE_STR, "GPU")
        .SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_EP_STR, "WebGPU");
    auto model = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL)
                     .RegisterModel(PathToUtf8(model_path), "webgpu-lifecycle:1", metadata);
    ASSERT_NE(model, nullptr);
    model->Load();
    ASSERT_TRUE(model->IsLoaded());
    EXPECT_EQ(CopyThroughSharedWebGpuEnvironment(), 1u) << "WebGPU EP devices per hardware device";
    if (unload_before_release) {
      model->Unload();
      EXPECT_FALSE(model->IsLoaded());
    }
  }
}
#endif

TEST(BuiltInWebGpuEpBootstrapperTest, DiscoveryAndRepeatedRegistrationUseBuiltInProviderWithoutInstalling) {
  BuiltInEpInventory inventory;
  test::NullLogger logger;
  auto root = test::TempPath::CreateTempDir("fl_builtin_webgpu_");
  test::ScopedEnvironmentVariable override(kOverrideEnv, (root.path() / "missing-provider").string());
  auto bootstrapper = std::make_unique<BuiltInWebGpuEpBootstrapper>(inventory.api, inventory.Env(), logger);
  auto* builtin = bootstrapper.get();
  std::vector<std::unique_ptr<IEpBootstrapper>> bootstrappers;
  bootstrappers.push_back(std::move(bootstrapper));
  EpDetector detector(inventory.api, inventory.Env(), std::move(bootstrappers), logger,
                      test::TestTelemetrySink());

  ASSERT_EQ(detector.GetDiscoverableEps().size(), 1u);
  EXPECT_TRUE(detector.GetDiscoverableEps()[0].is_registered);
  EXPECT_TRUE(detector.GetDiscoverableEpsCApi()[0].is_registered);
  EXPECT_TRUE(detector.PrepareForModelLoad("WebGpuExecutionProvider"));
  const std::vector<std::string> names{"WebGpuExecutionProvider"};
  for (int attempt = 0; attempt < 2; ++attempt) {
    auto result = detector.DownloadAndRegisterEps(&names, nullptr);
    EXPECT_TRUE(result.success);
    EXPECT_EQ(result.registered_eps, names);
  }

  bool downloaded = true;
  EXPECT_TRUE(builtin->DownloadAndRegister(true, nullptr, logger, &downloaded));
  EXPECT_FALSE(downloaded);
  auto result = detector.DownloadAndRegisterEps(&names, [](const std::string& name, float percent) {
    EXPECT_EQ(name, "WebGpuExecutionProvider");
    EXPECT_EQ(percent, 100.0f);
    return false;
  });
  EXPECT_FALSE(result.success);
  EXPECT_TRUE(result.cancelled);
  EXPECT_TRUE(detector.GetDiscoverableEps()[0].is_registered);
  EXPECT_TRUE(detector.GetDiscoverableEpsCApi()[0].is_registered);
  EXPECT_TRUE(std::filesystem::is_empty(root.path()));
}

TEST(BuiltInWebGpuEpBootstrapperTest, MissingOrNonGpuProviderStaysUnavailableWithoutPluginFallback) {
  test::NullLogger logger;
  for (int scenario = 0; scenario < 3; ++scenario) {
    BuiltInEpInventory inventory;
    if (scenario == 0) {
      inventory.count = 0;
    } else if (scenario == 1) {
      inventory.name = "CoreMLExecutionProvider";
    } else {
      inventory.type = OrtHardwareDeviceType_CPU;
    }

    std::vector<std::unique_ptr<IEpBootstrapper>> bootstrappers;
    bootstrappers.push_back(std::make_unique<BuiltInWebGpuEpBootstrapper>(inventory.api, inventory.Env(), logger));
    EpDetector detector(inventory.api, inventory.Env(), std::move(bootstrappers), logger,
                        test::TestTelemetrySink());
    EXPECT_FALSE(detector.GetDiscoverableEps()[0].is_registered);
    EXPECT_FALSE(detector.GetDiscoverableEpsCApi()[0].is_registered);
    EXPECT_FALSE(detector.PrepareForModelLoad("WebGpuExecutionProvider"));
    const auto result = detector.DownloadAndRegisterEps(nullptr, nullptr);
    EXPECT_FALSE(result.success);
    EXPECT_EQ(result.failed_eps, std::vector<std::string>{"WebGpuExecutionProvider"});
    EXPECT_FALSE(detector.GetDiscoverableEps()[0].is_registered);
    EXPECT_FALSE(detector.GetDiscoverableEpsCApi()[0].is_registered);
  }
}

TEST(BuiltInWebGpuEpBootstrapperTest, DeviceQueryFailureDoesNotClaimAvailability) {
  BuiltInEpInventory inventory;
  inventory.query_fails = true;
  test::NullLogger logger;
  BuiltInWebGpuEpBootstrapper bootstrapper(inventory.api, inventory.Env(), logger);
  EXPECT_FALSE(bootstrapper.IsRegistered());
  bool downloaded = true;
  EXPECT_FALSE(bootstrapper.DownloadAndRegister(true, nullptr, logger, &downloaded));
  EXPECT_FALSE(downloaded);
}

TEST(WebGpuEpBootstrapperTest, PlatformSupportMatchesPublishedBundles) {
#if (defined(_WIN32) && (defined(_M_ARM64) || defined(_M_X64))) || (defined(__APPLE__) && defined(__aarch64__))
  EXPECT_TRUE(WebGpuEpBootstrapper::IsSupportedPlatform());
#else
  EXPECT_FALSE(WebGpuEpBootstrapper::IsSupportedPlatform());
#endif
}

TEST(WebGpuEpBootstrapperTest, ScopedEnvironmentVariableRestoresExistingValue) {
  test::ScopedEnvironmentVariable restore_original(kScopedEnvironmentVariableTestEnv, "before");

  {
    test::ScopedEnvironmentVariable environment(kScopedEnvironmentVariableTestEnv, "during");
    EXPECT_EQ(test::GetEnvironmentVariable(kScopedEnvironmentVariableTestEnv), "during");
  }

  EXPECT_EQ(test::GetEnvironmentVariable(kScopedEnvironmentVariableTestEnv), "before");
}

TEST(WebGpuEpBootstrapperTest, ScopedEnvironmentVariableRestoresUnsetValue) {
  test::ScopedEnvironmentVariable restore_original(kScopedEnvironmentVariableTestEnv, "before");
  test::SetEnvironmentVariable(kScopedEnvironmentVariableTestEnv, std::nullopt);

  {
    test::ScopedEnvironmentVariable environment(kScopedEnvironmentVariableTestEnv, "during");
    EXPECT_EQ(test::GetEnvironmentVariable(kScopedEnvironmentVariableTestEnv), "during");
  }

  EXPECT_EQ(test::GetEnvironmentVariable(kScopedEnvironmentVariableTestEnv), std::nullopt);
}

TEST(WebGpuEpBootstrapperTest, OverrideRegistersUsingExistingProviderConvention) {
  auto root = test::TempPath::CreateTempDir("fl_webgpu_bootstrapper_");
  const auto provider_path = root.path() / "custom_webgpu_provider";
  std::ofstream(provider_path, std::ios::binary) << "test provider";
  test::ScopedEnvironmentVariable override(kOverrideEnv, provider_path.string());

  std::string registered_name;
  std::filesystem::path registered_path;
  int registration_count = 0;
  auto register_ep = [&](const std::string& name, const std::filesystem::path& path) {
    registered_name = name;
    registered_path = path;
    ++registration_count;
    return true;
  };
  WebGpuEpBootstrapper bootstrapper(root.string(), register_ep);
  StderrLogger logger;
  std::vector<std::pair<std::string, float>> progress;

  EXPECT_TRUE(bootstrapper.DownloadAndRegister(
      false,
      [&](const std::string& name, float percent) {
        progress.emplace_back(name, percent);
        return true;
      },
      logger));

  EXPECT_TRUE(bootstrapper.IsRegistered());
  EXPECT_EQ(registered_name, "Foundry.WebGPU");
  EXPECT_EQ(registered_path, std::filesystem::absolute(provider_path));
  EXPECT_EQ(registration_count, 1);
  ASSERT_EQ(progress.size(), 2u);
  EXPECT_EQ(progress[0], std::make_pair(std::string("WebGpuExecutionProvider"), kEpReadyToRegisterProgress));
  EXPECT_EQ(progress[1], std::make_pair(std::string("WebGpuExecutionProvider"), 100.0f));

  progress.clear();
  EXPECT_TRUE(bootstrapper.DownloadAndRegister(
      false,
      [&](const std::string& name, float percent) {
        progress.emplace_back(name, percent);
        return true;
      },
      logger));

  EXPECT_EQ(registration_count, 1);
  ASSERT_EQ(progress.size(), 1u);
  EXPECT_EQ(progress[0], std::make_pair(std::string("WebGpuExecutionProvider"), 100.0f));
}

TEST(WebGpuEpBootstrapperTest, HandlesUnicodeOverrideAndInstallDirectories) {
  auto root = test::TempPath::CreateTempDir("fl_unicode_webgpu_");
  const auto unicode_root = root.path() / u8"caf\u00e9-\u6f22\U0001f600";
  std::filesystem::create_directories(unicode_root);
  const auto provider_path = unicode_root / "override-provider";
  std::ofstream(provider_path, std::ios::binary) << "test provider";
#ifdef _WIN32
  constexpr auto name = L"FOUNDRY_LOCAL_WEBGPU_EP_LIBRARY";
  ::SetLastError(ERROR_SUCCESS);
  const auto size = ::GetEnvironmentVariableW(name, nullptr, 0);
  const bool existed = size != 0 || ::GetLastError() != ERROR_ENVVAR_NOT_FOUND;
  std::wstring original(size, L'\0');
  if (size != 0) {
    original.resize(::GetEnvironmentVariableW(name, original.data(), size));
  }
  ScopeGuard restore([&]() noexcept { ::SetEnvironmentVariableW(name, existed ? original.c_str() : nullptr); });
  ASSERT_TRUE(::SetEnvironmentVariableW(name, provider_path.c_str()));
#else
  test::ScopedEnvironmentVariable override(kOverrideEnv, PathToUtf8(provider_path));
#endif

  std::filesystem::path registered;
  auto register_ep = [&](const std::string&, const std::filesystem::path& path) {
    registered = path;
    return true;
  };
  test::NullLogger logger;
  WebGpuEpBootstrapper overridden(PathToUtf8(unicode_root / "unused"), register_ep);
  ASSERT_TRUE(overridden.DownloadAndRegister(false, nullptr, logger));
  EXPECT_EQ(registered, std::filesystem::absolute(provider_path));

#ifdef _WIN32
  ASSERT_TRUE(::SetEnvironmentVariableW(name, nullptr));
#else
  test::SetEnvironmentVariable(kOverrideEnv, std::nullopt);
#endif
  FakeDownloads downloads;
  const std::string url = "https://example.test/unicode-provider";
  downloads.SetSequence(url, {AsBytes("unicode-bundle-provider")});
  const auto manifest = MakeRawManifest("unicode-bundle", url);
  const auto install_root = unicode_root / "install";
  const auto load_manifest = [manifest] { return std::optional<EpBundleManifest>(manifest); };
  WebGpuEpBootstrapper installed(PathToUtf8(install_root), register_ep, load_manifest, downloads.AsFn());
  ASSERT_TRUE(installed.DownloadAndRegister(false, nullptr, logger));
  EXPECT_TRUE(std::filesystem::is_regular_file(registered));
  EXPECT_TRUE(std::filesystem::exists(install_root / "active"));
}

TEST(WebGpuEpBootstrapperTest, OverrideCancellationBeforeRegistrationReturnsFalse) {
  auto root = test::TempPath::CreateTempDir("fl_webgpu_bootstrapper_");
  const auto provider_path = root.path() / "custom_webgpu_provider";
  std::ofstream(provider_path, std::ios::binary) << "test provider";
  test::ScopedEnvironmentVariable override(kOverrideEnv, provider_path.string());

  int registration_count = 0;
  WebGpuEpBootstrapper bootstrapper(root.string(), [&](const std::string&, const std::filesystem::path&) {
    ++registration_count;
    return true;
  });
  StderrLogger logger;

  EXPECT_FALSE(bootstrapper.DownloadAndRegister(
      false, [](const std::string&, float percent) { return percent != kEpReadyToRegisterProgress; }, logger));
  EXPECT_FALSE(bootstrapper.IsRegistered());
  EXPECT_EQ(registration_count, 0);
}

TEST(WebGpuEpBootstrapperTest, BundleActivationFailurePreventsRegistration) {
  auto root = test::TempPath::CreateTempDir("fl_webgpu_bootstrapper_");
  FakeDownloads downloads;
  downloads.SetSequence("https://example.test/provider-v1.so", {AsBytes("bundle-v1-provider")});
  const auto manifest = MakeRawManifest("bundle-v1", "https://example.test/provider-v1.so");

  std::filesystem::create_directories(root.path());
  std::filesystem::create_directory(root.path() / "active");
  {
    std::ofstream(root.path() / "active" / "blocker") << "x";
  }

  int registration_count = 0;
  test::NullLogger logger;
  WebGpuEpBootstrapper bootstrapper(
      root.string(),
      [&](const std::string&, const std::filesystem::path&) {
        ++registration_count;
        return true;
      },
      [manifest] { return std::optional<EpBundleManifest>(manifest); },
      downloads.AsFn());

  EXPECT_FALSE(bootstrapper.DownloadAndRegister(false, /*progress_cb=*/nullptr, logger));
  EXPECT_EQ(registration_count, 0);
  EXPECT_FALSE(bootstrapper.IsRegistered());
  EXPECT_TRUE(std::filesystem::is_directory(root.path() / "active"));
}

TEST(WebGpuEpBootstrapperTest, BundleRegistrationFailureRollsBackToPreviousGeneration) {
  auto root = test::TempPath::CreateTempDir("fl_webgpu_bootstrapper_");
  FakeDownloads downloads;
  downloads.SetSequence("https://example.test/provider-v1.so", {AsBytes("bundle-v1-provider")});
  downloads.SetSequence("https://example.test/provider-v2.so", {AsBytes("bundle-v2-provider")});
  const auto manifest_v1 = MakeRawManifest("bundle-v1", "https://example.test/provider-v1.so");
  const auto manifest_v2 = MakeRawManifest("bundle-v2", "https://example.test/provider-v2.so");
  test::NullLogger logger;

  ASSERT_TRUE(test::InstallAndFinalize(root.path(), kLockFileName, "WebGPU EP", manifest_v1, downloads.AsFn(), logger)
                  .has_value());
  const auto active_v1 = ReadFile(root.path() / "active");

  int registration_count = 0;
  WebGpuEpBootstrapper bootstrapper(
      root.string(),
      [&](const std::string&, const std::filesystem::path&) {
        ++registration_count;
        return false;
      },
      [manifest_v2] { return std::optional<EpBundleManifest>(manifest_v2); },
      downloads.AsFn());

  EXPECT_FALSE(bootstrapper.DownloadAndRegister(false, /*progress_cb=*/nullptr, logger));
  EXPECT_EQ(registration_count, 1);
  EXPECT_FALSE(bootstrapper.IsRegistered());
  EXPECT_EQ(ReadFile(root.path() / "active"), active_v1);
  EXPECT_TRUE(std::filesystem::exists(root.path() / "bundles" / active_v1));

  const auto candidate_v2 = FindGenerationWithPrefix(root.path() / "bundles", "bundle-v2-");
  ASSERT_TRUE(candidate_v2.has_value());
  EXPECT_TRUE(std::filesystem::exists(root.path() / "bundles" / *candidate_v2));
}

TEST(WebGpuEpBootstrapperTest, SuccessfulBundleRegistrationFinalizesPreviousGenerationCleanup) {
  auto root = test::TempPath::CreateTempDir("fl_webgpu_bootstrapper_");
  FakeDownloads downloads;
  downloads.SetSequence("https://example.test/provider-v1.so", {AsBytes("bundle-v1-provider")});
  downloads.SetSequence("https://example.test/provider-v2.so", {AsBytes("bundle-v2-provider")});
  const auto manifest_v1 = MakeRawManifest("bundle-v1", "https://example.test/provider-v1.so");
  const auto manifest_v2 = MakeRawManifest("bundle-v2", "https://example.test/provider-v2.so");
  test::NullLogger logger;

  ASSERT_TRUE(test::InstallAndFinalize(root.path(), kLockFileName, "WebGPU EP", manifest_v1, downloads.AsFn(), logger)
                  .has_value());
  const auto active_v1 = ReadFile(root.path() / "active");

  int registration_count = 0;
  std::filesystem::path registered_path;
  WebGpuEpBootstrapper bootstrapper(
      root.string(),
      [&](const std::string&, const std::filesystem::path& path) {
        ++registration_count;
        registered_path = path;
        return true;
      },
      [manifest_v2] { return std::optional<EpBundleManifest>(manifest_v2); },
      downloads.AsFn());

  bool downloaded = false;
  EXPECT_TRUE(bootstrapper.DownloadAndRegister(false, /*progress_cb=*/nullptr, logger, &downloaded));
  EXPECT_TRUE(downloaded);
  EXPECT_EQ(registration_count, 1);
  EXPECT_TRUE(bootstrapper.IsRegistered());
  EXPECT_EQ(registered_path.filename(), "provider.so");

  const auto active_v2 = ReadFile(root.path() / "active");
  EXPECT_TRUE(active_v2.starts_with("bundle-v2-"));
  EXPECT_FALSE(std::filesystem::exists(root.path() / "bundles" / active_v1));
  EXPECT_TRUE(std::filesystem::exists(root.path() / "bundles" / active_v2));

  auto register_ep = [](const std::string&, const std::filesystem::path&) { return true; };
  auto manifest_factory = [manifest_v2] { return std::optional<EpBundleManifest>(manifest_v2); };
  WebGpuEpBootstrapper restarted(root.string(), register_ep, manifest_factory, downloads.AsFn());
  downloaded = true;
  EXPECT_TRUE(restarted.DownloadAndRegister(false, /*progress_cb=*/nullptr, logger, &downloaded));
  EXPECT_FALSE(downloaded);
  EXPECT_EQ(downloads.CallCount("https://example.test/provider-v2.so"), 1);
}

}  // namespace fl
