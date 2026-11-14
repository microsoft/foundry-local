// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include "exception.h"
#include "inferencing/generative/chat/search_options.h"

#include <array>
#include <cstdint>
#include <limits>
#include <optional>
#include <string>
#include <utility>

namespace fl {

enum class InferenceFailureCause {
  kContextLengthExceeded,
  kInvalidToolCall,
  kToolRecoveryFailed,
  kToolOutputInterrupted,
  kOutputBudgetExhausted,
  kBackendFailure,
};

inline const char* InferenceFailureCode(InferenceFailureCause cause) noexcept {
  switch (cause) {
    case InferenceFailureCause::kContextLengthExceeded:
      return "context_length_exceeded";
    case InferenceFailureCause::kInvalidToolCall:
      return "invalid_tool_call";
    case InferenceFailureCause::kToolRecoveryFailed:
      return "tool_call_recovery_failed";
    case InferenceFailureCause::kToolOutputInterrupted:
      return "tool_output_interrupted";
    case InferenceFailureCause::kOutputBudgetExhausted:
      return "output_budget_exhausted";
    case InferenceFailureCause::kBackendFailure:
      return "backend_failure";
  }

  return "inference_failed";
}

// Consumed work, including rejected attempts. Absent counters are unknown, not zero.
struct InferenceFailureUsage {
  std::optional<int64_t> prompt_tokens;
  std::optional<int64_t> completion_tokens;
  std::optional<int64_t> reasoning_tokens;
  std::optional<int64_t> cached_prompt_tokens;
  bool complete = false;

  void Normalize() {
    const auto nonnegative = [](auto& value) {
      if (value && *value < 0) {
        value.reset();
      }
    };
    nonnegative(prompt_tokens);
    nonnegative(completion_tokens);
    nonnegative(reasoning_tokens);
    nonnegative(cached_prompt_tokens);
    if (reasoning_tokens && completion_tokens && *reasoning_tokens > *completion_tokens) {
      reasoning_tokens.reset();
    }
    if (cached_prompt_tokens && prompt_tokens && *cached_prompt_tokens > *prompt_tokens) {
      cached_prompt_tokens.reset();
    }

    complete = complete && prompt_tokens && completion_tokens && reasoning_tokens && cached_prompt_tokens &&
               *prompt_tokens <= (std::numeric_limits<int64_t>::max)() - *completion_tokens;
  }

  InferenceFailureUsage Add(const InferenceFailureUsage& other) const {
    const auto sum = [](const auto& first, const auto& second) -> std::optional<int64_t> {
      const auto first_value = first.value_or(-1);
      const auto second_value = second.value_or(-1);
      if (first_value < 0 || second_value < 0 ||
          first_value > (std::numeric_limits<int64_t>::max)() - second_value) {
        return std::nullopt;
      }

      return first_value + second_value;
    };

    InferenceFailureUsage total{
        sum(prompt_tokens, other.prompt_tokens),
        sum(completion_tokens, other.completion_tokens),
        sum(reasoning_tokens, other.reasoning_tokens),
        sum(cached_prompt_tokens, other.cached_prompt_tokens),
        complete && other.complete};
    total.Normalize();
    return total;
  }
};

struct InferenceFailureDetails {
  static constexpr size_t kMaxDiagnosticBytes = 4096;

  InferenceFailureCause cause = InferenceFailureCause::kInvalidToolCall;
  std::optional<RequestBudget> budget = std::nullopt;
  std::optional<InferenceFailureUsage> usage = std::nullopt;
  std::array<std::optional<InferenceFailureUsage>, 2> attempts{};
  std::string original_error{};
  std::optional<InferenceFailureCause> recovery_cause = std::nullopt;
  bool recovery_attempted = false;
};

class InferenceFailureException : public Exception {
 public:
  InferenceFailureException(const CodeLocation& location, const std::string& message,
                            InferenceFailureDetails details, flErrorCode code = FOUNDRY_LOCAL_ERROR_INTERNAL)
      : Exception(location, message, code), details_(std::move(details)) {
    if (details_.usage) {
      details_.usage->Normalize();
    }
    for (auto& attempt : details_.attempts) {
      if (attempt) {
        attempt->Normalize();
      }
    }

    if (details_.original_error.size() > InferenceFailureDetails::kMaxDiagnosticBytes) {
      size_t end = InferenceFailureDetails::kMaxDiagnosticBytes;
      while (end > 0 && (static_cast<unsigned char>(details_.original_error[end]) & 0xC0) == 0x80) {
        --end;
      }

      details_.original_error.resize(end);
    }
  }

  const InferenceFailureDetails& details() const noexcept { return details_; }

 private:
  InferenceFailureDetails details_;
};

}  // namespace fl
