// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "util/string_utils.h"

#include <nlohmann/json.hpp>
#include <oatpp/web/mime/multipart/Multipart.hpp>
#include <oatpp/web/mime/multipart/Part.hpp>
#include <oatpp/web/mime/multipart/StatefulParser.hpp>

#include <cstdint>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

namespace fl {

namespace multipart = oatpp::web::mime::multipart;

// Don't use PartList: it retains even ignored parts. Keep only recognized fields and the single file's bytes.
class AudioTranscriptionForm final : public oatpp::data::stream::WriteCallback {
 public:
  explicit AudioTranscriptionForm(const oatpp::String& boundary)
      : parts_(std::make_shared<Parts>()), parser_(boundary, parts_, nullptr) {}

  oatpp::v_io_size write(const void* data, v_buff_size count, oatpp::async::Action& action) override {
    oatpp::data::buffer::InlineWriteData input(data, count);
    parser_.parseNext(input, action);
    return count;
  }

  std::vector<uint8_t> ReadFields(nlohmann::json& fields) {
    if (!parser_.finished()) {
      throw std::invalid_argument("Incomplete multipart body: expected closing boundary");
    }

    if (parts_->file.empty()) {
      throw std::invalid_argument("Expected a non-empty 'file' upload");
    }

    fields = std::move(parts_->fields);
    for (const auto& [name, field] : fields.items()) {
      const auto& value = field.get_ref<const std::string&>();
      if (!IsValidUtf8(value) || value.find('\0') != std::string::npos) {
        throw std::invalid_argument("Invalid text in field: " + name);
      }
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

    return std::move(parts_->file);
  }

 private:
  struct Parts final : multipart::StatefulParser::Listener {
    void onPartHeaders(const Headers& headers) override {
      if (++part_count > 32) {
        throw std::invalid_argument("Multipart request exceeds 32 parts");
      }

      const auto name = multipart::Part(headers).getName();
      reading_file = name && *name == "file";
      text = nullptr;
      if (reading_file) {
        if (saw_file) {
          throw std::invalid_argument("Duplicate multipart field: file");
        }
        saw_file = true;
      } else if (name) {
        for (const auto* key : {"model", "language", "response_format", "prompt", "temperature", "stream"}) {
          if (*name != key) continue;
          if (fields.contains(key)) {
            throw std::invalid_argument(std::string("Duplicate multipart field: ") + key);
          }

          fields[key] = "";
          text = &fields[key].get_ref<std::string&>();
          break;
        }
      }
    }

    void onPartData(const char* data, v_buff_size size) override {
      if (!size) return;
      if (reading_file) {
        file.insert(file.end(), data, data + size);
      } else if (text) {
        if (text->size() + static_cast<size_t>(size) > 16 * 1024) {
          throw std::invalid_argument("Multipart text field exceeds 16 KiB");
        }

        text->append(data, static_cast<size_t>(size));
      }
    }

    nlohmann::json fields = nlohmann::json::object();
    std::vector<uint8_t> file;
    std::string* text = nullptr;
    unsigned part_count = 0;
    bool saw_file = false;
    bool reading_file = false;
  };

  std::shared_ptr<Parts> parts_;
  multipart::StatefulParser parser_;
};

}  // namespace fl
