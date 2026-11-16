// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "util/utf8_path.h"

#include <fmt/format.h>
#include <spdlog/details/os.h>
#include <spdlog/sinks/base_sink.h>

#include <ctime>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <utility>

namespace fl {

inline spdlog::log_clock::time_point NextLocalMidnight(spdlog::log_clock::time_point time) {
  auto date = spdlog::details::os::localtime(spdlog::log_clock::to_time_t(time));
  ++date.tm_mday;
  date.tm_hour = 0;
  date.tm_min = 0;
  date.tm_sec = 0;
  date.tm_isdst = -1;
  return spdlog::log_clock::from_time_t(std::mktime(&date));
}

class NativeDailyFileSink final : public spdlog::sinks::base_sink<std::mutex> {
 public:
  explicit NativeDailyFileSink(std::filesystem::path directory,
                               spdlog::log_clock::time_point now = spdlog::log_clock::now())
      : directory_(std::move(directory)) {
    Open(now);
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
    const auto date = spdlog::details::os::localtime(spdlog::log_clock::to_time_t(time));
    const auto filename = fmt::format("foundry_local_{:04d}-{:02d}-{:02d}.log",
                                      date.tm_year + 1900, date.tm_mon + 1, date.tm_mday);
    const auto path = directory_ / filename;
    file_.close();
    file_.clear();
    file_.open(path, std::ios::out | std::ios::app | std::ios::binary);
    if (!file_) {
      throw spdlog::spdlog_ex("failed opening daily log file: " + PathToUtf8(path));
    }

    next_rotation_ = NextLocalMidnight(time);
  }

  std::filesystem::path directory_;
  std::ofstream file_;
  spdlog::log_clock::time_point next_rotation_;
};

}  // namespace fl
