// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <filesystem>
#include <string>
#include <string_view>

namespace fl {

inline std::filesystem::path PathFromUtf8(std::string_view value) {
#ifdef _WIN32
  return std::filesystem::path(std::u8string(value.begin(), value.end()));
#else
  return std::filesystem::path(value);
#endif
}

inline std::string PathToUtf8(const std::filesystem::path& path) {
#ifdef _WIN32
  const auto utf8 = path.u8string();
  return {utf8.begin(), utf8.end()};
#else
  return path.native();
#endif
}

}  // namespace fl
