// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "catalog/azure_catalog_client.h"
#include "http/model_http_transport.h"

#include "http/http_client.h"
#include "util/region_fallback.h"
#include "utils.h"
#include "version.h"

#include <nlohmann/json.hpp>
#include <semver/semver.hpp>

#include <algorithm>
#include <iterator>
#include <memory>
#include <optional>
#include <regex>
#include <set>
#include <string>
#include <unordered_set>
#include <utility>
#include <vector>

namespace fl {

namespace {

constexpr int kPageSize = 50;
constexpr const char* kDefaultDeploymentOption = "Foundry Local on Devices";
constexpr const char* kServedByClusterHeader = "azureml-served-by-cluster";

// The catalog and registry gateways reject requests without this User-Agent (HTTP 400).
constexpr const char* kUserAgent = "AzureAiStudio";

/// Strip all leading/trailing single quotes.
std::string TrimSingleQuotes(const std::string& s) {
  const auto begin = s.find_first_not_of('\'');
  if (begin == std::string::npos) {
    return {};
  }

  const auto end = s.find_last_not_of('\'');
  return s.substr(begin, end - begin + 1);
}

struct ParsedModelFilter {
  std::vector<std::string> values;
  bool uses_legacy_foundry_local_filter = false;
};

std::vector<std::string> ParseFilterValues(const std::string& value_list) {
  std::vector<std::string> values;
  std::size_t start = 0;
  while (start <= value_list.size()) {
    const auto comma = value_list.find(',', start);
    const auto count = (comma == std::string::npos) ? std::string::npos : comma - start;
    const auto entry = Trim(value_list.substr(start, count));

    if (!entry.empty()) {
      values.push_back(TrimSingleQuotes(entry));
    }

    if (comma == std::string::npos) {
      break;
    }

    start = comma + 1;
  }

  return values;
}

/// Preserve the original unqualified foundryLocal-tag contract while providing
/// an explicit syntax for the catalog-v2 deploymentOptions filter.
ParsedModelFilter CreateModelFilter(const std::string& filter_override) {
  const auto trimmed = Trim(filter_override);
  if (trimmed.empty() || TrimSingleQuotes(trimmed).empty()) {
    return {};
  }

  constexpr std::string_view kDeploymentOptionsPrefix = "deploymentOptions=";
  constexpr std::string_view kFoundryLocalPrefix = "foundryLocal=";
  if (trimmed.starts_with(kDeploymentOptionsPrefix)) {
    return {ParseFilterValues(trimmed.substr(kDeploymentOptionsPrefix.size())), false};
  }
  if (trimmed.starts_with(kFoundryLocalPrefix)) {
    return {ParseFilterValues(trimmed.substr(kFoundryLocalPrefix.size())), true};
  }

  return {ParseFilterValues(trimmed), true};
}

CatalogFilter MakeFilter(std::string field,
                         std::vector<std::string> values,
                         std::string op = "eq") {
  CatalogFilter f;
  f.field = std::move(field);
  f.op = std::move(op);
  f.values = std::move(values);
  return f;
}

std::vector<std::string> ResolveDeploymentOptions(const std::vector<std::string>& model_filter) {
  if (!model_filter.empty()) {
    return model_filter;
  }

  return {kDefaultDeploymentOption};
}

bool MatchesConfiguredHistoricalScope(const CatalogLocalModel& model,
                                      const std::vector<std::string>& model_filter,
                                      bool uses_legacy_foundry_local_filter) {
  // Older catalog records predate scope metadata; retain them, but reject any
  // record that carries scope metadata which does not match this endpoint.
  if (uses_legacy_foundry_local_filter) {
    if (!model.foundry_local || model_filter.empty()) {
      return true;
    }
    return std::find(model_filter.begin(), model_filter.end(), *model.foundry_local) !=
           model_filter.end();
  }

  if (!model.has_deployment_options) {
    return true;
  }

  const auto deployment_options = ResolveDeploymentOptions(model_filter);
  return std::any_of(model.deployment_options.begin(), model.deployment_options.end(),
                     [&deployment_options](const std::string& option) {
                       return std::find(deployment_options.begin(), deployment_options.end(), option) !=
                              deployment_options.end();
                     });
}

std::string BuildRequestBody(const std::vector<CatalogFilter>& filters,
                             const std::optional<std::string>& continuation_token) {
  AzureCatalogRequest request;
  request.filters = filters;
  request.page_size = kPageSize;
  request.continuation_token = continuation_token;

  const nlohmann::json body = request;
  return body.dump();
}

std::string ExtractRegionFromResponse(const http::HttpResponse& response) {
  const auto header = response.headers.find(kServedByClusterHeader);
  if (header == response.headers.end()) {
    return {};
  }

  static const std::regex kClusterPattern(R"(vienna-([[:alnum:]]+)-[[:digit:]]+)",
                                          std::regex::icase);
  std::smatch match;
  if (!std::regex_search(header->second, match, kClusterPattern)) {
    return {};
  }

  return ToLower(match[1].str());
}

std::vector<ModelInfo> ToModelInfos(const std::vector<CatalogLocalModel>& raw_models,
                                   bool uses_legacy_foundry_local_filter) {
  std::vector<ModelInfo> infos;
  for (const auto& model : raw_models) {
    if (!uses_legacy_foundry_local_filter && (!model.foundry_local || !model.foundry_local->empty())) {
      continue;
    }
    if (auto info = CatalogModelToModelInfo(model)) {
      infos.push_back(std::move(*info));
    }
  }

  return infos;
}

/// Build the full-service Asset Gallery filter sets used for catalog queries.
std::vector<std::vector<CatalogFilter>> BuildSearchFilters(const IEpDetector& ep_detector,
                                                           const std::vector<std::string>& model_filter,
                                                           bool uses_legacy_foundry_local_filter,
                                                           bool latest_only = true) {
  std::vector<std::vector<CatalogFilter>> filter_sets;
  auto devices = ep_detector.GetAvailableDevicesToEPs();
  if (devices.empty()) {
    devices.emplace("", std::vector<std::string>{});
  }

  for (const auto& [device, eps] : devices) {
    std::vector<CatalogFilter> filters{
        MakeFilter("type", {"models"}),
        MakeFilter("kind", {"Versioned"}),
    };
    if (uses_legacy_foundry_local_filter) {
      filters.push_back(MakeFilter("annotations/tags/foundryLocal", model_filter));
    } else {
      filters.push_back(MakeFilter("annotations/systemCatalogData/deploymentOptions",
                                   ResolveDeploymentOptions(model_filter)));
    }
    filters.push_back(MakeFilter("annotations/archived", {"true"}, "NotEquals"));
    if (latest_only) {
      filters.push_back(MakeFilter("labels", {"latest"}));
    }
    if (!device.empty()) {
      filters.push_back(MakeFilter("properties/variantInfo/variantMetadata/device", {ToLower(device)}));
      filters.push_back(MakeFilter("properties/variantInfo/variantMetadata/executionProvider", eps));
    }

    filter_sets.push_back(std::move(filters));
  }
  return filter_sets;
}

std::vector<CatalogFilter> BuildModelIdFilters(const std::vector<std::string>& model_ids) {
  std::vector<std::string> names;
  names.reserve(model_ids.size());
  for (const auto& model_id : model_ids) {
    const auto colon = model_id.rfind(':');
    names.push_back(colon == std::string::npos ? model_id : model_id.substr(0, colon));
  }

  std::vector<CatalogFilter> filters;
  filters.push_back(MakeFilter("type", {"models"}));
  filters.push_back(MakeFilter("kind", {"Versioned"}));
  filters.push_back(MakeFilter("name", names));
  return filters;
}

}  // namespace

bool IsFoundryLocalVersionCompatible(const std::string& current_version,
                                     const std::string& minimum_version) {
  try {
    const auto current = semver::version::parse(current_version);
    const auto minimum = semver::version::parse(minimum_version);
    if (current >= minimum) {
      return true;
    }

    // Package prereleases identify an unreleased build, but a stable catalog minimum denotes
    // the compatible model contract. A same-core prerelease therefore supports that contract.
    return current.is_prerelease() && !minimum.is_prerelease() &&
           current.without_suffixes() == minimum.without_suffixes();
  } catch (const semver::semver_exception&) {
    return false;
  }
}

AzureCatalogClient::AzureCatalogClient(const std::string& base_url,
                                       const std::string& filter_override,
                                       const IEpDetector& ep_detector,
                                       ILogger& logger,
                                       HttpPostResponseFn http_post,
                                       http::RetryConfig retry_config,
                                       std::shared_ptr<http::ModelHttpTransport> model_http_transport)
    : base_url_(base_url),
      ep_detector_(ep_detector),
      logger_(logger),
      http_post_response_(std::move(http_post)),
      retry_config_(retry_config) {
  auto parsed_filter = CreateModelFilter(filter_override);
  model_filter_ = std::move(parsed_filter.values);
  uses_legacy_foundry_local_filter_ = parsed_filter.uses_legacy_foundry_local_filter;
  if (!http_post_response_) {
    http_post_response_ = [transport = std::move(model_http_transport)](
                              const std::string& url, const std::string& body) {
      http::HttpRequestOptions options;
      options.user_agent = kUserAgent;
      options.headers["x-ms-use-full-service-contracts"] = "true";
      return transport ? transport->Request("POST", url, body, options)
                       : http::HttpPostWithResponse(url, body, options);
    };
  }
}

http::HttpResponse AzureCatalogClient::PostWithRetry(const std::string& body) {
  std::optional<http::HttpResponse> successful_response;
  http::RetryWithBackoff(
      [&]() -> http::RetryAttempt {
        http::HttpResponse response;
        try {
          response = http_post_response_(base_url_, body);
        } catch (const std::exception& exception) {
          return {http::RetryDecision::RetryTransient, {}, std::string("transport error: ") + exception.what()};
        }
        if (response.status >= 200 && response.status < 300) {
          successful_response = std::move(response);
          return {http::RetryDecision::Success, {}, {}};
        }

        return {IsRegionRetryableStatus(response.status) ? http::RetryDecision::RetryTransient
                                                         : http::RetryDecision::FailPermanent,
                {},
                http::DescribeFailure(response)};
      },
      retry_config_, logger_);
  return std::move(*successful_response);
}

std::vector<CatalogLocalModel> AzureCatalogClient::FetchFilterSet(const std::vector<CatalogFilter>& filters) {
  std::vector<CatalogLocalModel> models;
  std::optional<std::string> continuation_token;
  std::set<std::string> seen_continuation_tokens;

  while (true) {
    const std::string body = BuildRequestBody(filters, continuation_token);
    http::HttpResponse response = PostWithRetry(body);

    AzureCatalogResponse parsed;
    try {
      parsed = nlohmann::json::parse(response.body).get<AzureCatalogResponse>();
    } catch (const nlohmann::json::exception&) {
      FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL,
               "catalog response must be valid JSON with an array-valued 'value' or 'summaries' field");
    }
    if (parsed.skipped_record_count > 0) {
      const auto message = "catalog response skipped " + std::to_string(parsed.skipped_record_count) +
                           " of " + std::to_string(parsed.models.size() + parsed.skipped_record_count) +
                           " records due to malformed metadata";
      if (parsed.models.empty()) {
        FL_THROW(FOUNDRY_LOCAL_ERROR_INTERNAL, message + "; no valid records on non-empty page");
      }
      logger_.Log(LogLevel::Warning, message);
    }
    const auto detected_region = ExtractRegionFromResponse(response);
    for (auto& model : parsed.models) {
      model.detected_region = detected_region;
    }

    models.insert(models.end(), parsed.models.begin(), parsed.models.end());

    // A missing or empty continuation token means "done".
    if (parsed.continuation_token && !parsed.continuation_token->empty()) {
      if (!seen_continuation_tokens.insert(*parsed.continuation_token).second) {
        FL_THROW(FOUNDRY_LOCAL_ERROR_NETWORK,
                 "catalog response repeated continuation token: " + *parsed.continuation_token);
      }
      continuation_token = parsed.continuation_token;
    } else {
      break;
    }
  }

  return models;
}

std::vector<CatalogLocalModel> AzureCatalogClient::FetchAllModels() {
  std::vector<CatalogLocalModel> models;
  for (const auto& filters :
       BuildSearchFilters(ep_detector_, model_filter_, uses_legacy_foundry_local_filter_)) {
    auto page = FetchFilterSet(filters);
    models.insert(models.end(), std::make_move_iterator(page.begin()), std::make_move_iterator(page.end()));
  }

  return models;
}

std::vector<ModelInfo> AzureCatalogClient::FetchAllModelInfos() {
  return ToModelInfos(FetchAllModels(), uses_legacy_foundry_local_filter_);
}

std::vector<ModelInfo> AzureCatalogClient::FetchModelsByIds(
    const std::vector<std::string>& model_ids) {
  if (model_ids.empty()) {
    return {};
  }

  auto raw_models = FetchFilterSet(BuildModelIdFilters(model_ids));
  std::erase_if(raw_models, [this](const CatalogLocalModel& model) {
    return !MatchesConfiguredHistoricalScope(
        model, model_filter_, uses_legacy_foundry_local_filter_);
  });
  auto model_infos = ToModelInfos(raw_models, uses_legacy_foundry_local_filter_);
  std::erase_if(model_infos, [&model_ids](const ModelInfo& info) {
    return std::find(model_ids.begin(), model_ids.end(), info.model_id) == model_ids.end();
  });
  return model_infos;
}

std::vector<ModelInfo> AzureCatalogClient::FetchAllVersionsByAlias(
    const std::string& model_alias,
    const std::string& model_name,
    int max_versions) {
  // Historical versions may be archived and may predate systemCatalogData.
  // Query by the legacy tags alias while retaining the device/EP filters, then
  // validate the converted alias and optional variant name client-side.
  std::map<std::string, std::vector<ModelInfo>> versions_by_name;
  std::unordered_set<std::string> seen_model_ids;

  auto devices = ep_detector_.GetAvailableDevicesToEPs();
  if (devices.empty()) {
    devices.emplace("", std::vector<std::string>{});
  }

  for (const auto& [device, eps] : devices) {
    std::vector<CatalogFilter> filters{
        MakeFilter("type", {"models"}),
        MakeFilter("kind", {"Versioned"}),
        MakeFilter("annotations/tags/alias", {model_alias}),
    };
    if (!device.empty()) {
      filters.push_back(MakeFilter("properties/variantInfo/variantMetadata/device", {ToLower(device)}));
      filters.push_back(MakeFilter("properties/variantInfo/variantMetadata/executionProvider", eps));
    }

    if (!model_name.empty()) {
      filters.push_back(MakeFilter("name", {model_name}));
    }

    auto raw_models = FetchFilterSet(filters);
    std::erase_if(raw_models, [this](const CatalogLocalModel& model) {
      return !MatchesConfiguredHistoricalScope(
          model, model_filter_, uses_legacy_foundry_local_filter_);
    });
    auto infos = ToModelInfos(raw_models, uses_legacy_foundry_local_filter_);
    std::erase_if(infos, [](const ModelInfo& info) {
      const auto* minimum_version =
          info.GetPropertyStr(FOUNDRY_LOCAL_MODEL_PROP_MIN_FL_VERSION_STR);
      return minimum_version && !minimum_version->empty() &&
             !IsFoundryLocalVersionCompatible(FOUNDRY_LOCAL_VERSION, *minimum_version);
    });

    for (auto& info : infos) {
      if (info.alias != model_alias) {
        continue;
      }

      if (!model_name.empty() && info.name != model_name) {
        continue;
      }

      if (seen_model_ids.insert(info.model_id).second) {
        versions_by_name[info.name].push_back(std::move(info));
      }
    }
  }

  std::vector<ModelInfo> result;
  for (auto& [name, versions] : versions_by_name) {
    std::sort(versions.begin(), versions.end(), [](const ModelInfo& left, const ModelInfo& right) {
      if (left.version != right.version) {
        return left.version > right.version;
      }
      return left.model_id < right.model_id;
    });

    const auto count = max_versions > 0
                           ? std::min(versions.size(), static_cast<std::size_t>(max_versions))
                           : versions.size();
    result.insert(result.end(), std::make_move_iterator(versions.begin()),
                  std::make_move_iterator(versions.begin() + count));
  }

  return result;
}

std::unique_ptr<ICatalogClient> MakeCatalogClient(
    const std::string& base_url,
    const std::string& filter_override,
    const IEpDetector& ep_detector,
    ILogger& logger,
    const std::string& /*cache_directory*/) {
  return std::make_unique<AzureCatalogClient>(base_url, filter_override, ep_detector, logger);
}

}  // namespace fl
