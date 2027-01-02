// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "ep_detection/mlx_ep_bootstrapper.h"

#include "logger.h"
#include "util/utf8_path.h"

#include <utility>

namespace fl {

MlxEpBootstrapper::MlxEpBootstrapper(std::filesystem::path library_path, EpRegistrationCallback register_ep)
    : library_path_(std::move(library_path)), register_ep_(std::move(register_ep)) {}

const std::string& MlxEpBootstrapper::Name() const { return name_; }

bool MlxEpBootstrapper::IsRegistered() const { return registered_; }

bool MlxEpBootstrapper::DownloadAndRegister(bool /*force*/, const ProgressCallback& progress_cb, ILogger& logger,
                                            bool* downloaded) {
  if (downloaded) {
    *downloaded = false;
  }

  // No download endpoint yet. A forced refresh must not re-register a loaded local library.
  if (!registered_) {
    std::error_code ec;
    if (!library_path_.is_absolute() || !std::filesystem::is_regular_file(library_path_, ec)) {
      logger.Log(LogLevel::Warning, std::string("MLX EP: ") + kMlxEpLibraryEnv +
                                        " must point to an existing absolute library path: " +
                                        PathToUtf8(library_path_));
      return false;
    }

    if (progress_cb && !progress_cb(name_, kEpReadyToRegisterProgress)) {
      return false;
    }

    if (!register_ep_(name_, library_path_)) {
      return false;
    }
    registered_ = true;
  }

  if (progress_cb) {
    progress_cb(name_, 100.0f);
  }
  return true;
}

}  // namespace fl
