// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
//
// Unit tests for EpDetector download orchestration logic.
// Discovery and query paths are covered by sdk_api/ep_detection_test.cc
// (integration tests through the full Manager → EpDetector → real bootstrappers stack).
// These tests focus on behavior that can't be exercised via integration tests:
//   - Download orchestration (success, failure, partial failure)
//   - Name filtering
//   - Progress callback forwarding
//   - State mutation after registration
//   - Cancellation via callback
//
#include "ep_detection/ep_bootstrapper.h"
#include "ep_detection/ep_detector.h"
#include "ep_detection/ep_library_lifecycle.h"
#include "ep_detection/ep_types.h"
#include "internal_api/test_helpers.h"
#include "logger.h"
#include "telemetry/telemetry.h"

#include <onnxruntime_c_api.h>

#include <gtest/gtest.h>

#include <algorithm>
#include <functional>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

using namespace fl;

namespace {

struct RecordingEpShutdown {
  struct Status {
    RecordingEpShutdown* owner;
  };

  OrtApi api{};
  std::vector<std::string> events;
  bool fail_first_unregister = false;
  bool fail_register = false;

  RecordingEpShutdown() {
    api.RegisterExecutionProviderLibrary = &Register;
    api.UnregisterExecutionProviderLibrary = &Unregister;
    api.GetErrorMessage = &GetErrorMessage;
    api.ReleaseStatus = &ReleaseStatus;
  }

  OrtEnv* Env() { return reinterpret_cast<OrtEnv*>(this); }

  void Run(const OrtApi* api_to_use, OrtEnv* env_to_use) {
    const std::vector<std::string> names{"Foundry.CUDA", "Foundry.WebGPU"};
    detail::ShutdownAndUnregisterEpLibraries(
        api_to_use, env_to_use, names, [this] { events.emplace_back("shutdown"); },
        [this](const std::string& name, const char* message) {
          events.emplace_back("error:" + name + ":" + message);
        });
  }

  static OrtStatus* ORT_API_CALL Register(OrtEnv* env, const char* name, const ORTCHAR_T*) noexcept {
    auto& recording = *reinterpret_cast<RecordingEpShutdown*>(env);
    recording.events.emplace_back(std::string("register:") + name);
    if (recording.fail_register) {
      return reinterpret_cast<OrtStatus*>(new Status{&recording});
    }

    return nullptr;
  }

  static OrtStatus* ORT_API_CALL Unregister(OrtEnv* env, const char* name) noexcept {
    auto& recording = *reinterpret_cast<RecordingEpShutdown*>(env);
    recording.events.emplace_back(std::string("unregister:") + name);
    if (recording.fail_first_unregister && std::string_view(name) == "Foundry.WebGPU") {
      return reinterpret_cast<OrtStatus*>(new Status{&recording});
    }

    return nullptr;
  }

  static const char* ORT_API_CALL GetErrorMessage(const OrtStatus*) noexcept { return "test error"; }

  static void ORT_API_CALL ReleaseStatus(OrtStatus* status) {
    auto* recorded_status = reinterpret_cast<Status*>(status);
    recorded_status->owner->events.emplace_back("release status");
    delete recorded_status;
  }
};

}  // namespace

TEST(EpLibraryLifecycleTest, ShutsDownBeforeUnregisteringInReverseOrder) {
  RecordingEpShutdown recording;
  recording.Run(&recording.api, recording.Env());

  EXPECT_EQ(recording.events,
            (std::vector<std::string>{"shutdown", "unregister:Foundry.WebGPU", "unregister:Foundry.CUDA"}));
}

TEST(EpLibraryLifecycleTest, ReleasesFailureStatusAndContinuesUnregistering) {
  RecordingEpShutdown recording;
  recording.fail_first_unregister = true;
  recording.Run(&recording.api, recording.Env());

  EXPECT_EQ(recording.events,
            (std::vector<std::string>{"shutdown", "unregister:Foundry.WebGPU", "error:Foundry.WebGPU:test error",
                                      "release status", "unregister:Foundry.CUDA"}));
}

TEST(EpLibraryLifecycleTest, ContinuesWhenFailureReportingThrows) {
  RecordingEpShutdown recording;
  recording.fail_first_unregister = true;
  const std::vector<std::string> names{"Foundry.CUDA", "Foundry.WebGPU"};

  EXPECT_NO_THROW(detail::ShutdownAndUnregisterEpLibraries(
      &recording.api, recording.Env(), names, [&] { recording.events.emplace_back("shutdown"); },
      [](const std::string&, const char*) { throw std::runtime_error("logging failed"); }));
  EXPECT_EQ(recording.events, (std::vector<std::string>{"shutdown", "unregister:Foundry.WebGPU", "release status",
                                                        "unregister:Foundry.CUDA"}));
}

// Regression test for #1381: the WebGPU plugin must be registered once on the shared OrtEnv. A second registration of
// the same library (formerly made for GenAI) let one factory release run the plugin's process-global cleanup while the
// other registration was still live, so its later teardown aborted the process.
TEST(EpLibraryLifecycleTest, RegistersEachLibraryOnceAndUnregistersOnlyThatName) {
  RecordingEpShutdown recording;
  std::vector<std::string> registered;
  std::vector<std::string> errors;
  const auto path = ORT_TSTR("webgpu_plugin_ep.dll");

  EXPECT_TRUE(detail::RegisterEpLibrary(recording.api, *recording.Env(), "Foundry.WebGPU", path, registered,
                                        [&](const char* message) { errors.emplace_back(message); }));
  EXPECT_EQ(registered, std::vector<std::string>{"Foundry.WebGPU"});
  EXPECT_TRUE(errors.empty());

  detail::ShutdownAndUnregisterEpLibraries(
      &recording.api, recording.Env(), registered, [&] { recording.events.emplace_back("shutdown"); },
      [&](const std::string& name, const char*) { errors.push_back(name); });
  EXPECT_EQ(recording.events,
            (std::vector<std::string>{"register:Foundry.WebGPU", "shutdown", "unregister:Foundry.WebGPU"}));
  EXPECT_TRUE(errors.empty());
}

TEST(EpLibraryLifecycleTest, FailedRegistrationReleasesStatusAndRecordsNothing) {
  RecordingEpShutdown recording;
  recording.fail_register = true;
  std::vector<std::string> registered{"Foundry.CUDA"};
  std::vector<std::string> errors;

  EXPECT_FALSE(detail::RegisterEpLibrary(recording.api, *recording.Env(), "Foundry.WebGPU",
                                         ORT_TSTR("webgpu_plugin_ep.dll"), registered,
                                         [&](const char* message) { errors.emplace_back(message); }));
  EXPECT_EQ(registered, std::vector<std::string>{"Foundry.CUDA"});
  EXPECT_EQ(errors, std::vector<std::string>{"test error"});
  EXPECT_EQ(recording.events, (std::vector<std::string>{"register:Foundry.WebGPU", "release status"}));
}

TEST(EpLibraryLifecycleTest, ShutsDownWithoutAnOrtApiOrEnvironment) {
  RecordingEpShutdown recording;
  recording.Run(nullptr, recording.Env());
  recording.Run(&recording.api, nullptr);

  EXPECT_EQ(recording.events, (std::vector<std::string>{"shutdown", "shutdown"}));
}

// ========================================================================
// MockEpBootstrapper — tracks calls and optionally fails registration
// ========================================================================

class MockEpBootstrapper : public IEpBootstrapper {
 public:
  MockEpBootstrapper(std::string name, bool succeed_on_register = true)
      : name_(std::move(name)), succeed_(succeed_on_register) {}

  const std::string& Name() const override { return name_; }
  bool IsRegistered() const override { return registered_; }

  bool DownloadAndRegister(
      bool /*force*/,
      const ProgressCallback& progress_cb,
      ILogger& /*logger*/,
      bool* downloaded = nullptr) override {
    download_called_ = true;
    if (call_order_ != nullptr) {
      call_order_->push_back(name_);
    }
    if (downloaded) {
      *downloaded = downloaded_on_register_;
    }
    if (progress_cb) {
      if (!progress_cb(name_, 50.0f)) {
        return false;
      }
      if (!progress_cb(name_, 100.0f) && !ignore_terminal_cancellation_) {
        return false;
      }
    }
    if (succeed_) {
      registered_ = true;
    }
    return succeed_;
  }

  bool PrepareForModelLoad(ILogger&) override {
    prepare_called_ = true;
    return prepare_succeeds_;
  }

  bool download_called_ = false;
  bool prepare_called_ = false;
  bool prepare_succeeds_ = true;
  bool downloaded_on_register_ = true;
  bool ignore_terminal_cancellation_ = false;
  std::vector<std::string>* call_order_ = nullptr;

 private:
  std::string name_;
  bool succeed_;
  bool registered_ = false;
};

class RecordingTelemetry : public ITelemetry {
 public:
  void RecordAction(Action, ActionStatus, const InvocationContext&, int64_t, const std::string&) override {}
  void RecordException(Action, const std::exception&, const InvocationContext&) override {}
  void RecordModelUsage(const ModelUsageInfo&) override {}
  void RecordEpDownloadAndRegister(const EpDownloadAndRegisterInfo& info) override {
    ep_register_calls.push_back(info);
  }
  void RecordDownload(const DownloadInfo&) override {}
  void RecordCatalogFetch(const CatalogFetchInfo&) override {}
  void StartSession() override {}
  void EndSession() override {}

  void RecordEpDownloadAttempt(const EpDownloadAttemptInfo& info) override {
    ep_attempt_calls.push_back(info);
  }

  std::vector<EpDownloadAttemptInfo> ep_attempt_calls;
  std::vector<EpDownloadAndRegisterInfo> ep_register_calls;
};

// ========================================================================
// Fixture
// ========================================================================

class EpDetectorTest : public ::testing::Test {
 protected:
  StderrLogger logger_;
  const OrtApi* ort_api_ = OrtGetApiBase()->GetApi(ORT_API_VERSION);
  OrtEnv* ort_env_ = nullptr;

  void SetUp() override {
    ASSERT_NE(ort_api_, nullptr);
    OrtStatus* status = ort_api_->CreateEnv(ORT_LOGGING_LEVEL_WARNING, "ep_detector_test", &ort_env_);
    ASSERT_EQ(status, nullptr) << "Failed to create OrtEnv";
  }

  /// Build an EpDetector from a list of mock bootstrappers, retaining raw pointers.
  std::unique_ptr<EpDetector> MakeDetector(std::vector<MockEpBootstrapper*>& raw_ptrs,
                                           std::vector<std::pair<std::string, bool>> specs,
                                           ITelemetry& telemetry = fl::test::TestTelemetrySink()) {
    std::vector<std::unique_ptr<IEpBootstrapper>> bootstrappers;
    for (auto& [name, succeed] : specs) {
      auto mock = std::make_unique<MockEpBootstrapper>(name, succeed);
      raw_ptrs.push_back(mock.get());
      bootstrappers.push_back(std::move(mock));
    }
    return std::make_unique<EpDetector>(*ort_api_, *ort_env_, std::move(bootstrappers), logger_, telemetry);
  }
};

// ========================================================================
// Download orchestration — these exercise DownloadAndRegisterEps which
// can't be called safely in integration tests (would download real binaries).
// ========================================================================

TEST_F(EpDetectorTest, ExecutionTargetsEnumerateAllDevicesWithHardwareIdentityAndGpuTotalOnly) {
  struct FakeDevice {
    OrtHardwareDeviceType type;
    uint32_t id;
    const char* provider;
    bool supported;
  };
  static const FakeDevice fake_devices[] = {
      {OrtHardwareDeviceType_GPU, 7, "CUDAExecutionProvider", true},
      {OrtHardwareDeviceType_GPU, 2, "CUDAExecutionProvider", false},
      {OrtHardwareDeviceType_CPU, 11, "CPUExecutionProvider", true},
      {OrtHardwareDeviceType_NPU, 23, "QNNExecutionProvider", true},
  };
  static const OrtEpDevice* devices[] = {
      reinterpret_cast<const OrtEpDevice*>(&fake_devices[0]),
      reinterpret_cast<const OrtEpDevice*>(&fake_devices[1]),
      reinterpret_cast<const OrtEpDevice*>(&fake_devices[2]),
      reinterpret_cast<const OrtEpDevice*>(&fake_devices[3]),
  };
  OrtApi api = *ort_api_;
  api.GetEpDevices = [](const OrtEnv*, const OrtEpDevice* const** output, size_t* count) noexcept -> OrtStatus* {
    *output = devices;
    *count = 4;
    return nullptr;
  };
  api.EpDevice_Device = [](const OrtEpDevice* device) -> const OrtHardwareDevice* {
    return reinterpret_cast<const OrtHardwareDevice*>(device);
  };
  api.HardwareDevice_Type = [](const OrtHardwareDevice* device) {
    return reinterpret_cast<const FakeDevice*>(device)->type;
  };
  api.HardwareDevice_DeviceId = [](const OrtHardwareDevice* device) {
    return reinterpret_cast<const FakeDevice*>(device)->id;
  };
  api.EpDevice_EpName = [](const OrtEpDevice* device) {
    return reinterpret_cast<const FakeDevice*>(device)->provider;
  };
  api.EpDevice_EpOptions = [](const OrtEpDevice* device) -> const OrtKeyValuePairs* {
    const auto* fake = reinterpret_cast<const FakeDevice*>(device);
    return fake->type == OrtHardwareDeviceType_GPU ? reinterpret_cast<const OrtKeyValuePairs*>(device) : nullptr;
  };
  api.GetKeyValuePairs = [](const OrtKeyValuePairs* options, const char* const** keys,
                            const char* const** values, size_t* count) {
    static const char* option_keys[] = {"device_id"};
    static const char* first_values[] = {"0"};
    static const char* second_values[] = {"1"};
    *keys = option_keys;
    *values = reinterpret_cast<const FakeDevice*>(options)->id == 7 ? first_values : second_values;
    *count = 1;
  };
#if defined(FOUNDRY_LOCAL_HAS_EP_DEVICE_MEMORY_CAPACITY)
  static size_t capacity_queries;
  capacity_queries = 0;
  api.EpDevice_GetMemoryCapacity = [](const OrtEpDevice* device, OrtDeviceMemoryType memory_type,
                                      uint64_t* total, uint64_t* available) noexcept -> OrtStatus* {
    ++capacity_queries;
    EXPECT_EQ(memory_type, OrtDeviceMemoryType_DEFAULT);
    EXPECT_NE(total, nullptr);
    EXPECT_EQ(available, nullptr);
    const auto* fake = reinterpret_cast<const FakeDevice*>(device);
    if (!fake->supported) {
      return OrtGetApiBase()->GetApi(ORT_API_VERSION)->CreateStatus(ORT_NOT_IMPLEMENTED, "unsupported");
    }
    *total = 16;
    return nullptr;
  };
#endif
  EpDetector detector(api, *ort_env_, {}, logger_, fl::test::TestTelemetrySink());
  const auto targets = detector.GetExecutionTargets();
  ASSERT_EQ(targets.size(), 4u);
  EXPECT_EQ(targets[0].provider, "CUDAExecutionProvider");
  EXPECT_EQ(targets[0].device_id, 7u);
  EXPECT_EQ(targets[0].options.at("device_id"), "0");
  EXPECT_EQ(targets[0].device_type, "GPU");
  EXPECT_EQ(targets[1].provider, "CUDAExecutionProvider");
  EXPECT_EQ(targets[1].device_id, 2u);
  EXPECT_EQ(targets[1].options.at("device_id"), "1");
  EXPECT_EQ(targets[1].device_type, "GPU");
  EXPECT_EQ(targets[2].provider, "CPUExecutionProvider");
  EXPECT_EQ(targets[2].device_id, 11u);
  EXPECT_EQ(targets[2].device_type, "CPU");
  EXPECT_EQ(targets[3].provider, "QNNExecutionProvider");
  EXPECT_EQ(targets[3].device_id, 23u);
  EXPECT_EQ(targets[3].device_type, "NPU");
  EXPECT_FALSE(targets[1].capacity.total_vram_bytes.has_value());
  EXPECT_FALSE(targets[2].capacity.total_vram_bytes.has_value());
  EXPECT_FALSE(targets[3].capacity.total_vram_bytes.has_value());
#if defined(FOUNDRY_LOCAL_HAS_EP_DEVICE_MEMORY_CAPACITY)
  EXPECT_EQ(capacity_queries, 4u);
  EXPECT_EQ(targets[0].capacity.total_vram_bytes, 16u);
#else
  EXPECT_FALSE(targets[0].capacity.total_vram_bytes.has_value());
#endif
}

TEST_F(EpDetectorTest, ExecutionTargetsReturnEmptyOnEnumerationFailure) {
  OrtApi api = *ort_api_;
  api.GetEpDevices = [](const OrtEnv*, const OrtEpDevice* const**, size_t*) noexcept -> OrtStatus* {
    return OrtGetApiBase()->GetApi(ORT_API_VERSION)->CreateStatus(ORT_FAIL, "enumeration failed");
  };
  EpDetector detector(api, *ort_env_, {}, logger_, fl::test::TestTelemetrySink());
  EXPECT_TRUE(detector.GetExecutionTargets().empty());
}

TEST_F(EpDetectorTest, ExecutionTargetsReturnEmptyWhenNoDevicesAreRegistered) {
  OrtApi api = *ort_api_;
  api.GetEpDevices = [](const OrtEnv*, const OrtEpDevice* const** devices, size_t* count) noexcept -> OrtStatus* {
    *devices = nullptr;
    *count = 0;
    return nullptr;
  };
  EpDetector detector(api, *ort_env_, {}, logger_, fl::test::TestTelemetrySink());
  EXPECT_TRUE(detector.GetExecutionTargets().empty());
}

TEST_F(EpDetectorTest, GetAvailableDevices_AlwaysIncludesCpu) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}});

  const auto& devices = detector->GetAvailableDevicesToEPs();
  ASSERT_TRUE(devices.count("CPU"));
  EXPECT_FALSE(devices.at("CPU").empty());
}

TEST_F(EpDetectorTest, PrepareForModelLoad_DelegatesToMatchingBootstrapper) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}, {"WebGpuExecutionProvider", true}});

  EXPECT_TRUE(detector->PrepareForModelLoad("WebGpuExecutionProvider"));
  EXPECT_FALSE(mocks[0]->prepare_called_);
  EXPECT_TRUE(mocks[1]->prepare_called_);
}

TEST_F(EpDetectorTest, DownloadAll_CallsAllBootstrappers) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"QNNExecutionProvider", true}});

  auto result = detector->DownloadAndRegisterEps(nullptr, nullptr);

  EXPECT_TRUE(result.success);
  ASSERT_EQ(result.registered_eps.size(), 2u);
  EXPECT_EQ(result.registered_eps[0], "CUDAExecutionProvider");
  EXPECT_EQ(result.registered_eps[1], "QNNExecutionProvider");
  EXPECT_TRUE(result.failed_eps.empty());

  EXPECT_TRUE(mocks[0]->download_called_);
  EXPECT_TRUE(mocks[1]->download_called_);
}

TEST_F(EpDetectorTest, DownloadFiltered_CallsOnlyMatchingBootstrapper) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"QNNExecutionProvider", true}});

  std::vector<std::string> names = {"CUDAExecutionProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  ASSERT_EQ(result.registered_eps.size(), 1u);
  EXPECT_EQ(result.registered_eps[0], "CUDAExecutionProvider");

  EXPECT_TRUE(mocks[0]->download_called_);
  EXPECT_FALSE(mocks[1]->download_called_);
}

TEST_F(EpDetectorTest, DownloadAll_WhenOneFailsResultHasFailedEps) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"QNNExecutionProvider", false}});

  auto result = detector->DownloadAndRegisterEps(nullptr, nullptr);

  EXPECT_FALSE(result.success);
  EXPECT_EQ(result.status, "Some EPs failed to register");
  ASSERT_EQ(result.registered_eps.size(), 1u);
  EXPECT_EQ(result.registered_eps[0], "CUDAExecutionProvider");
  ASSERT_EQ(result.failed_eps.size(), 1u);
  EXPECT_EQ(result.failed_eps[0], "QNNExecutionProvider");
}

TEST_F(EpDetectorTest, DownloadAll_ProgressCallbackForwarded) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"QNNExecutionProvider", true}});

  std::vector<std::pair<std::string, float>> progress_events;
  auto cb = [&](const std::string& ep_name, float percent) -> bool {
    progress_events.emplace_back(ep_name, percent);
    return true;
  };

  detector->DownloadAndRegisterEps(nullptr, cb);

  // MockEpBootstrapper fires 50% and 100% for each EP.
  ASSERT_EQ(progress_events.size(), 4u);
  EXPECT_EQ(progress_events[0].first, "CUDAExecutionProvider");
  EXPECT_FLOAT_EQ(progress_events[0].second, 50.0f);
  EXPECT_EQ(progress_events[1].first, "CUDAExecutionProvider");
  EXPECT_FLOAT_EQ(progress_events[1].second, 100.0f);
  EXPECT_EQ(progress_events[2].first, "QNNExecutionProvider");
  EXPECT_FLOAT_EQ(progress_events[2].second, 50.0f);
  EXPECT_EQ(progress_events[3].first, "QNNExecutionProvider");
  EXPECT_FLOAT_EQ(progress_events[3].second, 100.0f);
}

TEST_F(EpDetectorTest, DownloadAll_DiscoverableEpsReflectRegistrationState) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"QNNExecutionProvider", false}});

  detector->DownloadAndRegisterEps(nullptr, nullptr);

  const auto& eps = detector->GetDiscoverableEps();
  ASSERT_EQ(eps.size(), 2u);
  EXPECT_TRUE(eps[0].is_registered);   // CUDA succeeded
  EXPECT_FALSE(eps[1].is_registered);  // QNN failed
}

TEST_F(EpDetectorTest, DownloadFiltered_UnknownNamesSkipped) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}});

  std::vector<std::string> names = {"CUDAExecutionProvider", "NonExistentProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  ASSERT_EQ(result.registered_eps.size(), 1u);
  EXPECT_EQ(result.registered_eps[0], "CUDAExecutionProvider");
  EXPECT_TRUE(result.failed_eps.empty());

  EXPECT_TRUE(mocks[0]->download_called_);
}

TEST_F(EpDetectorTest, DownloadFiltered_TelemetryCountsOnlyRecognizedNames) {
  RecordingTelemetry telemetry;
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}}, telemetry);

  std::vector<std::string> names = {"CUDAExecutionProvider", "NonExistentProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  ASSERT_EQ(telemetry.ep_attempt_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].num_providers, 1);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].attempts, 1);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].succeeded, 1);
  ASSERT_EQ(telemetry.ep_register_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_register_calls[0].download_status, ActionStatus::kSuccess);
  EXPECT_EQ(telemetry.ep_register_calls[0].register_status, ActionStatus::kSuccess);
  EXPECT_EQ(result.status, "All recognized EPs registered successfully");
}

TEST_F(EpDetectorTest, ReusedPackageRecordsSkippedDownloadAfterRestart) {
  RecordingTelemetry telemetry;
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}}, telemetry);
  mocks[0]->downloaded_on_register_ = false;

  EXPECT_TRUE(detector->DownloadAndRegisterEps(nullptr, nullptr).success);
  ASSERT_EQ(telemetry.ep_register_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_register_calls[0].download_status, ActionStatus::kSkipped);
  EXPECT_EQ(telemetry.ep_register_calls[0].register_status, ActionStatus::kSuccess);
}

TEST_F(EpDetectorTest, DownloadAll_CancelledProgressRecordsDownloadCancellation) {
  RecordingTelemetry telemetry;
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}, {"QNNExecutionProvider", true}},
                               telemetry);

  auto result = detector->DownloadAndRegisterEps(nullptr, [](const std::string&, float) { return false; });

  EXPECT_FALSE(result.success);
  EXPECT_TRUE(result.cancelled);
  EXPECT_TRUE(result.registered_eps.empty());
  EXPECT_TRUE(result.failed_eps.empty());
  ASSERT_EQ(telemetry.ep_attempt_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].status, ActionStatus::kCanceled);
  EXPECT_FALSE(telemetry.ep_attempt_calls[0].user_agent.empty());
  EXPECT_EQ(telemetry.ep_attempt_calls[0].attempts, 1);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].succeeded, 0);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].failed, 0);
  ASSERT_EQ(telemetry.ep_register_calls.size(), 1u);
  EXPECT_FALSE(telemetry.ep_register_calls[0].user_agent.empty());
  EXPECT_EQ(telemetry.ep_register_calls[0].download_status, ActionStatus::kCanceled);
  EXPECT_EQ(telemetry.ep_register_calls[0].register_status, ActionStatus::kSkipped);
}

TEST_F(EpDetectorTest, TerminalCancellationRetainsRegisteredProvider) {
  RecordingTelemetry telemetry;
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}, {"QNNExecutionProvider", true}}, telemetry);
  mocks[0]->ignore_terminal_cancellation_ = true;

  const auto result = detector->DownloadAndRegisterEps(
      nullptr, [](const std::string&, float percent) { return percent < 100.0f; });

  EXPECT_FALSE(result.success);
  EXPECT_TRUE(result.cancelled);
  ASSERT_EQ(result.registered_eps.size(), 1u);
  EXPECT_EQ(result.registered_eps[0], "CUDAExecutionProvider");
  EXPECT_TRUE(mocks[0]->IsRegistered());
  EXPECT_FALSE(mocks[1]->download_called_);
  EXPECT_TRUE(detector->GetDiscoverableEps()[0].is_registered);
  ASSERT_EQ(telemetry.ep_register_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_register_calls[0].register_status, ActionStatus::kSuccess);
  ASSERT_EQ(telemetry.ep_attempt_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].status, ActionStatus::kCanceled);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].succeeded, 1);
}

TEST_F(EpDetectorTest, DownloadFiltered_TrtRtxMissingCudaRecordsDependencyFailure) {
  RecordingTelemetry telemetry;
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"NvTensorRTRTXExecutionProvider", true}}, telemetry);
  std::vector<std::string> names = {"NvTensorRTRTXExecutionProvider"};

  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_FALSE(result.success);
  ASSERT_EQ(telemetry.ep_attempt_calls.size(), 1u);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].status, ActionStatus::kDependencyFailure);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].num_providers, 1);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].attempts, 0);
  EXPECT_EQ(telemetry.ep_attempt_calls[0].failed, 1);
  EXPECT_TRUE(telemetry.ep_register_calls.empty());
}

TEST_F(EpDetectorTest, DownloadFiltered_AllNamesUnknown_SucceedsWithNothing) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true}});

  std::vector<std::string> names = {"FakeProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  EXPECT_TRUE(result.registered_eps.empty());
  EXPECT_TRUE(result.failed_eps.empty());
  EXPECT_EQ(result.status, "No recognized EPs requested");

  EXPECT_FALSE(mocks[0]->download_called_);
}

// NvTensorRTRTX reuses the GenAI CUDA bridge shipped in the CUDA EP bundle, so requesting it by
// name must also auto-register the CUDA EP (when a CUDA bootstrapper is present).
TEST_F(EpDetectorTest, DownloadFiltered_TrtRtxAlsoRegistersCuda) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"NvTensorRtRtxExecutionProvider", true},
                                       {"CUDAExecutionProvider", true}});
  std::vector<std::string> call_order;
  mocks[0]->call_order_ = &call_order;
  mocks[1]->call_order_ = &call_order;

  std::vector<std::string> names = {"NvTensorRtRtxExecutionProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  EXPECT_TRUE(mocks[0]->download_called_);
  EXPECT_TRUE(mocks[1]->download_called_);
  EXPECT_EQ(call_order, (std::vector<std::string>{"CUDAExecutionProvider", "NvTensorRtRtxExecutionProvider"}));
  EXPECT_NE(std::find(result.registered_eps.begin(), result.registered_eps.end(), "CUDAExecutionProvider"),
            result.registered_eps.end());
}

TEST_F(EpDetectorTest, DownloadAll_RegistersCudaBeforeTrtRtxWithoutReorderingOtherProviders) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"QNNExecutionProvider", true},
                                       {"NvTensorRtRtxExecutionProvider", true},
                                       {"WebGpuExecutionProvider", true},
                                       {"CUDAExecutionProvider", true},
                                       {"VitisAIExecutionProvider", true}});
  std::vector<std::string> call_order;
  for (auto* mock : mocks) {
    mock->call_order_ = &call_order;
  }

  auto result = detector->DownloadAndRegisterEps(nullptr, nullptr);

  EXPECT_TRUE(result.success);
  EXPECT_EQ(call_order, (std::vector<std::string>{"QNNExecutionProvider",
                                                  "CUDAExecutionProvider",
                                                  "WebGpuExecutionProvider",
                                                  "NvTensorRtRtxExecutionProvider",
                                                  "VitisAIExecutionProvider"}));
}

TEST_F(EpDetectorTest, DownloadFiltered_CudaFailureStillAttemptsTrtRtxAndReportsBothOutcomes) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"NvTensorRtRtxExecutionProvider", true},
                                       {"CUDAExecutionProvider", false}});
  std::vector<std::string> call_order;
  mocks[0]->call_order_ = &call_order;
  mocks[1]->call_order_ = &call_order;

  std::vector<std::string> names = {"NvTensorRtRtxExecutionProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_FALSE(result.success);
  EXPECT_EQ(call_order, (std::vector<std::string>{"CUDAExecutionProvider", "NvTensorRtRtxExecutionProvider"}));
  EXPECT_EQ(result.failed_eps, (std::vector<std::string>{"CUDAExecutionProvider"}));
  EXPECT_EQ(result.registered_eps, (std::vector<std::string>{"NvTensorRtRtxExecutionProvider"}));
}

TEST_F(EpDetectorTest, DownloadFiltered_TrtRtxWithoutCudaReportsFailure) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"NvTensorRtRtxExecutionProvider", true}});

  std::vector<std::string> names = {"NvTensorRtRtxExecutionProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_FALSE(result.success);
  EXPECT_TRUE(result.registered_eps.empty());
  ASSERT_EQ(result.failed_eps.size(), 1u);
  EXPECT_EQ(result.failed_eps[0], "NvTensorRtRtxExecutionProvider");
  EXPECT_FALSE(mocks[0]->download_called_);
}

// A host with a CUDA bootstrapper but no NvTensorRTRTX bootstrapper (e.g. Linux + NVIDIA GPU) must
// preserve unknown-name behavior: requesting the unknown NvTensorRTRTX name must NOT pull in CUDA.
TEST_F(EpDetectorTest, DownloadFiltered_TrtRtxUnknownWithCudaPresent_NoInjection) {
  std::vector<MockEpBootstrapper*> mocks;
  auto detector = MakeDetector(mocks, {{"CUDAExecutionProvider", true},
                                       {"WebGpuExecutionProvider", true}});

  std::vector<std::string> names = {"NvTensorRTRTXExecutionProvider"};
  auto result = detector->DownloadAndRegisterEps(&names, nullptr);

  EXPECT_TRUE(result.success);
  EXPECT_TRUE(result.registered_eps.empty());
  EXPECT_FALSE(mocks[0]->download_called_);  // CUDA must not be injected
  EXPECT_FALSE(mocks[1]->download_called_);
}