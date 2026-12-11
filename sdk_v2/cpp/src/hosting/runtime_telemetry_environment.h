// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <nlohmann/json.hpp>

#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#endif

namespace fl::hosting {

inline constexpr size_t kMaxRuntimeTelemetryEnvironmentLength = 32768;

// Keep the raw value: Foundry, ORT, and GenAI do not all interpret the same tokens identically.
inline nlohmann::json CaptureRuntimeTelemetryEnvironment() {
#ifdef _WIN32
  for (int attempt = 0; attempt < 3; ++attempt) {
    SetLastError(ERROR_SUCCESS);
    const auto needed = GetEnvironmentVariableW(L"ORT_DISABLE_TELEMETRY", nullptr, 0);
    if (needed == 0) {
      const auto error = GetLastError();
      if (error == ERROR_ENVVAR_NOT_FOUND) return nullptr;
      if (error == ERROR_SUCCESS) return nlohmann::json::array();
      throw std::runtime_error("cannot read runtime telemetry environment");
    }
    if (needed == 1) return nlohmann::json::array();
    if (needed > kMaxRuntimeTelemetryEnvironmentLength + 1) {
      throw std::runtime_error("runtime telemetry environment is too long");
    }

    std::wstring value(needed, L'\0');
    const auto written = GetEnvironmentVariableW(L"ORT_DISABLE_TELEMETRY", value.data(), needed);
    if (written == 0 || written >= needed) continue;

    value.resize(written);
    return std::vector<uint16_t>(value.begin(), value.end());
  }
  throw std::runtime_error("runtime telemetry environment changed while reading");
#else
  const auto* value = std::getenv("ORT_DISABLE_TELEMETRY");
  if (!value) return nullptr;

  const auto length = ::strnlen(value, kMaxRuntimeTelemetryEnvironmentLength + 1);
  if (length > kMaxRuntimeTelemetryEnvironmentLength) {
    throw std::runtime_error("runtime telemetry environment is too long");
  }
  return std::vector<uint8_t>(value, value + length);
#endif
}

inline void ApplyRuntimeTelemetryEnvironment(const nlohmann::json& value) {
  if (!value.is_null() && (!value.is_array() || value.size() > kMaxRuntimeTelemetryEnvironmentLength)) {
    throw std::runtime_error("invalid runtime telemetry environment");
  }

#ifdef _WIN32
  std::wstring text;
  constexpr uint32_t kMaxUnit = 0xffff;
#else
  std::string text;
  constexpr uint32_t kMaxUnit = 0xff;
#endif
  for (const auto& unit : value) {
    const auto code = unit.is_number_unsigned() ? unit.get<uint64_t>() : 0;
    if (code == 0 || code > kMaxUnit) {
      throw std::runtime_error("invalid runtime telemetry environment");
    }

    text.push_back(static_cast<decltype(text)::value_type>(code));
  }

#ifdef _WIN32
  if (_wputenv_s(L"ORT_DISABLE_TELEMETRY", text.c_str()) != 0 ||
      (!value.is_null() && text.empty() && !SetEnvironmentVariableW(L"ORT_DISABLE_TELEMETRY", L""))) {
    throw std::runtime_error("cannot apply runtime telemetry environment");
  }
#else
  if ((value.is_null() ? unsetenv("ORT_DISABLE_TELEMETRY") : setenv("ORT_DISABLE_TELEMETRY", text.c_str(), 1)) != 0) {
    throw std::runtime_error("cannot apply runtime telemetry environment");
  }
#endif
  if (CaptureRuntimeTelemetryEnvironment() != value) {
    throw std::runtime_error("native host runtime telemetry environment did not match its profile");
  }
}

}  // namespace fl::hosting
