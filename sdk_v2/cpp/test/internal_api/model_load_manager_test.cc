// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "inferencing/model_load_manager.h"

#include "ep_detection/ep_detector.h"
#include "exception.h"
#include "inferencing/generative/chat/onnx_chat_engine.h"
#include "inferencing/generative/genai_model_instance.h"
#include "internal_api/test_helpers.h"
#include "internal_api/test_model_cache.h"
#include "logger.h"
#include "model_info.h"
#include "util/path_safety.h"
#include "utils/temp_path.h"

#include <gtest/gtest.h>

#include <filesystem>
#include <fstream>
#include <optional>
#include <string>
#include <utility>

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

class CapacityGpuEpDetector final : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {{"GPU", {"CUDAExecutionProvider", "WebGpuExecutionProvider"}}};
  }

  std::vector<fl::ExecutionTarget> GetExecutionTargets() const override {
    return {{"CUDAExecutionProvider", 99, "GPU", {cuda_fits ? 24u : 8u}},
            {"WebGpuExecutionProvider", 77, "GPU", {webgpu_fits ? 24u : 8u}}};
  }

  bool PrepareForModelLoad(std::string_view provider) override {
    prepared = provider;
    return false;
  }

  bool cuda_fits = true;
  bool webgpu_fits = true;
  std::string prepared;
};

class RoutingEpDetector final : public fl::IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    std::map<std::string, std::vector<std::string>> providers;
    for (const auto& target : targets) {
      providers[target.device_type].push_back(target.provider);
    }

    return providers;
  }

  std::vector<fl::ExecutionTarget> GetExecutionTargets() const override { return targets; }

  bool PrepareForModelLoad(std::string_view provider) override {
    prepared = provider;
    return false;
  }

  std::vector<fl::ExecutionTarget> targets;
  std::string prepared;
};

class RoutingLogger final : public fl::ILogger {
 public:
  void Log(fl::LogLevel, std::string_view message) override { messages.append(message).append("\n"); }
  std::string messages;
};

/// Creates a minimal model directory with a dummy genai_config.json.
/// Cleans up on destruction.
class TempModelDir {
 public:
  explicit TempModelDir(const std::string& model_name,
                        const std::string& provider = "",
                        const std::string& model_type = "phi3",
                        const std::string& provider_options = "{}")
      : root_(fl::test::TempPath::CreateTempDir("fl_model_load_" + model_name + "_")), path_(root_.string()) {
    // Write a minimal genai_config.json
    std::ofstream config(std::filesystem::path(path_) / "genai_config.json");
    if (provider.empty()) {
      config << R"({"model": {"type": ")" << model_type << R"("}})";
    } else {
      config << R"({"model":{"type":")" << model_type << R"(","decoder":{"session_options":{"provider_options":[{")"
              << provider << R"(":)" << provider_options << R"(}]}}}})";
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

#ifdef _WIN32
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

TEST(ModelLoadManagerTest, CapacityAwareGenericGpuLoadPreparesFittingProvider) {
  CapacityGpuEpDetector detector;
  fl::ModelInfo info;
  info.model_id = "model-generic-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-generic", "dml");
  fl::StderrLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  for (const bool cuda_fits : {false, true}) {
    SCOPED_TRACE(cuda_fits);
    detector.cuda_fits = cuda_fits;
    for (const auto override_ep : {fl::ExecutionProvider::kDefault, fl::ExecutionProvider::kCUDA}) {
      SCOPED_TRACE(static_cast<int>(override_ep));
      detector.prepared.clear();
      const bool insufficient_capacity = !cuda_fits && override_ep == fl::ExecutionProvider::kCUDA;
      const auto* expected_provider = cuda_fits ? "CUDAExecutionProvider" : "WebGpuExecutionProvider";
      try {
        manager.LoadModel(directory.path(), info.model_id, override_ep, &info);
        FAIL() << "Expected capacity rejection or injected preparation failure";
      } catch (const fl::Exception& error) {
        EXPECT_EQ(error.code(),
                  insufficient_capacity ? FOUNDRY_LOCAL_ERROR_INVALID_USAGE : FOUNDRY_LOCAL_ERROR_INTERNAL);
        EXPECT_NE(std::string(error.what()).find(insufficient_capacity ? "sufficient total GPU memory"
                                                                       : "failed to prepare"),
                  std::string::npos);
      }

      EXPECT_EQ(detector.prepared, insufficient_capacity ? "" : expected_provider);
    }
  }
}

TEST(ModelLoadManagerTest, CapacityAwareGenericGpuMultimodalLoadPreservesWebGpuRestrictionAndCudaOverride) {
  CapacityGpuEpDetector detector;
  fl::ModelInfo info;
  info.model_id = "model-generic-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-generic-multimodal", "webgpu", "phi3v");
  fl::StderrLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  for (const bool webgpu_fits : {false, true}) {
    SCOPED_TRACE(webgpu_fits);
    detector.webgpu_fits = webgpu_fits;
    for (const auto override_ep : {fl::ExecutionProvider::kDefault, fl::ExecutionProvider::kCUDA}) {
      SCOPED_TRACE(static_cast<int>(override_ep));
      detector.prepared.clear();
      const bool insufficient_capacity = !webgpu_fits && override_ep == fl::ExecutionProvider::kDefault;
      try {
        manager.LoadModel(directory.path(), info.model_id, override_ep, &info);
        FAIL() << "Expected capacity rejection or injected preparation failure";
      } catch (const fl::Exception& error) {
        EXPECT_EQ(error.code(),
                  insufficient_capacity ? FOUNDRY_LOCAL_ERROR_INVALID_USAGE : FOUNDRY_LOCAL_ERROR_INTERNAL);
        EXPECT_NE(std::string(error.what()).find(insufficient_capacity ? "sufficient total GPU memory"
                                                                       : "failed to prepare"),
                  std::string::npos);
      }

      const auto* expected_provider = override_ep == fl::ExecutionProvider::kCUDA ? "CUDAExecutionProvider"
                                : "WebGpuExecutionProvider";
      EXPECT_EQ(detector.prepared, insufficient_capacity ? "" : expected_provider);
    }
  }
}

TEST(ModelLoadManagerTest, CapacityAwareLoadPreservesConfiguredCudaOrdinalAndRedactsOptions) {
  class TargetDetector final : public fl::IEpDetector {
   public:
    std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
      return {{"GPU", {"CUDAExecutionProvider"}}};
    }

    std::vector<fl::ExecutionTarget> GetExecutionTargets() const override {
      return {{"CUDAExecutionProvider", 99, "GPU", {8}, {{"device_id", "0"}}},
              {"CUDAExecutionProvider", 99, "GPU", {second_capacity}, {{"device_id", "1"}}}};
    }

    bool PrepareForModelLoad(std::string_view provider) override {
      prepared = provider;
      return false;
    }

    std::string prepared;
    std::optional<uint64_t> second_capacity = 24;
  } detector;
  RoutingLogger logger;
  fl::ModelInfo info;
  info.model_id = "model-cuda-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-second-gpu", "cuda");
  fl::ModelLoadManager manager(detector, logger);
  std::ofstream(std::filesystem::path(directory.path()) / "genai_config.json")
      << R"({"model":{"type":"phi3","decoder":{"session_options":{"provider_options":[{"cuda":{"device_id":"0"}}]}}}})";
  try {
    manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info);
    FAIL() << "Expected insufficient capacity for the configured CUDA device";
  } catch (const fl::Exception& error) {
    EXPECT_EQ(error.code(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE);
    EXPECT_NE(std::string(error.what()).find("sufficient total GPU memory"), std::string::npos);
  }

  EXPECT_TRUE(detector.prepared.empty());
  for (const auto* options : {R"({"device_id":"1"})", R"({"device_filtering_options":{"hardware_device_id":99}})"}) {
    SCOPED_TRACE(options);
    std::ofstream(std::filesystem::path(directory.path()) / "genai_config.json")
        << R"({"model":{"type":"phi3","decoder":{"session_options":{"provider_options":[{"cuda":)"
        << options << R"(}]}}}})";
    detector.prepared.clear();
    try {
      manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info);
      FAIL() << "Expected injected preparation failure";
    } catch (const fl::Exception& error) {
      EXPECT_EQ(error.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
      EXPECT_NE(std::string(error.what()).find("failed to prepare CUDAExecutionProvider"), std::string::npos);
    }

    EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
  }

  EXPECT_NE(logger.messages.find("capacity-compatible provider CUDAExecutionProvider hardware_id=99"),
            std::string::npos);
  std::ofstream(std::filesystem::path(directory.path()) / "genai_config.json")
      << R"({"model":{"type":"phi3","decoder":{"session_options":{"provider_options":[{"cuda":{"device_id":"1"}}]}}}})";
  logger.messages.clear();
  detector.prepared.clear();
  EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kCUDA, &info), fl::Exception);
  EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
  EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
  detector.second_capacity.reset();
  std::ofstream(std::filesystem::path(directory.path()) / "genai_config.json")
      << R"({"model":{"type":"phi3v","decoder":{"session_options":{"provider_options":[{"cuda":{"device_id":"1"}}]}},
             "encoder":{"session_options":{"provider_options":[{"cuda":{"device_id":"1"}}]}}}})";
  detector.prepared.clear();
  EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
               fl::Exception);
  EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
  EXPECT_EQ(logger.messages.find("options="), std::string::npos);
  EXPECT_EQ(logger.messages.find("device_id"), std::string::npos);
  EXPECT_EQ(logger.messages.find("device_filtering_options"), std::string::npos);
}

TEST(ModelLoadManagerTest, CapacityAwareUnknownGenericGpuFallsBackToEligibleProvider) {
  for (const bool cuda_available : {false, true}) {
    for (const bool other_provider_insufficient : {false, true}) {
      SCOPED_TRACE(cuda_available);
      SCOPED_TRACE(other_provider_insufficient);
      RoutingEpDetector detector;
      const auto* expected_provider = cuda_available ? "CUDAExecutionProvider" : "WebGpuExecutionProvider";
      const auto* configured_provider = cuda_available ? "webgpu" : "cuda";
      detector.targets = {{expected_provider, 7, "GPU", {}, {}}};
      if (other_provider_insufficient) {
        const auto* other_provider = cuda_available ? "WebGpuExecutionProvider" : "CUDAExecutionProvider";
        detector.targets.push_back({other_provider, 9, "GPU", {8}, {}});
      }

      fl::ModelInfo info;
      info.model_id = "model-generic-gpu:1";
      info.device_type = fl::DeviceType::kGPU;
      info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
      TempModelDir directory("capacity-unknown-provider-fallback", configured_provider);
      RoutingLogger logger;
      fl::ModelLoadManager manager(detector, logger);
      EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
                   fl::Exception);
      EXPECT_EQ(detector.prepared, expected_provider);
      EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
    }
  }
}

TEST(ModelLoadManagerTest, CapacityAwareUnknownGenericGpuPreservesPriorityAndMultimodalRestriction) {
  for (const bool is_multimodal : {false, true}) {
    for (const bool webgpu_available : {false, true}) {
      SCOPED_TRACE(is_multimodal);
      SCOPED_TRACE(webgpu_available);
      RoutingEpDetector detector;
      detector.targets = {{"CUDAExecutionProvider", 7, "GPU", {}, {}}};
      if (webgpu_available) {
        detector.targets.push_back({"WebGpuExecutionProvider", 9, "GPU", {}, {}});
      }

      fl::ModelInfo info;
      info.model_id = "model-generic-gpu:1";
      info.device_type = fl::DeviceType::kGPU;
      info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
      TempModelDir directory("capacity-unknown-priority", "webgpu", is_multimodal ? "phi3v" : "phi3");
      RoutingLogger logger;
      fl::ModelLoadManager manager(detector, logger);
      EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
                   fl::Exception);
      EXPECT_EQ(detector.prepared, !is_multimodal ? "CUDAExecutionProvider"
                                   : webgpu_available ? "WebGpuExecutionProvider" : "");
      EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
    }
  }
}

TEST(ModelLoadManagerTest, UnknownCapacityDoesNotPromoteConstrainedGenericGpuProvider) {
  CapacityGpuEpDetector detector;
  fl::ModelInfo info;
  info.model_id = "model-generic-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-constrained", "webgpu", "phi3", R"({"device_id":"1"})");
  RoutingLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  for (const bool has_requirement : {true, false}) {
    SCOPED_TRACE(has_requirement);
    if (!has_requirement) {
      info.int_properties.clear();
    }

    detector.prepared.clear();
    EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
                 fl::Exception);
    EXPECT_EQ(detector.prepared, "WebGpuExecutionProvider");
    EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, CapacityAwareAmbiguousCudaDeviceReachesPreparationWithoutRetargeting) {
  RoutingEpDetector detector;
  detector.targets = {{"CUDAExecutionProvider", 99, "GPU", {8}, {{"device_id", "0"}}},
                      {"CUDAExecutionProvider", 99, "GPU", {24}, {{"device_id", "1"}}}};
  RoutingLogger logger;
  fl::ModelInfo info;
  info.model_id = "model-cuda-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-second-unconfigured-gpu", "cuda");
  fl::ModelLoadManager manager(detector, logger);
  try {
    manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info);
    FAIL() << "Expected injected preparation failure";
  } catch (const fl::Exception& error) {
    EXPECT_EQ(error.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
    EXPECT_NE(std::string(error.what()).find("failed to prepare CUDAExecutionProvider"), std::string::npos);
  }

  EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
  EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
}

TEST(ModelLoadManagerTest, CapacityAwareUnknownProviderCapacityPreservesConfiguredNonFirstGpu) {
  RoutingEpDetector detector;
  detector.targets = {{"AMDGPUExecutionProvider", 7, "GPU", {}, {{"device_id", "0"}}},
                      {"AMDGPUExecutionProvider", 9, "GPU", {}, {{"device_id", "1"}}}};
  fl::ModelInfo info;
  info.model_id = "configured-amdgpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-unknown-provider", "AMDGPUExecutionProvider", "phi3", R"({"device_id":"1"})");
  RoutingLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
               fl::Exception);
  EXPECT_EQ(detector.prepared, "AMDGPUExecutionProvider");
  EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
}

TEST(ModelLoadManagerTest, CapacityAwareUnknownGenericGpuPreservesConfiguredProviderAndDevice) {
  RoutingEpDetector detector;
  detector.targets = {{"CUDAExecutionProvider", 7, "GPU", {}, {{"device_id", "0"}}},
                      {"WebGpuExecutionProvider", 9, "GPU", {}, {{"device_id", "1"}}}};
  fl::ModelInfo info;
  info.model_id = "model-generic-gpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-unknown-generic", "webgpu", "phi3", R"({"device_id":"1"})");
  RoutingLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
               fl::Exception);
  EXPECT_EQ(detector.prepared, "WebGpuExecutionProvider");
  EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
}

TEST(ModelLoadManagerTest, CapacityAwareKnownFitRespectsFilterAndDoesNotLogOpaqueOptions) {
  RoutingEpDetector detector;
  detector.targets = {{"WebGpuExecutionProvider", 7, "GPU", {32}, {{"device_id", "0"}}},
                      {"WebGpuExecutionProvider", 9, "GPU", {24},
                       {{"device_id", "1"}, {"opaque_plugin_option", "sensitive-plugin-value"}}}};
  fl::ModelInfo info;
  info.model_id = "configured-webgpu:1";
  info.device_type = fl::DeviceType::kGPU;
  info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
  TempModelDir directory("capacity-filtered-fit", "webgpu", "phi3", R"({"device_id":"1"})");
  RoutingLogger logger;
  fl::ModelLoadManager manager(detector, logger);
  EXPECT_THROW(manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info),
               fl::Exception);
  EXPECT_EQ(detector.prepared, "WebGpuExecutionProvider");
  EXPECT_NE(logger.messages.find("capacity-compatible provider WebGpuExecutionProvider hardware_id=9"),
            std::string::npos);
  EXPECT_EQ(logger.messages.find("hardware_id=7"), std::string::npos);
  EXPECT_EQ(logger.messages.find("opaque_plugin_option"), std::string::npos);
  EXPECT_EQ(logger.messages.find("sensitive-plugin-value"), std::string::npos);
  EXPECT_EQ(logger.messages.find("options="), std::string::npos);
}

TEST(ModelLoadManagerTest, CapacityAwareCudaDeviceAndTuningPreservesProviderOnlyOverrides) {
  for (const auto ep : {fl::ExecutionProvider::kDefault, fl::ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    RoutingEpDetector detector;
    detector.targets = {{"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
                        {"CUDAExecutionProvider", 1, "GPU", {24}, {{"device_id", "1"}}}};
    fl::ModelInfo info;
    info.model_id = "configured-cuda:1";
    info.device_type = fl::DeviceType::kGPU;
    info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
    TempModelDir directory("capacity-cuda-tuning", "cuda", "phi3",
                           R"({"device_id":"1","enable_cuda_graph":"0"})");
    RoutingLogger logger;
    fl::ModelLoadManager manager(detector, logger);
    try {
      manager.LoadModel(directory.path(), info.model_id, ep, &info);
      FAIL() << "Expected injected preparation failure";
    } catch (const fl::Exception& error) {
      EXPECT_EQ(error.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
      EXPECT_NE(std::string(error.what()).find("failed to prepare CUDAExecutionProvider"), std::string::npos);
    }

    EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
    if (ep == fl::ExecutionProvider::kDefault) {
      EXPECT_NE(logger.messages.find("capacity-compatible provider CUDAExecutionProvider hardware_id=1"),
                std::string::npos);
      EXPECT_EQ(logger.messages.find("hardware_id=0"), std::string::npos);
    } else {
      EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
    }

    const auto config = fl::GenAIConfig::LoadFromFile(
        (std::filesystem::path(directory.path()) / "genai_config.json").string());
    EXPECT_EQ(config.model->decoder->session_options->provider_options.front().at("cuda"),
              R"({"device_id":"1","enable_cuda_graph":"0"})");
  }
}

TEST(ModelLoadManagerTest, CapacityAwareUnknownCudaDeviceAndTuningPreservesRouteUntilPreparation) {
  for (const auto ep : {fl::ExecutionProvider::kDefault, fl::ExecutionProvider::kCUDA}) {
    SCOPED_TRACE(static_cast<int>(ep));
    RoutingEpDetector detector;
    detector.targets = {{"CUDAExecutionProvider", 0, "GPU", {8}, {{"device_id", "0"}}},
                        {"CUDAExecutionProvider", 1, "GPU", {}, {{"device_id", "1"}}}};
    fl::ModelInfo info;
    info.model_id = "configured-cuda:1";
    info.device_type = fl::DeviceType::kGPU;
    info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
    TempModelDir directory("capacity-unknown-cuda-tuning", "cuda", "phi3",
                           R"({"device_id":"1","enable_cuda_graph":"0"})");
    RoutingLogger logger;
    fl::ModelLoadManager manager(detector, logger);
    try {
      manager.LoadModel(directory.path(), info.model_id, ep, &info);
      FAIL() << "Expected injected preparation failure";
    } catch (const fl::Exception& error) {
      EXPECT_EQ(error.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
      EXPECT_NE(std::string(error.what()).find("failed to prepare CUDAExecutionProvider"), std::string::npos);
    }

    EXPECT_EQ(detector.prepared, "CUDAExecutionProvider");
    EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
  }
}

TEST(ModelLoadManagerTest, CapacityAwareConfiguredDmlDeviceSeparatesRoutingFromPreparation) {
  for (const auto capacity : {std::optional<uint64_t>{24}, std::optional<uint64_t>{8}, std::optional<uint64_t>{}}) {
    RoutingEpDetector detector;
    detector.targets = {{"DmlExecutionProvider", 0, "GPU", {32}, {{"device_id", "0"}}},
                        {"DmlExecutionProvider", 1, "GPU", {capacity}, {{"device_id", "1"}}}};
    fl::ModelInfo info;
    info.model_id = "configured-dml:1";
    info.device_type = fl::DeviceType::kGPU;
    info.int_properties[FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT] = 16;
    TempModelDir directory("capacity-configured-dml", "dml", "phi3", R"({"device_id":"1"})");
    RoutingLogger logger;
    fl::ModelLoadManager manager(detector, logger);
    try {
      manager.LoadModel(directory.path(), info.model_id, fl::ExecutionProvider::kDefault, &info);
      FAIL() << "Expected insufficient capacity or dummy OGA config failure";
    } catch (const fl::Exception& error) {
      EXPECT_EQ(error.code(), capacity && *capacity < 16 ? FOUNDRY_LOCAL_ERROR_INVALID_USAGE
                                                       : FOUNDRY_LOCAL_ERROR_INTERNAL);
      EXPECT_EQ(std::string(error.what()).find("cannot override a provider"), std::string::npos);
    }

    EXPECT_TRUE(detector.prepared.empty());
    if (capacity && *capacity >= 16) {
      EXPECT_NE(logger.messages.find("capacity-compatible provider DmlExecutionProvider hardware_id=1"),
                std::string::npos);
      EXPECT_EQ(logger.messages.find("hardware_id=0"), std::string::npos);
    } else {
      EXPECT_EQ(logger.messages.find("capacity-compatible"), std::string::npos);
    }
  }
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
