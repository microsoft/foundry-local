// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "spdlog_logger.h"
#include "util/utf8_path.h"

#include <spdlog/async.h>
#include <spdlog/sinks/daily_file_sink.h>
#include <spdlog/sinks/stdout_color_sinks.h>
#include <spdlog/spdlog.h>
#ifdef _WIN32
#include <spdlog/details/os.h>
#include <spdlog/sinks/base_sink.h>
#include <chrono>
#include <ctime>
#include <fstream>
#include <mutex>
#include <utility>
#endif
#ifdef __ANDROID__
#include <spdlog/sinks/android_sink.h>
#endif

#include <filesystem>
#include <vector>

namespace fl {

namespace {

#ifdef _WIN32
class NativeDailyFileSink final : public spdlog::sinks::base_sink<std::mutex> {
 public:
  explicit NativeDailyFileSink(std::filesystem::path directory) : directory_(std::move(directory)) {
    Open(spdlog::log_clock::now());
  }

 protected:
  void sink_it_(const spdlog::details::log_msg& message) override {
    if (message.time >= next_rotation_) {
      Open(message.time);
    }

    spdlog::memory_buf_t formatted;
    formatter_->format(message, formatted);
    file_.write(formatted.data(), static_cast<std::streamsize>(formatted.size()));
    if (!file_) {
      throw spdlog::spdlog_ex("failed writing daily log file");
    }
  }

  void flush_() override {
    file_.flush();
    if (!file_) {
      throw spdlog::spdlog_ex("failed flushing daily log file");
    }
  }

 private:
  void Open(spdlog::log_clock::time_point time) {
    auto date = spdlog::details::os::localtime(spdlog::log_clock::to_time_t(time));
    const auto filename = fmt::format("foundry_local_{:04d}-{:02d}-{:02d}.log",
                                      date.tm_year + 1900, date.tm_mon + 1, date.tm_mday);
    const auto path = directory_ / filename;
    file_.close();
    file_.clear();
    file_.open(path, std::ios::out | std::ios::app | std::ios::binary);
    if (!file_) {
      throw spdlog::spdlog_ex("failed opening daily log file: " + PathToUtf8(path));
    }

    const auto now = spdlog::log_clock::now();
    date = spdlog::details::os::localtime(spdlog::log_clock::to_time_t(now));
    date.tm_hour = 0;
    date.tm_min = 0;
    date.tm_sec = 0;
    next_rotation_ = spdlog::log_clock::from_time_t(std::mktime(&date));
    if (next_rotation_ <= now) {
      next_rotation_ += std::chrono::hours(24);
    }
  }

  std::filesystem::path directory_;
  std::ofstream file_;
  spdlog::log_clock::time_point next_rotation_;
};
#endif

spdlog::level::level_enum ToSpdlogLevel(LogLevel level) {
  switch (level) {
    case LogLevel::Verbose:
      return spdlog::level::trace;
    case LogLevel::Debug:
      return spdlog::level::debug;
    case LogLevel::Information:
      return spdlog::level::info;
    case LogLevel::Warning:
      return spdlog::level::warn;
    case LogLevel::Error:
      return spdlog::level::err;
    case LogLevel::Fatal:
      return spdlog::level::critical;
    default:
      return spdlog::level::info;
  }
}

}  // namespace

SpdlogLogger::SpdlogLogger(LogLevel min_level, const std::string& logs_dir) {
  // Use a logger-owned async thread pool so logger lifetime is independent of
  // spdlog's global thread-pool teardown order.
  thread_pool_ = std::make_shared<spdlog::details::thread_pool>(8192, 1);

  std::vector<spdlog::sink_ptr> sinks;

#ifdef __ANDROID__
  // On Android, route logs to logcat (stderr is not visible).
  auto console_sink = std::make_shared<spdlog::sinks::android_sink_mt>("foundry_local");
  console_sink->set_pattern("%v");
#else
  // Colored stderr sink for desktop platforms.
  auto console_sink = std::make_shared<spdlog::sinks::stderr_color_sink_mt>();
  console_sink->set_pattern("[%l] %v");
#endif
  sinks.push_back(console_sink);

  // Daily rotating file sink — added when logs_dir is specified
  if (!logs_dir.empty()) {
    const auto native_logs_dir = PathFromUtf8(logs_dir);
    std::filesystem::create_directories(native_logs_dir);

    // Rotate daily at midnight, keep unlimited history (let the caller manage disk)
#ifdef _WIN32
    auto file_sink = std::make_shared<NativeDailyFileSink>(native_logs_dir);
#else
    auto log_path = PathToUtf8(native_logs_dir / "foundry_local.log");
    auto file_sink = std::make_shared<spdlog::sinks::daily_file_sink_mt>(log_path, 0, 0);
#endif
    file_sink->set_pattern("[%Y-%m-%d %H:%M:%S.%e] [%l] %v");
    sinks.push_back(file_sink);
  }

  logger_ = std::make_shared<spdlog::async_logger>("foundry_local",
                                                   sinks.begin(), sinks.end(),
                                                   thread_pool_,
                                                   spdlog::async_overflow_policy::block);

  logger_->set_level(ToSpdlogLevel(min_level));

  // Flush policy: by default we buffer low-severity logs and only force a flush at warning and
  // above (plus on destruction), avoiding a per-message flush on the hot path. We flush on every
  // message only when running in a debug build, or when the caller has explicitly opted into
  // Debug/Verbose diagnostics -- in those cases prompt, crash-safe output is worth the cost.
#ifndef NDEBUG
  constexpr bool debug_build = true;
#else
  constexpr bool debug_build = false;
#endif

  const bool flush_every_message = debug_build || min_level <= LogLevel::Debug;

  logger_->flush_on(flush_every_message ? spdlog::level::trace : spdlog::level::warn);

  spdlog::register_logger(logger_);
}

SpdlogLogger::~SpdlogLogger() {
  if (logger_) {
    logger_->flush();
    spdlog::drop(logger_->name());
    logger_.reset();
    thread_pool_.reset();
  }
}

void SpdlogLogger::Log(LogLevel level, std::string_view message) {
  logger_->log(ToSpdlogLevel(level), "{}", message);
}

}  // namespace fl
