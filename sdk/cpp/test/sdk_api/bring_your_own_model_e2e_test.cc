// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
// End-to-end coverage for registering existing local model assets and then running inference.

#include <foundry_local/foundry_local_cpp.h>
#include <gtest/gtest.h>
#include <nlohmann/json.hpp>
#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
#include <httplib.h>
#include <sstream>
#endif

#include "internal_api/test_model_cache.h"
#include "utils/temp_path.h"

#include <filesystem>
#include <fstream>
#include <memory>
#include <optional>
#include <string>
#include <system_error>

namespace {

constexpr const char* kByomSourceModelEnvironmentVariable = "FOUNDRY_LOCAL_BYOM_TEST_MODEL_PATH";
constexpr const char* kByomChatModelAlias = "qwen2.5-coder-0.5b-instruct-generic-cpu-3";

std::optional<fs::path> FindGenAiModelDirectory(const fs::path& model_path) {
  if (fs::exists(model_path / "genai_config.json")) {
    return fs::canonical(model_path);
  }

  if (!fs::is_directory(model_path)) {
    return std::nullopt;
  }

  for (const auto& entry : fs::directory_iterator(model_path)) {
    if (entry.is_directory() && fs::exists(entry.path() / "genai_config.json")) {
      return fs::canonical(entry.path());
    }
  }

  // Shared test data uses <root>/Microsoft/<alias>/<variant>. Also accept <root>/<alias> as the override so the
  // documented path remains useful even when that directory is an empty catalog placeholder.
  const auto publisher_model_path = model_path.parent_path() / "Microsoft" / model_path.filename();
  if (publisher_model_path != model_path && fs::is_directory(publisher_model_path)) {
    return FindGenAiModelDirectory(publisher_model_path);
  }

  return std::nullopt;
}

std::optional<fs::path> GetByomSourceModelPath() {
  const auto override_path = fl::test::SafeGetEnv(kByomSourceModelEnvironmentVariable);
  if (!override_path.empty()) {
    return FindGenAiModelDirectory(override_path);
  }

  try {
    return fl::test::GetTestModelPath(kByomChatModelAlias);
  } catch (const std::exception&) {
    return std::nullopt;
  }
}

void StageModelAssets(const fs::path& source, const fs::path& destination) {
  for (const auto& entry : fs::recursive_directory_iterator(source)) {
    const auto relative_path = fs::relative(entry.path(), source);
    if (relative_path.filename() == "inference_model.json") {
      continue;
    }

    const auto destination_path = destination / relative_path;
    if (entry.is_directory()) {
      fs::create_directories(destination_path);
      continue;
    }
    if (!entry.is_regular_file()) {
      continue;
    }

    fs::create_directories(destination_path.parent_path());
    std::error_code hard_link_error;
    fs::create_hard_link(entry.path(), destination_path, hard_link_error);
    if (hard_link_error) {
      fs::copy_file(entry.path(), destination_path, fs::copy_options::overwrite_existing);
    }
  }
}

std::string CollectResponseText(const foundry_local::Response& response) {
  std::string text;
  for (const auto& item : response.GetItems()) {
    if (item.GetType() == FOUNDRY_LOCAL_ITEM_TEXT) {
      text += item.GetText().text;
    } else if (item.GetType() == FOUNDRY_LOCAL_ITEM_MESSAGE) {
      for (const auto& part : item.GetMessage().parts) {
        if (part.GetType() == FOUNDRY_LOCAL_ITEM_TEXT) {
          text += part.GetText().text;
        }
      }
    }
  }

  return text;
}

class LocalRegistrationGuard {
 public:
  LocalRegistrationGuard(foundry_local::ICatalog& catalog,
                         std::unique_ptr<foundry_local::IModel> model,
                         std::string model_id)
      : catalog_(catalog), model_(std::move(model)), model_id_(std::move(model_id)) {}

  ~LocalRegistrationGuard() {
    try {
      if (model_ && model_->IsLoaded()) {
        model_->Unload();
      }
    } catch (const std::exception& ex) {
      ADD_FAILURE() << "Failed to unload local registration " << model_id_ << ": " << ex.what();
    } catch (...) {
      ADD_FAILURE() << "Failed to unload local registration " << model_id_ << ": unknown error";
    }

    model_.reset();
    try {
      catalog_.UnregisterModel(model_id_);
    } catch (const std::exception& ex) {
      ADD_FAILURE() << "Failed to unregister local model " << model_id_ << ": " << ex.what();
    } catch (...) {
      ADD_FAILURE() << "Failed to unregister local model " << model_id_ << ": unknown error";
    }
  }

  foundry_local::IModel& model() { return *model_; }

 private:
  foundry_local::ICatalog& catalog_;
  std::unique_ptr<foundry_local::IModel> model_;
  std::string model_id_;
};

}  // namespace

TEST(ByomE2eTest, CodingModelUsesTextChatSession) {
  using namespace foundry_local;

  auto root = fl::test::TempPath::CreateTempDir("fl_coding_e2e_");
  Configuration config("foundry_local_coding_test");
  config.SetAppDataDir((root.path() / "appdata").string())
      .SetModelCacheDir((root.path() / "cache").string());
  Manager manager(std::move(config));
  auto& catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);
  ModelInfo metadata;
  metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "coding");
  LocalRegistrationGuard registered(
      catalog, catalog.RegisterModel(fl::test::GetTestDataPath("tiny-paged-attention").string(), "coding:1", metadata),
      "coding:1");
  auto& model = registered.model();
  EXPECT_EQ(model.GetInfo().Task(), "coding");
  model.Load();

  ChatSession session(model);
  session.AddToolDefinition(ToolDefinition::Custom("edit", "Edit a file."));
  EXPECT_TRUE(session.RemoveToolDefinition("edit"));
  EXPECT_THROW(AudioSession{model}, std::invalid_argument);
  EXPECT_THROW(EmbeddingsSession{model}, std::invalid_argument);

  Request request{UserMessage("Write a function.")};
  RequestOptions options;
  options.search.max_output_tokens = 4;
  options.search.temperature = 0.0f;
  request.SetOptions(options);
  const auto preflight = session.PreflightRequest(request);
  EXPECT_TRUE(preflight.fits);
  EXPECT_GT(preflight.prompt_tokens, 0u);

  const auto response = session.ProcessRequest(request);
  EXPECT_FALSE(CollectResponseText(response).empty());
  EXPECT_EQ(session.TurnCount(), 1u);
}

TEST(ByomE2eTest, CodingOpenAIJsonRejectsImageAndAudioContent) {
  using namespace foundry_local;
  using json = nlohmann::json;

  auto root = fl::test::TempPath::CreateTempDir("fl_coding_json_e2e_");
  Configuration config("foundry_local_coding_json_test");
  config.SetAppDataDir((root.path() / "appdata").string())
      .SetModelCacheDir((root.path() / "cache").string());
  Manager manager(std::move(config));
  auto& catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);
  ModelInfo metadata;
  metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "coding");
  metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_INPUT_MODALITIES_STR, "text,image,audio");
  LocalRegistrationGuard registered(
      catalog, catalog.RegisterModel(fl::test::GetTestDataPath("tiny-paged-attention").string(), "coding:1", metadata),
      "coding:1");
  auto& model = registered.model();
  model.Load();
  ChatSession session(model);

  const json media_parts = {
      {{"type", "image_url"}, {"image_url", {{"url", "data:image/png;base64,AA=="}}}},
      {{"type", "input_audio"}, {"input_audio", {{"data", "AA=="}, {"format", "wav"}}}},
  };
  for (const auto& media : media_parts) {
    SCOPED_TRACE(media.dump());
    const json body = {
        {"model", "coding:1"},
        {"messages", {{{"role", "user"}, {"content", {{{"type", "text"}, {"text", "Write a function."}}, media}}}}},
        {"max_tokens", 4},
    };
    Request request{Item::Text(body.dump(), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON)};
    const auto expected = std::string(media.at("type") == "image_url" ? "IMAGE" : "AUDIO") +
                          " input is not supported by model task 'coding'";
    for (const bool preflight : {true, false}) {
      SCOPED_TRACE(preflight);
      try {
        if (preflight) {
          (void)session.PreflightRequest(request);
        } else {
          (void)session.ProcessRequest(request);
        }

        FAIL() << "Expected media content to be rejected";
      } catch (const Error& error) {
        EXPECT_EQ(error.Code(), FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT);
        EXPECT_NE(std::string(error.what()).find(expected), std::string::npos);
      }
    }
  }

  EXPECT_EQ(session.TurnCount(), 0u);
  Request text_request{Item::Text(
      R"({"model":"coding:1","messages":[{"role":"user","content":[{"type":"text","text":"Write a function."}]}],)"
      R"("max_tokens":4})",
      FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON)};
  EXPECT_TRUE(session.PreflightRequest(text_request).fits);
  EXPECT_GT(session.ProcessRequest(text_request).GetUsage().completion_tokens, 0u);
}

TEST(ByomE2eTest, RegisterModelPreservesAssetsAndRunsChatInference) {
  using namespace foundry_local;

  const auto source_model_path = GetByomSourceModelPath();
  if (!source_model_path) {
    GTEST_SKIP() << "BYOM source model not found. Set " << kByomSourceModelEnvironmentVariable
                 << " or stage " << kByomChatModelAlias << " under FOUNDRY_TEST_DATA_DIR/Microsoft.";
  }

  auto temp_root = fl::test::TempPath::CreateTempDir("fl_byom_e2e_");
  const auto staged_model_path = temp_root.path() / "model";
  const auto app_data_path = temp_root.path() / "appdata";
  const auto model_cache_path = temp_root.path() / "cache" / "models";
  fs::create_directories(staged_model_path);
  StageModelAssets(*source_model_path, staged_model_path);

  ASSERT_TRUE(fs::exists(staged_model_path / "genai_config.json"));
  ASSERT_FALSE(fs::exists(staged_model_path / "inference_model.json"));

  const auto registration_alias = temp_root.path().filename().string();
  const auto registration_id = registration_alias + ":1";
  const auto sibling_id = registration_alias + ":2";
  const auto index_path = model_cache_path / "foundry.local.modelinfo.json";

  {
    Configuration config("foundry_local_byom_inference_test");
    config.SetAppDataDir(app_data_path.string()).SetModelCacheDir(model_cache_path.string());
    Manager manager(std::move(config));
    auto& local_catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);

    ModelInfo sibling_metadata;
    sibling_metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "chat-completion");
    LocalRegistrationGuard registered_sibling(
        local_catalog, local_catalog.RegisterModel(staged_model_path.string(), sibling_id, sibling_metadata),
        sibling_id);

    ModelInfo metadata;
    metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "chat-completion");
    LocalRegistrationGuard registered(
        local_catalog, local_catalog.RegisterModel(staged_model_path.string(), registration_id, metadata),
        registration_id);
    auto& model = registered.model();

    EXPECT_EQ(model.GetInfo().Id(), registration_id);
    EXPECT_EQ(model.GetInfo().Alias(), registration_alias);
    EXPECT_EQ(model.GetInfo().Version(), 1);
    EXPECT_EQ(model.GetInfo().Task(), "chat-completion");
    EXPECT_TRUE(model.IsCached());
    EXPECT_FALSE(model.IsLoaded());
    EXPECT_TRUE(fs::is_regular_file(staged_model_path / "genai_config.json"));
    EXPECT_FALSE(fs::exists(staged_model_path / "inference_model.json"));

    model.Load();
    ASSERT_TRUE(model.IsLoaded());
    EXPECT_THROW(local_catalog.UnregisterModel(registration_alias), Error);

    ChatSession session(model);
    Request request{
        SystemMessage("You are a concise math assistant."),
        UserMessage("What is 2+2? Answer with only the number."),
    };
    RequestOptions options;
    options.search.temperature = 0.0f;
    options.search.max_output_tokens = 16;
    request.SetOptions(options);

    Response response = session.ProcessRequest(request);

    EXPECT_EQ(response.GetFinishReason(), FOUNDRY_LOCAL_FINISH_STOP);
    const auto response_text = CollectResponseText(response);
    EXPECT_FALSE(response_text.empty());
    EXPECT_NE(response_text.find('4'), std::string::npos) << "Unexpected response: " << response_text;
  }

  nlohmann::json index;
  std::ifstream(index_path) >> index;
  ASSERT_TRUE(index.contains("models"));
  ASSERT_TRUE(index["models"].is_array());
  EXPECT_TRUE(index["models"].empty());
}

TEST(ByomE2eTest, FlorenceRunsIndependentVisionTasksAndPreservesLocationTokens) {
  using namespace foundry_local;

  const auto model_path = fl::test::SafeGetEnv("FOUNDRY_LOCAL_FLORENCE_TEST_MODEL_PATH");
  const auto image_path = fl::test::SafeGetEnv("FOUNDRY_LOCAL_FLORENCE_TEST_IMAGE_PATH");
  if (model_path.empty() || image_path.empty()) {
    GTEST_SKIP() << "Set FOUNDRY_LOCAL_FLORENCE_TEST_MODEL_PATH to a Florence-2 export and "
                    "FOUNDRY_LOCAL_FLORENCE_TEST_IMAGE_PATH to a JPEG containing recognizable objects.";
  }

  auto root = fl::test::TempPath::CreateTempDir("fl_florence_e2e_");
  Configuration config("foundry_local_florence_test");
  config.SetAppDataDir((root.path() / "appdata").string()).SetModelCacheDir((root.path() / "models").string());
#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
  config.AddWebServiceEndpoint("http://127.0.0.1:0");
#endif
  Manager manager(std::move(config));
  const auto ep = fl::test::SafeGetEnv("FOUNDRY_LOCAL_FLORENCE_TEST_EP");
  if (!ep.empty()) {
    manager.DownloadAndRegisterEps({ep});
  }
  auto& catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);
  ModelInfo metadata;
  metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "vision-language-chat");
  const auto model_dir = fs::canonical(model_path).string();
  LocalRegistrationGuard registered(catalog, catalog.RegisterModel(model_dir, "florence-test:1", metadata),
                                    "florence-test:1");
  registered.model().Load();

  std::ifstream image(image_path, std::ios::binary);
  const std::vector<uint8_t> image_bytes{std::istreambuf_iterator<char>(image), std::istreambuf_iterator<char>()};
  ASSERT_FALSE(image_bytes.empty());

  const auto make_request = [&](const char* task, std::optional<int> limit = std::nullopt) {
    std::vector<Item> parts;
    parts.push_back(Item::Text(task));
    parts.push_back(Item::ImageFromData("jpeg", image_bytes.data(), image_bytes.size()));
    Request request{MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts))};
    RequestOptions options;
    options.search.max_output_tokens = limit;
    request.SetOptions(options);
    return request;
  };

  ChatSession session(registered.model());
  const auto caption = session.ProcessRequest(make_request("<CAPTION>"));
  EXPECT_FALSE(CollectResponseText(caption).empty());
  EXPECT_EQ(caption.GetFinishReason(), FOUNDRY_LOCAL_FINISH_STOP);
  EXPECT_GT(caption.GetUsage().prompt_tokens, 2);

  // Compare a short prefix to avoid near-tied coordinate tokens late in FP16 detection.
  constexpr int detection_limit = 32;
  auto detection_request = make_request("<OD>", detection_limit);
  const auto preflight = session.CaptureRequestPreflight(detection_request).Execute();
  EXPECT_TRUE(preflight.fits);
  EXPECT_EQ(preflight.output_reserve_tokens, detection_limit);
  const auto detection = session.ProcessRequest(detection_request);
  const auto detected = CollectResponseText(detection);
  EXPECT_NE(detected.find("<loc_"), std::string::npos) << detected;
  EXPECT_EQ(detected.find("</s>"), std::string::npos);
  EXPECT_EQ(preflight.prompt_tokens, detection.GetUsage().prompt_tokens);

  std::string streamed;
  session.SetStreamingCallback([&](Item item) {
    if (item.GetType() == FOUNDRY_LOCAL_ITEM_TEXT) {
      streamed += item.GetText().text;
    }
    return 0;
  });
  const auto streamed_detection = session.ProcessRequest(detection_request);
  session.SetStreamingCallback(nullptr);
  EXPECT_EQ(streamed, detected);
  EXPECT_EQ(streamed_detection.GetFinishReason(), detection.GetFinishReason());

  const auto limited = session.ProcessRequest(make_request("<CAPTION>", 1));
  EXPECT_EQ(limited.GetFinishReason(), FOUNDRY_LOCAL_FINISH_LENGTH);
  EXPECT_EQ(limited.GetUsage().completion_tokens, 1);
  EXPECT_THROW(session.ProcessRequest(Request{UserMessage("<CAPTION>")}), Error);

  for (const bool frequency : {true, false}) {
    auto request = make_request("<CAPTION>", 1);
    RequestOptions options;
    options.search.max_output_tokens = 1;
    (frequency ? options.search.frequency_penalty : options.search.presence_penalty) = 0.5f;
    request.SetOptions(options);
    EXPECT_THROW(session.CaptureRequestPreflight(request).Execute(), Error);
    EXPECT_THROW(session.ProcessRequest(request), Error);
  }

  const auto context_length = registered.model().GetInfo().ContextLength();
  ASSERT_TRUE(context_length.has_value());
  // Two seed tokens and the forced EOS slot are not available for completion text.
  const int capacity = static_cast<int>(*context_length) - 3;
  auto exact = make_request("<CAPTION>", capacity);
  const auto exact_budget = session.CaptureRequestPreflight(exact).Execute();
  EXPECT_TRUE(exact_budget.fits);
  EXPECT_EQ(exact_budget.required_tokens, exact_budget.context_limit_tokens);
  EXPECT_EQ(session.ProcessRequest(exact).GetFinishReason(), FOUNDRY_LOCAL_FINISH_STOP);

  auto overflow = make_request("<CAPTION>", capacity + 1);
  const auto overflow_budget = session.CaptureRequestPreflight(overflow).Execute();
  EXPECT_FALSE(overflow_budget.fits);
  EXPECT_EQ(overflow_budget.deficit_tokens, 1);
  EXPECT_THROW(session.ProcessRequest(overflow), Error);

  const std::string image_url = "data:image/png;base64,"
      "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";
  nlohmann::json body = {
      {"model", "florence-test:1"},
      {"messages", nlohmann::json::array({{{"role", "user"}, {"content", nlohmann::json::array({
          {{"type", "text"}, {"text", "<CAPTION>"}},
          {{"type", "image_url"}, {"image_url", {{"url", image_url}}}},
      })}}})},
      {"max_completion_tokens", 1},
  };
  const auto run_json = [&] {
    Request request;
    request.AddItem(Item::Text(body.dump(), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON));
    return session.ProcessRequest(request);
  };
  const auto json_response = nlohmann::json::parse(CollectResponseText(run_json()));
  EXPECT_EQ(json_response["choices"][0]["finish_reason"], "length");
  EXPECT_EQ(json_response["usage"]["completion_tokens"], 1);

  Request mixed_request{Item::Text(body.dump(), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON),
                        UserMessage("<OD>")};
  EXPECT_THROW(session.CaptureRequestPreflight(mixed_request).Execute(), Error);
  EXPECT_THROW(session.ProcessRequest(mixed_request), Error);

  auto& content = body["messages"][0]["content"];
  content[0]["text"] = std::string("<OPEN_VOCABULARY_DETECTION>dog") + '\0' + " and cat";
  try {
    run_json();
    ADD_FAILURE() << "Expected Florence to reject NUL in task text";
  } catch (const Error& error) {
    EXPECT_EQ(error.Code(), FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT);
  }
  content[0]["text"] = "<CAPTION>";

  body["messages"][0]["content"].push_back({{"type", "input_audio"}, {"input_audio", {{"data", "AA=="}}}});
  EXPECT_THROW(run_json(), Error);
  content.erase(content.size() - 1);
  content.erase(0);
  EXPECT_THROW(run_json(), Error);

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
  manager.StartWebService();
  const auto endpoints = manager.GetWebServiceEndpoints();
  ASSERT_FALSE(endpoints.empty());
  httplib::Client client(endpoints.front());
  client.set_read_timeout(120, 0);
  constexpr auto route = "/catalogs/local/v1/chat/completions";
  const std::string jpeg(image_bytes.begin(), image_bytes.end());
  content[0]["image_url"]["url"] = "data:image/jpeg;base64," + httplib::detail::base64_encode(jpeg);
  content.push_back({{"type", "text"}, {"text", "<OD>"}});
  body["max_completion_tokens"] = detection_limit;

  const auto complete = client.Post(route, body.dump(), "application/json");
  ASSERT_TRUE(complete);
  ASSERT_EQ(complete->status, 200) << complete->body;
  const auto expected = nlohmann::json::parse(complete->body);
  EXPECT_EQ(expected["choices"][0]["message"]["content"], detected);

  body["stream"] = true;
  body["stream_options"] = {{"include_usage", true}};
  const auto stream = client.Post(route, body.dump(), "application/json");
  ASSERT_TRUE(stream);
  ASSERT_EQ(stream->status, 200) << stream->body;
  std::istringstream events(stream->body);
  std::string streamed_text;
  nlohmann::json finish;
  nlohmann::json usage;
  bool done = false;
  for (std::string line; std::getline(events, line);) {
    if (!line.empty() && line.back() == '\r') line.pop_back();
    if (line.compare(0, 6, "data: ") != 0) continue;
    if (line == "data: [DONE]") {
      done = true;
      break;
    }

    const auto event = nlohmann::json::parse(line.substr(6));
    ASSERT_FALSE(event.contains("error")) << event;
    for (const auto& choice : event.at("choices")) {
      if (const auto text = choice.at("delta").find("content"); text != choice.at("delta").end() && text->is_string()) {
        streamed_text += text->get<std::string>();
      }
      if (!choice.at("finish_reason").is_null()) finish = choice.at("finish_reason");
    }
    if (event.contains("usage") && event["usage"].is_object()) usage = event["usage"];
  }
  EXPECT_TRUE(done);
  EXPECT_EQ(streamed_text, detected);
  EXPECT_EQ(finish, expected["choices"][0]["finish_reason"]);
  EXPECT_EQ(usage, expected["usage"]);

  constexpr auto responses_route = "/catalogs/local/v1/responses";
  nlohmann::json response_request = {
      {"model", body["model"]},
      {"input", nlohmann::json::array({{{"role", "user"}, {"content", nlohmann::json::array({
          {{"type", "input_text"}, {"text", "<CAPTION>"}},
          {{"type", "input_image"}, {"image_url", content[0]["image_url"]["url"]}},
      })}}})},
      {"max_output_tokens", 16},
      {"store", true},
  };
  const auto parent = client.Post(responses_route, response_request.dump(), "application/json");
  ASSERT_TRUE(parent);
  ASSERT_EQ(parent->status, 200) << parent->body;
  const auto parent_id = nlohmann::json::parse(parent->body).at("id").get<std::string>();
  response_request["previous_response_id"] = parent_id;
  const auto expect_rejected_continuation = [&] {
    const auto continuation = client.Post(responses_route, response_request.dump(), "application/json");
    ASSERT_TRUE(continuation);
    EXPECT_EQ(continuation->status, 400) << continuation->body;
    EXPECT_NE(continuation->body.find("Florence-2 does not support previous_response_id"), std::string::npos)
        << continuation->body;
  };
  expect_rejected_continuation();
  const auto removed = client.Delete(std::string(responses_route) + "/" + parent_id);
  ASSERT_TRUE(removed);
  ASSERT_EQ(removed->status, 200) << removed->body;
  expect_rejected_continuation();
  manager.StopWebService();
#endif
}

TEST(ByomE2eTest, RegistrationsPersistAcrossManagerRecreation) {
  using namespace foundry_local;

  const auto source_model_path = GetByomSourceModelPath();
  if (!source_model_path) {
    GTEST_SKIP() << "BYOM source model not found. Set " << kByomSourceModelEnvironmentVariable
                 << " or stage " << kByomChatModelAlias << " under FOUNDRY_TEST_DATA_DIR/Microsoft.";
  }

  auto temp_root = fl::test::TempPath::CreateTempDir("fl_byom_persistence_");
  const auto staged_model_path = temp_root.path() / "model";
  const auto app_data_path = temp_root.path() / "appdata";
  const auto model_cache_path = temp_root.path() / "cache" / "models";
  fs::create_directories(staged_model_path);
  StageModelAssets(*source_model_path, staged_model_path);

  const auto registration_alias = temp_root.path().filename().string();
  const auto first_id = registration_alias + ":1";
  const auto second_id = registration_alias + ":2";
  constexpr const char* kPersistenceMarker = "persistence_marker";

  const auto make_config = [&app_data_path, &model_cache_path]() {
    Configuration config("foundry_local_byom_persistence_test");
    config.SetAppDataDir(app_data_path.string())
        .SetModelCacheDir(model_cache_path.string())
        .SetExternalServiceUrl("http://127.0.0.1:1");
    return config;
  };

  {
    Manager manager(make_config());
    auto& local_catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);
    ModelInfo first_metadata;
    first_metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "chat-completion");
    first_metadata.SetStringProperty(kPersistenceMarker, "first");
    ModelInfo second_metadata;
    second_metadata.SetStringProperty(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, "chat-completion");
    second_metadata.SetStringProperty(kPersistenceMarker, "second");

    auto first = local_catalog.RegisterModel(staged_model_path.string(), first_id, first_metadata);
    auto second = local_catalog.RegisterModel(staged_model_path.string(), second_id, second_metadata);

    ASSERT_NE(first, nullptr);
    ASSERT_NE(second, nullptr);
    EXPECT_TRUE(first->IsCached());
    EXPECT_TRUE(second->IsCached());
  }

  const auto index_path = model_cache_path / "foundry.local.modelinfo.json";
  ASSERT_TRUE(fs::is_regular_file(index_path));
  nlohmann::json index;
  std::ifstream(index_path) >> index;
  ASSERT_TRUE(index.contains("models"));
  ASSERT_TRUE(index["models"].is_array());
  ASSERT_EQ(index["models"].size(), 2u);
  for (const auto& registration : index["models"]) {
    EXPECT_EQ(fs::path(registration.at("model_path").get<std::string>()), fs::absolute(staged_model_path));
  }

  {
    Manager manager(make_config());
    auto& local_catalog = manager.GetCatalog(FOUNDRY_LOCAL_CATALOG_LOCAL);
    auto first = local_catalog.GetModelVariant(first_id);
    auto second = local_catalog.GetModelVariant(second_id);

    ASSERT_NE(first, nullptr);
    ASSERT_NE(second, nullptr);
    const auto first_info = first->GetInfo();
    const auto second_info = second->GetInfo();
    EXPECT_EQ(first_info.Id(), first_id);
    EXPECT_EQ(second_info.Id(), second_id);
    const auto first_marker = first_info.GetStringProperty(kPersistenceMarker);
    const auto second_marker = second_info.GetStringProperty(kPersistenceMarker);
    ASSERT_TRUE(first_marker.has_value());
    ASSERT_TRUE(second_marker.has_value());
    EXPECT_EQ(*first_marker, "first");
    EXPECT_EQ(*second_marker, "second");
    EXPECT_TRUE(fs::equivalent(fs::path(std::string(first->GetPath())), staged_model_path));
    EXPECT_TRUE(fs::equivalent(fs::path(std::string(second->GetPath())), staged_model_path));

    first.reset();
    second.reset();
    local_catalog.UnregisterModel(first_id);
    local_catalog.UnregisterModel(second_id);
    EXPECT_EQ(local_catalog.GetModelVariant(first_id), nullptr);
    EXPECT_EQ(local_catalog.GetModelVariant(second_id), nullptr);
    EXPECT_TRUE(fs::is_regular_file(staged_model_path / "genai_config.json"));
  }

  std::ifstream cleaned_index_stream(index_path);
  ASSERT_TRUE(cleaned_index_stream);
  cleaned_index_stream >> index;
  ASSERT_TRUE(index.contains("models"));
  ASSERT_TRUE(index["models"].is_array());
  EXPECT_TRUE(index["models"].empty());
}
