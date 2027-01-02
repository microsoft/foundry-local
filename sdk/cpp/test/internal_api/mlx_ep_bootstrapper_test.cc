// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "ep_detection/mlx_ep_bootstrapper.h"
#include "logger.h"
#include "utils/temp_path.h"

#include <gtest/gtest.h>

#include <fstream>

namespace fl {
namespace {

TEST(MlxEpBootstrapperTest, RegistersLocalLibraryOnceWithoutDownloading) {
  const auto root = test::TempPath::CreateTempDir("fl_mlx_");
  const auto library = root.path() / "local mlx.dylib";
  std::ofstream(library).put('\0');
  int registrations = 0;
  StderrLogger logger;
  MlxEpBootstrapper bootstrapper(library, [&](const auto& name, const auto& path) {
    EXPECT_EQ(name, "MLXExecutionProvider");
    EXPECT_EQ(path, library);
    return ++registrations > 1;
  });

  bool downloaded = true;
  const auto cancel = [](const std::string&, float) { return false; };
  EXPECT_FALSE(bootstrapper.DownloadAndRegister(false, cancel, logger, &downloaded));
  EXPECT_FALSE(downloaded);
  EXPECT_EQ(registrations, 0);
  EXPECT_FALSE(bootstrapper.DownloadAndRegister(false, {}, logger));
  EXPECT_FALSE(bootstrapper.IsRegistered());
  EXPECT_TRUE(bootstrapper.DownloadAndRegister(false, {}, logger, &downloaded));
  EXPECT_TRUE(bootstrapper.IsRegistered());
  EXPECT_FALSE(downloaded);
  EXPECT_TRUE(bootstrapper.DownloadAndRegister(true, {}, logger));
  EXPECT_EQ(registrations, 2);
}

TEST(MlxEpBootstrapperTest, RejectsRelativeMissingAndDirectoryPaths) {
  const auto root = test::TempPath::CreateTempDir("fl_mlx_");
  StderrLogger logger;
  for (const auto& path : {std::filesystem::path("mlx.dylib"), root.path() / "missing.dylib", root.path()}) {
    MlxEpBootstrapper bootstrapper(path, [](const auto&, const auto&) {
      ADD_FAILURE() << "Invalid paths must not reach ORT registration";
      return true;
    });
    EXPECT_FALSE(bootstrapper.DownloadAndRegister(false, {}, logger));
    EXPECT_FALSE(bootstrapper.IsRegistered());
  }
}

}  // namespace
}  // namespace fl
