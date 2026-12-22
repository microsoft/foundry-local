// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
// Unit tests for SearchOptions and ApplySearchOptions.
// Uses a real OgaModel to create OgaGeneratorParams (the OGA API requires a model
// to construct params). Validates parameter mapping, token budget validation, and defaults.

#include "inferencing/generative/chat/search_options.h"
#include "inferencing/generative/chat/stop_strings.h"
#include "inferencing/generative/toolcalling/tool_call_context.h"
#include "inferencing/generative/toolcalling/tool_call_plan.h"
#include "exception.h"
#include "inferencing/generative/genai_config.h"
#include "inferencing/model_load_manager.h"
#include "ep_detection/ep_detector.h"
#include "logger.h"
#include "internal_api/test_helpers.h"
#include "internal_api/test_model_cache.h"

#include <ort_genai.h>
#include <gtest/gtest.h>

#include <limits>
#include <memory>
#include <string>
#include <utility>
#include <vector>

using namespace fl;

TEST(SearchOptionsParsingTest, CanonicalReasoningToolsUseWholeTurnGuidanceRatherThanScratchpadRegionGuidance) {
  ToolCallContext context;
  context.tools_json = R"([{"type":"function","function":{"name":"read","parameters":{"type":"object"}}}])";
  context.tool_plan = ToolCallPlan::Create(context.tools_json);
  context.tool_output = true;
  context.supports_reasoning = true;
  context.reasoning_start = "<think>";
  context.reasoning_end = "</think>";
  context.tool_call_start = "<tool_call>";
  context.tool_call_end = "</tool_call>";
  context.tool_call_start_token_id = 101;
  context.tool_call_end_token_id = 102;
  context.reasoning_start_token_id = 103;
  context.reasoning_end_token_id = 104;
  const auto whole_turn = ResolveTurnGuidanceOptions(context, /*prompt_opens_reasoning=*/true);
  ASSERT_TRUE(whole_turn.has_value());
  EXPECT_EQ(whole_turn->type, "lark_grammar");
  EXPECT_FALSE(whole_turn->user_specified);

  context.supports_reasoning = false;
  context.tool_body_grammar = context.tool_plan->Grammar();
  EXPECT_FALSE(ResolveTurnGuidanceOptions(context, false).has_value());
}

TEST(SearchOptionsParsingTest, TemperatureOutsideSupportedRangeThrows) {
  for (const char* temperature : {"-1", "2.1", "nan"}) {
    KeyValuePairs params;
    params.Add(FOUNDRY_LOCAL_PARAM_TEMPERATURE, temperature);

    EXPECT_THROW(SearchOptions::FromParameters(params), fl::Exception);
  }
}

TEST(SearchOptionsParsingTest, NumericParametersRejectTrailingCharacters) {
  for (const auto& [key, value] : {std::pair{FOUNDRY_LOCAL_PARAM_TEMPERATURE, "0.9oops"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_TOP_P, "0.9oops"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_TOP_K, "40oops"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_MAX_OUTPUT_TOKENS, "1.5"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_FREQUENCY_PENALTY, "0.1oops"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_PRESENCE_PENALTY, "0.1oops"},
                                   std::pair{FOUNDRY_LOCAL_PARAM_SEED, "42oops"}}) {
    KeyValuePairs params;
    params.Add(key, value);
    EXPECT_THROW(SearchOptions::FromParameters(params), fl::Exception) << key;
  }
}

TEST(SearchOptionsParsingTest, OmittedOutputLimitUsesTextAndMediaDefaults) {
  SearchOptions defaults;
  EXPECT_EQ(GetDefaultMaxOutputTokens(/*has_media=*/false), 2048);
  EXPECT_EQ(GetDefaultMaxOutputTokens(/*has_media=*/true), 3072);
  EXPECT_EQ(ResolveMaxOutputTokens(defaults, GetDefaultMaxOutputTokens(/*has_media=*/false)), 2048);
  EXPECT_EQ(ResolveMaxOutputTokens(defaults, GetDefaultMaxOutputTokens(/*has_media=*/true)), 3072);
}

TEST(SearchOptionsParsingTest, ExplicitOutputLimitOverridesTurnDefault) {
  SearchOptions explicit_limit;
  explicit_limit.max_output_tokens = 64;
  EXPECT_EQ(ResolveMaxOutputTokens(explicit_limit, GetDefaultMaxOutputTokens(/*has_media=*/false)), 64);
  EXPECT_EQ(ResolveMaxOutputTokens(explicit_limit, GetDefaultMaxOutputTokens(/*has_media=*/true)), 64);
}

TEST(SearchOptionsParsingTest, ModelContextLengthIsAuthoritativeWithLegacyFallback) {
  GenAIConfig config;
  config.model.emplace().context_length = 8192;
  config.search.emplace().max_length = 2048;
  EXPECT_EQ(GetModelMaxContextLength(config), 8192);

  config.model->context_length = 0;
  EXPECT_EQ(GetModelMaxContextLength(config), 2048);

  config.search->max_length = 0;
  EXPECT_THROW(GetModelMaxContextLength(config), fl::Exception);
}

TEST(SearchOptionsParsingTest, RequestBudgetReportsExactFitAndDeficit) {
  const auto exact = ComputeRequestBudget(90, 10, 100);
  EXPECT_TRUE(exact.fits);
  EXPECT_EQ(exact.required_tokens, 100);
  EXPECT_EQ(exact.deficit_tokens, 0);

  const auto over = ComputeRequestBudget(91, 10, 100);
  EXPECT_FALSE(over.fits);
  EXPECT_EQ(over.required_tokens, 101);
  EXPECT_EQ(over.deficit_tokens, 1);
}

TEST(SearchOptionsParsingTest, GeneratorBudgetValidatorMatchesPreflightBoundaries) {
  for (const int prompt_tokens : {90, 91}) {
    const auto budget = ComputeRequestBudget(prompt_tokens, 10, 100);
    EXPECT_EQ(budget.fits, prompt_tokens == 90);
    if (budget.fits) {
      EXPECT_EQ(ValidateGeneratorRequestBudget(prompt_tokens, 10, 100), 100);
    } else {
      EXPECT_THROW(ValidateGeneratorRequestBudget(prompt_tokens, 10, 100), fl::ContextLengthException);
    }
  }

  const auto overflow = ComputeRequestBudget(10, (std::numeric_limits<int>::max)(), 100);
  EXPECT_FALSE(overflow.fits);
  EXPECT_THROW(ValidateGeneratorRequestBudget(10, (std::numeric_limits<int>::max)(), 100), fl::Exception);
}

TEST(SearchOptionsParsingTest, StoredPromptTokensCountSlidingWindowPadding) {
  GenAIConfig config;
  auto& decoder = config.model.emplace().decoder.emplace();
  EXPECT_EQ(StoredPromptTokens(config, 30), 30);

  decoder.sliding_window.emplace().window_size = 64;
  EXPECT_EQ(StoredPromptTokens(config, 1), 64);
  EXPECT_EQ(StoredPromptTokens(config, 64), 64);
  EXPECT_EQ(StoredPromptTokens(config, 65), 128);
  // A negative count stays negative, so ComputeRequestBudget still rejects it.
  EXPECT_EQ(StoredPromptTokens(config, -1), -1);

  decoder.sliding_window->slide_inputs = false;
  EXPECT_EQ(StoredPromptTokens(config, 30), 30);
}

TEST(SearchOptionsParsingTest, OutputReserveMatchesBackendGenerationPolicy) {
  SearchOptions explicit_limit;
  explicit_limit.max_output_tokens = 64;
  EXPECT_EQ(ResolveOutputReserve(explicit_limit, ChatBackendKind::kEngine, false, 25, 100), 64);

  const SearchOptions defaults;
  EXPECT_EQ(ResolveOutputReserve(defaults, ChatBackendKind::kGenerator, false, 25, 100), 2048);
  EXPECT_EQ(ResolveOutputReserve(defaults, ChatBackendKind::kGenerator, true, 25, 100), 3072);
  EXPECT_EQ(ResolveOutputReserve(defaults, ChatBackendKind::kEngine, false, 25, 100), 75);
  EXPECT_EQ(ResolveOutputReserve(defaults, ChatBackendKind::kEngine, false, 100, 100), 1);

  const auto exhausted = ComputeRequestBudget(
      100, ResolveOutputReserve(defaults, ChatBackendKind::kEngine, false, 100, 100), 100);
  EXPECT_FALSE(exhausted.fits);
  EXPECT_EQ(exhausted.deficit_tokens, 1);
}

TEST(SearchOptionsParsingTest, RetainedGenerationSettingsAreBackendAware) {
  SearchOptions first;
  first.temperature = 0.5f;
  first.seed = 1;
  first.max_output_tokens = 16;
  first.tool_choice = FOUNDRY_LOCAL_TOOL_CHOICE_AUTO;

  SearchOptions second = first;
  second.max_output_tokens = 64;
  second.tool_choice = FOUNDRY_LOCAL_TOOL_CHOICE_REQUIRED;
  EXPECT_TRUE(first.HasSameRetainedGenerationSettings(second, ChatBackendKind::kGenerator));

  second.temperature = 1.0f;
  second.seed = 2;
  EXPECT_FALSE(first.HasSameRetainedGenerationSettings(second, ChatBackendKind::kGenerator));
  EXPECT_TRUE(first.HasSameRetainedGenerationSettings(second, ChatBackendKind::kEngine));

  second = first;
  second.frequency_penalty = 0.0f;
  second.presence_penalty = 0.0f;
  second.early_stopping = false;
  EXPECT_TRUE(first.HasSameRetainedGenerationSettings(second, ChatBackendKind::kGenerator));
}

TEST(SearchOptionsParsingTest, StopStringsRoundTripWithoutReplacingEarlyStopping) {
  KeyValuePairs params;
  StoreStopStringsOption({"END", "STOP"}, params);
  params.Add(FOUNDRY_LOCAL_PARAM_EARLY_STOPPING, "true");

  const SearchOptions options = SearchOptions::FromParameters(params);
  ASSERT_TRUE(options.early_stopping.has_value());
  EXPECT_TRUE(*options.early_stopping);
  EXPECT_EQ(options.stop_sequences, (std::vector<std::string>{"END", "STOP"}));
}

TEST(SamplingPlanTest, UnsetOptionsLeaveEveryKnobToModelPolicy) {
  const auto plan = ResolveSamplingPlan(SearchOptions{});
  EXPECT_FALSE(plan.greedy);
  EXPECT_FALSE(plan.do_sample.has_value());
  EXPECT_FALSE(plan.temperature.has_value());
  EXPECT_FALSE(plan.top_p.has_value());
  EXPECT_FALSE(plan.top_k.has_value());
}

TEST(SamplingPlanTest, ZeroTemperatureDropsIrrelevantTopPAndTopK) {
  SearchOptions options;
  options.temperature = 0.0f;
  options.top_p = 0.9f;
  options.top_k = 40;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_TRUE(plan.greedy);
  ASSERT_TRUE(plan.temperature.has_value());
  EXPECT_FLOAT_EQ(*plan.temperature, 0.0f);
  EXPECT_FALSE(plan.top_p.has_value());
  EXPECT_FALSE(plan.top_k.has_value());
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_FALSE(*plan.do_sample);
}

TEST(SamplingPlanTest, GreedyKeepsNeutralScalarsUpstreamAccepts) {
  SearchOptions options;
  options.do_sample = false;
  options.temperature = 1.0f;
  options.top_p = 1.0f;
  options.top_k = 0;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_TRUE(plan.greedy);
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_FALSE(*plan.do_sample);
  ASSERT_TRUE(plan.temperature.has_value());
  EXPECT_FLOAT_EQ(*plan.temperature, 1.0f);
  ASSERT_TRUE(plan.top_p.has_value());
  EXPECT_FLOAT_EQ(*plan.top_p, 1.0f);
  ASSERT_TRUE(plan.top_k.has_value());
  EXPECT_EQ(*plan.top_k, 0);
}

TEST(SamplingPlanTest, DoSampleFalseDropsContradictoryDistributionScalars) {
  SearchOptions options;
  options.do_sample = false;
  options.temperature = 0.7f;
  options.top_p = 0.9f;
  options.top_k = 32;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_TRUE(plan.greedy);
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_FALSE(*plan.do_sample);
  EXPECT_FALSE(plan.temperature.has_value());
  EXPECT_FALSE(plan.top_p.has_value());
  EXPECT_FALSE(plan.top_k.has_value());
}

TEST(SamplingPlanTest, TopKOneIsItsOwnGreedyCauseAndSurvives) {
  SearchOptions options;
  options.top_k = 1;
  options.top_p = 0.5f;
  options.temperature = 0.7f;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_TRUE(plan.greedy);
  ASSERT_TRUE(plan.top_k.has_value());
  EXPECT_EQ(*plan.top_k, 1);
  EXPECT_FALSE(plan.top_p.has_value());
  EXPECT_FALSE(plan.temperature.has_value());
}

TEST(SamplingPlanTest, ExplicitDoSampleAndZeroTemperatureBothSurvive) {
  SearchOptions options;
  options.do_sample = true;
  options.temperature = 0.0f;

  // Upstream accepts do_sample=true when the caller spelled greedy out itself (temperature 0 here).
  const auto plan = ResolveSamplingPlan(options);
  EXPECT_TRUE(plan.greedy);
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_TRUE(*plan.do_sample);
  ASSERT_TRUE(plan.temperature.has_value());
  EXPECT_FLOAT_EQ(*plan.temperature, 0.0f);
}

TEST(SamplingPlanTest, SampledTurnForwardsEveryExplicitScalar) {
  SearchOptions options;
  options.do_sample = true;
  options.temperature = 0.7f;
  options.top_p = 0.9f;
  options.top_k = 40;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_FALSE(plan.greedy);
  ASSERT_TRUE(plan.temperature.has_value());
  EXPECT_FLOAT_EQ(*plan.temperature, 0.7f);
  ASSERT_TRUE(plan.top_p.has_value());
  EXPECT_FLOAT_EQ(*plan.top_p, 0.9f);
  ASSERT_TRUE(plan.top_k.has_value());
  EXPECT_EQ(*plan.top_k, 40);
}

TEST(SamplingPlanTest, PositiveTemperatureEnablesSampling) {
  SearchOptions options;
  options.temperature = 0.7f;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_FALSE(plan.greedy);
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_TRUE(*plan.do_sample);
}

TEST(SamplingPlanTest, NeutralTemperaturePreservesModelSamplingDefault) {
  SearchOptions options;
  options.temperature = 1.0f;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_FALSE(plan.greedy);
  EXPECT_FALSE(plan.do_sample.has_value());
  ASSERT_TRUE(plan.temperature.has_value());
  EXPECT_FLOAT_EQ(*plan.temperature, 1.0f);
}

TEST(SamplingPlanTest, ExplicitSamplingWithNeutralTemperatureRemainsExplicit) {
  SearchOptions options;
  options.do_sample = true;
  options.temperature = 1.0f;

  const auto plan = ResolveSamplingPlan(options);
  EXPECT_FALSE(plan.greedy);
  ASSERT_TRUE(plan.do_sample.has_value());
  EXPECT_TRUE(*plan.do_sample);
}

TEST(SamplingPlanTest, OutOfRangeScalarsAreRejected) {
  for (float top_p : {-0.1f, 1.1f, std::numeric_limits<float>::infinity()}) {
    SearchOptions options;
    options.top_p = top_p;
    EXPECT_THROW(ResolveSamplingPlan(options), fl::Exception) << "top_p=" << top_p;
  }

  SearchOptions negative_top_k;
  negative_top_k.top_k = -1;
  EXPECT_THROW(ResolveSamplingPlan(negative_top_k), fl::Exception);
}

TEST(EngineTurnOptionsPlanTest, LeavesMaxOutputAndSamplingUnsetWhenCallerOmitsThem) {
  const auto plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, ToolCallContext{}, ChatBackendKind::kEngine, false);
  EXPECT_FALSE(plan.max_generated_tokens.has_value());
  EXPECT_FALSE(plan.sampling.do_sample.has_value());
  EXPECT_FALSE(plan.sampling.temperature.has_value());
  EXPECT_FALSE(plan.seed.has_value());
  EXPECT_TRUE(plan.stop_sequences.empty());
  EXPECT_FALSE(plan.guidance.has_value());
}

TEST(EngineTurnOptionsPlanTest, RejectsNonpositiveExplicitMaxOutputTokens) {
  for (int max_output_tokens : {0, -1}) {
    SearchOptions options;
    options.max_output_tokens = max_output_tokens;
    EXPECT_THROW(BuildEngineTurnOptionsPlan(options, ToolCallContext{}, ChatBackendKind::kEngine, false),
                 fl::Exception);
  }
}

TEST(EngineTurnOptionsPlanTest, CarriesStopStringsSeedAndGuidanceOnDynamicBackend) {
  SearchOptions options;
  options.max_output_tokens = 64;
  options.seed = 42;
  options.stop_sequences = {"END", "STOP"};

  ToolCallContext tool_ctx;
  tool_ctx.text_output = false;
  tool_ctx.tool_output = true;
  tool_ctx.guidance_type = "json_schema";
  tool_ctx.guidance_data = R"({"type":"object"})";

  const auto plan = BuildEngineTurnOptionsPlan(options, tool_ctx, ChatBackendKind::kEngine, false);
  ASSERT_TRUE(plan.max_generated_tokens.has_value());
  EXPECT_EQ(*plan.max_generated_tokens, 64);
  ASSERT_TRUE(plan.seed.has_value());
  EXPECT_EQ(*plan.seed, 42);
  EXPECT_EQ(plan.stop_sequences, (std::vector<std::string>{"END", "STOP"}));
  ASSERT_TRUE(plan.guidance.has_value());
  EXPECT_EQ(plan.guidance->type, "json_schema");
  EXPECT_EQ(plan.guidance->data, R"({"type":"object"})");
  EXPECT_TRUE(plan.guidance->user_specified);
}

TEST(EngineTurnOptionsPlanTest, NegativeSeedIsOmitted) {
  for (int seed : {-1, -2, std::numeric_limits<int>::min()}) {
    SearchOptions options;
    options.seed = seed;

    const auto plan =
        BuildEngineTurnOptionsPlan(options, ToolCallContext{}, ChatBackendKind::kEngine, false);
    EXPECT_FALSE(plan.seed.has_value());
  }
}

TEST(EngineTurnOptionsPlanTest, SuppressesNativeStopsOnlyForAssistantTextFraming) {
  SearchOptions options;
  options.stop_sequences = {"SS", "STOP"};
  ToolCallContext automatic;
  automatic.tools_json =
      R"([{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}])";
  automatic.tool_plan = ToolCallPlan::Create(automatic.tools_json);
  automatic.tool_call_start = "<tool_call>";
  automatic.tool_call_end = "</tool_call>";
  automatic.tool_call_start_token_id = 99;
  automatic.tool_call_end_token_id = 100;
  automatic.text_output = true;
  automatic.tool_output = true;
  ASSERT_TRUE(automatic.UsesAssistantTextFraming());

  auto required = automatic;
  required.text_output = false;
  auto disabled_tools = automatic;
  disabled_tools.tool_output = false;
  auto explicit_guidance = automatic;
  explicit_guidance.guidance_type = "json_schema";
  explicit_guidance.guidance_data = R"({"type":"object"})";
  auto raw = automatic;
  raw.raw_envelope = RawEnvelopeDescriptor{"lookup", "BEGIN", "END"};
  raw.tool_kinds.emplace("lookup", ToolKind::kCustom);
  ASSERT_NE(raw.ActiveRawEnvelope(), nullptr);

  const std::vector<std::pair<ToolCallContext, bool>> cases{
      {ToolCallContext{}, false}, {automatic, true}, {required, false},
      {disabled_tools, false}, {explicit_guidance, false}, {raw, false}};
  for (const auto& [context, framed] : cases) {
    for (const bool reasoning : {false, true}) {
      auto turn_context = context;
      turn_context.supports_reasoning = reasoning;
      turn_context.reasoning_start = "<think>";
      turn_context.reasoning_end = "</think>";
      turn_context.reasoning_start_token_id = 101;
      turn_context.reasoning_end_token_id = 102;
      for (const bool prompt_opens_reasoning : {false, true}) {
        const auto plan = BuildEngineTurnOptionsPlan(options, turn_context, ChatBackendKind::kEngine,
                                                     prompt_opens_reasoning);
        EXPECT_EQ(turn_context.UsesAssistantTextFraming(), framed);
        EXPECT_EQ(plan.stop_sequences, framed ? std::vector<std::string>{} : options.stop_sequences);
      }
    }
  }
  EXPECT_EQ(options.stop_sequences, (std::vector<std::string>{"SS", "STOP"}));
}

TEST(EngineTurnOptionsPlanTest, ZeroSeedIsForwarded) {
  SearchOptions options;
  options.seed = 0;

  const auto plan =
      BuildEngineTurnOptionsPlan(options, ToolCallContext{}, ChatBackendKind::kEngine, false);
  ASSERT_TRUE(plan.seed.has_value());
  EXPECT_EQ(*plan.seed, 0);
}

TEST(EngineTurnOptionsPlanTest, UserGuidanceAppliesWithoutToolOnlyMode) {
  ToolCallContext tool_ctx;
  tool_ctx.guidance_type = "json_schema";
  tool_ctx.guidance_data = R"({"type":"object","required":["answer"]})";

  const auto plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);

  ASSERT_TRUE(plan.guidance.has_value());
  EXPECT_EQ(plan.guidance->type, "json_schema");
  EXPECT_EQ(plan.guidance->data, R"({"type":"object","required":["answer"]})");
  EXPECT_TRUE(plan.guidance->user_specified);
}

TEST(EngineTurnOptionsPlanTest, RegionGuidanceDoesNotBecomeWholeTurnGuidance) {
  ToolCallContext tool_ctx;
  tool_ctx.tool_output = true;
  tool_ctx.tools_json = R"([{"type":"function","function":{"name":"grep",)"
                        R"("parameters":{"type":"object","properties":{"paths":{"type":"string"}}}}}])";
  tool_ctx.tool_body_grammar = "start: \"\\n<function=grep>\\n\"";

  const auto plan = BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);
  EXPECT_FALSE(plan.guidance.has_value());

  tool_ctx.guidance_type = "json_schema";
  tool_ctx.guidance_data = R"({"type":"object"})";
  const auto explicit_plan = BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);
  ASSERT_TRUE(explicit_plan.guidance.has_value());
  EXPECT_TRUE(explicit_plan.guidance->user_specified);
}

TEST(EngineTurnOptionsPlanTest, GuidedRetryReplacesRegionGuidanceWithWholeTurnJsonGuidance) {
  ToolCallContext tool_ctx;
  tool_ctx.tool_output = true;
  tool_ctx.tools_json = R"([{"type":"function","function":{"name":"grep",)"
                        R"("parameters":{"type":"object","properties":{"paths":{"type":"string"}}}}}])";
  tool_ctx.tool_call_start = "<tool_call>";
  tool_ctx.tool_call_end = "</tool_call>";
  tool_ctx.tool_plan = ToolCallPlan::Create(tool_ctx.tools_json);
  tool_ctx.tool_body_grammar = "start: \"\\n<function=grep>\\n\"";
  EXPECT_FALSE(BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false).guidance);

  tool_ctx.ConfigureForGuidedToolRetry();
  EXPECT_FALSE(tool_ctx.text_output);
  EXPECT_TRUE(tool_ctx.tool_output);
  EXPECT_FALSE(tool_ctx.tool_body_grammar);

  const auto retry = BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);
  ASSERT_TRUE(retry.guidance);
  EXPECT_EQ(retry.guidance->type, "lark_grammar");
  EXPECT_NE(retry.guidance->data.find("functioncall"), std::string::npos);
  EXPECT_FALSE(retry.guidance->user_specified);
}

TEST(EngineTurnOptionsPlanTest, ForcedRawToolWithoutCompatibleGrammarDisablesStructuredGuidance) {
  ToolCallContext tool_ctx;
  tool_ctx.text_output = false;
  tool_ctx.tool_output = true;
  tool_ctx.tools_json =
      R"([{"type":"function","function":{"name":"edit","parameters":{"type":"object"}}}])";
  tool_ctx.guidance_type = "json_schema";
  tool_ctx.guidance_data = R"({"type":"object"})";
  tool_ctx.guidance_disabled = true;

  const auto plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);

  EXPECT_FALSE(plan.guidance.has_value());
}

TEST(EngineTurnOptionsPlanTest, ForcedRawToolUsesItsCompatibleLarkGrammar) {
  ToolCallContext tool_ctx;
  tool_ctx.text_output = false;
  tool_ctx.tool_output = true;
  tool_ctx.guidance_type = "lark_grammar";
  tool_ctx.guidance_data = "start: \"BEGIN\" /(.|\\n)+/ \"END\"";

  const auto plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);

  ASSERT_TRUE(plan.guidance.has_value());
  EXPECT_EQ(plan.guidance->type, "lark_grammar");
  EXPECT_EQ(plan.guidance->data, tool_ctx.guidance_data);
}

TEST(EngineTurnOptionsPlanTest, PromptOpenedReasoningOmitsTheGrammarOpener) {
  ToolCallContext tool_ctx;
  tool_ctx.text_output = false;
  tool_ctx.tool_output = true;
  tool_ctx.supports_reasoning = true;
  tool_ctx.reasoning_start = "<think>";
  tool_ctx.reasoning_end = "</think>";
  tool_ctx.reasoning_start_token_id = 248058;
  tool_ctx.reasoning_end_token_id = 248059;
  tool_ctx.tools_json = R"([{"type":"function","function":{"name":"lookup","parameters":{"type":"object"}}}])";
  tool_ctx.tool_plan = ToolCallPlan::Create(tool_ctx.tools_json);
  tool_ctx.tool_call_start = "<tool_call>";
  tool_ctx.tool_call_end = "</tool_call>";

  const auto closed_plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, false);
  const auto open_plan =
      BuildEngineTurnOptionsPlan(SearchOptions{}, tool_ctx, ChatBackendKind::kEngine, true);

  ASSERT_TRUE(closed_plan.guidance.has_value());
  ASSERT_TRUE(open_plan.guidance.has_value());
  EXPECT_FALSE(closed_plan.guidance->user_specified);
  EXPECT_FALSE(open_plan.guidance->user_specified);
  EXPECT_NE(closed_plan.guidance->data.find("cot: <[248058]> plain_token*"), std::string::npos);
  EXPECT_NE(open_plan.guidance->data.find("cot: plain_token* <[248059]>"), std::string::npos);
  EXPECT_EQ(open_plan.guidance->data.find("cot: <[248058]>"), std::string::npos);
}

TEST(EngineTurnOptionsPlanTest, NeutralPenaltiesDoNotOverrideModelDefaults) {
  SearchOptions options;
  options.frequency_penalty = 0.0f;
  options.presence_penalty = 0.0f;

  EXPECT_NO_THROW(
      BuildEngineTurnOptionsPlan(options, ToolCallContext{}, ChatBackendKind::kEngine, false));
}

TEST(EngineTurnOptionsPlanTest, RejectsNonzeroPenalties) {
  for (const auto& [frequency, presence] :
       {std::pair{0.5f, 0.0f}, std::pair{0.0f, 0.3f}, std::pair{-0.5f, 0.0f},
        std::pair{0.0f, -0.3f}}) {
    SearchOptions options;
    options.frequency_penalty = frequency;
    options.presence_penalty = presence;

    EXPECT_THROW(BuildEngineTurnOptionsPlan(options, ToolCallContext{}, ChatBackendKind::kEngine, false),
                 fl::Exception);
  }
}

TEST(EngineTurnOptionsPlanTest, RejectsTrueEarlyStoppingAndAcceptsNeutralFalse) {
  SearchOptions enabled;
  enabled.early_stopping = true;
  EXPECT_THROW(BuildEngineTurnOptionsPlan(enabled, ToolCallContext{}, ChatBackendKind::kEngine, false),
               fl::Exception);

  SearchOptions disabled;
  disabled.early_stopping = false;
  EXPECT_NO_THROW(
      BuildEngineTurnOptionsPlan(disabled, ToolCallContext{}, ChatBackendKind::kEngine, false));
}

TEST(SearchOptionsParsingTest, EngineSupportsPerTurnStopStringsAndSeed) {
  EXPECT_TRUE(ShouldForwardStopSequencesToEngine(ChatBackendKind::kEngine));
  EXPECT_FALSE(ShouldForwardStopSequencesToEngine(ChatBackendKind::kGenerator));

  EXPECT_TRUE(SupportsPerTurnSeed(ChatBackendKind::kEngine));
  EXPECT_FALSE(SupportsPerTurnSeed(ChatBackendKind::kGenerator));
}

// ---------------------------------------------------------------------------
// Test fixture: loads the shared test model once per suite
// ---------------------------------------------------------------------------

class SearchOptionsTest : public ::testing::Test {
 protected:
  static void SetUpTestSuite() {
    auto model_path = fl::test::GetTestModelPath(fl::test::kTestChatModelAlias);
    logger_ = std::make_unique<StderrLogger>();
    ep_detector_ = std::make_unique<test::CpuOnlyEpDetector>();
    load_manager_ = std::make_unique<ModelLoadManager>(*ep_detector_, *logger_);

    auto result = load_manager_->LoadModel(
        model_path.string(),
        fl::test::kTestChatModelAlias);

    ASSERT_EQ(result.status, ModelLoadManager::LoadStatus::kSuccess)
        << "Failed to load test model from: " << model_path;

    model_ = result.model;
  }

  static void TearDownTestSuite() {
    if (load_manager_) {
      load_manager_->UnloadModel(fl::test::kTestChatModelAlias);
    }

    load_manager_.reset();
    ep_detector_.reset();
    model_ = nullptr;
  }

  /// Create a fresh OgaGeneratorParams for the loaded model.
  std::unique_ptr<OgaGeneratorParams> MakeParams() {
    return OgaGeneratorParams::Create(model_->GetOgaModel());
  }

  GenAIModelInstance& GetModel() { return *model_; }
  const GenAIConfig& GetConfig() { return model_->GetGenAIConfig(); }

  static inline std::unique_ptr<StderrLogger> logger_;
  static inline std::unique_ptr<test::CpuOnlyEpDetector> ep_detector_;
  static inline std::unique_ptr<ModelLoadManager> load_manager_;
  static inline GenAIModelInstance* model_ = nullptr;
};

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

class ModelSamplingOptionsTest : public SearchOptionsTest {
 protected:
  static void SetUpTestSuite() {
    logger_ = std::make_unique<StderrLogger>();
    ep_detector_ = std::make_unique<test::CpuOnlyEpDetector>();
    load_manager_ = std::make_unique<ModelLoadManager>(*ep_detector_, *logger_);
    const auto model_path = fl::test::GetTestDataPath("tiny-paged-attention");
    const auto result = load_manager_->LoadModel(model_path.string(), fl::test::kTestChatModelAlias);
    ASSERT_EQ(result.status, ModelLoadManager::LoadStatus::kSuccess);
    model_ = result.model;
  }
};

TEST_F(ModelSamplingOptionsTest, SlidingWindowMaxLengthCountsPaddedPrompt) {
  auto config = GetConfig();
  config.model.emplace().context_length = 256;
  config.model->decoder.emplace().sliding_window.emplace().window_size = 64;
  SearchOptions options;
  options.max_output_tokens = 12;

  // ORT GenAI stores a 30-token prompt as 64 tokens, so 30 + 12 = 42 would reject the append.
  auto params = MakeParams();
  EXPECT_EQ(ApplySearchOptions(options, 30, config, *params, ExecutionProvider::kCPU), 64 + 12);
  EXPECT_EQ(params->GetSearchNumber("max_length"), 64 + 12);

  // The padded prompt has to fit as well: 200 tokens are stored as 256, leaving no room for output.
  params = MakeParams();
  EXPECT_THROW(ApplySearchOptions(options, 200, config, *params, ExecutionProvider::kCPU), fl::ContextLengthException);
}

TEST_F(ModelSamplingOptionsTest, PreservesExplicitModelDefaultWithoutCallerPolicy) {
  auto config = GetConfig();
  config.search.emplace();
  for (const bool do_sample : {false, true}) {
    config.search->do_sample = do_sample;
    for (const auto temperature : {std::optional<float>{}, std::optional<float>{1.0f}}) {
      SearchOptions options;
      options.max_output_tokens = 8;
      options.temperature = temperature;
      auto params = MakeParams();
      params->SetSearchOptionBool("do_sample", !do_sample);
      ApplySearchOptions(options, 10, config, *params, ExecutionProvider::kCPU);
      EXPECT_EQ(params->GetSearchBool("do_sample"), do_sample);
    }
  }
}

TEST_F(ModelSamplingOptionsTest, CallerPolicyOverridesModelDefault) {
  auto config = GetConfig();
  config.search.emplace();
  for (const bool model_do_sample : {false, true}) {
    config.search->do_sample = model_do_sample;
    for (const float temperature : {0.0f, 0.7f}) {
      SearchOptions options;
      options.max_output_tokens = 8;
      options.temperature = temperature;
      auto params = MakeParams();
      params->SetSearchOptionBool("do_sample", model_do_sample);
      ApplySearchOptions(options, 10, config, *params, ExecutionProvider::kCPU);
      EXPECT_EQ(params->GetSearchBool("do_sample"), temperature != 0.0f);
      EXPECT_NEAR(params->GetSearchNumber("temperature"), temperature, 0.00001);
    }
  }
}

TEST_F(ModelSamplingOptionsTest, MissingModelPolicyRetainsLegacyDefault) {
  auto config = GetConfig();
  for (const bool has_search : {false, true}) {
    config.search.reset();
    if (has_search) {
      config.search.emplace();
    }

    SearchOptions options;
    options.max_output_tokens = 8;
    auto params = MakeParams();
    params->SetSearchOptionBool("do_sample", false);
    ApplySearchOptions(options, 10, config, *params, ExecutionProvider::kCPU);
    EXPECT_TRUE(params->GetSearchBool("do_sample"));
  }
}

TEST_F(SearchOptionsTest, DefaultOptionsApplySuccessfully) {
  SearchOptions opts;
  auto params = MakeParams();

  int max_length = ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);
  EXPECT_GT(max_length, 10);
  // Default output tokens = 2048, so max_length should be 10 + 2048 = 2058
  EXPECT_EQ(max_length, 2058);
}

TEST_F(SearchOptionsTest, MaxOutputTokensRespected) {
  SearchOptions opts;
  opts.max_output_tokens = 100;
  auto params = MakeParams();

  int max_length = ApplySearchOptions(opts, 50, GetConfig(), *params, ExecutionProvider::kDefault);
  EXPECT_EQ(max_length, 150);  // 50 input + 100 output
}

TEST_F(SearchOptionsTest, TokenBudgetExceededThrows) {
  SearchOptions opts;
  // Model max_length is 32768. Request more than that.
  opts.max_output_tokens = 32000;
  auto params = MakeParams();

  EXPECT_THROW(ApplySearchOptions(opts, 1000, GetConfig(), *params, ExecutionProvider::kDefault),
               fl::Exception);
}

TEST_F(SearchOptionsTest, TemperatureZeroDisablesSampling) {
  SearchOptions opts;
  opts.temperature = 0.0f;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_EQ(params->GetSearchNumber("temperature"), 0.0);
  EXPECT_FALSE(params->GetSearchBool("do_sample"));
}

TEST_F(SearchOptionsTest, GreedyTurnDoesNotForwardIrrelevantTopP) {
  SearchOptions opts;
  opts.temperature = 0.0f;
  opts.top_p = 0.9f;
  auto params = MakeParams();
  const double model_top_p = params->GetSearchNumber("top_p");
  ASSERT_NE(model_top_p, 0.9);

  // Upstream rejects an explicitly set top_p strictly inside (0, 1) on a turn that selects the top logit, so a
  // request that only asked for temperature 0 must not be turned into a rejected combination.
  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_EQ(params->GetSearchNumber("top_p"), model_top_p);
}

TEST_F(SearchOptionsTest, SampledTurnForwardsTopPAndTopK) {
  SearchOptions opts;
  opts.temperature = 0.7f;
  opts.top_p = 0.9f;
  opts.top_k = 25;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_FLOAT_EQ(static_cast<float>(params->GetSearchNumber("top_p")), 0.9f);
  EXPECT_EQ(params->GetSearchNumber("top_k"), 25);
}

TEST_F(SearchOptionsTest, AbsentDoSamplePreservesGeneratorSamplingDefault) {
  SearchOptions opts;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_TRUE(params->GetSearchBool("do_sample"));
}

TEST_F(SearchOptionsTest, ExplicitDoSampleFalseIsForwarded) {
  SearchOptions opts;
  opts.do_sample = false;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_FALSE(params->GetSearchBool("do_sample"));
}

TEST_F(SearchOptionsTest, OutOfRangeTopPOrNegativeTopKThrows) {
  SearchOptions bad_top_p;
  bad_top_p.top_p = 1.5f;
  auto params = MakeParams();
  EXPECT_THROW(ApplySearchOptions(bad_top_p, 10, GetConfig(), *params, ExecutionProvider::kDefault), fl::Exception);

  SearchOptions bad_top_k;
  bad_top_k.top_k = -1;
  auto other_params = MakeParams();
  EXPECT_THROW(ApplySearchOptions(bad_top_k, 10, GetConfig(), *other_params, ExecutionProvider::kDefault),
               fl::Exception);
}

TEST_F(SearchOptionsTest, TemperaturePositiveEnablesSampling) {
  SearchOptions opts;
  opts.temperature = 0.7f;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_TRUE(params->GetSearchBool("do_sample"));
}

TEST_F(SearchOptionsTest, TemperatureOutsideSupportedRangeThrows) {
  for (float temperature : {-1.0f, 2.1f, std::stof("nan")}) {
    SearchOptions opts;
    opts.temperature = temperature;
    auto params = MakeParams();

    EXPECT_THROW(ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault),
                 fl::Exception);
  }
}

TEST_F(SearchOptionsTest, TemperatureRangeBoundariesApplySuccessfully) {
  for (float temperature : {0.0f, 2.0f}) {
    SearchOptions opts;
    opts.temperature = temperature;
    auto params = MakeParams();

    EXPECT_NO_THROW(ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault));
  }
}

TEST_F(SearchOptionsTest, AllOptionsSetSimultaneously) {
  SearchOptions opts;
  opts.temperature = 0.8f;
  opts.top_p = 0.9f;
  opts.top_k = 50;
  opts.max_output_tokens = 256;
  opts.seed = 42;
  opts.do_sample = true;
  auto params = MakeParams();

  int max_length = ApplySearchOptions(opts, 20, GetConfig(), *params, ExecutionProvider::kDefault);
  EXPECT_EQ(max_length, 276);  // 20 + 256
}

TEST_F(SearchOptionsTest, EarlyStoppingRemainsSupportedByClassicGenerator) {
  SearchOptions opts;
  opts.early_stopping = true;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_TRUE(params->GetSearchBool("early_stopping"));
}

TEST_F(SearchOptionsTest, ZeroPenaltiesDoNotOverrideModelDefaults) {
  SearchOptions opts;
  opts.frequency_penalty = 0.0f;
  opts.presence_penalty = 0.0f;
  auto params = MakeParams();
  const auto repetition_penalty = params->GetSearchNumber("repetition_penalty");
  const auto diversity_penalty = params->GetSearchNumber("diversity_penalty");

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_EQ(params->GetSearchNumber("repetition_penalty"), repetition_penalty);
  EXPECT_EQ(params->GetSearchNumber("diversity_penalty"), diversity_penalty);
}

TEST_F(SearchOptionsTest, NonzeroPenaltiesAreRejected) {
  for (const auto& [frequency, presence] :
       {std::pair{0.5f, 0.0f}, std::pair{0.0f, 0.3f}, std::pair{-0.5f, 0.0f}, std::pair{0.0f, -0.3f}}) {
    SearchOptions opts;
    opts.frequency_penalty = frequency;
    opts.presence_penalty = presence;
    auto params = MakeParams();

    EXPECT_THROW(ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault), fl::Exception);
  }
}

TEST_F(SearchOptionsTest, NonpositiveMaxOutputTokensThrow) {
  for (int max_output_tokens : {0, -5}) {
    SearchOptions opts;
    opts.max_output_tokens = max_output_tokens;
    auto params = MakeParams();

    EXPECT_THROW(ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault),
                 fl::Exception)
        << "max_output_tokens=" << max_output_tokens;
  }
}

TEST_F(SearchOptionsTest, ExplicitDoSampleAndZeroTemperatureAreBothForwarded) {
  SearchOptions opts;
  opts.temperature = 0.0f;
  opts.do_sample = true;
  auto params = MakeParams();

  // The caller spelled greedy out itself with temperature 0, which upstream accepts alongside do_sample=true.
  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kDefault);

  EXPECT_TRUE(params->GetSearchBool("do_sample"));
  EXPECT_EQ(params->GetSearchNumber("temperature"), 0.0);
}

TEST_F(SearchOptionsTest, LargeInputFitsExactly) {
  SearchOptions opts;
  // Model max_length is 32768. Set output to fit exactly.
  opts.max_output_tokens = 768;
  auto params = MakeParams();

  int max_length = ApplySearchOptions(opts, 32000, GetConfig(), *params, ExecutionProvider::kDefault);
  EXPECT_EQ(max_length, 32768);  // Exactly at limit
}

TEST_F(SearchOptionsTest, LargeInputExceedsByOneThrows) {
  SearchOptions opts;
  opts.max_output_tokens = 769;
  auto params = MakeParams();

  EXPECT_THROW(ApplySearchOptions(opts, 32000, GetConfig(), *params, ExecutionProvider::kDefault),
               fl::Exception);
}

TEST_F(SearchOptionsTest, ChunkedPrefillDefaultsTo2048ForSupportedExecutionProviders) {
  SearchOptions opts;

  for (ExecutionProvider ep : {ExecutionProvider::kCPU, ExecutionProvider::kCUDA,
                               ExecutionProvider::kTensorRT_RTX, ExecutionProvider::kWebGPU}) {
    auto params = MakeParams();
    ApplySearchOptions(opts, 10, GetConfig(), *params, ep);
    EXPECT_EQ(params->GetSearchNumber("chunk_size"), 2048) << "EP: " << static_cast<int>(ep);
  }
}

TEST_F(SearchOptionsTest, ChunkedPrefillSkippedForUnlistedEp) {
  SearchOptions opts;
  auto params = MakeParams();

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kOpenVINO);
  EXPECT_EQ(params->GetSearchNumber("chunk_size"), 0);
}

TEST_F(SearchOptionsTest, ChunkedPrefillResolvesSupportedProvidersFromConfig) {
  SearchOptions opts;
  GenAIConfig config;
  auto& model = config.model.emplace();
  auto& decoder = model.decoder.emplace();
  auto& session_options = decoder.session_options.emplace();
  config.search.emplace().max_length = 32768;

  for (const char* provider : {"cpu", "cuda", "NvTensorRtRtx", "WebGPU"}) {
    session_options.provider_options = {{{provider, "{}"}}};
    auto params = MakeParams();
    ApplySearchOptions(opts, 10, config, *params, ExecutionProvider::kDefault);
    EXPECT_EQ(params->GetSearchNumber("chunk_size"), 2048) << "Provider: " << provider;
  }
}

TEST_F(SearchOptionsTest, ChunkedPrefillPreservesModelSetting) {
  SearchOptions opts;
  auto params = MakeParams();
  params->SetSearchOption("chunk_size", 1024);

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kCPU);
  EXPECT_EQ(params->GetSearchNumber("chunk_size"), 1024);
}

TEST_F(SearchOptionsTest, ChunkedPrefillTreatsZeroAsUnset) {
  SearchOptions opts;
  auto params = MakeParams();
  params->SetSearchOption("chunk_size", 0);

  ApplySearchOptions(opts, 10, GetConfig(), *params, ExecutionProvider::kCPU);
  EXPECT_EQ(params->GetSearchNumber("chunk_size"), 2048);
}
