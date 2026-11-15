// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "ep_detection/webgpu_ep_bootstrapper.h"

#include "logger.h"
#include "platform/dynlib_loader.h"
#include "utils.h"

#include <fmt/format.h>
#include <onnxruntime_cxx_api.h>

#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>

namespace {

constexpr const char* kLockFileName = "webgpu-ep.lock";
constexpr int kMaxInstallAttempts = 5;

constexpr const char* kRegistrationName = "Foundry.WebGPU";
constexpr const char* kWebGpuProviderOverrideEnv = "FOUNDRY_LOCAL_WEBGPU_EP_LIBRARY";
constexpr uint64_t kArchiveMaxBytes = 64ULL * 1024 * 1024;

std::optional<fl::EpBundleManifest> BuildWebGpuManifest() {
#if defined(_WIN32) && defined(_M_ARM64)
  fl::EpBundleManifest manifest;
  manifest.bundle_id = "webgpu-ep-0.6.0-win-arm64";
  manifest.provider_relative_path = "onnxruntime_providers_webgpu.dll";
  manifest.artifacts = {{
      .id = "webgpu-ep",
      .url = "https://foundrypackages-ffhrdhbxb7gpdreh.b02.azurefd.net/webgpu_ep_0.6.0_win-arm64.zip",
      .is_archive = true,
      .archive_sha256 = "50c2e995eb2ef632d1b95877f667bdbbb2f78b79c0cb3bbfa22079fa66d92d3c",
      .extracted_files =
          {
              {.relative_path = "D3D12/D3D12Core.dll",
               .sha256 = "22b9a7bcc14c73c159b5bca6dccea8621e671c0a2563a4a6984511c34c7c0662"},
              {.relative_path = "D3D12/d3d12SDKLayers.dll",
               .sha256 = "7a70eae8658cdb42eb0f2e868516a0587c01826797741f55da00ec32edeb8e12"},
              {.relative_path = "dxcompiler.dll",
               .sha256 = "06d7e616e7825083f2bb80a3e1d48ad83a43ce981502543b7904e176a81ba3b8"},
              {.relative_path = "onnxruntime_providers_webgpu.dll",
               .sha256 = "2f62bddd2a902d76107f8b10015bab9c6e7dfbc296f1eb673006b6486b2f664b"},
          },
      .ignored_archive_paths = {"version.json"},
      .archive_max_bytes = kArchiveMaxBytes,
      .raw_relative_path = "",
      .raw_sha256 = "",
      .raw_max_bytes = 0,
  }};
  return manifest;
#elif defined(_WIN32) && defined(_M_X64)
  fl::EpBundleManifest manifest;
  manifest.bundle_id = "webgpu-ep-0.6.0-win-x64";
  manifest.provider_relative_path = "onnxruntime_providers_webgpu.dll";
  manifest.artifacts = {{
      .id = "webgpu-ep",
      .url = "https://foundrypackages-ffhrdhbxb7gpdreh.b02.azurefd.net/webgpu_ep_0.6.0_win-x64.zip",
      .is_archive = true,
      .archive_sha256 = "42824c6177439c515ebc533784b2416b7f7473eb5da507df815044c62f499699",
      .extracted_files =
          {
              {.relative_path = "D3D12/D3D12Core.dll",
               .sha256 = "85d7f21ffa11fd96d0657ec30c75c805bcd0d2458f602a27b7f111789e64e116"},
              {.relative_path = "D3D12/d3d12SDKLayers.dll",
               .sha256 = "77e982bc1148d48d1d47301c7bc8bc2c62dea987bf23f5b4c16b7786ac2d4f01"},
              {.relative_path = "dxcompiler.dll",
               .sha256 = "0e7b89bb8642589b64dfec46c99f147ce391379ec21120f8d488d9bb2a6ff620"},
              {.relative_path = "onnxruntime_providers_webgpu.dll",
               .sha256 = "cbb86ec91872880a323179814a0e31f88ceaa1750574cec57a15ece1a1e29fee"},
          },
      .ignored_archive_paths = {"version.json"},
      .archive_max_bytes = kArchiveMaxBytes,
      .raw_relative_path = "",
      .raw_sha256 = "",
      .raw_max_bytes = 0,
  }};
  return manifest;
#elif defined(__APPLE__) && defined(__aarch64__)
  fl::EpBundleManifest manifest;
  manifest.bundle_id = "webgpu-ep-0.6.0-macos-arm64";
  manifest.provider_relative_path = "libonnxruntime_providers_webgpu.dylib";
  manifest.artifacts = {{
      .id = "webgpu-ep",
      .url = "https://foundrypackages-ffhrdhbxb7gpdreh.b02.azurefd.net/webgpu_ep_0.6.0_macos-arm64.zip",
      .is_archive = true,
      .archive_sha256 = "a1f15414fc5c2ea1f5d446df64118e4a507d0c8da3b6a4b999d208512ed85a14",
      .extracted_files =
          {
              {.relative_path = "libonnxruntime_providers_webgpu.dylib",
               .sha256 = "1824eff20892a46458fe276b412c2cbcb2f704a8d056084e89d7a45374c72fb8"},
          },
      .ignored_archive_paths = {"version.json"},
      .archive_max_bytes = kArchiveMaxBytes,
      .raw_relative_path = "",
      .raw_sha256 = "",
      .raw_max_bytes = 0,
  }};
  return manifest;
#else
  return std::nullopt;
#endif
}

}  // anonymous namespace

namespace fl {

BuiltInWebGpuEpBootstrapper::BuiltInWebGpuEpBootstrapper(const OrtApi& ort_api, const OrtEnv& ort_env, ILogger& logger) {
  const OrtEpDevice* const* devices = nullptr;
  size_t count = 0;
  Ort::Status status(ort_api.GetEpDevices(&ort_env, &devices, &count));
  if (!status.IsOK()) {
    logger.Log(LogLevel::Warning, "WebGPU EP: failed to query built-in provider: " + status.GetErrorMessage());
    return;
  }

  for (size_t i = 0; i < count; ++i) {
    const char* name = ort_api.EpDevice_EpName(devices[i]);
    if (name != nullptr && name_ == name &&
        ort_api.HardwareDevice_Type(ort_api.EpDevice_Device(devices[i])) == OrtHardwareDeviceType_GPU) {
      registered_ = true;
      break;
    }
  }

  logger.Log(registered_ ? LogLevel::Information : LogLevel::Warning,
             registered_ ? "WebGPU EP: using the provider built into ONNX Runtime"
                         : "WebGPU EP: built-in provider is unavailable; plugin loading is disabled");
}

const std::string& BuiltInWebGpuEpBootstrapper::Name() const { return name_; }

bool BuiltInWebGpuEpBootstrapper::IsRegistered() const { return registered_; }

bool BuiltInWebGpuEpBootstrapper::DownloadAndRegister(bool /*force*/, const ProgressCallback& progress_cb,
                                                      ILogger& /*logger*/, bool* downloaded) {
  if (downloaded) {
    *downloaded = false;
  }

  return registered_ && (!progress_cb || progress_cb(name_, 100.0f));
}

bool BuiltInWebGpuEpBootstrapper::PrepareForModelLoad(ILogger& /*logger*/) { return registered_; }

WebGpuEpBootstrapper::WebGpuEpBootstrapper(std::string root_dir, EpRegistrationCallback register_ep,
                                           EpBundleManifestFactory manifest_factory, EpArtifactDownloadFn download_fn)
    : register_ep_(std::move(register_ep)),
      manifest_factory_(manifest_factory ? std::move(manifest_factory) : [] { return BuildWebGpuManifest(); }),
      installer_(std::filesystem::path(root_dir), kLockFileName, "WebGPU EP", std::move(download_fn)) {}

const std::string& WebGpuEpBootstrapper::Name() const { return name_; }

bool WebGpuEpBootstrapper::IsRegistered() const { return registered_; }

bool WebGpuEpBootstrapper::DownloadAndRegister(bool force, const ProgressCallback& progress_cb, ILogger& logger,
                                               bool* downloaded) {
  if (downloaded) {
    *downloaded = false;
  }

  if (registered_ && !force) {
    if (progress_cb) {
      progress_cb(name_, 100.0f);
    }
    return true;
  }

  if (!force && attempts_ >= kMaxInstallAttempts) {
    logger.Log(LogLevel::Warning, "WebGPU EP: max install attempts reached");
    return false;
  }

  attempts_++;

  try {
    auto override_path = Utils::GetEnv(kWebGpuProviderOverrideEnv);
    if (override_path.has_value() && !override_path->empty()) {
      std::filesystem::path provider_path = std::filesystem::absolute(*override_path);

      if (!std::filesystem::exists(provider_path)) {
        logger.Log(LogLevel::Warning, fmt::format("WebGPU EP: {} set but file does not exist ({})",
                                                  kWebGpuProviderOverrideEnv, provider_path.string()));
        return false;
      }

      if (progress_cb && !progress_cb(name_, kEpReadyToRegisterProgress)) {
        return false;
      }

      if (!register_ep_(kRegistrationName, provider_path)) {
        logger.Log(LogLevel::Warning, fmt::format("WebGPU EP: ORT registration failed for override {}={}",
                                                  kWebGpuProviderOverrideEnv, provider_path.string()));
        return false;
      }

      registered_ = true;
      bundle_dir_ = provider_path.parent_path();

      if (progress_cb) {
        progress_cb(name_, 100.0f);
      }

      logger.Log(LogLevel::Information, fmt::format("WebGPU EP: ready (override_env={} install_path={})",
                                                    kWebGpuProviderOverrideEnv, provider_path.string()));
      return true;
    }

    auto manifest = manifest_factory_();
    if (!manifest.has_value()) {
      logger.Log(LogLevel::Warning, "WebGPU EP: no bundle available for this platform");
      return false;
    }

    const auto install_policy = force ? EpBundleInstallPolicy::ForceDownload : EpBundleInstallPolicy::ReuseVerified;
    auto txn = installer_.EnsureInstalled(*manifest, progress_cb, logger, install_policy);
    if (!txn) {
      return false;
    }

    if (!txn->Activate()) {
      logger.Log(LogLevel::Warning, "WebGPU EP: failed to activate bundle");
      return false;
    }

    const auto provider_path = txn->provider_path();
    if (!register_ep_(kRegistrationName, provider_path)) {
      logger.Log(LogLevel::Warning, "WebGPU EP: ORT registration failed");
      txn->Rollback();
      return false;
    }

    registered_ = true;
    bundle_dir_ = txn->bin_dir();
    if (downloaded) {
      *downloaded = txn->downloaded();
    }
    txn->Finalize();

    if (progress_cb) {
      progress_cb(name_, 100.0f);
    }

    logger.Log(LogLevel::Information, fmt::format("WebGPU EP: ready (install_path={})", txn->bin_dir().string()));
    return true;
  } catch (const std::exception& e) {
    logger.Log(LogLevel::Warning, fmt::format("WebGPU EP: error: {}", e.what()));
    return false;
  }
}

bool WebGpuEpBootstrapper::PrepareForModelLoad(ILogger& logger) {
#ifdef _WIN32
  return platform::SetDynamicLibrarySearchDirectory(bundle_dir_, logger);
#else
  (void)logger;
  return true;
#endif
}

bool WebGpuEpBootstrapper::IsSupportedPlatform() {
#if (defined(_WIN32) && (defined(_M_ARM64) || defined(_M_X64))) || (defined(__APPLE__) && defined(__aarch64__))
  return true;
#else
  return false;
#endif
}

}  // namespace fl
