// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "util/path_safety.h"

#include "platform/path.h"
#include "util/utf8_path.h"

#include <string>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <limits>
#endif

namespace fl {

namespace {

struct NormalizedModelPath {
  std::string value;
  bool resolved;
};

NormalizedModelPath NormalizeModelPathImpl(std::string_view path) {
  const auto input = PathFromUtf8(path);
  std::filesystem::path normalized;
  std::string error_message;
  const bool resolved = platform::GetWeaklyCanonicalPath(input, normalized, error_message);
  if (!resolved) {
    std::error_code ec;
    normalized = std::filesystem::absolute(input, ec);
    if (ec) {
      normalized = input;
    }
  }

  normalized = normalized.lexically_normal();
  if (normalized.has_relative_path() && normalized.filename().empty()) {
    normalized = normalized.parent_path();
  }

#ifdef _WIN32
  const auto& native = normalized.native();
  if (native.starts_with(L"\\\\?\\UNC\\")) {
    normalized = std::filesystem::path(L"\\\\" + native.substr(8));
  } else if (native.starts_with(L"\\\\?\\") && native.size() >= 7 && native[5] == L':') {
    normalized = std::filesystem::path(native.substr(4));
  }
#endif

  return {PathToUtf8(normalized), resolved};
}

}  // namespace

std::string NormalizeModelPath(std::string_view path) {
  return NormalizeModelPathImpl(path).value;
}

bool ModelPathsEqual(std::string_view left, std::string_view right) {
  const auto left_result = NormalizeModelPathImpl(left);
  const auto right_result = NormalizeModelPathImpl(right);
  const auto& normalized_left = left_result.value;
  const auto& normalized_right = right_result.value;
#ifdef _WIN32
  if (normalized_left == normalized_right) {
    return true;
  }
  if (!left_result.resolved || !right_result.resolved) {
    return false;
  }

  const auto left_path = PathFromUtf8(normalized_left);
  const auto right_path = PathFromUtf8(normalized_right);
  const auto& left_native = left_path.native();
  const auto& right_native = right_path.native();
  constexpr auto max_length = static_cast<size_t>((std::numeric_limits<int>::max)());
  if (left_native.empty() || right_native.empty() || left_native.size() > max_length ||
      right_native.size() > max_length) {
    return false;
  }

  if (::CompareStringOrdinal(left_native.data(), static_cast<int>(left_native.size()),
                             right_native.data(), static_cast<int>(right_native.size()), TRUE) != CSTR_EQUAL) {
    return false;
  }

  std::error_code ec;
  const bool left_exists = std::filesystem::exists(left_path, ec);
  if (ec) {
    return false;
  }

  const bool right_exists = std::filesystem::exists(right_path, ec);
  if (ec || left_exists != right_exists) {
    return false;
  }
  if (left_exists) {
    const bool equivalent = std::filesystem::equivalent(left_path, right_path, ec);
    return !ec && equivalent;
  }

  if (normalized_left.size() != normalized_right.size()) {
    return false;
  }

  const auto ascii_lower = [](unsigned char c) {
    return c >= 'A' && c <= 'Z' ? static_cast<unsigned char>(c + 'a' - 'A') : c;
  };
  for (size_t i = 0; i < normalized_left.size(); ++i) {
    if (ascii_lower(normalized_left[i]) != ascii_lower(normalized_right[i])) {
      return false;
    }
  }

  return true;
#else
  return normalized_left == normalized_right;
#endif
}

std::optional<bool> TryIsPathWithinDirectory(const std::filesystem::path& candidate,
                                             const std::filesystem::path& root) {
  std::filesystem::path canonical_candidate;
  std::filesystem::path canonical_root;
  std::string error_message;

  if (!platform::GetWeaklyCanonicalPath(candidate, canonical_candidate, error_message)) {
    return std::nullopt;
  }

  if (!platform::GetWeaklyCanonicalPath(root, canonical_root, error_message)) {
    return std::nullopt;
  }

  // Compare path components rather than raw strings to avoid trailing-separator
  // and case-sensitivity edge cases (e.g. "/foo/bar" should not be considered
  // inside "/foo/ba"). path::iterator yields one component at a time.
  auto root_it = canonical_root.begin();
  auto root_end = canonical_root.end();
  auto cand_it = canonical_candidate.begin();
  auto cand_end = canonical_candidate.end();

  for (; root_it != root_end; ++root_it, ++cand_it) {
    if (cand_it == cand_end || *cand_it != *root_it) {
      return false;
    }
  }

  return true;
}

bool IsPathWithinDirectory(const std::filesystem::path& candidate, const std::filesystem::path& root) {
  return TryIsPathWithinDirectory(candidate, root).value_or(false);
}

}  // namespace fl
