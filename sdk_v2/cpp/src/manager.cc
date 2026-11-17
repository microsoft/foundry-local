// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "manager.h"

#include <fmt/format.h>
#include <onnxruntime_c_api.h>
#include <ort_genai_c.h>

#include <atomic>
#include <DebugEvents.hpp>
#include <charconv>
#include <limits>
#include <string_view>

#include "catalog.h"
#include "catalog/azure_model_catalog.h"
#include "catalog/local_model_catalog.h"
#include "catalog/azure_registry_catalog.h"
#include "download/download_manager.h"
#if FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS
#include "ep_detection/cuda_ep_bootstrapper.h"
#endif
#include "ep_detection/ep_detector.h"
#include "ep_detection/ep_types.h"
#include "ep_detection/runtime_version_info.h"
#if FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS
#include "ep_detection/webgpu_ep_bootstrapper.h"
#endif
#include "exception.h"
#include "inferencing/model_load_manager.h"
#include "inferencing/session/session_manager.h"
#include "spdlog_logger.h"
#include "telemetry/telemetry_action_tracker.h"
#include "telemetry/one_ds_telemetry.h"
#include "telemetry/telemetry_environment.h"
#include "telemetry/telemetry_metadata.h"
#include "util/process_shutdown.h"
#include "util/string_utils.h"
#include "util/utf8_path.h"
#include "utils.h"

#if FOUNDRY_LOCAL_HAS_EP_CATALOG
#include "ep_detection/winml_ep_bootstrapper.h"
#endif

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
#include "service/web_service.h"
#endif

#if defined(__ANDROID__) && !defined(NDEBUG)
#include "platform/android/ssl_cert_checker.h"
#endif

namespace fl {

namespace {

std::atomic<ILogger*> s_ort_logger{nullptr};
std::atomic<ILogger*> s_oga_logger{nullptr};

bool IsTruthyConfigValue(const std::string& value) {
  const auto lowered = ToLower(value);
  return lowered == "true" || lowered == "1" || lowered == "yes";
}

bool IsGenAIVerboseLoggingEnabled() {
  auto env = Utils::GetEnv("ORTGENAI_ORT_VERBOSE_LOGGING");
  if (!env.has_value()) {
    return false;
  }

  return IsTruthyConfigValue(*env);
}

bool IsAdditionalOptionEnabled(const Configuration& config, const std::string& option_name) {
  const auto it = config.additional_options.find(option_name);
  return it != config.additional_options.cend() && IsTruthyConfigValue(it->second);
}

uint64_t UnsignedAdditionalOption(const Configuration& config,
                                  const std::string& name,
                                  uint64_t fallback) {
  const auto found = config.additional_options.find(name);
  if (found == config.additional_options.end()) return fallback;
  uint64_t value{};
  const auto& text = found->second;
  const auto [end, error] =
      std::from_chars(text.data(), text.data() + text.size(), value);
  if (error != std::errc{} || end != text.data() + text.size() || !value)
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, name,
             " must be a positive integer");
  return value;
}

OrtLoggingLevel GetDefaultOrtLoggingLevel(bool genai_verbose_logging_enabled) {
  // If someone explicitly enables ORTGENAI_ORT_VERBOSE_LOGGING, treat this as
  // a debug scenario and default ORT logging to verbose as well.
  return genai_verbose_logging_enabled ? ORT_LOGGING_LEVEL_VERBOSE : ORT_LOGGING_LEVEL_ERROR;
}

LogLevel MapOrtLogLevel(OrtLoggingLevel severity) {
  switch (severity) {
    case ORT_LOGGING_LEVEL_VERBOSE:
      return LogLevel::Verbose;
    case ORT_LOGGING_LEVEL_INFO:
      return LogLevel::Information;
    case ORT_LOGGING_LEVEL_WARNING:
      return LogLevel::Warning;
    case ORT_LOGGING_LEVEL_ERROR:
      return LogLevel::Error;
    case ORT_LOGGING_LEVEL_FATAL:
      return LogLevel::Fatal;
    default:
      return LogLevel::Information;
  }
}

void ORT_API_CALL OrtLogCallback(void* /*logger_param*/, OrtLoggingLevel severity, const char* category,
                                 const char* logid, const char* code_location, const char* message) {
  auto* logger = s_ort_logger.load(std::memory_order_acquire);
  if (logger == nullptr) {
    return;
  }

  try {
    std::string payload = "ORT";
    if (category && category[0] != '\0') {
      payload += " [";
      payload += category;
      payload += "]";
    }

    if (logid && logid[0] != '\0') {
      payload += " [";
      payload += logid;
      payload += "]";
    }

    if (code_location && code_location[0] != '\0') {
      payload += " [";
      payload += code_location;
      payload += "]";
    }

    payload += " ";
    payload += (message && message[0] != '\0') ? message : "(no message)";

    logger->Log(MapOrtLogLevel(severity), payload);
  } catch (...) {
    // Logging callbacks must not throw across the C boundary.
  }
}

void OGA_API_CALL OgaLogCallback(const char* string, size_t length) {
  auto* logger = s_oga_logger.load(std::memory_order_acquire);
  if (logger == nullptr) {
    return;
  }

  try {
    std::string_view message;
    if (string != nullptr) {
      message = std::string_view(string, length);
    }

    std::string payload = "GenAI ";
    payload += message.empty() ? "(no message)" : std::string(message);
    logger->Log(LogLevel::Information, payload);
  } catch (...) {
    // Logging callbacks must not throw across the C boundary.
  }
}

void SetOgaLogCallback(ILogger* logger) {
  if (logger != nullptr) {
    s_oga_logger.store(logger, std::memory_order_release);
  }

  OgaResult* result = OgaSetLogCallback(logger != nullptr ? OgaLogCallback : nullptr);
  if (result == nullptr) {
    if (logger == nullptr) {
      s_oga_logger.store(nullptr, std::memory_order_release);
    }
    return;
  }

  if (logger == nullptr) {
    OgaDestroyResult(result);
    s_oga_logger.store(nullptr, std::memory_order_release);
    return;
  }

  const char* err = OgaResultGetError(result);
  std::string err_msg = err ? err : "unknown";
  OgaDestroyResult(result);

  logger->Log(LogLevel::Warning, "Failed to set GenAI log callback: " + err_msg);
  s_oga_logger.store(nullptr, std::memory_order_release);
}

}  // namespace

std::mutex Manager::s_mutex_;
Manager::InstanceOwner* Manager::s_owner_ = nullptr;
bool Manager::s_destroyed_ = false;

struct Manager::InstanceOwner {
  explicit InstanceOwner(std::unique_ptr<Manager> initial_instance) : instance(std::move(initial_instance)) {
    // Prime the mutex even when the first Manager suppresses telemetry and a later Create enables it.
    // An empty diagnostic source starts no uploader and emits no collector event.
    ::Microsoft::Applications::Events::DebugEventSource source;
    source.DispatchEvent({});
  }

  ~InstanceOwner() {
    // DLL process detach runs after Windows terminates other threads, which may still own our locks.
    // Leave the Manager and its workers to process reclamation; ordinary Destroy/FreeLibrary still clean up.
    if (IsDllShutdownInProgress()) {
      (void)instance.release();
      return;
    }

    std::lock_guard<std::mutex> lock(s_mutex_);
    s_destroyed_ = true;
    instance.reset();
    s_owner_ = nullptr;
  }

  std::unique_ptr<Manager> instance;
};

void Manager::PrepareOrtEnvironment() {
#ifdef _WIN32
  // Temporary workaround until our ORT core and EP bundles include microsoft/onnxruntime#33291.
  // Suppress uploader initialization before any ORT/GenAI calls, including in subsequently loaded EP libraries.
  if (!::SetEnvironmentVariableW(L"ORT_DISABLE_TELEMETRY", L"1")) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL,
             fmt::format("Failed to disable ORT telemetry (Windows error {}).", ::GetLastError()));
  }
#endif
}

Manager::Manager(const Configuration& config) : config_(config) {
  config_.Validate();
  const auto non_generative_memory_budget_bytes =
      UnsignedAdditionalOption(
          config_, "NonGenerativeMemoryBudgetBytes",
          (std::numeric_limits<uint64_t>::max)());
  const auto non_generative_readiness_concurrency =
      UnsignedAdditionalOption(
          config_, "NonGenerativeReadinessConcurrency", 1);
  if (non_generative_readiness_concurrency >
      (std::numeric_limits<size_t>::max)())
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "NonGenerativeReadinessConcurrency exceeds size_t");
  PrepareOrtEnvironment();

  const auto user_agent = config_.additional_options.find("UserAgent");
  SetDefaultUserAgent(user_agent == config_.additional_options.end() ? std::string_view{}
                                                                     : std::string_view(user_agent->second));

  const bool genai_verbose_logging = IsGenAIVerboseLoggingEnabled();
  const auto logger_level = genai_verbose_logging ? LogLevel::Verbose : config_.log_level;

  logger_ = std::make_unique<SpdlogLogger>(logger_level, config_.logs_dir.value_or(""));
  s_ort_logger.store(logger_.get(), std::memory_order_release);

  if (genai_verbose_logging) {
    SetOgaLogCallback(logger_.get());
  }

#if defined(__ANDROID__) && !defined(NDEBUG)
  CheckSslCertSetup(*logger_);
#endif

  // OrtEnv is a singleton — CreateEnv returns the existing instance if GenAI
  // (or any other ORT consumer) already created one, with a bumped refcount.
  // We own one refcount and release it (plus unregister each EP we registered)
  // in ~Manager().
  ort_api_ = OrtGetApiBase()->GetApi(ORT_API_VERSION);
  if (!ort_api_) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, "ORT API not available");
  }

  {
    OrtStatus* status = ort_api_->CreateEnvWithCustomLogger(
        OrtLogCallback, nullptr, GetDefaultOrtLoggingLevel(genai_verbose_logging), "foundry_local", &ort_env_);
    if (status != nullptr) {
      const char* msg = ort_api_->GetErrorMessage(status);
      std::string err = std::string("Failed to create OrtEnv: ") + (msg ? msg : "unknown");
      ort_api_->ReleaseStatus(status);
      FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, err);
    }
  }

  LogRuntimeVersions(*logger_);

#if FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS
  // Build the EP registration callback. When a bootstrapper successfully
  // prepares an EP, this callback registers it with ORT via the C API.
  EpRegistrationCallback register_ep = [this, &log = *logger_](const std::string& registration_name,
                                                               const std::filesystem::path& library_path) -> bool {
    OrtStatus* status =
        ort_api_->RegisterExecutionProviderLibrary(ort_env_, registration_name.c_str(), library_path.c_str());
    if (status != nullptr) {
      const char* msg = ort_api_->GetErrorMessage(status);
      log.Log(LogLevel::Warning, std::string("EP registration: RegisterExecutionProviderLibrary failed for '") +
                                     registration_name + "': " + (msg ? msg : "unknown"));
      ort_api_->ReleaseStatus(status);
      return false;
    }

    registered_ep_libraries_.push_back(registration_name);
    if (registration_name == "Foundry.WebGPU") {
      constexpr std::string_view oga_registration_name =
          "WebGpuExecutionProvider";
      try {
        OgaRegisterExecutionProviderLibrary(oga_registration_name.data(),
                                            PathToUtf8(library_path).c_str());
        oga_registered_ep_libraries_.emplace_back(oga_registration_name);
      } catch (const std::exception& error) {
        OrtStatus* unregister_status =
            ort_api_->UnregisterExecutionProviderLibrary(
                ort_env_, registration_name.c_str());
        if (unregister_status != nullptr)
          ort_api_->ReleaseStatus(unregister_status);
        registered_ep_libraries_.pop_back();
        log.Log(LogLevel::Warning,
                std::string("EP registration: ORT GenAI registration failed for '") +
                    registration_name + "': " + error.what());
        return false;
      }
    }

    auto version = GetEpVersion(*ort_api_, *ort_env_, registration_name);
    log.Log(LogLevel::Information, std::string("EP registration: '") + registration_name +
                                       "' registered successfully (library=" + PathToUtf8(library_path) +
                                       ", version=" + version + ")");
    return true;
  };
#endif

  // Discover bootstrappers from available EP sources
  std::vector<std::unique_ptr<IEpBootstrapper>> bootstrappers;

#if FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS
  // Detected once and reused below for the WinML catalog skip-list and CUDA bootstrapper.
  // Avoid probing NVML on platforms where Foundry Local does not publish a CUDA bundle.
  const bool has_nvidia_gpu =
      CudaEpBootstrapper::IsSupportedPlatform() && CudaEpBootstrapper::HasNvidiaGpu(*logger_);

#if FOUNDRY_LOCAL_HAS_EP_CATALOG
  // WinML EPs — enumerate from the OS EP catalog (Windows 10 19H1+ reg-free runtime).
  // Only present when the WinML EP catalog NuGet package was successfully resolved
  // at CMake time (gated on WinMLEpCatalog_FOUND in sdk_v2/cpp/CMakeLists.txt).

  auto winml_providers = WinMLEpBootstrapper::DiscoverProviders(register_ep, *logger_);
  for (auto& p : winml_providers) {
    bootstrappers.push_back(std::move(p));
  }
#endif

  // CUDA EP — only if an NVIDIA GPU is detected. Rooted under app_data_dir (not the model cache
  // parent) so the install survives a user pointing model_cache_dir somewhere ephemeral.
  if (has_nvidia_gpu) {
    const auto cuda_ep_root = PathFromUtf8(*config_.app_data_dir) / "ep" / "cuda-ep";
    bootstrappers.push_back(std::make_unique<CudaEpBootstrapper>(PathToUtf8(cuda_ep_root), register_ep));
  }

#if defined(__APPLE__)
#if defined(__aarch64__)
  // macOS uses ORT's built-in WebGPU provider, never the separately downloaded plugin.
  bootstrappers.push_back(std::make_unique<BuiltInWebGpuEpBootstrapper>(*ort_api_, *ort_env_, *logger_));
#endif
#else
  // Avoid downloading WebGPU when ORT's pre-registration hardware inventory has no GPU.
  if (WebGpuEpBootstrapper::IsSupportedPlatform() &&
      Utils::HasGpuHardwareDevice(*ort_api_, *ort_env_, *logger_)) {
    const auto webgpu_ep_root = PathFromUtf8(*config_.app_data_dir) / "ep" / "webgpu-ep";
    bootstrappers.push_back(std::make_unique<WebGpuEpBootstrapper>(PathToUtf8(webgpu_ep_root), register_ep));
  }
#endif
#endif

  const bool disable_nonessential_telemetry =
      config_.disable_nonessential_telemetry || IsAdditionalOptionEnabled(config_, "DisableNonessentialTelemetry") ||
      TelemetryEnvironment::IsTelemetryDisabledByEnvVar();
  const bool telemetry_hard_disabled = TelemetryEnvironment::IsCiEnvironment();
  auto telemetry = std::make_unique<OneDsTelemetry>(config_.app_name, *logger_, disable_nonessential_telemetry);
  try {
    telemetry->RecordProcessInfo(config_);
  } catch (const std::exception& ex) {
    logger_->Log(LogLevel::Warning,
                 fmt::format("telemetry ProcessInfo failed during Manager initialization: {}",
                             TelemetryInternal::SanitizeTelemetryValue(BoundedTelemetryCString(ex.what()))));
  } catch (...) {
    logger_->Log(LogLevel::Warning, "telemetry ProcessInfo failed during Manager initialization.");
  }

  telemetry_ = std::move(telemetry);
  ep_detector_ =
      std::make_unique<EpDetector>(*ort_api_, *ort_env_, std::move(bootstrappers), *logger_, *telemetry_);
  if (!disable_nonessential_telemetry && !telemetry_hard_disabled) {
    try {
      telemetry_->RecordHardwareInfo(BuildHardwareInfo(ep_detector_->GetAvailableDevicesToEPs()));
    } catch (const std::exception& ex) {
      logger_->Log(LogLevel::Warning,
                   fmt::format("telemetry HardwareInfo failed during initialization: {}",
                               TelemetryInternal::SanitizeTelemetryValue(BoundedTelemetryCString(ex.what()))));
    } catch (...) {
      logger_->Log(LogLevel::Warning, "telemetry HardwareInfo failed during initialization.");
    }
  }

  // Read configurable download concurrency (default 64)
  int download_concurrency = 64;
  auto it = config_.additional_options.find("NumModelDownloadThreads");
  if (it != config_.additional_options.end()) {
    try {
      download_concurrency = std::stoi(it->second);
      if (download_concurrency < 1) {
        download_concurrency = 1;
      }
    } catch (const std::exception&) {
      // Ignore invalid values, use default
    }
  }

  // Read whether cross-region fallback should be disabled (default: enabled).
  // Accepts case-insensitive true/1/yes.
  const bool disable_region_fallback = IsAdditionalOptionEnabled(config_, "DisableRegionFallback");

  download_manager_ =
      std::make_unique<DownloadManager>(*config_.model_cache_dir, config_.catalog_region.value_or("auto"),
                                        download_concurrency, *logger_, *telemetry_, disable_region_fallback);
  model_load_manager_ = std::make_unique<ModelLoadManager>(
      *ep_detector_, *logger_, non_generative_memory_budget_bytes,
      static_cast<size_t>(non_generative_readiness_concurrency));
  session_manager_ = std::make_unique<SessionManager>(*logger_);

  public_catalog_ = std::make_unique<AzureModelCatalog>(
      config_.catalog_urls, download_manager_->GetCacheDirectory(),
      [this](ModelInfo info, std::string local_path) { return CreateModel(std::move(info), std::move(local_path)); },
      *ep_detector_, *logger_, config_.external_service_url.has_value(), *telemetry_);
  local_catalog_ = std::make_unique<LocalModelCatalog>(
      PathFromUtf8(download_manager_->GetCacheDirectory()),
      [this](ModelInfo info, std::string local_path) {
        return CreateLocalModel(std::move(info), std::move(local_path));
      },
      *logger_);
}

Manager::~Manager() {
  const auto safe_log = [this](LogLevel level, std::string_view message) noexcept {
    try {
      if (logger_ != nullptr) {
        logger_->Log(level, message);
      }
    } catch (...) {
    }
  };

  try {
    Shutdown();
  } catch (const std::exception& e) {
    safe_log(LogLevel::Error,
             std::string("Exception while shutting down Manager subsystems during destruction: ") + e.what());
  } catch (...) {
    safe_log(LogLevel::Error, "Unknown exception while shutting down Manager subsystems during destruction.");
  }

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
  web_service_.reset();
#endif
  session_manager_.reset();
  if (model_load_manager_) {
    model_load_manager_->WaitForPredictiveRequests();
    model_load_manager_->ReleasePredictiveSessions();
  }
  model_load_manager_.reset();
  download_manager_.reset();
  local_catalog_.reset();
  public_catalog_.reset();
  azure_registry_catalogs_.clear();
  telemetry_.reset();

  for (auto it = oga_registered_ep_libraries_.rbegin();
       it != oga_registered_ep_libraries_.rend(); ++it) {
    try {
      OgaUnregisterExecutionProviderLibrary(it->c_str());
    } catch (const std::exception& error) {
      safe_log(LogLevel::Warning,
               std::string("EP unregister: ORT GenAI unregister failed for '") +
                   *it + "': " + error.what());
    }
  }
  oga_registered_ep_libraries_.clear();
  OgaShutdown();

  if (ort_api_ != nullptr && ort_env_ != nullptr) {
    for (auto it = registered_ep_libraries_.rbegin(); it != registered_ep_libraries_.rend(); ++it) {
      const auto& name = *it;
      OrtStatus* status = ort_api_->UnregisterExecutionProviderLibrary(ort_env_, name.c_str());
      if (status != nullptr) {
        const char* msg = ort_api_->GetErrorMessage(status);
        safe_log(LogLevel::Warning, std::string("EP unregister: UnregisterExecutionProviderLibrary failed for '") +
                                        name + "': " + (msg ? msg : "unknown"));
        ort_api_->ReleaseStatus(status);
      }
    }

    ep_detector_.reset();
    ort_api_->ReleaseEnv(ort_env_);
    ort_env_ = nullptr;
  } else {
    ep_detector_.reset();
  }

  if (s_oga_logger.load(std::memory_order_acquire) != nullptr) {
    SetOgaLogCallback(nullptr);
  }

  safe_log(LogLevel::Information, "Manager is being disposed.");

  // ORT may still emit late teardown logs from internal static cleanup after Manager destruction
  // due to GenAI keeping the OrtEnv alive until the process exits.
  // Clear s_ort_logger so OrtLogCallback does not dereference a dangling pointer and ignores late logs.
  s_ort_logger.store(nullptr, std::memory_order_release);
}

Manager& Manager::Create(const Configuration& config) {
  std::lock_guard<std::mutex> lock(s_mutex_);

  if (s_destroyed_) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE, "Manager cannot be created during process shutdown.");
  }

  if (s_owner_ != nullptr && s_owner_->instance != nullptr) {
    FL_LOG_AND_THROW(s_owner_->instance->GetLogger(), FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
                     "Manager already created. Call Destroy() first.");
  }

  // Construct into a local unique_ptr so a throw between construction and the post-init
  // telemetry/log calls cleans up the partially-initialized Manager instead of leaking it.
  // The constructor validates and resolves defaults; if it throws, no Manager exists.
  auto created = std::unique_ptr<Manager>(new Manager(config));

  // Telemetry/log failure during init must not leave the singleton in a half-initialized
  // state: catch and log, then proceed. The Manager itself is fully constructed at this
  // point — only the post-construction signaling can fail, and it's not load-bearing.
  try {
    created->telemetry_->RecordAction(Action::kCoreInitialize, ActionStatus::kSuccess, "", false, 0);
  } catch (const std::exception& ex) {
    created->GetLogger().Log(LogLevel::Error,
                             fmt::format("telemetry RecordAction failed during Create: {}",
                                         TelemetryInternal::SanitizeTelemetryValue(
                                             BoundedTelemetryCString(ex.what()))));
  }

  created->GetLogger().Log(LogLevel::Information, "Manager initialized successfully.");

  if (s_owner_ == nullptr) {
    // Register the actual owner after Manager's construction has initialized its static dependencies.
    static InstanceOwner owner(std::move(created));
    s_owner_ = &owner;
  } else {
    s_owner_->instance = std::move(created);
  }
  return *s_owner_->instance;
}

Manager& Manager::Instance() {
  std::lock_guard<std::mutex> lock(s_mutex_);
  if (s_owner_ == nullptr || s_owner_->instance == nullptr) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
             "Manager not created. Call Create() first. "
             "Manager must remain valid until all Model and Session instances are destroyed.");
  }

  return *s_owner_->instance;
}

void Manager::Destroy() {
  std::lock_guard<std::mutex> lock(s_mutex_);
  if (s_owner_ != nullptr) {
    s_owner_->instance.reset();
  }
}

ICatalog& Manager::GetCatalog() {
  return *public_catalog_;
}

ICatalog& Manager::GetCatalog(CatalogType type) {
  switch (type) {
    case CatalogType::kPublic:
      return *public_catalog_;
    case CatalogType::kLocal:
      return *local_catalog_;
    case CatalogType::kAzureRegistry:
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
               "Azure Registry catalog requires option 'name'; call GetCatalog(type, options)");
    default:
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "unknown catalog type");
  }
}

ICatalog& Manager::GetCatalog(CatalogType type, const KeyValuePairs& options) {
  if (type != CatalogType::kAzureRegistry) {
    if (!options.empty()) FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "this catalog does not accept options");
    return GetCatalog(type);
  }
  const auto settings = AzureRegistryCatalog::NormalizeOptions(options);
  std::lock_guard lock(azure_registry_catalogs_mutex_);
  auto& catalog = azure_registry_catalogs_[settings.Entries()];
  if (!catalog) {
    catalog = std::make_unique<AzureRegistryCatalog>(settings.Find("name"), config_, *ep_detector_, *model_load_manager_,
        *logger_, *telemetry_, nullptr, settings.Find("credential"),
        IsAdditionalOptionEnabled(config_, "AzureRegistryModelCacheOnly"));
    if (catalog_runtime_devices_) {
      static_cast<RemoteModelCatalog&>(*catalog).SetRuntimeDevices(*catalog_runtime_devices_, catalog_execution_targets_);
    }
  }
  return *catalog;
}

void Manager::SetCatalogRuntimeDevices(std::map<std::string, std::vector<std::string>> devices,
                                      std::vector<ExecutionTarget> execution_targets) {
  std::lock_guard lock(azure_registry_catalogs_mutex_);
  static_cast<RemoteModelCatalog&>(*public_catalog_).SetRuntimeDevices(devices, execution_targets);
  for (auto& [registry, catalog] : azure_registry_catalogs_) {
    static_cast<RemoteModelCatalog&>(*catalog).SetRuntimeDevices(devices, execution_targets);
  }
  catalog_runtime_devices_ = std::move(devices);
  catalog_execution_targets_ = std::move(execution_targets);
}

void Manager::StartWebService() {
  if (web_service_running_) {
    FL_LOG_AND_THROW(*logger_, FOUNDRY_LOCAL_ERROR_INVALID_USAGE, "web service is already running");
  }

  if (config_.external_service_url.has_value()) {
    FL_LOG_AND_THROW(*logger_, FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
                     "cannot start local web service when external_service_url is configured");
  }

  ActionTracker tracker(Action::kCoreServiceStart, *telemetry_);

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
  web_service_ = std::make_unique<WebService>(*public_catalog_, *local_catalog_, *logger_, *config_.model_cache_dir, *model_load_manager_, *session_manager_, *telemetry_, [this]() { RequestShutdown(); }, shared_host_lifetime_);

  auto endpoints = config_.web_service_endpoints;
  if (endpoints.empty()) {
    endpoints.push_back("http://127.0.0.1:0");
  }

  auto urls = web_service_->Start(endpoints);
  {
    std::lock_guard lock(urls_mutex_);
    bound_urls_ = std::move(urls);
  }

  web_service_running_ = true;
  try {
    telemetry_->StartSession();
  } catch (const std::exception& ex) {
    logger_->Log(LogLevel::Warning, "telemetry StartSession failed: " +
                                        TelemetryInternal::SanitizeTelemetryValue(BoundedTelemetryCString(ex.what())));
  } catch (...) {
    logger_->Log(LogLevel::Warning, "telemetry StartSession failed with unknown error");
  }
  tracker.SetStatus(ActionStatus::kSuccess);
#else
  FL_LOG_AND_THROW(*logger_, FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
                   "web service requires oatpp (build with FOUNDRY_LOCAL_BUILD_SERVICE=ON)");
#endif
}

void Manager::SetSharedHostLifetime(std::shared_ptr<hosting::HostLifetime> lifetime) {
  if (!lifetime || web_service_running_ ||
      (shared_host_lifetime_ && shared_host_lifetime_ != lifetime)) {
    FL_LOG_AND_THROW(*logger_, FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
                     "shared-host HTTP admission must be configured once before starting the web service");
  }

  shared_host_lifetime_ = std::move(lifetime);
}

const std::vector<std::string>& Manager::GetWebServiceUrls() const {
  std::lock_guard lock(urls_mutex_);
  return *url_snapshots_.insert(bound_urls_).first;
}

void Manager::StopWebService() {
  if (!web_service_running_) {
    // No-op rather than throw: the public-API contract treats StopWebService() as idempotent so
    // callers can shut down unconditionally without first probing service state.
    logger_->Log(LogLevel::Information, "StopWebService called but web service is not running; ignoring");
    return;
  }

  ActionTracker tracker(Action::kCoreServiceStop, *telemetry_);

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
  web_service_->Stop();
  try {
    telemetry_->EndSession();
  } catch (const std::exception& ex) {
    logger_->Log(LogLevel::Warning, "telemetry EndSession failed: " +
                                        TelemetryInternal::SanitizeTelemetryValue(BoundedTelemetryCString(ex.what())));
  } catch (...) {
    logger_->Log(LogLevel::Warning, "telemetry EndSession failed with unknown error");
  }
  web_service_.reset();
  web_service_running_ = false;
  {
    std::lock_guard lock(urls_mutex_);
    bound_urls_.clear();
  }
  tracker.SetStatus(ActionStatus::kSuccess);
#else
  FL_LOG_AND_THROW(*logger_, FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
                   "web service requires oatpp (build with FOUNDRY_LOCAL_BUILD_SERVICE=ON)");
#endif
}

void Manager::RequestShutdown() {
  bool expected = false;
  if (!shutdown_requested_.compare_exchange_strong(expected, true)) {
    return;  // already shutting down
  }

  logger_->Log(LogLevel::Information, "Shutdown requested");

  model_load_manager_->RejectNewLoads();
  session_manager_->CancelAll();
}

void Manager::Shutdown() {
  RequestShutdown();

  bool expected = false;
  if (!shutdown_started_.compare_exchange_strong(expected, true)) {
    return;
  }

  // Order matters:
  //   1. Reject new loads so callers gated on IsShutdownRequested can stop early.
  //   2. Cancel in-flight generations BEFORE stopping the web service. StopWebService() hard-joins
  //      streaming threads; a generation grinding in ORT GenAI only stops when request cancellation is
  //      set, so cancelling first is what lets JoinAll() return promptly instead of deadlocking
  //      process shutdown.
  //   3. Stop the web service (JoinAll now unblocks), then drain HTTP-tracked sessions.
  //   4. Unload all models, polling per-model session refcount for direct-API users who haven't
  //      dropped their flSession* yet. Bounded by timeout so a stuck caller can't block shutdown.
  if (web_service_running_) {
    StopWebService();
  }

  session_manager_->WaitForDrain();
  model_load_manager_->UnloadAll();
}

bool Manager::IsShutdownRequested() const { return shutdown_requested_.load(); }

const Configuration& Manager::GetConfiguration() const { return config_; }

Model Manager::CreateModel(ModelInfo info, std::string local_path) {
  return Model::FromModelInfo(std::move(info), std::move(local_path), *download_manager_, *model_load_manager_);
}

Model Manager::CreateLocalModel(ModelInfo info, std::string local_path) {
  return Model::FromLocalRegistration(std::move(info), std::move(local_path), *download_manager_,
                                      *model_load_manager_);
}

DownloadManager& Manager::GetDownloadManager() { return *download_manager_; }

ModelLoadManager& Manager::GetModelLoadManager() { return *model_load_manager_; }

SessionManager& Manager::GetSessionManager() { return *session_manager_; }

ILogger& Manager::GetLogger() { return *logger_; }

ITelemetry& Manager::GetTelemetry() { return *telemetry_; }

const IEpDetector& Manager::GetEpDetector() const { return *ep_detector_; }

IEpDetector& Manager::GetEpDetector() { return *ep_detector_; }

EpDownloadResult Manager::DownloadAndRegisterEps(const std::vector<std::string>* names,
                                                 const IEpBootstrapper::ProgressCallback& progress_cb) {
  auto result = ep_detector_->DownloadAndRegisterEps(names, progress_cb);

  // EP registration changes which device/EP filters the catalog uses. Invalidate whenever at
  // least one EP registered — including partial success, where result.success is false because
  // another EP failed — so the next catalog query re-fetches with the updated filters.
  if (!result.registered_eps.empty()) {
    public_catalog_->InvalidateCache();
    std::lock_guard lock(azure_registry_catalogs_mutex_);
    for (auto& [registry, catalog] : azure_registry_catalogs_) catalog->InvalidateCache();
  }

  // Warn if any EPs failed to download or register, but keep going: CPU is always available and
  // any EPs that did register remain usable. This is not treated as an error.
  if (!result.cancelled && !result.failed_eps.empty()) {
    const auto join = [](const std::vector<std::string>& eps) {
      std::string joined;
      for (size_t i = 0; i < eps.size(); ++i) {
        joined += (i ? ", " : "") + eps[i];
      }
      return joined;
    };

    std::string message = "Failed to download or register EP(s) [" + join(result.failed_eps) +
                          "]; continuing with the remaining execution providers (CPU is always "
                          "available";
    if (!result.registered_eps.empty()) {
      message += "; also registered: [" + join(result.registered_eps) + "]";
    }
    message += "). See earlier logs for the underlying cause.";
    logger_->Log(LogLevel::Warning, message);
  }

  return result;
}

}  // namespace fl
