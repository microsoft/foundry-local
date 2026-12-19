// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
#include "service/request_lifetime.h"

#include "hosting/host_lifetime.h"
#include "service/handler_utils.h"
#include "util/string_utils.h"

#include <oatpp/network/tcp/Connection.hpp>
#include <oatpp/web/protocol/http/encoding/Chunked.hpp>

#include <algorithm>
#include <charconv>
#include <chrono>

#ifdef _WIN32
#include <winsock2.h>
#else
#include <poll.h>
#include <sys/socket.h>
#endif

namespace fl {
namespace {

// oat++ 1.3.1 also returns FINISHED on premature socket EOF. Only a finish while processing actual input
// means the decoder consumed the terminal chunk. transfer() itself returns a byte count even on decoder errors.
class CheckedChunkDecoder final : public oatpp::web::protocol::http::encoding::DecoderChunked {
 public:
  v_int32 iterate(oatpp::data::buffer::InlineReadData& input, oatpp::data::buffer::InlineReadData& output) override {
    const auto result = DecoderChunked::iterate(input, output);
    complete = result == Error::FINISHED && input.currBufferPtr != nullptr;
    return result;
  }

  bool complete = false;
};

class BodySink final : public oatpp::data::stream::WriteCallback {
 public:
  BodySink(oatpp::data::stream::WriteCallback& sink, size_t limit, size_t length, bool& complete)
      : sink_(sink), limit_(limit), length_(length), complete_(complete) {}

  oatpp::v_io_size write(const void* data, v_buff_size count, oatpp::async::Action& action) override {
    const auto size = static_cast<size_t>(count);
    if (size > limit_ - received_) {
      throw std::length_error("Request body too large");
    }

    received_ += size;
    // A parser may reject a field in the final fixed-size buffer. We have already read those bytes.
    complete_ = received_ == length_;
    return sink_.write(data, count, action);
  }

 private:
  oatpp::data::stream::WriteCallback& sink_;
  size_t limit_;
  size_t length_;
  bool& complete_;
  size_t received_ = 0;
};

// The synchronous worker releases the response after send(). Half-close only then, so an in-flight upload
// cannot reset the connection before the peer sees the error (RFC 9112 section 9.6).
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
    size_t remaining = 72 * 1024 * 1024;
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

struct AdmittedResponse {
  std::shared_ptr<void> work;
  std::shared_ptr<HttpRequestHandler::OutgoingResponse> response;
};

class SharedHostHandler final : public HttpRequestHandler {
 public:
  SharedHostHandler(std::shared_ptr<HttpRequestHandler> handler, std::shared_ptr<hosting::HostLifetime> lifetime)
      : handler_(std::move(handler)), lifetime_(std::move(lifetime)) {}

  std::shared_ptr<OutgoingResponse> handle(const std::shared_ptr<IncomingRequest>& request) override {
    auto admission = lifetime_->TryAdmitHttpWork(std::chrono::steady_clock::now());
    if (!admission) {
      return ErrorResponse(Status::CODE_503, "Shared host has no active sponsoring SDK manager or is stopping HTTP");
    }

    auto work = std::make_shared<hosting::HostLifetime::WorkGuard>(std::move(admission));
    HttpRequestLifetime scope(work);
    auto retained = std::make_shared<AdmittedResponse>();
    retained->work = std::move(work);
    retained->response = handler_->handle(request);
    // Keep the original response, including body/headers/bundle, through synchronous or asynchronous delivery.
    return std::shared_ptr<OutgoingResponse>(retained, retained->response.get());
  }

 private:
  const std::shared_ptr<HttpRequestHandler> handler_;
  const std::shared_ptr<hosting::HostLifetime> lifetime_;
};

}  // namespace

void HttpRequestBody::Transfer(oatpp::data::stream::WriteCallback& sink, size_t max_bytes) {
  const auto length = request_.getHeader("Content-Length");
  const auto encoding = request_.getHeader("Transfer-Encoding");
  if (request_.getHeader("Content-Encoding") || (encoding && (length || ToLower(Trim(*encoding)) != "chunked"))) {
    throw std::invalid_argument("Unsupported or conflicting HTTP body framing");
  }

  size_t bytes = 0;
  if (length) {
    const auto end = length->data() + length->size();
    const auto parsed = std::from_chars(length->data(), end, bytes);
    if (parsed.ec != std::errc{} || parsed.ptr != end) {
      throw std::invalid_argument("Invalid Content-Length");
    }
    if (bytes > max_bytes) {
      throw std::length_error("Request body too large");
    }
  }

  if (!encoding && !bytes) {
    complete_ = true;
    return;
  }

  // Keep header-only rejections ahead of 100 Continue, just like SimpleBodyDecoder.
  const auto expect = request_.getHeader("Expect");
  if (expect && ToLower(Trim(*expect)) == "100-continue") {
    constexpr std::string_view message = "HTTP/1.1 100 Continue\r\n\r\n";
    const auto connection = request_.getConnection();
    constexpr auto count = static_cast<v_buff_size>(message.size());
    if (!connection || connection->writeExactSizeDataSimple(message.data(), count) != count) {
      throw std::runtime_error("Could not send 100 Continue");
    }
  }

  char buffer[8192];
  const auto stream = request_.getBodyStream();
  BodySink bounded(sink, max_bytes, bytes, complete_);
  if (encoding) {
    CheckedChunkDecoder decoder;
    oatpp::data::stream::transfer(stream, &bounded, 0, buffer, sizeof(buffer), &decoder);
    complete_ = decoder.complete;
  } else {
    oatpp::data::stream::transfer(stream, &bounded, static_cast<oatpp::v_io_size>(bytes), buffer, sizeof(buffer));
  }

  if (!complete_) {
    throw std::invalid_argument("Incomplete HTTP request body");
  }
}

std::shared_ptr<HttpRequestHandler::OutgoingResponse> HttpRequestBody::Reject(
    std::shared_ptr<HttpRequestHandler::OutgoingResponse> error) {
  const auto length = request_.getHeader("Content-Length");
  if (complete_ || (!request_.getHeader("Transfer-Encoding") && (!length || *length == "0"))) {
    return error;
  }

  // oat++ 1.3.1 prioritizes an explicit request keep-alive over a response close directive.
  request_.putOrReplaceHeader("Connection", "close");
  error->putHeader("Connection", "close");
  auto tcp = std::dynamic_pointer_cast<oatpp::network::tcp::Connection>(request_.getConnection());
  if (!tcp) return error;

  auto rejected = std::make_shared<RejectedUpload>(error, std::move(tcp));
  return std::shared_ptr<HttpRequestHandler::OutgoingResponse>(rejected, error.get());
}

std::shared_ptr<HttpRequestHandler> WithSharedHostAdmission(std::shared_ptr<HttpRequestHandler> handler,
                                                            std::shared_ptr<hosting::HostLifetime> lifetime) {
  return lifetime ? std::make_shared<SharedHostHandler>(std::move(handler), std::move(lifetime)) : std::move(handler);
}

}  // namespace fl
#endif
