// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <onnxruntime_c_api.h>

#include <memory>
#include <string>
#include <vector>

namespace fl::detail {

template <typename Shutdown, typename OnError>
void ShutdownAndUnregisterEpLibraries(const OrtApi* api, OrtEnv* env, const std::vector<std::string>& names,
                                      Shutdown&& shutdown, OnError&& on_error) {
  shutdown();
  if (api == nullptr || env == nullptr) {
    return;
  }

  auto release_status = [api](OrtStatus* status) noexcept { api->ReleaseStatus(status); };
  for (auto it = names.rbegin(); it != names.rend(); ++it) {
    std::unique_ptr<OrtStatus, decltype(release_status)> status(
        api->UnregisterExecutionProviderLibrary(env, it->c_str()), release_status);
    if (status) {
      try {
        on_error(*it, api->GetErrorMessage(status.get()));
      } catch (...) {
        // A logging failure must not interrupt teardown.
      }
    }
  }
}

}  // namespace fl::detail
