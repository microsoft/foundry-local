// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
// Tests for the HTTP status / error-type mapping the Chat Completions and Responses handlers share.

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE

#include "service/handler_utils.h"

#include "contracts/chat_completions_converter.h"
#include "exception.h"
#include "inferencing/generative/chat/search_options.h"

#include <gtest/gtest.h>

#include <limits>
#include <string>

using namespace fl;

namespace {

/// Build the exception the inference path raises for the given error code, exactly as FL_THROW would.
fl::Exception MakeException(flErrorCode code, const std::string& message) {
  return fl::Exception(fl::CodeLocation{__FILE__, __LINE__, __func__}, message, code);
}

}  // namespace

TEST(HandlerErrorMappingTest, InvalidArgumentIsAClientError) {
  // Everything the transcript rejects about a caller's conversation uses INVALID_ARGUMENT: unknown, duplicate, and
  // already-answered tool call IDs, and supplied tool arguments that are not a JSON object.
  const auto status = StatusForException(
      MakeException(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
                    "tool result references unknown tool call id 'call_missing'"));

  EXPECT_EQ(status.code, Status::CODE_400.code);
  EXPECT_STREQ(ErrorTypeForStatus(status), "invalid_request_error");
}

TEST(HandlerErrorMappingTest, DuplicateCallIdIsAClientError) {
  const auto status = StatusForException(
      MakeException(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
                    "tool call id 'call_1' is already used by another tool call"));

  EXPECT_EQ(status.code, Status::CODE_400.code);
}

TEST(HandlerErrorMappingTest, MalformedSuppliedArgumentsAreAClientError) {
  const auto status = StatusForException(
      MakeException(FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT,
                    "tool call 'get_weather' has arguments that are not a JSON object: [1,2]"));

  EXPECT_EQ(status.code, Status::CODE_400.code);
}

TEST(HandlerErrorMappingTest, InternalFailuresRemainServerErrors) {
  const auto status = StatusForException(MakeException(FOUNDRY_LOCAL_ERROR_INTERNAL, "token generation failed"));

  EXPECT_EQ(status.code, Status::CODE_500.code);
  EXPECT_STREQ(ErrorTypeForStatus(status), "server_error");
}

TEST(HandlerErrorMappingTest, InvalidCatalogDefaultMapsToServerError) {
  ChatCompletionRequest req;
  KeyValuePairs settings;
  settings.Add("top_p", "-0.1");

  try {
    chat_completions::ApplyCatalogDefaults(req, settings);
    FAIL() << "Expected an invalid catalog default to fail";
  } catch (const fl::Exception& ex) {
    const auto status = StatusForException(ex);
    EXPECT_EQ(status.code, Status::CODE_500.code);
    EXPECT_STREQ(ErrorTypeForStatus(status), "server_error");
  }
}

TEST(HandlerErrorMappingTest, InvalidClientSettingStillMapsToClientError) {
  ChatCompletionRequest req;
  req.top_p = -0.1f;
  KeyValuePairs settings;
  settings.Add("top_p", "0.9");

  chat_completions::ApplyCatalogDefaults(req, settings);
  Request session_request;
  chat_completions::MapRequestParameters(req, session_request);

  try {
    ResolveSamplingPlan(SearchOptions::FromParameters(session_request.options));
    FAIL() << "Expected the client setting to fail";
  } catch (const fl::Exception& ex) {
    const auto status = StatusForException(ex);
    EXPECT_EQ(status.code, Status::CODE_400.code);
    EXPECT_STREQ(ErrorTypeForStatus(status), "invalid_request_error");
  }
}

TEST(HandlerErrorMappingTest, OtherErrorCodesRemainServerErrors) {
  // Only invalid-argument is reclassified; existing handling for every other code is preserved.
  for (auto code : {FOUNDRY_LOCAL_ERROR_INVALID_USAGE, FOUNDRY_LOCAL_ERROR_NOT_IMPLEMENTED,
                    FOUNDRY_LOCAL_ERROR_NETWORK}) {
    EXPECT_EQ(StatusForException(MakeException(code, "failure")).code, Status::CODE_500.code)
        << "error code: " << static_cast<int>(code);
  }
}

TEST(HandlerErrorMappingTest, ContextRejectionSerializesItsAuthoritativeBudget) {
  try {
    ValidateGeneratorRequestBudget(20, 16, 32);
    FAIL() << "Expected context rejection";
  } catch (const Exception& ex) {
    const auto error = ExceptionErrorJson(StatusForException(ex), ex);
    EXPECT_EQ(error.at("type"), "invalid_request_error");
    EXPECT_EQ(error.at("code"), "context_length_exceeded");
    const auto& details = error.at("details");
    EXPECT_EQ(details.at("stage"), "request_budget");
    EXPECT_FALSE(details.at("retryable").get<bool>());
    EXPECT_EQ(details.at("budget").at("required_tokens"), 36);
    EXPECT_EQ(details.at("budget").at("deficit_tokens"), 4);
    EXPECT_FALSE(details.contains("usage"));
  }
}

TEST(HandlerErrorMappingTest, FailedRepairRetainsKnownAttemptCountersAndHonorsUsageOptOut) {
  const InferenceFailureUsage first{10, 3, 2, 5, true};
  const InferenceFailureUsage second{20, 4, 1, std::nullopt, false};
  const InferenceFailureException ex(
      FL_WHERE, "Repair rejected",
      {.cause = InferenceFailureCause::kToolRecoveryFailed,
       .usage = first.Add(second),
       .attempts = {first, second},
       .original_error = "Required property missing",
       .recovery_cause = InferenceFailureCause::kInvalidToolCall,
       .recovery_attempted = true});
  const auto error = ExceptionErrorJson(StatusForException(ex), ex);
  EXPECT_EQ(error.at("type"), "server_error");
  EXPECT_EQ(error.at("code"), "tool_call_recovery_failed");
  const auto& details = error.at("details");
  EXPECT_EQ(details.at("original_error"), "Required property missing");
  EXPECT_EQ(details.at("recovery_cause"), "invalid_tool_call");
  const auto& usage = details.at("usage");
  EXPECT_EQ(usage.at("accounting"), "consumed");
  EXPECT_FALSE(usage.at("complete").get<bool>());
  EXPECT_EQ(usage.at("prompt_tokens"), 30);
  EXPECT_EQ(usage.at("completion_tokens"), 7);
  EXPECT_EQ(usage.at("reasoning_tokens"), 3);
  EXPECT_FALSE(usage.contains("cached_prompt_tokens"));
  EXPECT_EQ(usage.at("attempts").at(0).at("cached_prompt_tokens"), 5);
  EXPECT_FALSE(usage.at("attempts").at(1).contains("cached_prompt_tokens"));
  EXPECT_FALSE(ExceptionErrorJson(StatusForException(ex), ex, "", false).at("details").contains("usage"));

  nlohmann::json response = {{"error", {{"code", "server_error"}, {"message", "Repair rejected"}}},
                             {"output", nlohmann::json::array()}};
  AddResponsesFailureDetails(response, ex);
  EXPECT_TRUE(response.at("usage").is_null());
  EXPECT_TRUE(response.at("output").empty());
  EXPECT_EQ(response.at("error").at("type"), "server_error");
}

TEST(HandlerErrorMappingTest, FailedResponsesExposeCompleteConsumedUsageWithoutPublishingOutput) {
  const InferenceFailureUsage first{10, 3, 2, 5, true};
  const InferenceFailureUsage second{20, 4, 1, 6, true};
  const InferenceFailureException ex(
      FL_WHERE, "Repair rejected",
      {.cause = InferenceFailureCause::kToolRecoveryFailed,
       .usage = first.Add(second),
       .attempts = {first, second},
       .recovery_attempted = true});
  nlohmann::json response = {{"error", {{"code", "server_error"}, {"message", "Repair rejected"}}},
                             {"output", nlohmann::json::array()}};
  AddResponsesFailureDetails(response, ex);
  const auto& usage = response.at("usage");
  EXPECT_EQ(usage.at("input_tokens"), 30);
  EXPECT_EQ(usage.at("output_tokens"), 7);
  EXPECT_EQ(usage.at("total_tokens"), 37);
  EXPECT_EQ(usage.at("input_tokens_details").at("cached_tokens"), 11);
  EXPECT_EQ(usage.at("output_tokens_details").at("reasoning_tokens"), 3);
  EXPECT_TRUE(response.at("output").empty());
}

TEST(HandlerErrorMappingTest, ServiceFailuresWithoutAccountingDoNotPublishDefaultUsage) {
  for (const bool sdk_error : {false, true}) {
    const std::runtime_error plain("Backend failure");
    const auto sdk = MakeException(FOUNDRY_LOCAL_ERROR_INTERNAL, "Backend failure");
    const std::exception& error = sdk_error ? static_cast<const std::exception&>(sdk) : plain;
    nlohmann::json response = {{"error", {{"code", "server_error"}, {"message", "Backend failure"}}},
                               {"usage", {{"input_tokens", 0}, {"output_tokens", 0}}}};
    const auto original_error = response.at("error");
    AddResponsesFailureDetails(response, error);
    EXPECT_TRUE(response.at("usage").is_null());
    EXPECT_EQ(response.at("error"), original_error);
  }
}

TEST(HandlerErrorMappingTest, InvalidAttemptCountersRemainUnknownWithoutOverflow) {
  const InferenceFailureUsage first{(std::numeric_limits<int64_t>::max)(), 1, -1, 0, true};
  const InferenceFailureUsage second{1, 1, 0, 0, true};
  const InferenceFailureException ex(
      FL_WHERE, "Repair rejected",
      {.cause = InferenceFailureCause::kToolRecoveryFailed,
       .usage = first.Add(second),
       .attempts = {first, second},
       .recovery_attempted = true});
  const auto error = ExceptionErrorJson(StatusForException(ex), ex);
  const auto& usage = error.at("details").at("usage");
  EXPECT_FALSE(usage.at("complete").get<bool>());
  EXPECT_FALSE(usage.contains("prompt_tokens"));
  EXPECT_FALSE(usage.contains("reasoning_tokens"));
  EXPECT_EQ(usage.at("completion_tokens"), 2);
  EXPECT_FALSE(usage.at("attempts").at(0).contains("reasoning_tokens"));

  nlohmann::json response = {{"error", {{"message", "Repair rejected"}}}};
  AddResponsesFailureDetails(response, ex);
  EXPECT_TRUE(response.at("usage").is_null());
}

TEST(HandlerErrorMappingTest, FailureDiagnosticsStayUtf8SafeAtTheExistingByteLimit) {
  const std::string original(InferenceFailureDetails::kMaxDiagnosticBytes - 1, 'x');
  const InferenceFailureException ex(
      FL_WHERE, "Repair rejected",
      {.cause = InferenceFailureCause::kToolRecoveryFailed, .original_error = original + "\xE2\x82\xAC"});
  const auto error = ExceptionErrorJson(StatusForException(ex), ex);
  EXPECT_EQ(error.at("details").at("original_error"), original);
  EXPECT_NO_THROW(error.dump());
}

#endif  // FOUNDRY_LOCAL_HAS_WEB_SERVICE
