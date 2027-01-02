// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <onnxruntime_c_api.h>

#include <memory>
#include <string>
#include <vector>

namespace fl::detail {

// Registers a provider library exactly once on the process-wide OrtEnv and records the name for teardown. GenAI shares
// that OrtEnv and finds plugin providers through its device list, so it must not register the same library again:
// releasing either registration of a library whose factory release performs process-global cleanup (WebGPU plugin
// 0.2.x) invalidates state that the other registration still uses, and its later teardown aborts (issue #1381).
template <typename OnError>
bool RegisterEpLibrary(const OrtApi& api, OrtEnv& env, const std::string& name, const ORTCHAR_T* path,
                       std::vector<std::string>& registered, OnError&& on_error) {
  registered.reserve(registered.size() + 1);
  auto release_status = [&api](OrtStatus* status) noexcept { api.ReleaseStatus(status); };
  std::unique_ptr<OrtStatus, decltype(release_status)> status(
      api.RegisterExecutionProviderLibrary(&env, name.c_str(), path), release_status);
  if (status) {
    on_error(api.GetErrorMessage(status.get()));
    return false;
  }

  registered.push_back(name);
  return true;
}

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
