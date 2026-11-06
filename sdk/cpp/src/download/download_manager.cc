// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "download/download_manager.h"
#include "catalog/non_generative_package.h"
#include "http/model_http_transport.h"
#include "platform/cross_process_file_lock.h"
#include "download/inference_model_writer.h"
#include "exception.h"
#include "inferencing/model_load_manager.h"
#include "inferencing/generative/genai_config.h"
#include "log_level.h"
#include "logger.h"
#include "telemetry/download_tracker.h"
#include "telemetry/telemetry.h"
#include "util/path_safety.h"
#include "util/region_fallback.h"
#include "util/utf8_path.h"
#include "utils.h"

#include <foundry_local/foundry_local_c.h>
#include <nlohmann/json.hpp>

#include <cctype>
#include <chrono>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>

namespace fl {

namespace {

const char* kDownloadSignalFileName = "download.tmp";
const char* kGenAIConfigFileName = "genai_config.json";
const char* kInferenceModelFileName = "inference_model.json";
const char* kDefaultRegistryRegion = "centralus";

bool IsRevisionName(const std::filesystem::path& name) {
  const auto value = PathToUtf8(name);
  if (value.size() < 2 || value.front() != 'v') {
    return false;
  }

  for (size_t i = 1; i < value.size(); ++i) {
    if (value[i] < '0' || value[i] > '9') {
      return false;
    }
  }

  return true;
}

std::string ReadModelIdForRemoval(const std::filesystem::path& metadata_path) {
  std::ifstream metadata(metadata_path);
  if (!metadata.is_open()) {
    return {};
  }

  const auto json = nlohmann::json::parse(metadata, nullptr, false);
  if (!json.is_object() || !json.contains("Name") || !json["Name"].is_string()) {
    return {};
  }

  auto model_id = json["Name"].get<std::string>();
  if (!model_id.empty() && model_id.find(':') == std::string::npos) {
    model_id += ":0";
  }

  return model_id;
}

void ValidateRemovalOwnership(const std::filesystem::path& root, const std::string& model_id) {
  for (const auto& entry : std::filesystem::recursive_directory_iterator(root)) {
    if (!entry.is_regular_file() || entry.path().filename() != kInferenceModelFileName) {
      continue;
    }

    const auto metadata_id = ReadModelIdForRemoval(entry.path());
    if (!metadata_id.empty() && metadata_id != model_id) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE,
               "cannot remove model cache containing another model: " + metadata_id + " at " +
                   PathToUtf8(entry.path()));
    }
  }
}

// The caller must hold the parent's download lock throughout inspection and removal.
bool CanRemoveNonstandardParent(const std::filesystem::path& parent, const std::string& model_id) {
  bool has_ownership_evidence = false;
  for (const auto& entry : std::filesystem::directory_iterator(parent)) {
    const auto name = entry.path().filename();
    if (entry.is_regular_file() && (name == kDownloadSignalFileName || name == ".download.progress")) {
      has_ownership_evidence = true;
    } else if (entry.is_regular_file() && name == ".download.lock") {
      continue;
    } else if (entry.is_regular_file() && name == kInferenceModelFileName) {
      const auto metadata_id = ReadModelIdForRemoval(entry.path());
      if (!metadata_id.empty() && metadata_id != model_id) {
        return false;
      }

      has_ownership_evidence = has_ownership_evidence || metadata_id == model_id;
    } else if (entry.is_directory() && !entry.is_symlink() && IsRevisionName(name)) {
      const auto metadata_id = ReadModelIdForRemoval(entry.path() / kInferenceModelFileName);
      // Corrupt metadata must not prevent cleanup, but a known different model must never be removed.
      if (!metadata_id.empty() && metadata_id != model_id) {
        return false;
      }
    } else {
      return false;
    }
  }

  return has_ownership_evidence;
}

/// Check whether inference_model.json exists at the root or in any immediate
/// subdirectory.  This is the definitive proof that a download completed
/// successfully — DownloadModel writes it in Step 3.
bool HasInferenceModelJson(const std::string& model_path) {
  const auto native_path = PathFromUtf8(model_path);
  if (std::filesystem::exists(native_path / kInferenceModelFileName)) {
    return true;
  }

  std::error_code ec;
  std::filesystem::directory_iterator it(native_path, ec);
  if (ec) {
    return false;
  }

  for (const auto& entry : it) {
    if (entry.is_directory(ec)) {
      if (std::filesystem::exists(entry.path() / kInferenceModelFileName)) {
        return true;
      }
    }
  }

  return false;
}

/// Resolve the effective model path — the directory containing genai_config.json.
/// For single-variant models this is model_path itself.
/// For multi-variant models it's the first subdirectory containing genai_config.json.
std::string ResolveEffectiveModelPath(const std::string& model_path) {
  const auto native_path = PathFromUtf8(model_path);
  auto root_config = native_path / kGenAIConfigFileName;
  if (std::filesystem::exists(root_config)) {
    return model_path;
  }

  std::error_code ec;
  std::filesystem::directory_iterator it(native_path, ec);
  if (ec) {
    return model_path;
  }

  for (const auto& entry : it) {
    if (entry.is_directory(ec)) {
      auto sub_config = entry.path() / kGenAIConfigFileName;
      if (std::filesystem::exists(sub_config)) {
        return PathToUtf8(entry.path());
      }
    }
  }

  // No genai_config.json found — return root
  return model_path;
}

/// Convert ':<version>' suffix to '-<version>' for filesystem compatibility.
/// Matches C# AzureFoundryLocalDownloadClientProvider.GetModelDirectoryName.
std::string FixVersionSuffix(const std::string& name) {
  auto last_colon = name.rfind(':');
  if (last_colon == std::string::npos || last_colon == 0) {
    return name;
  }

  // Check that what follows the colon is a number
  auto suffix = name.substr(last_colon + 1);
  bool all_digits = !suffix.empty();
  for (char c : suffix) {
    if (c < '0' || c > '9') {
      all_digits = false;
      break;
    }
  }

  if (!all_digits) {
    return name;
  }

  return name.substr(0, last_colon) + "-" + suffix;
}

/// Reject any string that, if used as a single path segment, could escape the cache root or
/// produce a Windows-reserved/ambiguous path. The catalog is HTTPS-fetched from MS-controlled
/// servers, so this is defense-in-depth — we never trust untrusted bytes to address the
/// filesystem directly.
std::string SanitizeForPathSegment(std::string_view name) {
  if (name.empty()) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "path segment is empty");
  }

  // Whitespace at either end and a trailing '.' are silently stripped by Windows when
  // resolving paths, which can cause surprising aliasing. Reject outright.
  auto first = static_cast<unsigned char>(name.front());
  auto last = static_cast<unsigned char>(name.back());
  if (std::isspace(first) || std::isspace(last) || name.front() == '.' || name.back() == '.') {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "path segment has leading/trailing whitespace or '.': '" + std::string(name) + "'");
  }

  for (char c : name) {
    if (c == '\0') {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "path segment contains null byte");
    }

    // Reject any path separator or Windows drive/stream marker so the value cannot
    // expand into multiple components or address an unrelated volume.
    if (c == '/' || c == '\\' || c == ':') {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
               std::string("path segment contains forbidden character '") + c + "': '" +
                   std::string(name) + "'");
    }
  }

  // Reject `..` (and any segment that is purely dots) — even after the separator check
  // above, a literal ".." would still resolve as parent on every filesystem.
  bool only_dots = true;
  for (char c : name) {
    if (c != '.') {
      only_dots = false;
      break;
    }
  }
  if (only_dots) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "path segment is reserved ('.' or '..'): '" + std::string(name) + "'");
  }

  return std::string(name);
}

std::string NormalizeConfiguredRegion(std::string_view catalog_region) {
  const auto normalized = ToLower(std::string(catalog_region));
  return normalized == "auto" ? "" : normalized;
}

std::string ResolveRegion(const std::string& config_region, const ModelInfo& info) {
  // Explicit configured region always wins; then the model's detected region; then the default registry region.
  if (!config_region.empty()) {
    return config_region;
  }

  if (!info.detected_region.empty()) {
    return info.detected_region;
  }

  return kDefaultRegistryRegion;
}

}  // anonymous namespace

DownloadManager::DownloadManager(std::string cache_directory, std::string_view catalog_region, int max_concurrency,
                                 ILogger& logger, ITelemetry& telemetry, bool disable_region_fallback,
                                 std::unique_ptr<ModelRegistryClient> registry_client,
                                 std::unique_ptr<IBlobDownloader> blob_downloader,
                                 std::function<ModelContainer(const ModelInfo&)> artifact_resolver,
                                 std::shared_ptr<http::ModelHttpTransport> model_http_transport)
    : cache_directory_(std::move(cache_directory)),
      config_region_(NormalizeConfiguredRegion(catalog_region)),
      max_concurrency_(max_concurrency),
      logger_(logger),
      registry_client_(registry_client ? std::move(registry_client)
                                       : std::make_unique<ModelRegistryClient>(
                                             kDefaultRegistryRegion, logger,
                                             std::make_unique<RegionFallback>(logger, !disable_region_fallback),
                                             HttpGetResponseFn{}, model_http_transport)),
      blob_downloader_(blob_downloader ? std::move(blob_downloader) : std::make_unique<AzureBlobDownloader>(logger, model_http_transport ? model_http_transport->AzureTransport() : nullptr)),
      artifact_resolver_(std::move(artifact_resolver)),
      telemetry_(telemetry) {}

DownloadManager::~DownloadManager() = default;

std::string DownloadManager::ComputeModelPath(const ModelInfo& info) const {
  // Get publisher from string properties
  std::string publisher;
  auto it = info.string_properties.find(FOUNDRY_LOCAL_MODEL_PROP_PUBLISHER_STR);
  if (it != info.string_properties.end()) {
    publisher = it->second;
  }

  // Sanitize each component separately so untrusted catalog input cannot inject path
  // separators, '..', drive letters, or trailing dots that would let it escape
  // cache_directory_ or alias another model.
  // model_id format is "name:version" — split, sanitize each piece, then re-join via
  // FixVersionSuffix so the on-disk layout is unchanged for valid inputs.
  std::string sanitized_model_dir;
  auto last_colon = info.model_id.rfind(':');
  if (last_colon == std::string::npos || last_colon == 0) {
    sanitized_model_dir = SanitizeForPathSegment(info.model_id);
  } else {
    auto bare_id = std::string_view(info.model_id).substr(0, last_colon);
    auto version = std::string_view(info.model_id).substr(last_colon + 1);
    SanitizeForPathSegment(bare_id);
    SanitizeForPathSegment(version);
    sanitized_model_dir = FixVersionSuffix(info.model_id);
  }

  auto full_path = PathFromUtf8(cache_directory_);
  if (!publisher.empty()) {
    full_path /= PathFromUtf8(SanitizeForPathSegment(publisher));
  }
  full_path /= PathFromUtf8(sanitized_model_dir);

  // Final defense in depth: even after segment-level sanitization, confirm the
  // resolved path is still inside the cache directory.
  if (!IsPathWithinDirectory(full_path, PathFromUtf8(cache_directory_))) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
             "computed model path escapes cache directory: " + PathToUtf8(full_path));
  }

  return PathToUtf8(full_path);
}

std::string DownloadManager::DownloadModel(const ModelInfo& info,
                                           std::function<int(float)> progress_cb,
                                           const std::string& user_agent) {
  using clock = std::chrono::steady_clock;
  auto lock_wait_start = clock::now();

  // Serialize all model downloads in this process: only one runs at a time, so it
  // gets the full network and disk instead of competing with another download.
  // The cross-process file lock taken below extends the guarantee across every
  // process and app that shares this cache directory.
  std::unique_lock<std::mutex> download_guard(download_mutex_);

  // RAII telemetry tracker — emits a "Download" event on destruction with whatever
  // fields have been populated. Default status is kFailure so abrupt exits (exceptions)
  // are recorded as failures; the happy path explicitly sets kSuccess / kSkipped.
  DownloadTracker tracker(info.model_id, user_agent, telemetry_);
  tracker.SetMaxConcurrency(static_cast<int32_t>(max_concurrency_));
  auto record_lock_wait = [&]() {
    tracker.SetLockWaitMs(std::chrono::duration_cast<std::chrono::milliseconds>(
                              clock::now() - lock_wait_start)
                              .count());
  };
  auto record_stats = [&](const BlobDownloadStats& stats) {
    tracker.SetEnumerationMs(stats.enumeration_ms);
    tracker.SetDownloadMs(stats.download_ms);
    tracker.SetFileCount(stats.file_count);
    tracker.SetTotalSizeBytes(stats.total_size_bytes);
    tracker.SetAlreadyCachedBytes(stats.already_cached_bytes);
    tracker.SetSkippedFileCount(stats.skipped_file_count);
  };

  auto model_path = ComputeModelPath(info);
  const auto native_model_path = PathFromUtf8(model_path);

  // Fast path: serve the cache without taking the cross-process lock.
  // A valid cache hit requires: directory exists, no in-progress signal file, and
  // inference_model.json is present (written by DownloadModel on successful completion).
  auto signal_path = native_model_path / kDownloadSignalFileName;
  if (IsCompletedModelPath(model_path)) {
    // Already cached and download was complete — cancellation request is
    // meaningless at 100%, so the return value is intentionally ignored.
    if (progress_cb) {
      progress_cb(100.0f);
    }

    record_lock_wait();
    tracker.SetStatus(ActionStatus::kSkipped);
    return ResolveEffectiveModelPath(model_path);
  }

  if (info.uri.empty()) {
    auto ex = std::runtime_error("cannot download model: empty URI (asset_id)");
    tracker.RecordException(ex);
    FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, "cannot download model: empty URI (asset_id)");
  }

  // Create output directory before taking the cross-process lock, since the lock
  // file lives inside it.
  std::filesystem::create_directories(native_model_path);

  // Serialize across processes that share this cache directory. Inside the
  // running process the download mutex already serializes downloads; the file
  // lock protects against a second SDK instance (e.g. another service or CLI)
  // racing on the same model directory.
  auto cancel_pred = [&progress_cb]() -> bool {
    // progress_cb returning non-zero is the SDK's cancellation signal. Reusing
    // it here also acts as a periodic heartbeat (0%) while we wait for the
    // other process to finish.
    return progress_cb && progress_cb(0.0f) != 0;
  };
  auto lock = CrossProcessFileLock::TryAcquireForDirectory(native_model_path, logger_);
  if (!lock) {
    logger_.Log(LogLevel::Information,
                "Model download is being performed by another process. Waiting on lock at '" +
                    model_path + "'...");
    // Don't hold the in-process download mutex while blocking on the cross-process
    // lock: that wait can last minutes to hours (another process is downloading),
    // and freezing every unrelated in-process model download for that long is far
    // worse than the bandwidth contention this mutex exists to prevent. Release it
    // for the wait and re-acquire before the cache re-check + download below.
    //
    // Re-acquiring after the wait can briefly hold this model's file lock while a
    // different model's download owns the mutex: this model's lock is then held but
    // idle, so another process waiting on it is blocked until the in-process download
    // ahead finishes. That window is bounded — the mutex holder is always making
    // progress and releases it — not a deadlock. Deadlock-freedom relies on the
    // blocking file-lock wait staying outside the mutex: the fast path above locks
    // mutex-then-file-lock while this path locks file-lock-then-mutex, and the
    // opposite order is only safe because the *blocking* file-lock acquire
    // (WaitForDirectoryLock) never runs while the mutex is held — the in-line acquire
    // at the top is the non-blocking TryAcquireForDirectory. Keep it that way.
    download_guard.unlock();
    CrossProcessFileLock::WaitExitReason wait_exit_reason = CrossProcessFileLock::WaitExitReason::kNone;
    try {
      lock = CrossProcessFileLock::WaitForDirectoryLock(
          native_model_path, cancel_pred, logger_, std::chrono::milliseconds{1250}, std::chrono::hours{3},
          &wait_exit_reason);
    } catch (const std::exception& ex) {
      record_lock_wait();
      switch (wait_exit_reason) {
        case CrossProcessFileLock::WaitExitReason::kCanceled:
          tracker.SetDownloadWaitResult("Canceled");
          break;
        case CrossProcessFileLock::WaitExitReason::kTimedOut:
          tracker.SetDownloadWaitResult("TimedOut");
          break;
        default:
          tracker.SetDownloadWaitResult("Failed");
          break;
      }
      tracker.RecordException(ex);
      throw;
    }
    download_guard.lock();
  }
  record_lock_wait();

  // Another process may have just completed the download we were waiting on.
  // Re-check the cache now that we hold the lock.
  if (IsCompletedModelPath(model_path)) {
    if (progress_cb) {
      progress_cb(100.0f);
    }
    tracker.SetStatus(ActionStatus::kSkipped);
    tracker.SetDownloadWaitResult("CompletedByOtherProcess");
    return ResolveEffectiveModelPath(model_path);
  }

  // Create download signal file
  {
    std::ofstream signal(signal_path);
    // Empty file — its presence indicates download is in progress
  }

  BlobDownloadStats stats;
  try {
    // Emit 0% immediately so callers know the download process has started.
    // This provides a heartbeat during the silent container resolution phase.
    if (progress_cb && progress_cb(0.0f) != 0) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_OPERATION_CANCELLED, "download cancelled by user progress callback");
    }

    // Step 1: Resolve SAS URI from the region that served this model's catalog entry
    // (or the explicit override / default registry-region fallback).
    auto container = artifact_resolver_ ? artifact_resolver_(info) :
        registry_client_->ResolveModelContainer(info.uri, ResolveRegion(config_region_, info));

    if (container.blob_sas_uri.empty()) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, "model registry returned empty SAS URI for: " + info.uri);
    }

    // Step 2: Download blobs
    BlobDownloadOptions download_opts;
    download_opts.path_prefix = container.path_prefix;
    download_opts.max_concurrency = max_concurrency_;

    if (progress_cb) {
      download_opts.progress = [&progress_cb](float percent) {
        return progress_cb(percent);
      };
    }

    try {
      DownloadBlobsToDirectory(*blob_downloader_, container.blob_sas_uri,
                               model_path, download_opts, stats, logger_);
    } catch (const Exception& error) {
      if (!artifact_resolver_ || error.code() != FOUNDRY_LOCAL_ERROR_NETWORK) throw;
      logger_.Log(LogLevel::Information, "Refreshing test-model artifact access and resuming download.");
      container = artifact_resolver_(info);
      download_opts.path_prefix = container.path_prefix;
      DownloadBlobsToDirectory(*blob_downloader_, container.blob_sas_uri,
                               model_path, download_opts, stats, logger_);
    }

    if (artifact_resolver_) {
      if (stats.file_count == 0) {
        FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "test model package contains no files: " + info.model_id);
      }
      const auto config_path = native_model_path / kGenAIConfigFileName;
      if (info.task == "ranking" || info.task == "decision") {
        const auto package = ReadNonGenerativePackage(native_model_path, /*allow_in_progress=*/true);
        if (!package || (!package->task.empty() && package->task != info.task)) {
          FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "model package does not match task: ", info.task);
        }
      } else if (info.task == "chat-completion" || info.task == "coding" ||
                 info.task == "vision-language-chat" || info.task == "automatic-speech-recognition" ||
                 info.task == "embeddings") {
        if (!GenAIConfig::LoadFromFile(config_path).model) {
          FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT, "test model package has no GenAI model configuration");
        }
      } else {
        FL_THROW(FOUNDRY_LOCAL_ERROR_NOT_IMPLEMENTED, "unsupported model package task: ", info.task);
      }
    }

    record_stats(stats);
    tracker.SetDownloadWaitResult("Completed");

    // Step 3: Write inference_model.json — use model_id (includes version) so the
    // local model scanner can match it back to catalog entries during startup.
    WriteInferenceModelJson(model_path, info.model_id, info.prompt_templates);

    // Step 4: Fix variant download
    FixVariantInferenceModelJson(model_path);

    // Step 5: Remove download signal — marks download as complete
    std::filesystem::remove(signal_path);

    tracker.SetStatus(ActionStatus::kSuccess);
    return ResolveEffectiveModelPath(model_path);
  } catch (const std::exception& e) {
    record_stats(stats);
    tracker.SetDownloadWaitResult(ActionStatusFromException(e) == ActionStatus::kCanceled ? "Canceled" : "Failed");
    tracker.RecordException(e);
    // Leave the signal file in place so the incomplete download is detected
    throw;
  }
}

bool DownloadManager::IsModelCached(const ModelInfo& info) const {
  return IsCompletedModelPath(ComputeModelPath(info));
}

bool DownloadManager::IsCompletedModelPath(const std::string& path) {
  const auto root = PathFromUtf8(path);
  return !path.empty() && std::filesystem::is_directory(root) &&
      !std::filesystem::exists(root / kDownloadSignalFileName) &&
      !std::filesystem::exists(root.parent_path() / kDownloadSignalFileName) &&
      HasInferenceModelJson(path);
}

std::string DownloadManager::GetModelCachePath(const ModelInfo& info) const {
  auto model_path = ComputeModelPath(info);
  if (std::filesystem::exists(PathFromUtf8(model_path))) {
    return model_path;
  }

  return {};
}

std::string DownloadManager::GetCompletedModelCachePath(const ModelInfo& info) const {
  if (!IsModelCached(info)) {
    return {};
  }

  return ResolveEffectiveModelPath(ComputeModelPath(info));
}

void DownloadManager::RemoveModelFromCache(const ModelInfo& info, const std::string& local_path,
                                           ModelLoadManager& model_load_manager) {
  // The download lock coordinates cache mutations, not model use. Both Model::Download's cached-state shortcut and
  // DownloadModel's on-disk cache-hit path bypass it, so another instance can report download success while removal
  // deletes the files it considers cached. Its cached flag/path can then remain stale, and a later load can fail.
  // Loaded models in other processes do not hold this lock either. Applications sharing a cache must coordinate
  // removal with other instances using that model.
  auto model_path = PathFromUtf8(ComputeModelPath(info));
  // Downloads can return a revision subdirectory. Remove their computed root, but preserve support for models
  // discovered by the scanner at a different location within the configured cache.
  const bool nonstandard_path = !local_path.empty() && !IsPathWithinDirectory(PathFromUtf8(local_path), model_path);
  if (nonstandard_path) {
    model_path = PathFromUtf8(local_path);
  }

  const auto cache_root = PathFromUtf8(cache_directory_);
  const auto validate_path = [&]() {
    if (!IsPathWithinDirectory(model_path, cache_root) || IsPathWithinDirectory(cache_root, model_path)) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
               "model removal path is not inside the cache: " + PathToUtf8(model_path));
    }
  };

  validate_path();
  std::unique_ptr<CrossProcessFileLock> parent_lock;
  const auto parent = model_path.parent_path();
  if (nonstandard_path && IsRevisionName(model_path.filename()) && IsPathWithinDirectory(parent, cache_root) &&
      !IsPathWithinDirectory(cache_root, parent) && std::filesystem::is_directory(parent)) {
    parent_lock = CrossProcessFileLock::TryAcquireForDirectory(parent, logger_);
    if (!parent_lock) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE, "cannot remove model cache while a download is in progress");
    }

    if (CanRemoveNonstandardParent(parent, info.model_id)) {
      model_path = parent;
    }
  }

  if (!std::filesystem::exists(model_path)) {
    if (local_path.empty()) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE, "model is not cached locally");
    }
    return;
  }

  // Keep the parent lock even when ownership checks restrict deletion to the inference directory.
  std::unique_ptr<CrossProcessFileLock> lock;
  if (parent_lock && model_path == parent) {
    lock = std::move(parent_lock);
  } else {
    lock = CrossProcessFileLock::TryAcquireForDirectory(model_path, logger_);
  }

  if (!lock) {
    FL_THROW(FOUNDRY_LOCAL_ERROR_INVALID_USAGE, "cannot remove model cache while a download is in progress");
  }

  validate_path();
  ValidateRemovalOwnership(model_path, info.model_id);
  // Keep the root and its live lock intact: unlinking the lock during protected work would let another downloader
  // acquire a different lock file. The lock removes itself on release; an empty root is not a cache hit.
  model_load_manager.RunWithUnloadedModelsInDirectory(PathToUtf8(model_path), [&]() {
    for (const auto& entry : std::filesystem::directory_iterator(model_path)) {
      if (entry.path() != lock->path()) {
        std::filesystem::remove_all(entry.path());
      }
    }
  });
}

}  // namespace fl
