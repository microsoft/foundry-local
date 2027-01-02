// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "ep_detection/ep_bootstrapper.h"
#include "ep_detection/ep_types.h"

namespace fl {

inline constexpr char kMlxEpLibraryEnv[] = "FOUNDRY_LOCAL_MLX_EP_LIBRARY";

class MlxEpBootstrapper final : public IEpBootstrapper {
 public:
  MlxEpBootstrapper(std::filesystem::path library_path, EpRegistrationCallback register_ep);

  const std::string& Name() const override;
  bool IsRegistered() const override;
  bool DownloadAndRegister(bool force, const ProgressCallback& progress_cb, ILogger& logger,
                           bool* downloaded = nullptr) override;

 private:
  std::string name_ = "MLXExecutionProvider";
  std::filesystem::path library_path_;
  EpRegistrationCallback register_ep_;
  bool registered_ = false;
};

}  // namespace fl
