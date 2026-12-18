// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
#include "service/audio_transcriptions_handler.h"

#include "c_api_types.h"
#include "catalog.h"
#include "contracts/audio_transcriptions.h"
#include "inferencing/generative/audio/audio_session.h"
#include "inferencing/generative/audio/pcm_utils.h"
#include "inferencing/model_load_manager.h"
#include "inferencing/session/session_manager.h"
#include "inferencing/session/session_registration.h"
#include "items/audio_item.h"
#include "items/text_item.h"
#include "service/audio_transcription_form.h"
#include "service/web_service.h"
#include "telemetry/telemetry_action_tracker.h"
#include "util/string_utils.h"

#include <oatpp/network/tcp/Connection.hpp>

#include <algorithm>
#include <charconv>
#include <chrono>
#include <filesystem>
#include <fmt/format.h>
#include <fstream>
#include <string_view>
#include <thread>
#include <utility>

#ifdef _WIN32
#include <winsock2.h>
#else
#include <poll.h>
#include <sys/socket.h>
#endif

namespace fl {

namespace {

// oat++'s synchronous HTTP worker releases the response after send(). Half-close only then, so an in-flight
// upload cannot reset the connection before the peer sees the error (RFC 9112 section 9.6). The worker never
// parses another request on this connection. Bound both the bytes discarded and the time spent waiting for EOF.
struct RejectedUpload {
  std::shared_ptr<HttpRequestHandler::OutgoingResponse> response;
  std::shared_ptr<oatpp::network::tcp::Connection> connection;

  RejectedUpload(std::shared_ptr<HttpRequestHandler::OutgoingResponse> error,
                 std::shared_ptr<oatpp::network::tcp::Connection> tcp)
      : response(std::move(error)), connection(std::move(tcp)) {}

  ~RejectedUpload() {
#ifdef _WIN32
    const auto socket = static_cast<SOCKET>(connection->getHandle());
    if (::shutdown(socket, SD_SEND) != 0) return;
    WSAPOLLFD descriptor{socket, POLLRDNORM, 0};
#else
    const auto socket = static_cast<int>(connection->getHandle());
    if (::shutdown(socket, SHUT_WR) != 0) return;
    pollfd descriptor{socket, POLLIN, 0};
#endif
    using namespace std::chrono;
    const auto deadline = steady_clock::now() + seconds(2);
    // Allow one in-flight upload plus framing and a modest overrun, never an unbounded stream.
    size_t remaining = AudioTranscriptionForm::kMaxBodyBytes + 8 * 1024 * 1024;
    char buffer[32 * 1024];
    while (remaining > 0) {
      const auto wait = duration_cast<milliseconds>(deadline - steady_clock::now()).count();
      if (wait <= 0) break;
#ifdef _WIN32
      if (::WSAPoll(&descriptor, 1, static_cast<int>(wait)) <= 0) break;
#else
      if (::poll(&descriptor, 1, static_cast<int>(wait)) <= 0) break;
#endif
      const auto count = ::recv(socket, buffer, static_cast<int>((std::min)(remaining, sizeof(buffer))), 0);
      if (count <= 0) break;
      remaining -= static_cast<size_t>(count);
    }
  }
};

// Only return diagnostics known not to contain local paths, stack traces or input bytes.
std::pair<Status, std::string> AudioError(const std::exception& ex) {
  if (const auto* wav = dynamic_cast<const AudioInternal::InvalidWav*>(&ex)) {
    return {Status::CODE_400, wav->reason};
  }
  if (const auto* error = dynamic_cast<const fl::Exception*>(&ex)) {
    const auto status = StatusForException(*error);
    return {status, status.code == Status::CODE_400.code ? "Invalid audio request" : "Audio transcription failed"};
  }

  // GenAI exposes decoder failures as std::runtime_error with a component tag, not an error code.
  if (std::string_view(ex.what()).starts_with("[AudioDecoder]:")) {
    return {Status::CODE_400, "Could not decode audio. Provide a valid audio file supported by the selected model."};
  }

  return {Status::CODE_500, "Audio transcription failed"};
}

std::pair<Status, std::string> RecordAudioError(const std::exception& ex, ActionTracker* tracker, ILogger& logger) {
  auto error = AudioError(ex);
  if (error.first.code == Status::CODE_400.code) {
    if (tracker) {
      tracker->SetStatus(ActionStatus::kClientError);
    }
  } else {
    if (tracker) {
      tracker->RecordException(ex);
      // INVALID_USAGE can mean a model setup failure here, not bad audio.
      if (ActionStatusFromException(ex) == ActionStatus::kClientError) {
        tracker->SetStatus(ActionStatus::kFailure);
      }
    }

    logger.Log(LogLevel::Error, fmt::format("Audio transcription inference failed: {}", ex.what()));
  }

  return error;
}

}  // namespace

// ========================================================================
// AudioTranscriptionsHandler — POST /v1/audio/transcriptions
// ========================================================================

AudioTranscriptionsHandler::AudioTranscriptionsHandler(ServiceContext& ctx) : ctx_(ctx) {}

// --- Extracted steps ---

std::shared_ptr<HttpRequestHandler::OutgoingResponse> AudioTranscriptionsHandler::ParseAndValidateRequest(
    const IncomingRequest& request, AudioTranscriptionRequest& req, Request& session_request) {
  const auto header = request.getHeader("Content-Type");
  const auto media_type = header ? ToLower(Trim(header->substr(0, header->find(';')))) : "application/json";

  if (media_type == "multipart/form-data") {
    nlohmann::json fields;
    oatpp::String file;
    try {
      // transferBody sends 100 Continue. Reject known bad headers before inviting the client to upload.
      const auto boundary = multipart::Multipart::parseBoundaryFromHeaders(request.getHeaders());
      if (!boundary || boundary->empty()) {
        return ErrorResponse(Status::CODE_400, "Missing multipart boundary");
      }

      const auto length = request.getHeader("Content-Length");
      if (length) {
        uint64_t bytes = 0;
        const auto end = length->data() + length->size();
        const auto parsed = std::from_chars(length->data(), end, bytes);
        if (parsed.ec != std::errc{} || parsed.ptr != end || request.getHeader("Transfer-Encoding")) {
          return ErrorResponse(Status::CODE_400, "Invalid multipart Content-Length or conflicting framing");
        }
        if (bytes > AudioTranscriptionForm::kMaxBodyBytes) {
          return ErrorResponse(Status::CODE_413, AudioTranscriptionForm::kTooLarge);
        }
      } else if (!request.getHeader("Transfer-Encoding")) {
        return ErrorResponse(Status::CODE_400, "Missing multipart body");
      }

      AudioTranscriptionForm form(boundary);
      request.transferBody(&form);
      file = form.ReadFields(fields);
    } catch (const std::length_error& ex) {
      return ErrorResponse(Status::CODE_413, ex.what());
    } catch (const std::invalid_argument& ex) {
      return ErrorResponse(Status::CODE_400, "Invalid multipart request", ex.what());
    } catch (const std::runtime_error&) {
      return ErrorResponse(Status::CODE_400, "Invalid multipart request", "Check the boundary and form fields");
    }

    req = fields.get<AudioTranscriptionRequest>();
    session_request.AddOwnedItem(std::make_unique<TextItem>(fields.dump(), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON));
    session_request.AddOwnedItem(std::make_unique<AudioItem>(std::vector<uint8_t>(file->begin(), file->end())));
    return nullptr;
  }

  if (media_type != "application/json") {
    return ErrorResponse(Status::CODE_415,
                         "Expected multipart/form-data with 'file' or application/json with 'filename'");
  }

  auto body = request.readBodyToString();
  if (!body || body->empty()) {
    return ErrorResponse(Status::CODE_400, "Empty request body");
  }

  try {
    req = nlohmann::json::parse(*body).get<AudioTranscriptionRequest>();
  } catch (const nlohmann::json::parse_error&) {
    return ErrorResponse(Status::CODE_400, "Invalid JSON", "Use multipart/form-data for audio uploads");
  } catch (const nlohmann::json::exception&) {
    return ErrorResponse(Status::CODE_400, "Expected JSON with string fields 'model' and 'filename'");
  }

  if (req.model.empty()) {
    return ErrorResponse(Status::CODE_400, "Missing required field: model");
  }

  if (req.filename.empty()) {
    return ErrorResponse(Status::CODE_400, "Missing required field: filename");
  }

  std::error_code ec;
  if (req.filename.find('\0') != std::string::npos || !std::filesystem::is_regular_file(req.filename, ec) ||
      !std::ifstream(req.filename, std::ios::binary).good()) {
    return ErrorResponse(Status::CODE_400, "Audio file not found or unreadable",
                         "Provide a filename accessible to the server");
  }

  session_request.AddOwnedItem(std::make_unique<TextItem>(std::move(*body), FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON));
  return nullptr;
}

std::shared_ptr<HttpRequestHandler::OutgoingResponse> AudioTranscriptionsHandler::ResolveModel(
    const std::string& model_name, Model*& model, GenAIModelInstance*& loaded) {
  model = ctx_.catalog.GetModelVariant(model_name);
  if (!model) {
    return ErrorResponse(Status::CODE_404, "Model not found", "No model matching '" + model_name + "'");
  }

  loaded = ctx_.model_load_manager.GetLoadedModel(model->Id(), model->GetPath());
  if (!loaded) {
    return ErrorResponse(Status::CODE_400, "Model not loaded",
                         "Model '" + model_name + "' must be loaded before inference");
  }

  if (model->Info().task != "automatic-speech-recognition") {
    return ErrorResponse(Status::CODE_400, "Model does not support audio transcription",
                         "Model '" + model_name + "' has task '" + model->Info().task + "'");
  }

  return nullptr;
}

// --- Main handler ---

std::shared_ptr<HttpRequestHandler::OutgoingResponse> AudioTranscriptionsHandler::handle(
    const std::shared_ptr<IncomingRequest>& request) {
  auto route_ctx = InvocationContext::Direct(GetUserAgent(request));
  auto tracker = std::make_unique<ActionTracker>(Action::kOpenAIAudioTranscribe, ctx_.telemetry, route_ctx);

  AudioTranscriptionRequest req;
  Request session_request;
  if (auto err = ParseAndValidateRequest(*request, req, session_request)) {
    // oat++ 1.3.1 consults an explicit request Connection header before the response's close directive.
    request->putOrReplaceHeader("Connection", "close");
    err->putHeader("Connection", "close");
    tracker->SetStatus(ActionStatus::kClientError);
    auto tcp = std::dynamic_pointer_cast<oatpp::network::tcp::Connection>(request->getConnection());
    if (!tcp) return err;

    auto rejected = std::make_shared<RejectedUpload>(err, std::move(tcp));
    return std::shared_ptr<OutgoingResponse>(rejected, err.get());
  }

  bool stream = req.stream.value_or(false);

  ctx_.logger.Log(LogLevel::Debug,
                  fmt::format("HandleAudioTranscriptionRequest: model={} stream={}", req.model, stream));

  Model* model = nullptr;
  GenAIModelInstance* loaded = nullptr;
  if (auto err = ResolveModel(req.model, model, loaded)) {
    tracker->SetStatus(ActionStatus::kClientError);
    return err;
  }

  tracker->SetModelId(req.model);

  // The session and the inference it drives are indirect children of this route.
  auto session_ctx = route_ctx.AsIndirect();

  try {
    auto session = CreateSessionWithTelemetry<AudioSession>(*model, *loaded, ctx_, session_ctx);

    if (stream) {
      // The route action is recorded by the streaming thread on completion.
      return HandleStreaming(std::move(*session), std::move(session_request), std::move(tracker));
    } else {
      SessionRegistration reg(ctx_.session_manager, *session);
      auto response = HandleNonStreaming(*session, session_request);
      tracker->SetStatus(ResponseToActionStatus(response));
      return response;
    }
  } catch (const std::exception& ex) {
    const auto [status, message] = RecordAudioError(ex, tracker.get(), ctx_.logger);
    return ErrorResponse(status, message);
  } catch (...) {
    ctx_.logger.Log(LogLevel::Error, "Audio transcription failed with unknown exception type");
    return ErrorResponse(Status::CODE_500, "Inference failed", "Unknown error");
  }
}

// --- Inference dispatch ---

std::shared_ptr<HttpRequestHandler::OutgoingResponse> AudioTranscriptionsHandler::HandleNonStreaming(
    AudioSession& session, Request& session_request) {
  ctx_.logger.Log(LogLevel::Debug, "HandleNonStreaming: creating audio session request");

  fl::Response session_response;
  session.ProcessRequest(session_request, session_response);

  // AudioSession produces a single OPENAI_JSON-tagged TextItem with the AudioTranscriptionResponse.
  if (session_response.items.empty() || session_response.items[0]->type != FOUNDRY_LOCAL_ITEM_TEXT) {
    return ErrorResponse(Status::CODE_500, "Internal error", "Expected text response from audio session");
  }

  auto& text_item = static_cast<TextItem&>(*session_response.items[0]);

  if (text_item.text_type != FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON) {
    return ErrorResponse(Status::CODE_500, "Internal error", "Expected OPENAI_JSON response from audio session");
  }

  auto response_json = nlohmann::json::parse(text_item.text);

  return JsonResponse(Status::CODE_200, response_json);
}

std::shared_ptr<HttpRequestHandler::OutgoingResponse> AudioTranscriptionsHandler::HandleStreaming(
    AudioSession&& session, Request session_request, std::unique_ptr<ActionTracker> route_tracker) {
  auto body = std::make_shared<SseStreamBody>();
  auto stream = body->Stream();
  auto req = std::make_shared<Request>(std::move(session_request));
  stream->BindRequest(req);
  auto& logger = ctx_.logger;
  auto& tracker = ctx_.thread_tracker;

  tracker.Start([bg_session = std::move(session), stream, &logger, req,
                 route_tracker = std::move(route_tracker),
                 &session_manager = ctx_.session_manager]() mutable {
    try {
      // Register inside the try so a shutdown rejection (Register throws) is reported as a stream error
      // instead of escaping this raw std::thread and calling std::terminate.
      SessionRegistration reg(session_manager, bg_session);

      fl::Response bg_response;

      // Callback receives OPENAI_JSON-tagged TextItem chunks from AudioSession — just wrap in SSE framing.
      Session::StreamingCallbackFn callback_fn = [&](flStreamingCallbackData event, void*) -> int {
        fl::ItemQueue* queue = reinterpret_cast<fl::ItemQueue*>(event.item_queue);
        auto item = queue->TryPop();
        if (!item) {
          return 0;
        }

        if (item->type == FOUNDRY_LOCAL_ITEM_TEXT) {
          auto& text_item = static_cast<fl::TextItem&>(*item);
          stream->Push("data: " + text_item.text + "\n\n");
        } else {
          logger.Log(LogLevel::Error,
                     fmt::format("Unexpected item type {} in audio streaming callback",
                                 static_cast<int>(item->type)));
        }

        return 0;
      };

      bg_session.SetStreamingCallback(callback_fn);
      if (stream->IsDisconnected()) {
        route_tracker->SetStatus(ActionStatus::kCanceled);
        stream->Finish();
        reg.Release();
        return;
      }

      bg_session.ProcessRequest(*req, bg_response);

      // Send terminal event
      stream->Push("data: [DONE]\n\n");

      if (route_tracker) {
        route_tracker->SetStatus(ActionStatus::kSuccess);
      }
    } catch (const std::exception& ex) {
      // Push error to stream so client doesn't hang
      const auto [status, message] = RecordAudioError(ex, route_tracker.get(), logger);
      nlohmann::json error = {{"error", {{"message", message}, {"type", ErrorTypeForStatus(status)}}}};
      stream->Push("data: " + error.dump() + "\n\n");
    }

    stream->Finish();
  });

  auto response = oatpp::web::protocol::http::outgoing::Response::createShared(Status::CODE_200, body);
  response->putHeader("Content-Type", "text/event-stream");
  response->putHeader("Cache-Control", "no-cache");
  return response;
}

// ========================================================================
// Factory function
// ========================================================================

std::shared_ptr<oatpp::web::server::HttpRequestHandler> CreateAudioTranscriptionsHandler(ServiceContext& ctx) {
  return std::make_shared<AudioTranscriptionsHandler>(ctx);
}

}  // namespace fl

#endif  // FOUNDRY_LOCAL_HAS_WEB_SERVICE
