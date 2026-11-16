// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
//
// Tests for utility functions in utils.h.
//
#include "utils.h"

#include "configuration.h"
#include "logger.h"
#include "spdlog_logger.h"
#include "util/scope_guard.h"
#include "util/utf8_path.h"
#include "utils/scoped_environment_variable.h"
#include "utils/temp_path.h"

#include <gtest/gtest.h>

#include <chrono>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>
#include <string_view>

#ifdef _WIN32
#include "util/native_daily_file_sink.h"

#include <ctime>
#include <windows.h>
#else
#include <unistd.h>
#endif

using namespace fl;

namespace {

struct LogEntry {
  LogLevel level;
  std::string message;
};

class RecordingLogger : public ILogger {
 public:
  void Log(LogLevel level, std::string_view message) override {
    entries.push_back(LogEntry{level, std::string(message)});
  }

  std::vector<LogEntry> entries;
};

}  // namespace

TEST(UtilsTest, UnicodeHomeUsesNativeDirectoriesAndWritesDailyLog) {
  auto root = fl::test::TempPath::CreateTempDir("fl_unicode_home_");
  const auto home = root.path() / u8"caf\u00e9-\u6f22\U0001f600";
  std::filesystem::create_directories(home);
#ifdef _WIN32
  ::SetLastError(ERROR_SUCCESS);
  const auto size = ::GetEnvironmentVariableW(L"USERPROFILE", nullptr, 0);
  const bool existed = size != 0 || ::GetLastError() != ERROR_ENVVAR_NOT_FOUND;
  std::wstring original(size, L'\0');
  if (size != 0) {
    original.resize(::GetEnvironmentVariableW(L"USERPROFILE", original.data(), size));
  }
  ScopeGuard restore([&]() noexcept {
    ::SetEnvironmentVariableW(L"USERPROFILE", existed ? original.c_str() : nullptr);
  });
  ASSERT_TRUE(::SetEnvironmentVariableW(L"USERPROFILE", home.c_str()));
#else
  fl::test::ScopedEnvironmentVariable profile("HOME", PathToUtf8(home));
#endif

  Configuration config;
  config.app_name = "unicode-home-test";
  config.Validate();
  const auto app_data = home / ".unicode-home-test";
  EXPECT_EQ(*config.app_data_dir, PathToUtf8(home) + "/.unicode-home-test");
  EXPECT_TRUE(Utils::EnsureDirectoryExists(*config.model_cache_dir));
  EXPECT_TRUE(std::filesystem::is_directory(app_data / "cache" / "models"));
  {
    SpdlogLogger logger(LogLevel::Information, *config.logs_dir);
    logger.Log(LogLevel::Warning, "unicode-home-log");
  }

  bool found_log = false;
  for (const auto& entry : std::filesystem::directory_iterator(app_data / "logs")) {
    std::ifstream input(entry.path(), std::ios::binary);
    const std::string text((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
    found_log |= text.find("unicode-home-log") != std::string::npos;
  }
  EXPECT_TRUE(found_log);
}

#ifdef _WIN32
TEST(UtilsTest, NativeDailyLogRotatesAtLocalMidnightAcrossDaylightSavingTransitions) {
  const auto original_timezone = (fl::test::GetEnvironmentVariable)("TZ");
  ScopeGuard restore([&]() noexcept {
    try {
      (fl::test::SetEnvironmentVariable)("TZ", original_timezone);
      _tzset();
    } catch (...) {
    }
  });
  (fl::test::SetEnvironmentVariable)("TZ", "PST8PDT");
  _tzset();

  const auto local_time = [](int year, int month, int day, int hour, int minute) {
    std::tm date{};
    date.tm_year = year - 1900;
    date.tm_mon = month - 1;
    date.tm_mday = day;
    date.tm_hour = hour;
    date.tm_min = minute;
    date.tm_isdst = -1;
    return spdlog::log_clock::from_time_t(std::mktime(&date));
  };
  const auto spring = local_time(2026, 3, 8, 0, 1);
  const auto fall = local_time(2026, 11, 1, 0, 1);
  EXPECT_EQ(NextLocalMidnight(spring), local_time(2026, 3, 9, 0, 0));
  EXPECT_EQ(NextLocalMidnight(fall), local_time(2026, 11, 2, 0, 0));
  EXPECT_EQ(NextLocalMidnight(spring) - local_time(2026, 3, 8, 0, 0), std::chrono::hours(23));
  EXPECT_EQ(NextLocalMidnight(fall) - local_time(2026, 11, 1, 0, 0), std::chrono::hours(25));

  auto root = fl::test::TempPath::CreateTempDir("fl_daily_log_");
  const auto directory = root.path() / u8"caf\u00e9-\u6f22\U0001f600";
  std::filesystem::create_directories(directory);
  const auto write = [](NativeDailyFileSink& sink, spdlog::log_clock::time_point time, const char* text) {
    sink.log(spdlog::details::log_msg(time, {}, "test", spdlog::level::info, text));
  };
  {
    NativeDailyFileSink sink(directory, spring);
    sink.set_pattern("%v");
    write(sink, spring, "spring-start");
    write(sink, local_time(2026, 3, 8, 23, 59), "spring-end");
    write(sink, local_time(2026, 3, 9, 0, 0), "spring-next");
    write(sink, local_time(2026, 3, 9, 23, 59), "ordinary-end");
    write(sink, local_time(2026, 3, 10, 0, 0), "ordinary-next");
    write(sink, fall, "fall-start");
    write(sink, local_time(2026, 11, 1, 23, 59), "fall-end");
    write(sink, local_time(2026, 11, 2, 0, 0), "fall-next");
    sink.flush();
  }
  {
    NativeDailyFileSink sink(directory, local_time(2026, 11, 2, 12, 0));
    sink.set_pattern("%v");
    write(sink, local_time(2026, 11, 2, 12, 0), "appended");
    sink.flush();
  }

  const auto contents = [&](const char* name) {
    std::ifstream input(directory / name, std::ios::binary);
    return std::string(std::istreambuf_iterator<char>(input), std::istreambuf_iterator<char>());
  };
  EXPECT_EQ(contents("foundry_local_2026-03-08.log"), "spring-start\r\nspring-end\r\n");
  EXPECT_EQ(contents("foundry_local_2026-03-09.log"), "spring-next\r\nordinary-end\r\n");
  EXPECT_EQ(contents("foundry_local_2026-03-10.log"), "ordinary-next\r\n");
  EXPECT_EQ(contents("foundry_local_2026-11-01.log"), "fall-start\r\nfall-end\r\n");
  EXPECT_EQ(contents("foundry_local_2026-11-02.log"), "fall-next\r\nappended\r\n");
}
#endif

// ========================================================================
// SplitModelNameAndVersion tests
// ========================================================================

TEST(SplitModelNameAndVersionTest, NameWithNumericVersion) {
  auto [name, version] = Utils::SplitModelNameAndVersion("model-name:3");
  EXPECT_EQ(name, "model-name");
  EXPECT_EQ(version, 3);
}

TEST(SplitModelNameAndVersionTest, NameWithVersionZero) {
  auto [name, version] = Utils::SplitModelNameAndVersion("model-name:0");
  EXPECT_EQ(name, "model-name");
  EXPECT_EQ(version, 0);
}

TEST(SplitModelNameAndVersionTest, NameWithoutVersion) {
  auto [name, version] = Utils::SplitModelNameAndVersion("model-name");
  EXPECT_EQ(name, "model-name");
  EXPECT_EQ(version, 0);
}

TEST(SplitModelNameAndVersionTest, MultipleColonsUsesLast) {
  // rfind should find the last colon
  auto [name, version] = Utils::SplitModelNameAndVersion("model:name:3");
  EXPECT_EQ(name, "model:name");
  EXPECT_EQ(version, 3);
}

TEST(SplitModelNameAndVersionTest, NonNumericSuffixReturnsWholeString) {
  auto [name, version] = Utils::SplitModelNameAndVersion("model-name:abc");
  EXPECT_EQ(name, "model-name:abc");
  EXPECT_EQ(version, 0);
}

TEST(SplitModelNameAndVersionTest, EmptySuffixAfterColon) {
  // Colon at the last position — pos == model_id.size() - 1
  auto [name, version] = Utils::SplitModelNameAndVersion("model-name:");
  EXPECT_EQ(name, "model-name:");
  EXPECT_EQ(version, 0);
}

TEST(SplitModelNameAndVersionTest, ColonAtPositionZero) {
  // pos == 0 — the implementation returns the whole string
  auto [name, version] = Utils::SplitModelNameAndVersion(":3");
  EXPECT_EQ(name, ":3");
  EXPECT_EQ(version, 0);
}

TEST(SplitModelNameAndVersionTest, EmptyString) {
  auto [name, version] = Utils::SplitModelNameAndVersion("");
  EXPECT_EQ(name, "");
  EXPECT_EQ(version, 0);
}

// ========================================================================
// RemoveDirectoryRecursive tests
// ========================================================================

class RemoveDirectoryRecursiveTest : public ::testing::Test {
 protected:
  std::filesystem::path temp_dir_;

  void SetUp() override {
    temp_dir_ = std::filesystem::temp_directory_path() / ("fl_remove_test_" + std::to_string(GetPid()));
    std::filesystem::create_directories(temp_dir_);
  }

  void TearDown() override {
    std::filesystem::remove_all(temp_dir_);
  }

#ifdef _WIN32
  static DWORD GetPid() { return ::GetCurrentProcessId(); }
#else
  static pid_t GetPid() { return ::getpid(); }
#endif
};

TEST_F(RemoveDirectoryRecursiveTest, RemovesEmptyDirectory) {
  auto target = temp_dir_ / "empty_dir";
  std::filesystem::create_directories(target);
  ASSERT_TRUE(std::filesystem::exists(target));

  EXPECT_TRUE(Utils::RemoveDirectoryRecursive(target.string()));
  EXPECT_FALSE(std::filesystem::exists(target));
}

TEST_F(RemoveDirectoryRecursiveTest, RemovesDirectoryWithFiles) {
  auto target = temp_dir_ / "dir_with_files";
  std::filesystem::create_directories(target);
  std::ofstream(target / "file1.txt") << "content1";
  std::ofstream(target / "file2.txt") << "content2";
  ASSERT_TRUE(std::filesystem::exists(target / "file1.txt"));

  EXPECT_TRUE(Utils::RemoveDirectoryRecursive(target.string()));
  EXPECT_FALSE(std::filesystem::exists(target));
}

TEST_F(RemoveDirectoryRecursiveTest, RemovesNestedDirectories) {
  auto target = temp_dir_ / "nested";
  std::filesystem::create_directories(target / "sub1" / "sub2");
  std::ofstream(target / "root.txt") << "root";
  std::ofstream(target / "sub1" / "mid.txt") << "mid";
  std::ofstream(target / "sub1" / "sub2" / "deep.txt") << "deep";

  EXPECT_TRUE(Utils::RemoveDirectoryRecursive(target.string()));
  EXPECT_FALSE(std::filesystem::exists(target));
}

TEST_F(RemoveDirectoryRecursiveTest, EmptyPathReturnsFalse) {
  EXPECT_FALSE(Utils::RemoveDirectoryRecursive(""));
}

TEST_F(RemoveDirectoryRecursiveTest, NonExistentPathFails) {
  auto target = temp_dir_ / "does_not_exist";
  EXPECT_FALSE(Utils::RemoveDirectoryRecursive(target.string()));
}

TEST(UtilsTest, LogAndThrowWithLocationLogsAndThrowsFormattedMessage) {
  RecordingLogger logger;
  CodeLocation location("C:/repo/src/worker.cc", 44, "Worker",
                        {"frame_alpha", "frame_beta"});

  bool caught = false;
  try {
    Utils::LogAndThrow(logger, location, "unable to continue", FOUNDRY_LOCAL_ERROR_INTERNAL);
  } catch (const Exception& ex) {
    caught = true;
    ASSERT_EQ(logger.entries.size(), 1u);
    EXPECT_EQ(logger.entries[0].level, LogLevel::Error);
    EXPECT_EQ(logger.entries[0].message, ex.what());
    EXPECT_NE(logger.entries[0].message.find("worker.cc:44 Worker unable to continue"), std::string::npos);
    EXPECT_NE(logger.entries[0].message.find("Stacktrace:"), std::string::npos);
    EXPECT_NE(logger.entries[0].message.find("  frame_alpha"), std::string::npos);
    EXPECT_NE(logger.entries[0].message.find("  frame_beta"), std::string::npos);
  }
  EXPECT_TRUE(caught) << "expected fl::Exception";
}
