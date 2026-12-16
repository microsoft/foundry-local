// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "util/string_utils.h"

#include <nlohmann/json.hpp>
#include <oatpp/web/mime/multipart/InMemoryDataProvider.hpp>
#include <oatpp/web/mime/multipart/PartList.hpp>
#include <oatpp/web/protocol/http/Http.hpp>

#include <memory>
#include <stdexcept>
#include <string>

namespace fl {

namespace multipart = oatpp::web::mime::multipart;

// Use the oat++ parser directly so we can check the closing boundary and bound the whole request, including
// chunked transfers. The file's Content-Disposition filename is never used.
class AudioTranscriptionForm final : public oatpp::data::stream::WriteCallback {
 public:
  explicit AudioTranscriptionForm(const oatpp::web::protocol::http::Headers& headers)
      : parts_(headers), parser_(parts_.getBoundary(), MakeListener(), nullptr) {
    if (parts_.getBoundary()->empty()) {
      throw std::invalid_argument("Missing multipart boundary");
    }
  }

  oatpp::v_io_size write(const void* data, v_buff_size count, oatpp::async::Action& action) override {
    if (count > remaining_) {
      throw std::length_error("Multipart audio request exceeds 64 MiB");
    }

    remaining_ -= count;
    oatpp::data::buffer::InlineWriteData input(data, count);
    parser_.parseNext(input, action);
    return count;
  }

  oatpp::String ReadFields(nlohmann::json& fields) {
    if (!parser_.finished()) {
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
  multipart::PartList parts_;
  multipart::StatefulParser parser_;
};

}  // namespace fl
