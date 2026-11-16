// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <filesystem>
#include <optional>
#include <string>
#include <string_view>

namespace fl {

/// Normalize model artifact identity using the platform's weak canonicalization, with a lexical fallback.
/// Removes trailing separators and equivalent Windows extended drive/UNC prefixes.
std::string NormalizeModelPath(std::string_view path);

/// Compare normalized artifact paths. Windows matching folds ASCII letters only; other UTF-8 bytes must match.
bool ModelPathsEqual(std::string_view left, std::string_view right);

/// Returns containment, or nullopt if either path cannot be resolved. Paths need not exist on disk.
std::optional<bool> TryIsPathWithinDirectory(const std::filesystem::path& candidate,
                                             const std::filesystem::path& root);

/// Returns true if `candidate` resolves inside (or equal to) `root`; returns false on resolution errors.
bool IsPathWithinDirectory(const std::filesystem::path& candidate,
                           const std::filesystem::path& root);

}  // namespace fl
