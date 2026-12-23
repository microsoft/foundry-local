// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE
#include "service/request_lifetime.h"

#include "hosting/host_lifetime.h"
#include "service/handler_utils.h"
#include "util/string_utils.h"

#include <oatpp/network/tcp/Connection.hpp>

#include <algorithm>
#include <charconv>
#include <chrono>
#include <optional>
#include <stdexcept>
#include <string_view>

#ifdef _WIN32
#include <winsock2.h>
#else
#include <poll.h>
#include <sys/socket.h>
#endif

namespace fl {
namespace {

constexpr size_t kMaxChunkLine = 8192;
constexpr size_t kMaxChunkExtensions = 8192;
constexpr size_t kMaxTrailers = 8192;

void SkipWhitespace(std::string_view& text) {
  while (!text.empty() && (text.front() == ' ' || text.front() == '\t')) text.remove_prefix(1);
}

// RFC 9112 section 6.3: repeated and combined Content-Length values must all denote the same decimal number.
bool AddLengths(std::string_view values, std::optional<size_t>& length) {
  for (;;) {
    SkipWhitespace(values);
    size_t bytes = 0;
    const auto parsed = std::from_chars(values.data(), values.data() + values.size(), bytes);
    if (parsed.ec != std::errc{} || (length && *length != bytes)) return false;
    length = bytes;
    values.remove_prefix(static_cast<size_t>(parsed.ptr - values.data()));
    SkipWhitespace(values);
    if (values.empty()) return true;
    if (values.front() != ',') return false;
    values.remove_prefix(1);
  }
}

bool IsTokenChar(unsigned char c) {
  return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
         std::string_view("!#$%&'*+-.^_`|~").find(static_cast<char>(c)) != std::string_view::npos;
}

bool ConsumeToken(std::string_view& text) {
  const auto start = text.size();
  while (!text.empty() && IsTokenChar(text.front())) text.remove_prefix(1);
  return text.size() != start;
}

bool IsFieldByte(unsigned char c) {
  return c == '\t' || (c >= ' ' && c != 0x7f);
}

bool ConsumeExtensionValue(std::string_view& text) {
  if (!text.starts_with('"')) return ConsumeToken(text);
  text.remove_prefix(1);
  while (!text.empty()) {
    const char c = text.front();
    text.remove_prefix(1);
    if (c == '"') return true;
    if (!IsFieldByte(c)) return false;
    if (c == '\\') {
      if (text.empty() || !IsFieldByte(text.front())) return false;
      text.remove_prefix(1);
    }
  }
  return false;
}

bool ValidChunkExtensions(std::string_view text) {
  while (!text.empty()) {
    SkipWhitespace(text);
    if (!text.starts_with(';')) return false;
    text.remove_prefix(1);
    SkipWhitespace(text);
    if (!ConsumeToken(text)) return false;
    if (text.empty()) break;
    SkipWhitespace(text);
    if (text.empty()) return false;
    if (text.front() == '=') {
      text.remove_prefix(1);
      SkipWhitespace(text);
      if (!ConsumeExtensionValue(text)) return false;
    }
  }
  return true;
}

using InputStream = oatpp::data::stream::InputStream;
using WriteCallback = oatpp::data::stream::WriteCallback;

void ReadExact(InputStream& stream, char* data, v_buff_size count) {
  if (stream.readExactSizeDataSimple(data, count) != count) {
    throw std::invalid_argument("Incomplete HTTP request body");
  }
}

// The request stream is already buffered. Read delimiters exactly, leaving any pipelined request in that buffer.
std::string ReadChunkLine(InputStream& stream, size_t limit) {
  std::string line;
  for (;;) {
    char c;
    ReadExact(stream, &c, 1);
    if (c == '\r') {
      ReadExact(stream, &c, 1);
      if (c == '\n') return line;
      throw std::invalid_argument("Invalid HTTP chunk delimiter");
    }
    if (line.size() >= limit || !IsFieldByte(c)) {
      throw std::invalid_argument("Invalid or oversized HTTP chunk line");
    }
    line.push_back(c);
  }
}

void ReadTrailers(InputStream& stream) {
  size_t remaining = kMaxTrailers;
  while (remaining >= 2) {
    const auto line = ReadChunkLine(stream, remaining - 2);
    if (line.empty()) return;
    remaining -= line.size() + 2;
    std::string_view rest(line);
    if (!ConsumeToken(rest) || !rest.starts_with(':')) {
      throw std::invalid_argument("Invalid HTTP chunk trailer");
    }
    const auto name = ToLower(line.substr(0, line.size() - rest.size()));
    if (name == "content-length" || name == "transfer-encoding") {
      throw std::invalid_argument("Unexpected framing header in HTTP chunk trailer");
    }
  }
  throw std::invalid_argument("Oversized HTTP chunk trailers");
}

void ReadPayload(InputStream& stream, WriteCallback& sink, size_t bytes, bool* complete = nullptr) {
  char buffer[8192];
  while (bytes) {
    const auto count = static_cast<v_buff_size>((std::min)(bytes, sizeof(buffer)));
    ReadExact(stream, buffer, count);
    bytes -= static_cast<size_t>(count);
    // A field error in the last fixed-length buffer need not close a fully consumed connection.
    if (complete) *complete = bytes == 0;
    if (sink.writeExactSizeDataSimple(buffer, count) != count) {
      throw std::runtime_error("Could not deliver HTTP request data");
    }
  }
}

// oat++ 1.3.1 treats an invalid hex size as zero and premature EOF as FINISHED. Neither ends a valid message.
void ReadChunked(InputStream& stream, WriteCallback& sink, size_t remaining) {
  size_t extension_budget = kMaxChunkExtensions;
  for (;;) {
    const auto line = ReadChunkLine(stream, kMaxChunkLine);
    size_t bytes = 0;
    const auto end = line.data() + line.size();
    const auto parsed = std::from_chars(line.data(), end, bytes, 16);
    const std::string_view extensions(parsed.ptr, static_cast<size_t>(end - parsed.ptr));
    if (parsed.ec != std::errc{} || extensions.size() > extension_budget || !ValidChunkExtensions(extensions)) {
      throw std::invalid_argument("Invalid HTTP chunk size or extension");
    }

    extension_budget -= extensions.size();
    if (!bytes) {
      ReadTrailers(stream);
      return;
    }

    if (bytes > remaining) throw std::length_error("Request body too large");
    remaining -= bytes;
    ReadPayload(stream, sink, bytes);
    char delimiter[2];
    ReadExact(stream, delimiter, sizeof(delimiter));
    if (delimiter[0] != '\r' || delimiter[1] != '\n') {
      throw std::invalid_argument("Invalid HTTP chunk delimiter");
    }
  }
}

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

HttpRequestBody::HttpRequestBody(Handler::IncomingRequest& request) : request_(request) {
  std::optional<size_t> length;
  for (const auto& [name, value] : request.getHeaders().getAll()) {
    if (name == "Content-Length") {
      if (!AddLengths(value.std_str(), length)) {
        framing_error_ = "Invalid or conflicting Content-Length";
        return;
      }
    } else if (name == "Transfer-Encoding") {
      // Only a single chunked coding is supported, never a chain or a second copy.
      if (chunked_ || ToLower(Trim(value.std_str())) != "chunked") {
        framing_error_ = "Unsupported or repeated Transfer-Encoding";
        return;
      }
      chunked_ = true;
    } else if (name == "Content-Encoding") {
      framing_error_ = "Unsupported Content-Encoding";
      return;
    }
  }

  if (length && chunked_) {
    framing_error_ = "Conflicting Content-Length and Transfer-Encoding";
    return;
  }

  length_ = length.value_or(0);
  complete_ = !chunked_ && !length_;
}

void HttpRequestBody::Transfer(WriteCallback& sink, size_t max_bytes) {
  if (framing_error_) throw std::invalid_argument(framing_error_);
  if (length_ > max_bytes) throw std::length_error("Request body too large");
  if (complete_) return;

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

  const auto stream = request_.getBodyStream();
  if (chunked_) {
    ReadChunked(*stream, sink, max_bytes);
    complete_ = true;
  } else {
    ReadPayload(*stream, sink, length_, &complete_);
  }
}

std::shared_ptr<HttpRequestHandler::OutgoingResponse> HttpRequestBody::Reject(
    std::shared_ptr<HttpRequestHandler::OutgoingResponse> error) {
  if (complete_) {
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
