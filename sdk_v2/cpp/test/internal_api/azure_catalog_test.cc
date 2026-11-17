// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "catalog/azure_catalog_client.h"
#include "catalog/catalog_client.h"
#include "c_api_types.h"
#include "exception.h"
#include "logger.h"
#include "telemetry/telemetry_logger.h"

#include <foundry_local/foundry_local_c.h>
#include <foundry_local/foundry_local_cpp.h>
#include <gtest/gtest.h>
#include <nlohmann/json.hpp>

#include <chrono>
#include <limits>
#include <map>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

using namespace fl;

namespace {

class CatalogRecordingLogger final : public ILogger {
 public:
  void Log(LogLevel level, std::string_view message) override {
    entries.emplace_back(level, std::string(message));
  }

  std::vector<std::pair<LogLevel, std::string>> entries;
};

http::HttpResponse MakeOkResponse(std::string body) {
  http::HttpResponse response;
  response.status = 200;
  response.body = std::move(body);
  return response;
}

std::string MakeSummaryResponse(const std::vector<std::pair<std::string, int>>& models,
                                std::string continuation_token = "") {
  nlohmann::json summaries = nlohmann::json::array();
  for (const auto& [name, version] : models) {
    summaries.push_back({
        {"assetId", "azureml://registries/azureml/models/" + name + "/versions/" + std::to_string(version)},
        {"name", name},
        {"alias", name},
        {"version", std::to_string(version)},
        {"foundryLocal", ""},
        {"variantInformation", {
                                   {"parents", {{{"assetId", "azureml://registries/azureml/models/" + name + "/versions/1"}}}},
                                   {"variantMetadata", {
                                                           {"modelType", "ONNX"},
                                                           {"device", "cpu"},
                                                           {"executionProvider", "CPUExecutionProvider"},
                                                       }},
                               }},
    });
  }

  return nlohmann::json{
      {"totalCount", static_cast<int>(models.size())},
      {"continuationToken", std::move(continuation_token)},
      {"summaries", std::move(summaries)},
  }
      .dump();
}

class CpuOnlyEpDetector final : public IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {{"CPU", {"CPUExecutionProvider"}}};
  }

  std::vector<ExecutionTarget> GetExecutionTargets() const override {
    return {{"CPUExecutionProvider", 0, "CPU", {}}};
  }
};

class AllDevicesEpDetector final : public IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override {
    return {
        {"CPU", {"CPUExecutionProvider"}},
        {"GPU", {"CUDAExecutionProvider"}},
        {"NPU", {"QNNExecutionProvider"}},
    };
  }

  std::vector<ExecutionTarget> GetExecutionTargets() const override {
    return {{"CPUExecutionProvider", 0, "CPU", {}},
            {"CUDAExecutionProvider", 0, "GPU", {}},
            {"QNNExecutionProvider", 0, "NPU", {}}};
  }
};

}  // namespace

TEST(AzureCatalogClientTest, VramRequirementPreservesOnlyExplicitNonnegativeIntegerBytes) {
  for (const nlohmann::json& footprint : {nlohmann::json(nullptr), nlohmann::json(-1), nlohmann::json("16"),
                                          nlohmann::json(1.5), nlohmann::json(UINT64_MAX), nlohmann::json(0),
                                          nlohmann::json(16)}) {
    SCOPED_TRACE(footprint.dump());
    auto response = nlohmann::json::parse(MakeSummaryResponse({{"model", 1}}));
    response["summaries"][0]["variantInformation"]["variantMetadata"]["vRamFootprintBytes"] = footprint;
    CpuOnlyEpDetector detector;
    StderrLogger logger;
    AzureCatalogClient client("https://catalog.test", "", detector, logger,
                              [&](const std::string&, const std::string&) { return MakeOkResponse(response.dump()); });
    const auto infos = client.FetchAllModelInfos();
    ASSERT_EQ(infos.size(), 1u);
    const auto* bytes = infos.front().GetPropertyInt(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT);
    if (footprint == nlohmann::json(0) || footprint == nlohmann::json(16)) {
      ASSERT_NE(bytes, nullptr);
      EXPECT_EQ(*bytes, footprint.get<int64_t>());
      const auto restored = ModelInfoFromJson(ModelInfoToJson(infos.front()));
      ASSERT_NE(restored.GetPropertyInt(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT), nullptr);
      EXPECT_EQ(*restored.GetPropertyInt(FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT), *bytes);
    } else {
      EXPECT_EQ(bytes, nullptr);
    }
  }
}

TEST(AzureCatalogClientTest, RequestUsesAssetGalleryContract) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://api.catalog.azureml.ms/asset-gallery/v1.0/models", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(R"({"totalCount":0,"continuationToken":"","summaries":[]})");
                            });

  client.FetchAllModels();

  EXPECT_EQ(captured["pageSize"], 50);
  const auto& filters = captured["filters"];
  ASSERT_EQ(filters.size(), 7u);
  EXPECT_EQ(filters[0]["field"], "type");
  EXPECT_EQ(filters[0]["values"], nlohmann::json({"models"}));
  EXPECT_EQ(filters[1]["field"], "kind");
  EXPECT_EQ(filters[1]["values"], nlohmann::json({"Versioned"}));
  EXPECT_EQ(filters[2]["field"], "annotations/systemCatalogData/deploymentOptions");
  EXPECT_EQ(filters[2]["values"], nlohmann::json({"Foundry Local on Devices"}));
  EXPECT_EQ(filters[3]["field"], "annotations/archived");
  EXPECT_EQ(filters[3]["operator"], "NotEquals");
  EXPECT_EQ(filters[3]["values"], nlohmann::json({"true"}));
  EXPECT_EQ(filters[4]["field"], "labels");
  EXPECT_EQ(filters[4]["values"], nlohmann::json({"latest"}));
  EXPECT_EQ(filters[5]["field"], "properties/variantInfo/variantMetadata/device");
  EXPECT_EQ(filters[5]["values"], nlohmann::json({"cpu"}));
  EXPECT_EQ(filters[6]["field"], "properties/variantInfo/variantMetadata/executionProvider");
}

TEST(AzureCatalogClientTest, UnknownHardwareMakesScopedDiscoveryAndHistoryRequests) {
  class UnknownEpDetector final : public IEpDetector {
   public:
    std::map<std::string, std::vector<std::string>> GetAvailableDevicesToEPs() const override { return {}; }
    std::vector<ExecutionTarget> GetExecutionTargets() const override { return {}; }
  } detector;
  StderrLogger logger;
  std::vector<nlohmann::json> requests;
  auto response = nlohmann::json::parse(MakeSummaryResponse({{"gpu-model", 1}}));
  auto& metadata = response["summaries"][0]["variantInformation"]["variantMetadata"];
  metadata["device"] = "gpu";
  metadata["executionProvider"] = "CUDAExecutionProvider";
  AzureCatalogClient client("https://catalog.test", "", detector, logger,
                            [&](const std::string&, const std::string& body) {
                              requests.push_back(nlohmann::json::parse(body));
                              return MakeOkResponse(response.dump());
                            });
  const auto listed = client.FetchAllModelInfos();
  const auto history = client.FetchAllVersionsByAlias("gpu-model");
  ASSERT_EQ(listed.size(), 1u);
  ASSERT_EQ(history.size(), 1u);
  EXPECT_EQ(listed.front().model_id, "gpu-model:1");
  EXPECT_EQ(history.front().model_id, "gpu-model:1");
  EXPECT_EQ(listed.front().execution_provider, "CUDAExecutionProvider");
  EXPECT_EQ(history.front().device_type, DeviceType::kGPU);
  ASSERT_EQ(requests.size(), 2u);
  for (size_t index = 0; index < requests.size(); ++index) {
    std::map<std::string, nlohmann::json> filters;
    for (const auto& filter : requests[index]["filters"]) {
      filters.emplace(filter["field"].get<std::string>(), filter);
    }

    EXPECT_FALSE(filters.contains("properties/variantInfo/variantMetadata/device"));
    EXPECT_FALSE(filters.contains("properties/variantInfo/variantMetadata/executionProvider"));
    EXPECT_EQ(filters.at("type")["values"], nlohmann::json({"models"}));
    EXPECT_EQ(filters.at("kind")["values"], nlohmann::json({"Versioned"}));
    EXPECT_EQ(filters.contains("labels"), index == 0);
    if (index == 0) {
      EXPECT_EQ(filters.at("annotations/systemCatalogData/deploymentOptions")["values"],
                nlohmann::json({"Foundry Local on Devices"}));
      EXPECT_EQ(filters.at("annotations/archived")["operator"], "NotEquals");
      EXPECT_EQ(filters.at("annotations/archived")["values"], nlohmann::json({"true"}));
      EXPECT_EQ(filters.at("labels")["values"], nlohmann::json({"latest"}));
    } else {
      EXPECT_EQ(filters.at("annotations/tags/alias")["values"], nlohmann::json({"gpu-model"}));
      EXPECT_FALSE(filters.contains("annotations/archived"));
    }
  }
}

TEST(AzureCatalogClientTest, OverrideReplacesDeploymentOptionFilter) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://test.com", "deploymentOptions=Custom One, 'Custom Two'", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(R"({"summaries":[]})");
                            });

  client.FetchAllModels();

  EXPECT_EQ(captured["filters"][2]["values"], nlohmann::json({"Custom One", "Custom Two"}));
}

TEST(AzureCatalogClientTest, UnqualifiedOverrideRetainsLegacyFoundryLocalFilter) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://test.com", "test", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(R"({"summaries":[]})");
                            });

  client.FetchAllModels();

  EXPECT_EQ(captured["filters"][2]["field"], "annotations/tags/foundryLocal");
  EXPECT_EQ(captured["filters"][2]["values"], nlohmann::json({"test"}));
}

TEST(AzureCatalogClientTest, QuotedEmptyLegacyOverrideUsesDefaultDeploymentOption) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://test.com", "''", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(R"({"summaries":[]})");
                            });

  client.FetchAllModels();

  EXPECT_EQ(captured["filters"][2]["field"], "annotations/systemCatalogData/deploymentOptions");
  EXPECT_EQ(captured["filters"][2]["values"], nlohmann::json({"Foundry Local on Devices"}));
}

TEST(AzureCatalogClientTest, UsesOneFilterSetPerDeviceAndProvider) {
  AllDevicesEpDetector ep;
  StderrLogger logger;
  std::vector<nlohmann::json> requests;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              requests.push_back(nlohmann::json::parse(body));
                              return MakeOkResponse(R"({"summaries":[]})");
                            });

  client.FetchAllModels();

  ASSERT_EQ(requests.size(), 3u);
  EXPECT_EQ(requests[0]["filters"][5]["values"], nlohmann::json({"cpu"}));
  EXPECT_EQ(requests[1]["filters"][5]["values"], nlohmann::json({"gpu"}));
  EXPECT_EQ(requests[2]["filters"][5]["values"], nlohmann::json({"npu"}));
}

TEST(AzureCatalogClientTest, FiltersOutNonemptyFoundryLocalTags) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "value": [{
      "assetId": "azureml://registries/azureml/models/test-model/versions/1",
      "annotations": {
        "tags": {"alias": "test-model", "foundryLocal": "test"},
        "systemCatalogData": {
          "deploymentOptions": ["Foundry Local on Devices"]
        }
      },
      "properties": {
        "name": "test-model", "version": 1,
        "variantInfo": {
          "variantMetadata": {"modelType": "ONNX", "device": "cpu", "executionProvider": "CPUExecutionProvider"}
        }
      }
    }, {
      "assetId": "azureml://registries/azureml/models/hidden-model/versions/1",
      "annotations": {
        "tags": {"alias": "test-model", "foundryLocal": "hide"},
        "systemCatalogData": {
          "deploymentOptions": ["Foundry Local on Devices"]
        }
      },
      "properties": {
        "name": "hidden-model", "version": 1,
        "variantInfo": {
          "variantMetadata": {"modelType": "ONNX", "device": "cpu", "executionProvider": "CPUExecutionProvider"}
        }
      }
    }]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto raw_models = client.FetchAllModels();
  ASSERT_EQ(raw_models.size(), 2u);
  EXPECT_EQ(raw_models.front().foundry_local, "test");
  EXPECT_EQ(raw_models.back().foundry_local, "hide");
  ASSERT_TRUE(CatalogModelToModelInfo(raw_models.front()).has_value());
  ASSERT_TRUE(CatalogModelToModelInfo(raw_models.back()).has_value());
  EXPECT_TRUE(client.FetchAllModelInfos().empty());
  EXPECT_TRUE(client.FetchModelsByIds({"test-model:1", "hidden-model:1"}).empty());
  EXPECT_TRUE(client.FetchAllVersionsByAlias("test-model").empty());
}

TEST(AzureCatalogClientTest, LegacyTagOverridesBypassDefaultAllowlistAcrossCatalogQueries) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  auto response = nlohmann::json::parse(
      MakeSummaryResponse({{"matching", 3}, {"different", 2}, {"legacy", 1}}));
  for (auto& record : response["summaries"]) {
    record["alias"] = "shared-alias";
  }
  response["summaries"][0]["foundryLocal"] = "Private Ring";
  response["summaries"][1]["foundryLocal"] = "Other Ring";
  response["summaries"][2].erase("foundryLocal");

  for (const auto* filter_override : {"foundryLocal=Private Ring", "Private Ring"}) {
    SCOPED_TRACE(filter_override);
    for (const std::string query : {"list", "ids", "versions"}) {
      SCOPED_TRACE(query);
      AzureCatalogClient client("https://test.com", filter_override, ep, logger,
                                [&](const std::string&, const std::string& body) {
                                  if (query == "list") {
                                    const auto request = nlohmann::json::parse(body);
                                    EXPECT_EQ(request["filters"][2]["field"], "annotations/tags/foundryLocal");
                                    EXPECT_EQ(request["filters"][2]["values"], nlohmann::json({"Private Ring"}));
                                    auto filtered_response = response;
                                    filtered_response["summaries"] = nlohmann::json::array({response["summaries"][0]});
                                    filtered_response["totalCount"] = 1;
                                    return MakeOkResponse(filtered_response.dump());
                                  }
                                  return MakeOkResponse(response.dump());
                                });

      std::vector<ModelInfo> models;
      if (query == "list") {
        models = client.FetchAllModelInfos();
      } else if (query == "ids") {
        models = client.FetchModelsByIds({"matching:3", "different:2", "legacy:1"});
      } else {
        models = client.FetchAllVersionsByAlias("shared-alias");
      }

      std::vector<std::string> actual_ids;
      for (const auto& model : models) {
        actual_ids.push_back(model.model_id);
      }
      std::sort(actual_ids.begin(), actual_ids.end());
      const std::vector<std::string> expected_ids = query == "list"
                                                        ? std::vector<std::string>{"matching:3"}
                                                        : std::vector<std::string>{"legacy:1", "matching:3"};
      EXPECT_EQ(actual_ids, expected_ids);
    }
  }
}

TEST(AzureCatalogClientTest, FiltersOutModelsWithoutFoundryLocalTag) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  auto response = nlohmann::json::parse(MakeSummaryResponse({{"untagged", 1}}));
  response["summaries"][0].erase("foundryLocal");
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response.dump()); });

  const auto raw_models = client.FetchAllModels();
  ASSERT_EQ(raw_models.size(), 1u);
  EXPECT_FALSE(raw_models.front().foundry_local.has_value());
  ASSERT_TRUE(CatalogModelToModelInfo(raw_models.front()).has_value());
  EXPECT_TRUE(client.FetchAllModelInfos().empty());
}

TEST(AzureCatalogClientTest, ParsesFlatAssetGalleryResponse) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "totalCount": 1,
    "continuationToken": "",
    "summaries": [{
      "assetId": "azureml://registries/azureml/models/phi-4-mini-generic-cpu/versions/2",
      "name": "phi-4-mini-generic-cpu",
      "alias": "phi-4-mini",
      "displayName": "Phi-4 Mini",
      "version": "2",
      "foundryLocal": "",
      "publisher": "Microsoft",
      "license": "MIT",
      "minFLVersion": "0.1.0",
      "isTestModel": true,
      "createdTime": "2026-06-02T07:03:01.3390586+00:00",
      "inferenceTasks": ["chat-completion"],
      "modelCapabilities": ["tool-calling", "reasoning"],
      "modelLimits": {"textLimits": {"inputContextWindow": 4096, "maxOutputTokens": 2048}},
      "variantInformation": {
        "parents": [{"assetId": "azureml://registries/azureml/models/phi-4-mini/versions/1"}],
        "variantMetadata": {
          "modelType": "ONNX", "quantization": ["RTN"], "device": "cpu",
          "executionProvider": "CPUExecutionProvider", "fileSizeBytes": 4294967296
        }
      }
    }]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto model_infos = client.FetchAllModelInfos();
  ASSERT_EQ(model_infos.size(), 1u);
  const auto& info = model_infos.front();
  EXPECT_EQ(info.model_id, "phi-4-mini-generic-cpu:2");
  EXPECT_EQ(info.alias, "phi-4-mini");
  EXPECT_EQ(info.device_type, DeviceType::kCPU);
  EXPECT_EQ(info.execution_provider, "CPUExecutionProvider");
  EXPECT_EQ(info.string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_QUANTIZATION_STR), "RTN");
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_FILESIZE_MB_INT), 4096);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 1);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT), 1);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT), 4096);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_MAX_OUTPUT_TOKENS_INT), 2048);
  EXPECT_EQ(info.string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_MIN_FL_VERSION_STR), "0.1.0");
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_IS_TEST_MODEL_INT), 1);
}

TEST(AzureCatalogClientTest, SkipsModelsWithInvalidVersions) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({"summaries":[
    {"assetId":"azureml://registries/azureml/models/missing/versions/1",
     "name":"missing","alias":"test","foundryLocal":"","variantInformation":{}},
    {"assetId":"azureml://registries/azureml/models/negative/versions/-1",
     "name":"negative","alias":"test","foundryLocal":"","version":"-1","variantInformation":{}},
    {"assetId":"azureml://registries/azureml/models/nonnumeric/versions/a",
     "name":"nonnumeric","alias":"test","foundryLocal":"","version":"abc","variantInformation":{}},
    {"assetId":"azureml://registries/azureml/models/trailing/versions/1x",
     "name":"trailing","alias":"test","foundryLocal":"","version":"1x","variantInformation":{}},
    {"assetId":"azureml://registries/azureml/models/overflow/versions/999999999999999999999",
     "name":"overflow","alias":"test","foundryLocal":"","version":"999999999999999999999","variantInformation":{}},
    {"assetId":"azureml://registries/azureml/models/valid/versions/7",
     "name":"valid","alias":"test","foundryLocal":"","version":"7","variantInformation":{}}
  ]})";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto model_infos = client.FetchAllModelInfos();
  ASSERT_EQ(model_infos.size(), 1u);
  EXPECT_EQ(model_infos.front().model_id, "valid:7");
}

TEST(AzureCatalogClientTest, PreservesCodingAsFirstInferenceTask) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  auto response = nlohmann::json::parse(MakeSummaryResponse({{"coding-model", 1}}));
  response["summaries"][0]["inferenceTasks"] = {"coding", "chat-completion"};
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response.dump()); });

  const auto models = client.FetchAllModelInfos();

  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().task, "coding");
  EXPECT_EQ(models.front().string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR), "coding");
}

TEST(AzureCatalogClientTest, ParsesFullServiceMetadataWithoutPromptOrDelimiterFields) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "value": [{
      "assetId": "azureml://registries/azureml/models/phi-4-mini-generic-cpu/versions/2",
      "annotations": {
        "tags": {"supportsReasoning": "false", "foundryLocal": "test", "promptTemplate": "{}", "toolCallStart": "<tool>"},
        "systemCatalogData": {
          "alias": "phi-4-mini", "license": "MIT", "licenseDescription": "License terms",
          "minFLVersion": "0.1.0", "supportsToolCalling": true,
          "reasoningStart": "<think>", "inferenceTasks": ["chat-completion"],
          "deploymentOptions": ["Foundry Local on Devices"],
          "textContextWindow": 4096, "maxOutputTokens": 2048,
          "inputModalities": ["text", "image"], "outputModalities": ["text"]
        }
      },
      "properties": {
        "name": "phi-4-mini-generic-cpu", "version": 2,
        "creationContext": {"createdTime": "2026-06-02T07:03:01Z"},
        "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
      }
    }]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto models = client.FetchAllModels();
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().deployment_options,
            std::vector<std::string>({"Foundry Local on Devices"}));
  EXPECT_EQ(models.front().foundry_local, "test");
  const auto converted = CatalogModelToModelInfo(models.front());
  ASSERT_TRUE(converted.has_value());
  const auto& info = *converted;
  EXPECT_EQ(info.string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_LICENSE_DESCRIPTION_STR), "License terms");
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 1);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT), 0);
  EXPECT_FALSE(info.string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_TOOL_CALL_START_STR));
  EXPECT_FALSE(info.string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_REASONING_START_STR));

  const foundry_local::ModelInfo public_info(*AsHandle<flModelInfo>(&info));
  EXPECT_EQ(public_info.MaxOutputTokens(), 2048);
  EXPECT_EQ(public_info.InputModalities(), "text,image");
  EXPECT_EQ(public_info.OutputModalities(), "text");
  EXPECT_TRUE(public_info.IsTestModel());
}

TEST(AzureCatalogClientTest, ContextLengthTagFallbackPreservesValidCatalogLimits) {
  struct ContextLengthCase {
    const char* name;
    nlohmann::json tag_value;
    std::optional<int64_t> structured_limit;
    std::optional<int64_t> direct_limit;
    std::optional<int64_t> expected;
  };

  const std::vector<ContextLengthCase> cases = {
      {"integer", 262144, {}, {}, 262144},
      {"string", "262144", {}, {}, 262144},
      {"minimum", 1, {}, {}, 1},
      {"maximum integer", std::numeric_limits<int64_t>::max(), {}, {}, std::numeric_limits<int64_t>::max()},
      {"maximum string", "9223372036854775807", {}, {}, std::numeric_limits<int64_t>::max()},
      {"zero", 0, {}, {}, {}},
      {"negative", -1, {}, {}, {}},
      {"fraction", 262144.5, {}, {}, {}},
      {"integral float", 262144.0, {}, {}, {}},
      {"boolean", true, {}, {}, {}},
      {"null", nullptr, {}, {}, {}},
      {"object", nlohmann::json::object(), {}, {}, {}},
      {"array", nlohmann::json::array(), {}, {}, {}},
      {"empty string", "", {}, {}, {}},
      {"nonnumeric string", "unknown", {}, {}, {}},
      {"trailing characters", "262144tokens", {}, {}, {}},
      {"leading plus", "+262144", {}, {}, {}},
      {"leading whitespace", " 262144", {}, {}, {}},
      {"negative string", "-262144", {}, {}, {}},
      {"zero string", "0", {}, {}, {}},
      {"fractional string", "262144.0", {}, {}, {}},
      {"overflow string", "9223372036854775808", {}, {}, {}},
      {"overflow integer", std::numeric_limits<uint64_t>::max(), {}, {}, {}},
      {"structured limit", 262144, 4096, {}, 4096},
      {"direct limit", 262144, {}, 8192, 8192},
      {"direct limit overrides structured limit", 262144, 4096, 8192, 8192},
      {"zero direct limit preserves structured limit", 262144, 4096, 0, 4096},
      {"negative direct limit preserves structured limit", 262144, 4096, -1, 4096},
      {"zero structured limit", 262144, 0, {}, 262144},
      {"negative structured limit", 262144, -1, {}, 262144},
      {"zero direct limit", 262144, {}, 0, 262144},
      {"invalid tag with structured limit", false, 4096, {}, 4096},
  };
  const auto base_response = nlohmann::json::parse(R"({
    "value": [{
      "assetId": "azureml://registries/azureml/models/qwen3.5-2b-text-generic-cpu/versions/1",
      "annotations": {
        "tags": {"foundryLocal": ""},
        "systemCatalogData": {
          "alias": "qwen3.5-2b-text",
          "maxOutputTokens": 2048,
          "deploymentOptions": ["Foundry Local on Devices"]
        }
      },
      "properties": {
        "name": "qwen3.5-2b-text-generic-cpu", "version": 1,
        "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
      }
    }]
  })");
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto& test_case : cases) {
    SCOPED_TRACE(test_case.name);
    auto response = base_response;
    auto& annotations = response["value"][0]["annotations"];
    annotations["tags"]["contextLength"] = test_case.tag_value;
    auto& system_data = annotations["systemCatalogData"];
    if (test_case.structured_limit) {
      system_data["modelLimits"]["textLimits"]["inputContextWindow"] = *test_case.structured_limit;
    }

    if (test_case.direct_limit) {
      system_data["textContextWindow"] = *test_case.direct_limit;
    }

    AzureCatalogClient client("https://test.com", "", ep, logger,
                              [&](const std::string&, const std::string&) { return MakeOkResponse(response.dump()); });
    const auto models = client.FetchAllModelInfos();
    ASSERT_EQ(models.size(), 1u);
    const foundry_local::ModelInfo public_info(*AsHandle<flModelInfo>(&models.front()));
    EXPECT_EQ(public_info.ContextLength(), test_case.expected);
    EXPECT_EQ(public_info.MaxOutputTokens(), 2048);
  }
}

TEST(AzureCatalogClientTest, ParsesToolCallingCapabilityFromHistoricalTag) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "value": [{
      "assetId": "azureml://registries/azureml/models/qwen2.5-coder-3b/versions/1",
      "annotations": {
        "tags": {"supportsToolCalling": " true ", "foundryLocal": ""},
        "systemCatalogData": {"alias": "qwen2.5-coder-3b"}
      },
      "properties": {
        "name": "qwen2.5-coder-3b", "version": 1,
        "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
      }
    }, {
      "assetId": "azureml://registries/azureml/models/modern-model/versions/2",
      "annotations": {
        "tags": {"supportsToolCalling": "true", "foundryLocal": ""},
        "systemCatalogData": {"alias": "modern-model", "supportsToolCalling": false}
      },
      "properties": {
        "name": "modern-model", "version": 2,
        "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
      }
    }]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(response);
                            });

  const auto model_infos = client.FetchAllModelInfos();
  ASSERT_EQ(model_infos.size(), 2u);
  EXPECT_EQ(model_infos[0].model_id, "qwen2.5-coder-3b:1");
  EXPECT_EQ(model_infos[0].int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 1);
  EXPECT_FALSE(model_infos[0].string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_TOOL_CALL_START_STR));
  EXPECT_FALSE(model_infos[0].string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_TOOL_CALL_END_STR));
  EXPECT_EQ(model_infos[1].int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 0);
}

TEST(AzureCatalogClientTest, PreservesContextLengthAndCapabilitiesFromCatalogTags) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "value": [{
      "assetId": "azureml://registries/azureml/models/gemma-4-e2b-it-generic-cpu/versions/3",
      "annotations": {
        "tags": {
          "alias": "gemma-4-e2b-it", "foundryLocal": "",
          "contextLength": "131072", "capabilities": "reasoning,tool-calling"
        },
        "systemCatalogData": {"textContextWindow": null, "modelCapabilities": null}
      },
      "properties": {
        "name": "gemma-4-e2b-it-generic-cpu", "version": 3,
        "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
      }
    }]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto model_infos = client.FetchAllModelInfos();
  ASSERT_EQ(model_infos.size(), 1u);
  const auto& info = model_infos.front();
  const foundry_local::ModelInfo public_info(*AsHandle<flModelInfo>(&info));
  EXPECT_EQ(public_info.GetIntProperty(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT, -1), 131072);
  EXPECT_EQ(public_info.GetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR), "reasoning,tool-calling");
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 1);
  EXPECT_EQ(info.int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT), 1);
}

TEST(AzureCatalogClientTest, StructuredMetadataTakesPrecedenceOverCatalogTags) {
  auto record = nlohmann::json::parse(R"({
    "assetId": "azureml://registries/azureml/models/test-model/versions/1",
    "annotations": {
      "tags": {"contextLength": "131072", "capabilities": "reasoning,tool-calling"},
      "systemCatalogData": {
        "textContextWindow": 4096, "modelCapabilities": ["embedding"],
        "supportsToolCalling": false, "supportsReasoning": false
      }
    },
    "properties": {"name": "test-model", "version": 1, "variantInfo": {}}
  })");

  auto converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
  ASSERT_TRUE(converted.has_value());
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT), 4096);
  EXPECT_EQ(converted->string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR), "embedding");
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 0);
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT), 0);

  auto& system_data = record["annotations"]["systemCatalogData"];
  system_data.erase("textContextWindow");
  system_data["modelLimits"]["textLimits"]["inputContextWindow"] = 8192;
  system_data["modelCapabilities"] = nlohmann::json::array();
  converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
  ASSERT_TRUE(converted.has_value());
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT), 8192);
  EXPECT_FALSE(converted->string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR));

  system_data.erase("modelCapabilities");
  converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
  ASSERT_TRUE(converted.has_value());
  EXPECT_EQ(converted->string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR), "reasoning,tool-calling");
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT), 0);
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT), 0);

  system_data["textContextWindow"] = 0;
  converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
  ASSERT_TRUE(converted.has_value());
  EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT), 8192);
}

TEST(AzureCatalogClientTest, HandlesOptionalCatalogTagsWithoutDroppingModels) {
  auto record = nlohmann::json::parse(R"({
    "assetId": "azureml://registries/azureml/models/test-model/versions/1",
    "annotations": {"tags": {}, "systemCatalogData": {}},
    "properties": {"name": "test-model", "version": 1, "variantInfo": {}}
  })");
  auto& tags = record["annotations"]["tags"];
  tags["capabilities"] = " reasoning, , tool-calling, ";
  for (const auto& value : {nlohmann::json("4294967296"), nlohmann::json("9223372036854775807"),
                            nlohmann::json(4096)}) {
    tags["contextLength"] = value;
    const auto converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
    ASSERT_TRUE(converted.has_value()) << value;
    const auto expected = value.is_string() ? std::stoll(value.get<std::string>()) : value.get<int64_t>();
    EXPECT_EQ(converted->int_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT), expected);
  }

  for (const auto& value : {nlohmann::json(), nlohmann::json(""), nlohmann::json("0"), nlohmann::json("-1"),
                            nlohmann::json("4096tokens"), nlohmann::json("9223372036854775808")}) {
    tags["contextLength"] = value;
    const auto converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
    ASSERT_TRUE(converted.has_value()) << value;
    EXPECT_FALSE(converted->int_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT)) << value;
    EXPECT_EQ(converted->string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR), "reasoning,tool-calling");
  }

  tags.erase("contextLength");
  for (const auto& value : {nlohmann::json(), nlohmann::json(""), nlohmann::json(4096)}) {
    tags["capabilities"] = value;
    const auto converted = CatalogModelToModelInfo(record.get<CatalogLocalModel>());
    ASSERT_TRUE(converted.has_value()) << value;
    EXPECT_FALSE(converted->int_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT));
    EXPECT_FALSE(converted->string_properties.contains(FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR));
  }
}

TEST(AzureCatalogClientTest, PreservesMinFlVersionForCatalogLevelFiltering) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(R"({"summaries":[
                                {
                                  "assetId":"azureml://registries/azureml/models/future/versions/1",
                                  "name":"future", "alias":"future", "version":"1", "foundryLocal":"",
                                  "minFLVersion":"999.0.0", "variantInformation":{}
                                },
                                {
                                  "assetId":"azureml://registries/azureml/models/current/versions/1",
                                  "name":"current", "alias":"current", "version":"1", "foundryLocal":"",
                                  "variantInformation":{}
                                }
                              ]})");
                            });

  const auto models = client.FetchAllModelInfos();
  ASSERT_EQ(models.size(), 2u);
  EXPECT_EQ(models[0].name, "future");
  EXPECT_EQ(models[0].string_properties.at(FOUNDRY_LOCAL_MODEL_PROP_MIN_FL_VERSION_STR), "999.0.0");
  EXPECT_EQ(models[1].name, "current");
}

TEST(AzureCatalogClientTest, StampsModelsWithServingRegion) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              auto response = MakeOkResponse(MakeSummaryResponse({{"phi-4-mini", 1}}));
                              response.headers["azureml-served-by-cluster"] = "vienna-WestUS2-01";
                              return response;
                            });

  const auto models = client.FetchAllModelInfos();
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().detected_region, "westus2");
}

TEST(AzureCatalogClientTest, RetriesTransientCatalogFailures) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int attempts = 0;
  http::RetryConfig retry_config;
  retry_config.max_retries = 1;
  retry_config.base_delay = std::chrono::milliseconds::zero();
  AzureCatalogClient client("https://test.com", "", ep, logger, [&](const std::string&, const std::string&) {
                              ++attempts;
                              if (attempts == 1) {
                                http::HttpResponse response;
                                response.status = 429;
                                return response;
                              }
                              return MakeOkResponse(R"({"summaries":[]})"); }, retry_config);

  EXPECT_TRUE(client.FetchAllModels().empty());
  EXPECT_EQ(attempts, 2);
}

TEST(AzureCatalogClientTest, RetriesThrownCatalogTransportFailure) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int attempts = 0;
  http::RetryConfig retry_config;
  retry_config.max_retries = 1;
  retry_config.base_delay = std::chrono::milliseconds::zero();
  AzureCatalogClient client("https://test.com", "", ep, logger, [&](const std::string&, const std::string&) {
                              ++attempts;
                              if (attempts == 1) {
                                throw std::runtime_error("connection reset");
                              }
                              return MakeOkResponse(R"({"summaries":[]})"); }, retry_config);

  EXPECT_TRUE(client.FetchAllModels().empty());
  EXPECT_EQ(attempts, 2);
}

TEST(AzureCatalogClientTest, ExhaustsRetryBudgetForThrownCatalogTransportFailures) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int attempts = 0;
  http::RetryConfig retry_config;
  retry_config.max_retries = 1;
  retry_config.base_delay = std::chrono::milliseconds::zero();
  AzureCatalogClient client("https://test.com", "", ep, logger, [&](const std::string&, const std::string&) -> http::HttpResponse {
                              ++attempts;
                              throw std::runtime_error("connection reset"); }, retry_config);

  try {
    client.FetchAllModels();
    FAIL() << "Expected catalog request to exhaust its retry budget";
  } catch (const fl::Exception& exception) {
    EXPECT_EQ(exception.code(), FOUNDRY_LOCAL_ERROR_NETWORK);
  }
  EXPECT_EQ(attempts, 2);
}

TEST(AzureCatalogClientTest, ComparesPipelineSemVerPrereleaseAndBuildVersions) {
  EXPECT_TRUE(IsFoundryLocalVersionCompatible("0.1.0-dev.202605111234", "0.1.0-dev.202605111000"));
  EXPECT_TRUE(IsFoundryLocalVersionCompatible("2.0.0-dev.202609230000", "2.0.0"));
  EXPECT_FALSE(IsFoundryLocalVersionCompatible("2.0.0-dev.202609230000", "2.0.0-rc.1"));
  EXPECT_FALSE(IsFoundryLocalVersionCompatible("2.0.0-dev.202609230000", "2.0.1"));
  EXPECT_TRUE(IsFoundryLocalVersionCompatible("2.0.1-rc.1", "2.0.1-rc.1+build.42"));
  EXPECT_TRUE(IsFoundryLocalVersionCompatible("2.0.1", "2.0.1-rc.1"));
}

TEST(AzureCatalogClientTest, SkipsAbstractParentModels) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(R"({"summaries":[{
                                "assetId":"azureml://registries/azureml/models/parent/versions/1",
                                "name":"parent", "version":"1", "foundryLocal":""
                              }]})");
                            });

  EXPECT_TRUE(client.FetchAllModelInfos().empty());
}

TEST(AzureCatalogClientTest, DerivesAliasFromParentWhenExplicitAliasIsMissing) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(R"({"summaries":[{
                                "assetId":"azureml://registries/azureml/models/child/versions/1",
                                "name":"child", "version":"1", "foundryLocal":"",
                                "variantInformation":{"parents":[{
                                  "assetId":"azureml://registries/azureml/models/parent/versions/1"
                                }]}
                              }]})");
                            });

  const auto models = client.FetchAllModelInfos();
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().alias, "parent");
}

TEST(AzureCatalogClientTest, SkipsEntriesMissingAssetIdOrName) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(R"({"summaries":[
                                {"name":"missing-asset","version":"1","foundryLocal":"","variantInformation":{}},
                                {"assetId":"azureml://registries/azureml/models/missing-name/versions/1",
                                 "version":"1","foundryLocal":"","variantInformation":{}}
                              ]})");
                            });

  EXPECT_TRUE(client.FetchAllModelInfos().empty());
}

TEST(AzureCatalogClientTest, FollowsContinuationToken) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int calls = 0;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              ++calls;
                              const auto request = nlohmann::json::parse(body);
                              if (calls == 1) {
                                return MakeOkResponse(MakeSummaryResponse({{"model-a", 1}}, "next"));
                              }
                              EXPECT_EQ(request["continuationToken"], "next");
                              return MakeOkResponse(MakeSummaryResponse({{"model-b", 1}}));
                            });

  EXPECT_EQ(client.FetchAllModels().size(), 2u);
  EXPECT_EQ(calls, 2);
}

TEST(AzureCatalogClientTest, FollowsContinuationTokenAfterEmptyPage) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int calls = 0;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              ++calls;
                              const auto request = nlohmann::json::parse(body);
                              if (calls == 1) {
                                return MakeOkResponse(MakeSummaryResponse({}, "next"));
                              }
                              EXPECT_EQ(request["continuationToken"], "next");
                              return MakeOkResponse(MakeSummaryResponse({{"model-a", 1}}));
                            });

  const auto models = client.FetchAllModels();
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().name, "model-a");
  EXPECT_EQ(calls, 2);
}

TEST(AzureCatalogClientTest, RejectsRepeatedContinuationToken) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  int calls = 0;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              ++calls;
                              return MakeOkResponse(MakeSummaryResponse({{"model-a", 1}}, "loop"));
                            });

  EXPECT_THROW(client.FetchAllModels(), fl::Exception);
  EXPECT_EQ(calls, 2);
}

TEST(AzureCatalogClientTest, FetchModelsByIdsUsesNamesButReturnsExactVersions) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(MakeSummaryResponse({{"phi-4-mini", 1}, {"phi-4-mini", 2}}));
                            });

  const auto models = client.FetchModelsByIds({"phi-4-mini:1"});
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().model_id, "phi-4-mini:1");
  ASSERT_EQ(captured["filters"].size(), 3u);
  EXPECT_EQ(captured["filters"][2]["field"], "name");
  EXPECT_EQ(captured["filters"][2]["values"], nlohmann::json({"phi-4-mini"}));
}

TEST(AzureCatalogClientTest, FetchModelsByIdsHonorsDeploymentScopeAndKeepsLegacyRecords) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto* filter_override : {"", "deploymentOptions=Private Ring"}) {
    SCOPED_TRACE(filter_override);
    nlohmann::json request;
    auto response = nlohmann::json::parse(MakeSummaryResponse(
        {{"phi", 1}, {"phi", 2}, {"phi", 3}, {"phi", 4}, {"phi", 5}}));
    const auto* matching_scope = std::string(filter_override).empty()
                                     ? "Foundry Local on Devices"
                                     : "Private Ring";
    response["summaries"][0]["deploymentOptions"] = {"Other Ring", matching_scope};
    response["summaries"][1]["deploymentOptions"] = {"Other Ring"};
    response["summaries"][3]["deploymentOptions"] = nlohmann::json::array();
    response["summaries"][4]["deploymentOptions"] = {matching_scope};
    AzureCatalogClient client("https://test.com", filter_override, ep, logger,
                              [&](const std::string&, const std::string& body) {
                                request = nlohmann::json::parse(body);
                                return MakeOkResponse(response.dump());
                              });

    const auto models = client.FetchModelsByIds({"phi:1", "phi:2", "phi:3", "phi:4"});

    ASSERT_EQ(models.size(), 2u);
    EXPECT_EQ(models[0].model_id, "phi:1");
    EXPECT_EQ(models[1].model_id, "phi:3");
    ASSERT_EQ(request["filters"].size(), 3u);
    EXPECT_EQ(request["filters"][2]["field"], "name");
  }
}

TEST(AzureCatalogClientTest, FetchModelsByIdsHonorsLegacyScopeAndKeepsRecordsWithoutMetadata) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto* filter_override : {"foundryLocal=Private Ring", "Private Ring"}) {
    SCOPED_TRACE(filter_override);
    nlohmann::json request;
    auto response = nlohmann::json::parse(MakeSummaryResponse(
        {{"phi", 1}, {"phi", 2}, {"phi", 3}, {"phi", 4}}));
    response["summaries"][0]["foundryLocal"] = "Private Ring";
    response["summaries"][1]["foundryLocal"] = "Other Ring";
    response["summaries"][2].erase("foundryLocal");
    response["summaries"][3]["foundryLocal"] = "Private Ring";
    AzureCatalogClient client("https://test.com", filter_override, ep, logger,
                              [&](const std::string&, const std::string& body) {
                                request = nlohmann::json::parse(body);
                                return MakeOkResponse(response.dump());
                              });

    const auto models = client.FetchModelsByIds({"phi:1", "phi:2", "phi:3"});

    ASSERT_EQ(models.size(), 2u);
    EXPECT_EQ(models[0].model_id, "phi:1");
    EXPECT_EQ(models[1].model_id, "phi:3");
    ASSERT_EQ(request["filters"].size(), 3u);
    EXPECT_EQ(request["filters"][2]["field"], "name");
  }
}

TEST(AzureCatalogClientTest, FetchModelsByIdsEmptyDoesNotIssueRequest) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  bool called = false;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              called = true;
                              return MakeOkResponse(R"({"summaries":[]})");
                            });

  EXPECT_TRUE(client.FetchModelsByIds({}).empty());
  EXPECT_FALSE(called);
}

TEST(AzureCatalogClientTest, ArchivedCachedVersionIsResolvedOnce) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  TelemetryLogger telemetry("catalog-test", logger);
  int calls = 0;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              ++calls;
                              if (calls == 1) {
                                return MakeOkResponse(MakeSummaryResponse({{"phi-4-mini", 2}}));
                              }

                              const auto request = nlohmann::json::parse(body);
                              const auto& filters = request["filters"];
                              const auto has_filter = [&filters](const std::string& field) {
                                return std::any_of(filters.begin(), filters.end(), [&field](const auto& filter) {
                                  return filter["field"] == field;
                                });
                              };
                              EXPECT_FALSE(has_filter("annotations/systemCatalogData/deploymentOptions"));
                              EXPECT_FALSE(has_filter("annotations/archived"));
                              return MakeOkResponse(MakeSummaryResponse({{"phi-4-mini", 1}, {"phi-4-mini", 2}}));
                            });

  const auto models =
      FetchAllModelInfosWithCachedModels(client, {"phi-4-mini:1"}, logger, telemetry, CatalogFetchInfo{});
  ASSERT_EQ(models.size(), 2u);
  EXPECT_EQ(calls, 2);
}

TEST(AzureCatalogClientTest, UnknownCachedModelIsOmitted) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  TelemetryLogger telemetry("catalog-test", logger);
  int calls = 0;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              ++calls;
                              return MakeOkResponse(calls == 1 ? MakeSummaryResponse({{"phi-4-mini", 2}})
                                                               : R"({"summaries":[]})");
                            });

  const auto models =
      FetchAllModelInfosWithCachedModels(client, {"custom-model:1"}, logger, telemetry, CatalogFetchInfo{});
  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models.front().model_id, "phi-4-mini:2");
  EXPECT_EQ(calls, 2);
}

TEST(AzureCatalogClientTest, FetchAllVersionsOmitsLatestFilter) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json captured;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              captured = nlohmann::json::parse(body);
                              return MakeOkResponse(MakeSummaryResponse({{"phi-4-mini", 1}, {"phi-4-mini", 2}}));
                            });

  const auto models = client.FetchAllVersionsByAlias("phi-4-mini");
  EXPECT_EQ(models.size(), 2u);
  for (const auto& filter : captured["filters"]) {
    EXPECT_NE(filter["field"], "labels");
  }
}

TEST(AzureCatalogClientTest, FetchAllVersionsUsesLegacyTagAliasFromFullServiceResponse) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  const char* response = R"({
    "value": [
      {
        "assetId": "azureml://registries/azureml/models/qwen2.5-0.5b-cpu/versions/1",
        "annotations": {
          "tags": {"alias": "qwen2.5-0.5b", "foundryLocal": ""},
          "systemCatalogData": {}
        },
        "properties": {
          "name": "qwen2.5-0.5b-cpu", "version": 1,
          "variantInfo": {
            "parents": [{"assetId": "azureml://registries/azureml/models/legacy-parent/versions/1"}],
            "variantMetadata": {"modelType": "ONNX", "device": "cpu"}
          }
        }
      },
      {
        "assetId": "azureml://registries/azureml/models/qwen2.5-0.5b-cpu/versions/2",
        "annotations": {"tags": {"foundryLocal": ""}, "systemCatalogData": {"alias": "qwen2.5-0.5b"}},
        "properties": {
          "name": "qwen2.5-0.5b-cpu", "version": 2,
          "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
        }
      },
      {
        "assetId": "azureml://registries/azureml/models/qwen2.5-0.5b-cpu/versions/3",
        "annotations": {"tags": {"foundryLocal": ""}, "systemCatalogData": {"alias": "qwen2.5-0.5b"}},
        "properties": {
          "name": "qwen2.5-0.5b-cpu", "version": 3,
          "variantInfo": {"variantMetadata": {"modelType": "ONNX", "device": "cpu"}}
        }
      }
    ]
  })";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) { return MakeOkResponse(response); });

  const auto models = client.FetchAllVersionsByAlias("qwen2.5-0.5b");

  ASSERT_EQ(models.size(), 3u);
  EXPECT_EQ(models[0].version, 3);
  EXPECT_EQ(models[1].version, 2);
  EXPECT_EQ(models[2].version, 1);
  EXPECT_TRUE(std::all_of(models.begin(), models.end(), [](const ModelInfo& info) {
    return info.alias == "qwen2.5-0.5b";
  }));
}

TEST(AzureCatalogClientTest, FetchAllVersionsSortsDeduplicatesAndLimitsPerVariant) {
  AllDevicesEpDetector ep;
  StderrLogger logger;
  int calls = 0;
  const auto make_response = [](const std::vector<std::pair<std::string, int>>& entries) {
    auto response = nlohmann::json::parse(MakeSummaryResponse(entries));
    for (auto& summary : response["summaries"]) {
      summary["alias"] = "phi-4-mini";
    }
    return MakeOkResponse(response.dump());
  };
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              ++calls;
                              if (calls == 1) {
                                return make_response(
                                    {{"phi-4-mini", 1}, {"phi-4-mini", 3}, {"phi-4-mini-vision", 2}});
                              }
                              if (calls == 2) {
                                return make_response(
                                    {{"phi-4-mini", 3}, {"phi-4-mini", 2}, {"phi-4-mini-vision", 1}});
                              }
                              return make_response({{"phi-4-mini", 2}, {"phi-4-mini-vision", 2}});
                            });

  const auto models = client.FetchAllVersionsByAlias("phi-4-mini", "", 2);

  ASSERT_EQ(calls, 3);
  ASSERT_EQ(models.size(), 4u);
  EXPECT_EQ(models[0].model_id, "phi-4-mini:3");
  EXPECT_EQ(models[1].model_id, "phi-4-mini:2");
  EXPECT_EQ(models[2].model_id, "phi-4-mini-vision:2");
  EXPECT_EQ(models[3].model_id, "phi-4-mini-vision:1");
}

TEST(AzureCatalogClientTest, FetchAllVersionsLimitsAfterRemovingIncompatibleVersions) {
  AllDevicesEpDetector ep;
  StderrLogger logger;
  auto response = nlohmann::json::parse(
      MakeSummaryResponse({{"phi-4-mini", 3}, {"phi-4-mini", 2}}));
  for (auto& summary : response["summaries"]) {
    summary["alias"] = "phi-4-mini";
  }
  response["summaries"][0]["minFLVersion"] = "999.0.0";
  response["summaries"][1]["minFLVersion"] = "0.0.0";
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [&](const std::string&, const std::string&) {
                              return MakeOkResponse(response.dump());
                            });

  const auto models = client.FetchAllVersionsByAlias("phi-4-mini", "", 1);

  ASSERT_EQ(models.size(), 1u);
  EXPECT_EQ(models[0].model_id, "phi-4-mini:2");
}

TEST(AzureCatalogClientTest, AcceptsEmptyRecognizedResponseArrays) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto* response_body : {R"({"value":[]})", R"({"summaries":[]})"}) {
    AzureCatalogClient client("https://test.com", "", ep, logger,
                              [response_body](const std::string&, const std::string&) {
                                return MakeOkResponse(response_body);
                              });
    EXPECT_TRUE(client.FetchAllModels().empty());
  }
}

TEST(AzureCatalogClientTest, SkipsMalformedRecordWithoutDiscardingValidRecords) {
  CpuOnlyEpDetector ep;
  for (const auto* field : {"value", "summaries"}) {
    SCOPED_TRACE(field);
    CatalogRecordingLogger logger;
    auto records = nlohmann::json::parse(MakeSummaryResponse(
        {{"valid-before", 1}, {"malformed", 1}, {"also-malformed", 1}, {"valid-after", 1}}))["summaries"];
    records[1]["inferenceTasks"] = {"chat-completion", 42};
    records[2]["deploymentOptions"] = {false};
    const nlohmann::json response = {{field, records}};
    auto parsed = response.get<AzureCatalogResponse>();
    EXPECT_EQ(parsed.skipped_record_count, 2u);
    from_json(nlohmann::json{{field, nlohmann::json::array()}}, parsed);
    EXPECT_EQ(parsed.skipped_record_count, 0u);
    EXPECT_TRUE(parsed.models.empty());
    AzureCatalogClient client("https://test.com", "", ep, logger,
                              [&](const std::string&, const std::string&) {
                                return MakeOkResponse(response.dump());
                              });

    const auto models = client.FetchAllModels();

    ASSERT_EQ(models.size(), 2u);
    EXPECT_EQ(models[0].name, "valid-before");
    EXPECT_EQ(models[1].name, "valid-after");
    ASSERT_EQ(logger.entries.size(), 1u);
    EXPECT_EQ(logger.entries[0].first, LogLevel::Warning);
    EXPECT_EQ(logger.entries[0].second,
              "catalog response skipped 2 of 4 records due to malformed metadata");
  }
}

TEST(AzureCatalogClientTest, RejectsAllMalformedPageEvenAfterValidPage) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto* field : {"value", "summaries"}) {
    for (const bool valid_first_page : {false, true}) {
      SCOPED_TRACE(field);
      SCOPED_TRACE(valid_first_page);
      auto records = nlohmann::json::parse(MakeSummaryResponse({{"malformed", 1}}))["summaries"];
      records[0]["inferenceTasks"] = {42};
      const nlohmann::json response = {{field, records}};
      int calls = 0;
      AzureCatalogClient client("https://test.com", "", ep, logger,
                                [&](const std::string&, const std::string&) {
                                  ++calls;
                                  if (valid_first_page && calls == 1) {
                                    return MakeOkResponse(MakeSummaryResponse({{"valid", 1}}, "next"));
                                  }
                                  return MakeOkResponse(response.dump());
                                });

      try {
        client.FetchAllModelInfos();
        FAIL() << "Expected all-malformed page to fail the endpoint";
      } catch (const fl::Exception& exception) {
        EXPECT_EQ(exception.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
        EXPECT_NE(std::string(exception.what()).find("skipped 1 of 1 records"), std::string::npos);
        EXPECT_NE(std::string(exception.what()).find("no valid records on non-empty page"),
                  std::string::npos);
      }
      EXPECT_EQ(calls, valid_first_page ? 2 : 1);
    }
  }
}

TEST(AzureCatalogClientTest, RejectsMalformedSuccessfulResponseShapes) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  for (const auto* response_body : {R"({})", R"([])", R"({"error":{"code":"bad"}})",
                                    R"({"summaries":"not an array"})"}) {
    AzureCatalogClient client("https://test.com", "", ep, logger,
                              [response_body](const std::string&, const std::string&) {
                                return MakeOkResponse(response_body);
                              });
    try {
      client.FetchAllModels();
      FAIL() << "Expected malformed catalog response to throw";
    } catch (const fl::Exception& exception) {
      EXPECT_EQ(exception.code(), FOUNDRY_LOCAL_ERROR_INTERNAL);
    }
  }
}

TEST(AzureCatalogClientTest, RaisesNetworkErrorForFailedRequest) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  AzureCatalogClient client("https://test.com", "", ep, logger,
                            [](const std::string&, const std::string&) {
                              http::HttpResponse response;
                              response.status = 503;
                              return response;
                            });

  try {
    client.FetchAllModels();
    FAIL() << "Expected catalog request to throw";
  } catch (const fl::Exception& exception) {
    EXPECT_EQ(exception.code(), FOUNDRY_LOCAL_ERROR_NETWORK);
  }
}

TEST(AzureCatalogClientTest, FetchAllVersionsHonorsDeploymentOptionAndKeepsLegacyRecords) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json request;
  auto response = nlohmann::json::parse(
      MakeSummaryResponse({{"matching", 3}, {"different", 2}, {"legacy", 1}}));
  for (auto& summary : response["summaries"]) {
    summary["alias"] = "phi";
  }
  response["summaries"][0]["deploymentOptions"] = {"Private Ring"};
  response["summaries"][1]["deploymentOptions"] = {"Other Ring"};

  AzureCatalogClient client("https://test.com", "deploymentOptions=Private Ring", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              request = nlohmann::json::parse(body);
                              return MakeOkResponse(response.dump());
                            });

  const auto models = client.FetchAllVersionsByAlias("phi");

  ASSERT_EQ(models.size(), 2u);
  EXPECT_TRUE(std::any_of(models.begin(), models.end(), [](const ModelInfo& model) {
    return model.name == "matching";
  }));
  EXPECT_TRUE(std::any_of(models.begin(), models.end(), [](const ModelInfo& model) {
    return model.name == "legacy";
  }));
  EXPECT_TRUE(std::none_of(request["filters"].begin(), request["filters"].end(),
                           [](const nlohmann::json& filter) {
                             return filter["field"] ==
                                    "annotations/systemCatalogData/deploymentOptions";
                           }));
}

TEST(AzureCatalogClientTest, FetchAllVersionsHonorsLegacyFilterAndKeepsRecordsWithoutMetadata) {
  CpuOnlyEpDetector ep;
  StderrLogger logger;
  nlohmann::json request;
  auto response = nlohmann::json::parse(
      MakeSummaryResponse({{"matching", 3}, {"different", 2}, {"legacy", 1}}));
  for (auto& summary : response["summaries"]) {
    summary["alias"] = "phi";
  }
  response["summaries"][0]["foundryLocal"] = "Private Ring";
  response["summaries"][1]["foundryLocal"] = "Other Ring";
  response["summaries"][2].erase("foundryLocal");

  AzureCatalogClient client("https://test.com", "foundryLocal=Private Ring", ep, logger,
                            [&](const std::string&, const std::string& body) {
                              request = nlohmann::json::parse(body);
                              return MakeOkResponse(response.dump());
                            });

  const auto models = client.FetchAllVersionsByAlias("phi");

  ASSERT_EQ(models.size(), 2u);
  EXPECT_TRUE(std::any_of(models.begin(), models.end(), [](const ModelInfo& model) {
    return model.name == "matching";
  }));
  EXPECT_TRUE(std::any_of(models.begin(), models.end(), [](const ModelInfo& model) {
    return model.name == "legacy";
  }));
  EXPECT_TRUE(std::none_of(request["filters"].begin(), request["filters"].end(),
                           [](const nlohmann::json& filter) {
                             return filter["field"] == "annotations/tags/foundryLocal";
                           }));
}