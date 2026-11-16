// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
//
// Direct ChatSession integration tests for vision models.
//
// Unlike responses_vision_test.cc (which goes through the web service),
// these tests exercise ChatSession directly via the public C++ API with
// real image bytes loaded from testdata/Taittinger.jpg.

#include "model_fixture.h"

#include "malformed-image-test-data.h"
#include "utils/string_utils.h"

#include <future>

using fl::test::ToLower;

namespace {

fs::path GetImagePath() {
#ifdef FOUNDRY_LOCAL_TEST_DATA_DIR
  return fs::path(FOUNDRY_LOCAL_TEST_DATA_DIR) / "Taittinger.jpg";
#else
  return fs::current_path() / "testdata" / "Taittinger.jpg";
#endif
}

std::vector<uint8_t> LoadFile(const fs::path& path) {
  std::ifstream in(path, std::ios::binary);
  return {std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
}

}  // namespace

// ========================================================================
// Tests — use the shared VisionFixture from model_fixture.h
// ========================================================================

TEST_F(VisionFixture, ChatSessionWithImageProducesDescriptiveOutput) {
  using namespace foundry_local;

  auto image_path = GetImagePath();
  if (!fs::exists(image_path)) {
    GTEST_SKIP() << "testdata/Taittinger.jpg not found";
  }
  auto image_bytes = LoadFile(image_path);

  ChatSession session(vision_model());
  // Vision models expand image bytes into hundreds of visual tokens. The ORT
  // GenAI max_length is computed from text-approximate prompt + max_output_tokens,
  // so we set this high enough to cover the post-expansion token count.
  RequestOptions session_opts;
  session_opts.search.temperature = 0.0f;
  session_opts.search.max_output_tokens = 1024;
  session.SetOptions(session_opts);

  // Build a multi-part user message: text prompt + image bytes.
  std::vector<Item> parts;
  parts.push_back(Item::Text("Describe this image in one short sentence."));
  parts.push_back(Item::ImageFromData("jpeg", image_bytes.data(), image_bytes.size()));

  Request request{
      MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts)),
  };

  Response response = session.ProcessRequest(request);

  EXPECT_EQ(response.GetFinishReason(), FOUNDRY_LOCAL_FINISH_STOP)
      << "Response should have STOP finish reason";
  EXPECT_FALSE(response.GetItems().empty())
      << "Response should contain at least one output item";

  std::string output_text = CollectResponseText(response);
  std::string lower = ToLower(output_text);

  // The image shows bottles of Taittinger champagne.
  EXPECT_NE(lower.find("bottle"), std::string::npos)
      << "Expected vision model to mention bottles. Got: " << output_text;
  std::cout << "Vision output: " << output_text << "\n";

  auto usage = response.GetUsage();
  EXPECT_GT(usage.prompt_tokens, 0) << "Should report prompt token usage";
  EXPECT_GT(usage.completion_tokens, 0) << "Should report completion token usage";
}

TEST_F(VisionFixture, SessionBaseClassWithVisionModelWorks) {
  using namespace foundry_local;

  auto image_path = GetImagePath();
  if (!fs::exists(image_path)) {
    GTEST_SKIP() << "testdata/Taittinger.jpg not found";
  }
  auto image_bytes = LoadFile(image_path);

  // Verify that the base Session class also works with vision models (no task check in Session).
  Session session(vision_model());
  RequestOptions session_opts;
  session_opts.search.temperature = 0.0f;
  session_opts.search.max_output_tokens = 1024;
  session.SetOptions(session_opts);

  std::vector<Item> parts;
  parts.push_back(Item::Text("What is in this image? One word."));
  parts.push_back(Item::ImageFromData("jpeg", image_bytes.data(), image_bytes.size()));

  Request request{
      MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts)),
  };

  Response response = session.ProcessRequest(request);

  std::string output_text = CollectResponseText(response);
  EXPECT_FALSE(output_text.empty()) << "Session base class should produce output for vision model";
  std::cout << "Session-base vision output: " << output_text << "\n";
}

TEST_F(VisionFixture, MalformedImagesDoNotPreventSameSessionRecovery) {
  using namespace foundry_local;

  const auto image_bytes = LoadFile(GetImagePath());
  ASSERT_FALSE(image_bytes.empty()) << "testdata/Taittinger.jpg is required";

  for (const bool openai_json : {false, true}) {
    for (const bool streaming : {false, true}) {
      SCOPED_TRACE(::testing::Message() << "OPENAI_JSON=" << openai_json << " streaming=" << streaming);
      ChatSession session(vision_model());
      RequestOptions options;
      options.search.temperature = 0.0f;
      options.search.max_output_tokens = 32;
      session.SetOptions(options);

      std::string streamed_text;
      if (streaming) {
        session.SetStreamingCallback([&](Item item) {
          if (item.GetType() == FOUNDRY_LOCAL_ITEM_TEXT) {
            streamed_text += item.GetText().text;
          } else if (item.GetType() == FOUNDRY_LOCAL_ITEM_MESSAGE) {
            streamed_text += CollectMessageText(item.GetMessage());
          }
          return 0;
        });
      }

      for (const auto& image : fl::test::MalformedImages()) {
        SCOPED_TRACE(image.name);
        Request request;
        if (openai_json) {
          const json content = json::array(
              {{{"type", "text"}, {"text", "Describe this image."}},
               {{"type", "image_url"},
                {"image_url", {{"url", std::string("data:image/") + image.format + ";base64," + image.base64}}}}});
          const json body = {
              {"messages", json::array({{{"role", "user"}, {"content", content}}})}, {"max_tokens", 32}};
          request.AddItem(Item::Text(body.dump(), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON));
        } else {
          std::vector<Item> parts;
          parts.push_back(Item::Text("Describe this image."));
          parts.push_back(Item::ImageFromData(image.format, image.bytes.data(), image.bytes.size()));
          request.AddItem(MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts)));
        }

        for (int attempt = 0; attempt < 2; ++attempt) {
          SCOPED_TRACE(attempt);
          try {
            session.ProcessRequest(request);
            FAIL() << "Malformed image was accepted";
          } catch (const Error& error) {
            const auto message = ToLower(error.what());
            EXPECT_TRUE(message.find("image") != std::string::npos || message.find("jpeg") != std::string::npos ||
                        message.find("png") != std::string::npos)
                << error.what();
          }

          EXPECT_EQ(session.TurnCount(), 0u);
          EXPECT_TRUE(streamed_text.empty());
        }
      }

      std::vector<Item> parts;
      parts.push_back(Item::Text("What is in this image?"));
      parts.push_back(Item::ImageFromData("jpeg", image_bytes.data(), image_bytes.size()));
      Request valid{MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts))};
      const auto response = session.ProcessRequest(valid);
      EXPECT_FALSE((streaming ? streamed_text : CollectResponseText(response)).empty());
      EXPECT_EQ(session.TurnCount(), 1u);

      streamed_text.clear();
      Request followup{MessageItem(FOUNDRY_LOCAL_ROLE_USER, "Summarize your answer in a few words.")};
      const auto continued = session.ProcessRequest(followup);
      EXPECT_FALSE((streaming ? streamed_text : CollectResponseText(continued)).empty());
      EXPECT_EQ(session.TurnCount(), 2u);
    }
  }
}

TEST_F(VisionFixture, ConcurrentSessionsSharingModelComplete) {
  using namespace foundry_local;

  auto image_path = GetImagePath();
  if (!fs::exists(image_path)) {
    GTEST_SKIP() << "testdata/Taittinger.jpg not found";
  }
  auto image_bytes = LoadFile(image_path);

#ifdef _WIN32
  constexpr int kIterations = 3;
#else
  constexpr int kIterations = 1;
#endif

  for (int iteration = 0; iteration < kIterations; ++iteration) {
    std::promise<void> start_promise;
    auto start = start_promise.get_future().share();

    auto run_request = [&]() {
      ChatSession session(vision_model());
      RequestOptions options;
      options.search.temperature = 0.0f;
      options.search.max_output_tokens = 64;
      session.SetOptions(options);

      std::vector<Item> parts;
      parts.push_back(Item::Text("What is in this image? One word."));
      parts.push_back(Item::ImageFromData("jpeg", image_bytes.data(), image_bytes.size()));
      Request request{
          MessageItem(FOUNDRY_LOCAL_ROLE_USER, std::move(parts)),
      };

      start.wait();
      return CollectResponseText(session.ProcessRequest(request));
    };

    auto first = std::async(std::launch::async, run_request);
    auto second = std::async(std::launch::async, run_request);
    start_promise.set_value();

    EXPECT_FALSE(first.get().empty());
    EXPECT_FALSE(second.get().empty());
  }
}
