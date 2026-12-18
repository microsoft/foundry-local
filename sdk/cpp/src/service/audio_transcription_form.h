// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "util/string_utils.h"

#include <nlohmann/json.hpp>
#include <oatpp/web/mime/multipart/InMemoryDataProvider.hpp>
#include <oatpp/web/mime/multipart/PartList.hpp>

#include <memory>
#include <optional>
#include <stdexcept>
#include <string>

namespace fl {

namespace multipart = oatpp::web::mime::multipart;

// Use the oat++ parser directly so we can check the closing boundary and bound the whole request, including
// chunked transfers. The file's Content-Disposition filename is never used.
class AudioTranscriptionForm final : public oatpp::data::stream::WriteCallback {
 public:
  explicit AudioTranscriptionForm(const oatpp::String& boundary) : parts_(boundary) {
    if (boundary && !boundary->empty()) {
      parser_.emplace(boundary, MakeListener(), nullptr);
    }
  }

  oatpp::v_io_size write(const void* data, v_buff_size count, oatpp::async::Action& action) override {
    if (parser_) {
      remaining_ -= count;
      if (remaining_ >= 0) {
        oatpp::data::buffer::InlineWriteData input(data, count);
        try {
          parser_->parseNext(input, action);
          return count;
        } catch (const std::runtime_error&) {
          // Report malformed input in ReadFields after consuming the rejected tail.
        }
      }

      parser_.reset();
    }

    // Closing with unread bytes can reset the connection on Windows before the client reads the error.
    // Keep the same HTTP decoder for chunk framing, but discard only a bounded tail without buffering it.
    discard_remaining_ -= count;
    return discard_remaining_ < 0 ? 0 : count;
  }

  oatpp::String ReadFields(nlohmann::json& fields) {
    if (remaining_ < 0) {
      throw std::length_error("Multipart audio request exceeds 64 MiB");
    }
    if (!parser_) {
      throw std::invalid_argument("Check the multipart boundary and form fields");
    }
    if (!parser_->finished()) {
      throw std::invalid_argument("Incomplete multipart body: expected closing boundary");
    }

    const auto file = parts_.getNamedPart("file");
    if (!file || file->getPayload()->getKnownSize() == 0) {
      throw std::invalid_argument("Expected a non-empty 'file' upload");
    }
    if (parts_.getNamedParts("file").size() != 1) {
      throw std::invalid_argument("Expected exactly one 'file' upload");
    }

    for (const auto* name : kTextFields) {
      const auto part = parts_.getNamedPart(name);
      if (!part) {
        continue;
      }

      const auto value = part->getPayload()->getInMemoryData();
      if (!IsValidUtf8(*value) || value->find('\0') != std::string::npos) {
        throw std::invalid_argument(std::string("Invalid text in field: ") + name);
      }

      fields[name] = *value;
    }

    if (!fields.contains("model") || fields["model"] == "") {
      throw std::invalid_argument("Missing required field: model");
    }
    if (fields.contains("temperature")) {
      auto temperature = nlohmann::json::parse(fields["temperature"].get_ref<const std::string&>(), nullptr, false);
      if (!temperature.is_number() || temperature < 0 || temperature > 1) {
        throw std::invalid_argument("Expected temperature between 0 and 1");
      }

      fields["temperature"] = temperature;
    }
    if (fields.contains("stream")) {
      if (fields["stream"] != "true" && fields["stream"] != "false") {
        throw std::invalid_argument("Expected stream to be true or false");
      }

      fields["stream"] = fields["stream"] == "true";
    }

    return file->getPayload()->getInMemoryData();
  }

 private:
  std::shared_ptr<multipart::PartsParser> MakeListener() {
    auto listener = std::make_shared<multipart::PartsParser>(&parts_);
    listener->setPartReader("file", multipart::createInMemoryPartReader(remaining_));
    auto text_reader = multipart::createInMemoryPartReader(16 * 1024);
    for (const auto* name : kTextFields) {
      listener->setPartReader(name, text_reader);
    }

    return listener;
  }

  static constexpr const char* kTextFields[] = {
      "model", "language", "response_format", "prompt", "temperature", "stream"};
  v_buff_size remaining_ = 64 * 1024 * 1024;
  v_buff_size discard_remaining_ = 64 * 1024;
  multipart::PartList parts_;
  std::optional<multipart::StatefulParser> parser_;
};

}  // namespace fl
