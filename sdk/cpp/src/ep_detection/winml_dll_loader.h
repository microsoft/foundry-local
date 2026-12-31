// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#pragma once

#include <filesystem>
#include <windows.h>

namespace fl::detail {

template <typename LoadLibrary>
HMODULE LoadWinMLDll(const std::filesystem::path& sdk_path, LoadLibrary load) {
  constexpr wchar_t kWinMLDllName[] = L"Microsoft.Windows.AI.MachineLearning.dll";
  if (!sdk_path.empty()) {
    const auto dll_path = sdk_path.parent_path() / kWinMLDllName;
    constexpr DWORD search_flags = LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS;
    if (const auto module = load(dll_path.c_str(), nullptr, search_flags)) {
      return module;
    }
  }

  return load(kWinMLDllName, nullptr, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
}

}  // namespace fl::detail
