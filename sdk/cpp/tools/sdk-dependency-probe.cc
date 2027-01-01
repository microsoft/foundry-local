// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#include <foundry_local/foundry_local_c.h>

#include "../src/util/utf8_path.h"

#include <chrono>
#include <cstdio>
#include <filesystem>
#include <memory>
#include <optional>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>

#ifdef _WIN32
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace {
using Clock = std::chrono::steady_clock;

double Milliseconds(Clock::time_point start) {
  return std::chrono::duration<double, std::milli>(Clock::now() - start).count();
}

void Check(const flApi& api, flStatus* status) {
  if (status == nullptr) return;
  std::string message = api.Status_GetErrorMessage(status);
  api.Status_Release(status);
  throw std::runtime_error(message);
}

#ifdef _WIN32
void CheckWinML(const std::filesystem::path& expected) {
  const auto module = GetModuleHandleW(L"Microsoft.Windows.AI.MachineLearning.dll");
  if (expected.empty() && !module) return;
  if (!module) throw std::runtime_error("Expected WinML to be loaded");

  std::wstring loaded(32768, L'\0');
  const auto length = GetModuleFileNameW(module, loaded.data(), static_cast<DWORD>(loaded.size()));
  if (length == 0 || length == loaded.size()) throw std::runtime_error("Cannot resolve loaded WinML path");

  loaded.resize(length);
  if (expected.empty() || !std::filesystem::equivalent(loaded, expected)) {
    throw std::runtime_error("Unexpected WinML location: " + fl::PathToUtf8(loaded));
  }
}
#endif
}  // namespace

int Run(const std::filesystem::path& library_arg, const std::filesystem::path& home_arg,
        std::optional<std::string> model_id, bool ensure_model,
        [[maybe_unused]] const std::optional<std::filesystem::path>& expected_winml = std::nullopt) {
  try {
    const auto library = std::filesystem::absolute(library_arg);
    const auto home = std::filesystem::absolute(home_arg);
    std::filesystem::create_directories(home);
    const auto load_start = Clock::now();
#ifdef _WIN32
    auto module = LoadLibraryExW(library.c_str(), nullptr,
                                 LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (module == nullptr) throw std::runtime_error("Cannot load SDK: " + std::to_string(GetLastError()));
    auto get_api = reinterpret_cast<decltype(&FoundryLocalGetApi)>(GetProcAddress(module, "FoundryLocalGetApi"));
#else
    auto module = dlopen(library.c_str(), RTLD_NOW | RTLD_LOCAL);
    if (module == nullptr) throw std::runtime_error(dlerror());
    auto get_api = reinterpret_cast<decltype(&FoundryLocalGetApi)>(dlsym(module, "FoundryLocalGetApi"));
#endif
    if (get_api == nullptr) throw std::runtime_error("SDK does not export FoundryLocalGetApi");
    const auto* api = get_api(FOUNDRY_LOCAL_API_VERSION);
    if (api == nullptr) throw std::runtime_error("SDK does not support the probe's ABI");
    const double load_ms = Milliseconds(load_start);
    const auto* config_api = api->GetConfigurationApi();
    flConfiguration* config = nullptr;
    Check(*api, config_api->Create(ensure_model ? "ci-model-fixtures" : "dependency-benchmark", &config));
    Check(*api, config_api->SetAppDataDir(config, fl::PathToUtf8(home).c_str()));
    Check(*api, config_api->SetModelCacheDir(config, fl::PathToUtf8(home / "models").c_str()));
    Check(*api, config_api->SetLogsDir(config, fl::PathToUtf8(home / "logs").c_str()));
    Check(*api, config_api->SetDefaultLogLevel(config, FOUNDRY_LOCAL_LOG_ERROR));
    const auto create_start = Clock::now();
    flManager* manager = nullptr;
    Check(*api, api->Manager_Create(config, &manager));
    std::unique_ptr<flManager, decltype(api->Manager_Release)> manager_handle(manager, api->Manager_Release);
    const double create_ms = Milliseconds(create_start);
    config_api->Configuration_Release(config);
#ifdef _WIN32
    if (expected_winml) CheckWinML(*expected_winml);
#endif

    double download_ms = 0;
    uintmax_t download_bytes = 0;
    if (model_id) {
      flCatalog* catalog = nullptr;
      flModel* model = nullptr;
      Check(*api, api->Manager_GetCatalog(manager, &catalog));
      Check(*api, api->GetCatalogApi()->GetModelVariant(catalog, model_id->c_str(), &model));
      int cached = 0;
      Check(*api, api->GetModelApi()->IsCached(model, &cached));
      if (cached && !ensure_model) throw std::runtime_error("Download benchmark must not use an already-cached model");
      if (!cached) {
        const auto download_start = Clock::now();
        Check(*api, api->GetModelApi()->Download(model, nullptr, nullptr));
        download_ms = Milliseconds(download_start);
        Check(*api, api->GetModelApi()->IsCached(model, &cached));
        if (!cached) throw std::runtime_error("Download did not produce a complete model cache");
      }

      if (!ensure_model) {
        const char* path = nullptr;
        Check(*api, api->GetModelApi()->GetPath(model, &path));
        for (const auto& entry : std::filesystem::recursive_directory_iterator(fl::PathFromUtf8(path))) {
          if (entry.is_regular_file()) download_bytes += entry.file_size();
        }
      }
    }

    const auto destroy_start = Clock::now();
    manager_handle.reset();
    if (ensure_model) {
      std::printf("Ready: %s\n", model_id->c_str());
      return 0;
    }

    const double destroy_ms = Milliseconds(destroy_start);
    std::printf(
        "FOUNDRY_BENCHMARK {\"load_ms\":%.6f,\"create_ms\":%.6f,\"destroy_ms\":%.6f,"
        "\"download_ms\":%.6f,\"download_bytes\":%llu}\n",
        load_ms, create_ms, destroy_ms, download_ms, static_cast<unsigned long long>(download_bytes));
    return 0;
  } catch (const std::exception& error) {
    std::fprintf(stderr, "%s failed: %s\n", ensure_model ? "SDK model provisioning" : "SDK benchmark", error.what());
    return 1;
  }
}

#ifdef _WIN32
int wmain(int argc, wchar_t* argv[]) {
#else
int main(int argc, char* argv[]) {
#endif
  const auto arg = [&](int index) { return fl::PathToUtf8(std::filesystem::path(argv[index])); };
#ifdef _WIN32
  if ((argc == 5 || argc == 6) && arg(3) == "--expect-winml") {
    const auto directory = argc == 6 ? AddDllDirectory(argv[5]) : nullptr;
    if (argc == 6 && !directory) {
      std::fprintf(stderr, "Cannot register the WinML directory: %lu\n", GetLastError());
      return 1;
    }

    const auto result = Run(argv[1], argv[2], std::nullopt, false, std::filesystem::path(argv[4]));
    if (directory) RemoveDllDirectory(directory);
    return result;
  }
#endif
  const bool ensure_model = argc >= 4 && arg(3) == "--ensure-model";
  if (ensure_model ? argc != 5 : (argc != 3 && argc != 4)) {
    std::fprintf(stderr, "Expected: sdk-dependency-probe <library> <isolated-home> [[--ensure-model] model-id]\n");
    return 1;
  }

  auto model_id = argc >= 4 ? std::optional<std::string>(arg(ensure_model ? 4 : 3)) : std::nullopt;
  return Run(std::filesystem::path(argv[1]), std::filesystem::path(argv[2]), std::move(model_id), ensure_model);
}
