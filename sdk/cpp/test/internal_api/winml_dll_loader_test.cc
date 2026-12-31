// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#define WIN32_LEAN_AND_MEAN
#include "ep_detection/winml_dll_loader.h"

#include <gtest/gtest.h>

namespace {

TEST(WinMLDllLoaderTest, UsesRestrictedSearchForSiblingAndFallback) {
  int calls = 0;
  const auto result = fl::detail::LoadWinMLDll(LR"(C:\sdk\foundry_local.dll)",
      [&](LPCWSTR name, HANDLE, DWORD flags) -> HMODULE {
        if (++calls == 1) {
          EXPECT_STREQ(name, LR"(C:\sdk\Microsoft.Windows.AI.MachineLearning.dll)");
          EXPECT_EQ(flags, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        } else {
          EXPECT_STREQ(name, L"Microsoft.Windows.AI.MachineLearning.dll");
          EXPECT_EQ(flags, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        }
        return nullptr;
      });
  EXPECT_EQ(calls, 2);
  EXPECT_EQ(result, nullptr);
}

}  // namespace
