// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
// Tests for the oatpp web service handlers.

#ifdef FOUNDRY_LOCAL_HAS_WEB_SERVICE

#include "catalog.h"
#include "catalog/non_generative_package.h"
#include "contracts/tool_definitions.h"
#include "ep_detection/ep_detector.h"
#include "http/http_client.h"
#include "inferencing/generative/chat/chat_session.h"
#include "inferencing/generative/genai_model_instance.h"
#include "inferencing/generative/openresponses/response_store.h"
#include "inferencing/model_load_manager.h"
#include "inferencing/predictive/non_generative_session.h"
#include "inferencing/session/session_manager.h"
#include "internal_api/test_helpers.h"
#include "internal_api/test_model_cache.h"
#include "internal_api/toolcalling/coding_agent_tools_fixture.h"
#include "internal_api/web_service_test_helpers.h"
#include "utils/safe_getenv.h"
#include "logger.h"
#include "manager.h"
#include "model.h"
#include "model_info.h"
#include "service/audio_transcriptions_handler.h"
#include "service/handler_utils.h"
#include "service/non_streaming_disconnect_monitor.h"
#include "service/web_service.h"
#include "util/path_safety.h"
#include "util/scope_guard.h"
#include "util/utf8_path.h"
#include "utils/temp_path.h"

#include <foundry_local/foundry_local_c.h>
#include <ort_genai_c.h>
#include <foundry_local/foundry_local_cpp.h>

#include <gtest/gtest.h>
#include <nlohmann/json.hpp>
#include <oatpp/core/data/stream/BufferStream.hpp>
#include <oatpp/network/virtual_/Socket.hpp>
#include <oatpp/web/protocol/http/incoming/SimpleBodyDecoder.hpp>
#include <oatpp/web/protocol/http/utils/CommunicationUtils.hpp>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <mutex>
#include <optional>
#include <semaphore>
#include <sstream>
#include <string>
#include <thread>
#include <tuple>
#include <vector>

#ifndef _WIN32
#include <netinet/in.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

#include <httplib.h>

using namespace fl;
using json = nlohmann::json;

namespace {

constexpr const char* kResponseStoreTestModelAlias = "response-store-test-model";
constexpr const char* kCodingTestModelAlias = "coding-test-model";

class CpuCudaEpDetector : public IEpDetector {
 public:
  std::map<std::string, std::vector<std::string>>
  GetAvailableDevicesToEPs() const override {
    return {{"CPU", {"CPUExecutionProvider"}},
            {"GPU", {"CUDAExecutionProvider"}}};
  }

  std::vector<ExecutionTarget> GetExecutionTargets() const override {
    return {{"CPUExecutionProvider", 0, "CPU", {}}, {"CUDAExecutionProvider", 0, "GPU", {}}};
  }

  bool PrepareForModelLoad(std::string_view ep_name) override {
    prepared = std::string(ep_name);
    return true;
  }

  std::string prepared;
};

TEST(HttpUserAgentTest, KeepsOnlyKnownProductAndNumericReleaseVersion) {
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1.2.3"), "foundry-local-cpp/1.2.3");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-python/0.6"), "foundry-local-python/0.6");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-core/1"), "foundry-local-core/1");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-csharp/1.2"), "foundry-local-csharp/1.2");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-js/1.2"), "foundry-local-js/1.2");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-rust/1.2"), "foundry-local-rust/1.2");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-js/2.0.0-dev.0"), "foundry-local-js/2.0.0");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-python/2.0.0.dev0"), "foundry-local-python/2.0.0");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-csharp/2.0.0-rc1"), "foundry-local-csharp/2.0.0");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/0.5.0-dev.local.20260924"), "foundry-local-cpp/0.5.0");
  EXPECT_EQ(SafeHttpUserAgent(""), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("telemetry-test-client"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1.0 customer@example.com"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1.0/secret"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1.0-secret"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1.0-dev.1234private"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/1..2"), "unknown-http-client");
  EXPECT_EQ(SafeHttpUserAgent("foundry-local-cpp/" + std::string(1024 * 1024, '1')), "unknown-http-client");
}

class WebUsageTelemetry : public TelemetryLogger {
 public:
  WebUsageTelemetry() : TelemetryLogger("test", fl::test::NullLog()) {}

  struct ActionCall {
    Action action;
    ActionStatus status;
    InvocationContext context;
    std::string model_id;
  };
  struct Snapshot {
    std::vector<ActionCall> actions;
    std::vector<ModelUsageInfo> models;
    std::vector<Action> exceptions;
  };

  void RecordAction(Action action, ActionStatus status, const InvocationContext& context,
                    int64_t /*duration_ms*/, const std::string& model_id) override {
    std::lock_guard<std::mutex> lock(mutex_);
    events_.actions.push_back({action, status, context, model_id});
  }

  void RecordModelUsage(const ModelUsageInfo& usage) override {
    std::lock_guard<std::mutex> lock(mutex_);
    events_.models.push_back(usage);
  }

  void RecordException(Action action, const std::exception&, const InvocationContext&) override {
    std::lock_guard<std::mutex> lock(mutex_);
    events_.exceptions.push_back(action);
  }

  Snapshot Events() const {
    std::lock_guard<std::mutex> lock(mutex_);
    return events_;
  }

 private:
  mutable std::mutex mutex_;
  Snapshot events_;
};

class WebTestSessionManager : public SessionManager {
 public:
  using SessionManager::SessionManager;

  void Register(Session& session) override {
    SessionManager::Register(session);
    std::lock_guard lock(disconnect_mutex_);
    disconnect_client_.reset();
  }

  void ResetClientOnNextRegistration(std::shared_ptr<oatpp::network::tcp::Connection> client) {
    std::lock_guard lock(disconnect_mutex_);
    disconnect_client_ = std::move(client);
  }

 private:
  std::mutex disconnect_mutex_;
  std::shared_ptr<oatpp::network::tcp::Connection> disconnect_client_;
};

std::string TestHttpGet(const std::string& url, const std::string& user_agent = "") {
  http::HttpRequestOptions options;
  options.user_agent = user_agent;
  options.close_connection = true;
  return http::HttpGet(url, options);
}

std::string TestHttpPost(const std::string& url, const std::string& json_body,
                         const std::string& user_agent = "",
                         std::chrono::milliseconds timeout = std::chrono::seconds(30)) {
  http::HttpRequestOptions options;
  options.user_agent = user_agent;
  options.close_connection = true;
  options.timeout = timeout;
  return http::HttpPost(url, json_body, options);
}

std::string TestHttpDelete(const std::string& url, const std::string& user_agent = "") {
  http::HttpRequestOptions options;
  options.user_agent = user_agent;
  options.close_connection = true;
  return http::HttpDelete(url, options);
}

}  // namespace

class NonStreamingDisconnectMonitorTest : public ::testing::Test {
 protected:
  using Socket = decltype(::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP));

  void SetUp() override {
#ifdef _WIN32
    WSADATA winsock{};
    ASSERT_EQ(::WSAStartup(MAKEWORD(2, 2), &winsock), 0);
#endif
    const auto listener_socket = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    ASSERT_NE(listener_socket, static_cast<Socket>(-1));
    auto listener = std::make_shared<oatpp::network::tcp::Connection>(listener_socket);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    ASSERT_EQ(::bind(listener_socket, reinterpret_cast<sockaddr*>(&address), sizeof(address)), 0);
    ASSERT_EQ(::listen(listener_socket, 1), 0);
#ifdef _WIN32
    int address_length = sizeof(address);
#else
    socklen_t address_length = sizeof(address);
#endif
    ASSERT_EQ(::getsockname(listener_socket, reinterpret_cast<sockaddr*>(&address), &address_length), 0);
    const auto client_socket = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    ASSERT_NE(client_socket, static_cast<Socket>(-1));
    client_ = std::make_shared<oatpp::network::tcp::Connection>(client_socket);
    ASSERT_EQ(::connect(client_socket, reinterpret_cast<sockaddr*>(&address), sizeof(address)), 0);
    const auto server_socket = ::accept(listener_socket, nullptr, nullptr);
    ASSERT_NE(server_socket, static_cast<Socket>(-1));
    server_ = std::make_shared<oatpp::network::tcp::Connection>(server_socket);
  }

  void TearDown() override {
    server_.reset();
    client_.reset();
#ifdef _WIN32
    ::WSACleanup();
#endif
  }

  void ResetClient() {
    linger abortive_close{1, 0};
    ASSERT_EQ(::setsockopt(static_cast<Socket>(client_->getHandle()), SOL_SOCKET, SO_LINGER,
                           reinterpret_cast<const char*>(&abortive_close), sizeof(abortive_close)),
              0);
    client_.reset();
  }

  std::shared_ptr<oatpp::network::tcp::Connection> client_;
  std::shared_ptr<oatpp::network::tcp::Connection> server_;
};

TEST_F(NonStreamingDisconnectMonitorTest, CancelsWhenClientResetsWithoutConsumingBufferedInput) {
  Request request;
  ASSERT_TRUE(request.TryBegin());
  NonStreamingDisconnectMonitor monitor(server_, request);
  ASSERT_EQ(::send(static_cast<Socket>(client_->getHandle()), "x", 1, 0), 1);
  std::this_thread::sleep_for(std::chrono::milliseconds(150));
  EXPECT_FALSE(request.IsCancellationRequested());
  char byte = 0;
  ASSERT_EQ(::recv(static_cast<Socket>(server_->getHandle()), &byte, 1, MSG_PEEK), 1);
  EXPECT_EQ(byte, 'x');

  ResetClient();
  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
  while (!request.IsCancellationRequested() && std::chrono::steady_clock::now() < deadline) {
    std::this_thread::sleep_for(std::chrono::milliseconds(10));
  }

  EXPECT_TRUE(monitor.Stop());
  EXPECT_TRUE(request.IsCancellationRequested());
#ifndef _WIN32
  ASSERT_EQ(::recv(static_cast<Socket>(server_->getHandle()), &byte, 1, MSG_PEEK), 1);
  EXPECT_EQ(byte, 'x');
#endif
}

TEST_F(NonStreamingDisconnectMonitorTest, CompletingRequestDoesNotCancelIt) {
  Request request;
  NonStreamingDisconnectMonitor monitor(server_, request);
  EXPECT_FALSE(monitor.Stop());
  ResetClient();
  EXPECT_FALSE(monitor.Stop());
  EXPECT_FALSE(request.IsCancellationRequested());
}

TEST_F(NonStreamingDisconnectMonitorTest, StopDetectsResetAfterLastWorkerPoll) {
  Request request;
  ASSERT_TRUE(request.TryBegin());
  NonStreamingDisconnectMonitor monitor(server_, request);
  ResetClient();
  fd_set readable;
  FD_ZERO(&readable);
  const auto server_socket = static_cast<Socket>(server_->getHandle());
  FD_SET(server_socket, &readable);
  timeval timeout{2, 0};
  ASSERT_EQ(::select(static_cast<int>(server_socket) + 1, &readable, nullptr, nullptr, &timeout), 1);
  EXPECT_TRUE(monitor.Stop());
  EXPECT_TRUE(request.IsCancellationRequested());
}

class NonStreamingHalfCloseTest : public NonStreamingDisconnectMonitorTest,
                                  public ::testing::WithParamInterface<bool> {};

TEST_P(NonStreamingHalfCloseTest, PreservesResponseWithOrWithoutBufferedInput) {
  Request request;
  ASSERT_TRUE(request.TryBegin());
  NonStreamingDisconnectMonitor monitor(server_, request);
  if (GetParam()) {
    ASSERT_EQ(::send(static_cast<Socket>(client_->getHandle()), "x", 1, 0), 1);
  }

#ifdef _WIN32
  ASSERT_EQ(::shutdown(static_cast<Socket>(client_->getHandle()), SD_SEND), 0);
#else
  ASSERT_EQ(::shutdown(static_cast<Socket>(client_->getHandle()), SHUT_WR), 0);
#endif
  std::this_thread::sleep_for(std::chrono::milliseconds(150));
  EXPECT_FALSE(monitor.Stop());
  EXPECT_FALSE(request.IsCancellationRequested());
}

INSTANTIATE_TEST_SUITE_P(Tcp, NonStreamingHalfCloseTest, ::testing::Bool());

// ========================================================================
// Test fixture — starts a real web service on an ephemeral port
// ========================================================================

class WebServiceTest : public ::testing::Test {
 protected:
  static void SetUpTestSuite() {
    logger_ = std::make_unique<StderrLogger>();
    ep_detector_ = std::make_unique<CpuCudaEpDetector>();
    model_load_manager_ = std::make_unique<ModelLoadManager>(*ep_detector_, *logger_);
    session_manager_ = std::make_unique<WebTestSessionManager>(*logger_);
    telemetry_ = std::make_unique<WebUsageTelemetry>();
    public_catalog_ = std::make_unique<test::MockCatalog>();
    local_catalog_ = std::make_unique<test::MockCatalog>();

    // Populate with test models
    public_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo("alpha-model", "acme-corp"), "",
        svc_.download_manager, svc_.model_load_manager));
    public_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo("beta-model", "contoso"), "",
        svc_.download_manager, svc_.model_load_manager));

    const auto loadable_model_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
    ASSERT_TRUE(std::filesystem::exists(loadable_model_path))
        << "Expected loadable test model at " << loadable_model_path;
    public_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo(test::kLoadableTestModelAlias, "microsoft"),
        loadable_model_path,
        svc_.download_manager,
        *model_load_manager_));

    const auto response_store_model_path = test::GetTestDataModelPath("tiny-paged-attention");
    ASSERT_TRUE(std::filesystem::exists(response_store_model_path))
        << "Expected response store test model at " << response_store_model_path;
    public_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo(kResponseStoreTestModelAlias, "microsoft"),
        response_store_model_path,
        svc_.download_manager,
        *model_load_manager_));
    public_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo(kCodingTestModelAlias, "microsoft", "coding"),
        response_store_model_path, svc_.download_manager, *model_load_manager_));
    local_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo(kCodingTestModelAlias, "local-owner", "coding"),
        response_store_model_path, svc_.download_manager, *model_load_manager_));

    local_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo("alpha-model", "local-owner"),
        loadable_model_path,
        svc_.download_manager,
        *model_load_manager_));
    local_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo("local-model", "local-owner"), "",
        svc_.download_manager, svc_.model_load_manager));
    local_catalog_->AddModel(Model::FromModelInfo(
        test::MakeTestModelInfo(kResponseStoreTestModelAlias, "local-owner"),
        response_store_model_path,
        svc_.download_manager,
        *model_load_manager_));

    service_ = std::make_unique<WebService>(*public_catalog_, *local_catalog_, *logger_, "/tmp/test-cache",
                                            *model_load_manager_, *session_manager_, *telemetry_, []() {});
    auto urls = service_->Start({"http://127.0.0.1:0"});
    ASSERT_EQ(urls.size(), 1u);
    base_url_ = urls[0];
  }

  static void TearDownTestSuite() {
    if (service_) {
      service_->Stop();
    }
    service_.reset();
    local_catalog_.reset();
    public_catalog_.reset();
    session_manager_.reset();
    telemetry_.reset();
    model_load_manager_.reset();
    ep_detector_.reset();
    logger_.reset();
  }

  // Convenience: GET a path and parse the response as JSON.
  json Get(const std::string& path) {
    auto body = TestHttpGet(base_url_ + path);
    return json::parse(body);
  }

  static NonGenerativePackageMetadata AddLocalPackage(
      const std::filesystem::path& path) {
    auto package = ReadNonGenerativePackage(path);
    if (!package) throw std::runtime_error("test package metadata is missing");
    const auto separator = package->model_id.rfind(':');
    ModelInfo info;
    info.model_id = package->model_id;
    info.name = package->model_id.substr(0, separator);
    info.version = std::stoi(package->model_id.substr(separator + 1));
    info.alias = package->alias;
    info.task = package->task;
    info.execution_provider = package->execution_provider;
    info.SetPropertyStr(FOUNDRY_LOCAL_MODEL_PROP_TASK_STR, package->task);
    info.SetPropertyStr(FOUNDRY_LOCAL_MODEL_PROP_EP_STR,
                        package->execution_provider);
    local_catalog_->AddModel(Model::FromLocalRegistration(
        std::move(info), path.string(), svc_.download_manager,
        *model_load_manager_));
    return *package;
  }

  static std::unique_ptr<test::MockCatalog> public_catalog_;
  static std::unique_ptr<test::MockCatalog> local_catalog_;
  static std::unique_ptr<CpuCudaEpDetector> ep_detector_;
  static std::unique_ptr<StderrLogger> logger_;
  static std::unique_ptr<ModelLoadManager> model_load_manager_;
  static std::unique_ptr<WebTestSessionManager> session_manager_;
  static std::unique_ptr<WebUsageTelemetry> telemetry_;
  static std::unique_ptr<WebService> service_;
  static std::string base_url_;
  static inline fl::test::FakeServiceBindings svc_;
};

// Static member definitions
std::unique_ptr<test::MockCatalog> WebServiceTest::public_catalog_;
std::unique_ptr<test::MockCatalog> WebServiceTest::local_catalog_;
std::unique_ptr<CpuCudaEpDetector> WebServiceTest::ep_detector_;
std::unique_ptr<StderrLogger> WebServiceTest::logger_;
std::unique_ptr<ModelLoadManager> WebServiceTest::model_load_manager_;
std::unique_ptr<WebTestSessionManager> WebServiceTest::session_manager_;
std::unique_ptr<WebUsageTelemetry> WebServiceTest::telemetry_;
std::unique_ptr<WebService> WebServiceTest::service_;
std::string WebServiceTest::base_url_;

// ========================================================================
// GET /status
// ========================================================================

TEST_F(WebServiceTest, StatusAdvertisesArtifactQualifiedModelManagementAsBoolean) {
  const auto body = Get("/status");
  ASSERT_TRUE(body.contains("artifact_qualified_model_management"));
  const auto& capability = body.at("artifact_qualified_model_management");
  ASSERT_TRUE(capability.is_boolean());
  EXPECT_TRUE(capability.get<bool>());
}

TEST_F(WebServiceTest, StatusReturnsModelCachePath) {
  auto j = Get("/status");

  EXPECT_EQ(j["modelCachePath"], "/tmp/test-cache")
      << "Response: " << j.dump(2);
}

TEST_F(WebServiceTest, StatusReturnsEndpoints) {
  auto j = Get("/status");

  ASSERT_TRUE(j.contains("endpoints")) << "Response: " << j.dump(2);
  ASSERT_TRUE(j["endpoints"].is_array()) << "Response: " << j.dump(2);
  EXPECT_GE(j["endpoints"].size(), 1u)
      << "Expected at least one endpoint. Response: " << j.dump(2);

  // The endpoint should match our base_url_
  bool found = false;
  for (const auto& ep : j["endpoints"]) {
    if (ep.get<std::string>() == base_url_) {
      found = true;
      break;
    }
  }

  EXPECT_TRUE(found) << "Expected base_url '" << base_url_
                     << "' in endpoints. Response: " << j.dump(2);
}

// ========================================================================
// GET /models/loaded
// ========================================================================

TEST_F(WebServiceTest, LoadedModelsReturnsEmptyWhenNoneLoaded) {
  auto j = Get("/models/loaded");

  ASSERT_TRUE(j.is_array()) << "Response: " << j.dump(2);
  EXPECT_EQ(j.size(), 0u) << "Expected empty array. Response: " << j.dump(2);
}

TEST_F(WebServiceTest, LoadedModelsReturnsModelIds) {
  auto* model = public_catalog_->GetModel(test::kLoadableTestModelAlias);
  ASSERT_NE(model, nullptr);
  ASSERT_TRUE(model->IsCached());

  auto load_result = Get(std::string("/models/load/") + test::kLoadableTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << "Response: " << load_result.dump(2);

  auto j = Get("/models/loaded");

  ASSERT_TRUE(j.is_array()) << "Response: " << j.dump(2);
  EXPECT_EQ(j.size(), 1u) << "Response: " << j.dump(2);
  EXPECT_EQ(j[0].get<std::string>(), std::string(test::kLoadableTestModelAlias) + ":1")
      << "Response: " << j.dump(2);
}

// ========================================================================
// GET /models/load/{name}
// ========================================================================

TEST_F(WebServiceTest, LoadModelReturnsNotFoundForUnknownModel) {
  // "nonexistent" is not in the catalog
  EXPECT_THROW(TestHttpGet(base_url_ + "/models/load/nonexistent"),
               std::exception);
}

TEST_F(WebServiceTest, LoadModelReturnsBadRequestWhenNotCached) {
  // "alpha-model" exists but is not cached (IsCached() == false)
  // The handler should return 400 or a non-success status.
  // WinHTTP throws on non-2xx responses.
  EXPECT_THROW(TestHttpGet(base_url_ + "/models/load/alpha-model"),
               std::exception);
}

// ========================================================================
// GET /models/unload/{name}
// ========================================================================

TEST_F(WebServiceTest, UnloadModelReturnsNotFoundForUnknownModel) {
  EXPECT_THROW(TestHttpGet(base_url_ + "/models/unload/nonexistent"),
               std::exception);
}

TEST_F(WebServiceTest, UnloadModelReturnsNotLoadedStatus) {
  // Model exists but is not loaded — handler should return 200 with "not_loaded"
  auto j = Get("/models/unload/alpha-model");

  EXPECT_EQ(j["status"], "not_loaded") << "Response: " << j.dump(2);
}

TEST_F(WebServiceTest, UnloadModelReturnsUnloadedStatusForLoadedModel) {
  auto* model = public_catalog_->GetModel(test::kLoadableTestModelAlias);
  ASSERT_NE(model, nullptr);
  ASSERT_TRUE(model->IsCached());

  auto load_result = Get(std::string("/models/load/") + test::kLoadableTestModelAlias);
  auto status = load_result["status"].get<std::string>();
  ASSERT_TRUE(status == "loaded" || status == "already_loaded") << "Response: " << load_result.dump(2);
  ASSERT_TRUE(model->IsLoaded());

  auto j = Get(std::string("/models/unload/") + test::kLoadableTestModelAlias);

  EXPECT_EQ(j["status"], "unloaded") << "Response: " << j.dump(2);
  EXPECT_FALSE(model->IsLoaded());
}

// ========================================================================
// Model management — exact IDs and aliases in both catalog scopes
// ========================================================================

class WebServiceModelManagementTest : public ::testing::TestWithParam<bool> {
 protected:
  void SetUp() override {
    const auto model_path = test::GetTestDataModelPath("tiny-paged-attention");
    ASSERT_TRUE(std::filesystem::exists(model_path)) << model_path;
    auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
    catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo("shared-model"), model_path,
                                          bindings_.download_manager, bindings_.model_load_manager));

    auto info = test::MakeTestModelInfo("shared-model");
    info.model_id = kExactId;
    info.name = "shared-model-second";
    info.version = 2;
    catalog.AddModel(Model::FromModelInfo(std::move(info), model_path, bindings_.download_manager,
                                          bindings_.model_load_manager));
    // An alias that collides with an exact ID must not take precedence over that variant.
    catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo(kExactId), "", bindings_.download_manager,
                                          bindings_.model_load_manager));

    prefix_ = GetParam() ? "/catalogs/local" : "";
    service_ = std::make_unique<WebService>(public_catalog_, local_catalog_, bindings_.logger, "/tmp/test-cache",
                                            bindings_.model_load_manager, sessions_, telemetry_, []() {});
    const auto urls = service_->Start({"http://127.0.0.1:0"});
    ASSERT_EQ(urls.size(), 1u);
    client_ = std::make_unique<httplib::Client>(urls[0]);
    client_->set_read_timeout(10, 0);
    client_->set_path_encode(false);
  }

  void TearDown() override {
    if (service_) {
      service_->Stop();
    }
  }

  Model* ExactModel() {
    return (GetParam() ? local_catalog_ : public_catalog_).GetModelVariant(kExactId);
  }

  void ExpectStatus(const std::string& operation, const std::string& name, const char* status) {
    const auto response = client_->Get(prefix_ + "/models/" + operation + "/" + name);
    ASSERT_TRUE(response) << httplib::to_string(response.error());
    ASSERT_EQ(response->status, 200) << response->body;
    const auto body = json::parse(response->body);
    EXPECT_EQ(body.at("status"), status);
    if (operation == "load") {
      EXPECT_EQ(body.at("model_id"), name == "shared-model" || name == "shared-model:1" || name == "shared-model%3a1"
                                         ? "shared-model:1"
                                         : kExactId);
      // The native Engine reports 1024 despite the artifact's lower search.max_length (128).
      EXPECT_EQ(body.at("context_length"), 1024);
      EXPECT_EQ(body.at("model_path"), NormalizeModelPath(ExactModel()->GetPath()));
      EXPECT_FALSE(body.contains("max_input_tokens"));
      EXPECT_FALSE(body.contains("max_output_tokens"));
    }
  }

  httplib::Result ManageWithExpectedPath(const std::string& operation, const std::string& name,
                                         const std::string& expected_path) {
    return client_->Get(prefix_ + "/models/" + operation + "/" + name +
                        "?expected_model_path=" + httplib::encode_uri_component(expected_path));
  }

  void ExpectPathMismatch(const std::string& operation, const std::string& expected_path) {
    const auto response = ManageWithExpectedPath(operation, kEncodedId, expected_path);
    ASSERT_TRUE(response);
    EXPECT_EQ(response->status, 409) << response->body;
    const auto body = json::parse(response->body);
    EXPECT_EQ(body.at("error").at("type"), "invalid_request_error");
    EXPECT_EQ(body.at("error").at("message"),
              "Model path mismatch: expected_model_path does not match the server's model path");
    EXPECT_FALSE(body.contains("model_path"));
  }

  static constexpr const char* kExactId = "publisher/shared model+%2F:2";
  static constexpr const char* kEncodedId = "publisher%2Fshared%20model%2B%252F%3A2";
  test::FakeServiceBindings bindings_;
  SessionManager sessions_{bindings_.logger};
  WebUsageTelemetry telemetry_;
  test::MockCatalog public_catalog_;
  test::MockCatalog local_catalog_;
  std::unique_ptr<WebService> service_;
  std::unique_ptr<httplib::Client> client_;
  std::string prefix_;
};

TEST_P(WebServiceModelManagementTest, EncodedExactIdTakesPrecedenceAndPreservesAliasSelection) {
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  const auto* alias = catalog.GetModel("shared-model");
  ASSERT_NE(alias, nullptr);
  ASSERT_EQ(alias->Id(), "shared-model:1");

  ExpectStatus("load", kEncodedId, "loaded");
  ASSERT_TRUE(ExactModel()->IsLoaded());
  EXPECT_FALSE(alias->IsLoaded());
  EXPECT_EQ(alias->Id(), "shared-model:1");
  ExpectStatus("load", kEncodedId, "already_loaded");

  ExpectStatus("unload", kEncodedId, "unloaded");
  EXPECT_FALSE(ExactModel()->IsLoaded());
  ExpectStatus("unload", kEncodedId, "not_loaded");
  ExpectStatus("load", "shared-model", "loaded");
  EXPECT_TRUE(alias->IsLoaded());
  EXPECT_FALSE(ExactModel()->IsLoaded());
  ExpectStatus("unload", "shared-model", "unloaded");
}

TEST_P(WebServiceModelManagementTest, RawColonAndLowercaseEscapesResolveExactIds) {
  ExpectStatus("load", "shared-model:1", "loaded");
  ExpectStatus("load", "shared-model%3a1", "already_loaded");
  ExpectStatus("unload", "shared-model%3a1", "unloaded");
  ExpectStatus("load", "publisher%2fshared%20model+%252F%3a2", "loaded");
  EXPECT_TRUE(ExactModel()->IsLoaded());
  ExpectStatus("unload", kEncodedId, "unloaded");
}

TEST_P(WebServiceModelManagementTest, StaleRegistrationPathIsRejectedBeforeLoadingOldArtifact) {
  const auto replacement_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  ASSERT_NE(NormalizeModelPath(replacement_path), NormalizeModelPath(ExactModel()->GetPath()));
  ExpectPathMismatch("load", replacement_path);
  ExpectPathMismatch("unload", replacement_path);
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel(kExactId), nullptr);
  EXPECT_FALSE(ExactModel()->IsLoaded());

  // Legacy callers may still explicitly load the host's old catalog snapshot.
  ExpectStatus("load", kEncodedId, "loaded");
  ExpectStatus("unload", kEncodedId, "unloaded");
  service_->Stop();
  const auto actions = telemetry_.Events().actions;
  ASSERT_EQ(actions.size(), 4u);
  for (size_t i = 0; i < 2; ++i) {
    EXPECT_EQ(actions[i].status, ActionStatus::kClientError);
    EXPECT_EQ(actions[i].model_id, kExactId);
  }
}

TEST_P(WebServiceModelManagementTest, StaleRegistrationCannotReuseOrUnloadOldArtifactWithLiveSession) {
  ExpectStatus("load", kEncodedId, "loaded");
  auto* original = bindings_.model_load_manager.GetLoadedModel(kExactId);
  ASSERT_NE(original, nullptr);
  auto session = std::make_unique<ChatSession>(*ExactModel(), *original, bindings_.logger, telemetry_);
  const auto replacement_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  ExpectPathMismatch("load", replacement_path);
  ExpectPathMismatch("unload", replacement_path);
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel(kExactId), original);
  EXPECT_TRUE(ExactModel()->IsLoaded());
  EXPECT_EQ(original->SessionRefCount(), 1);
  session.reset();
  ExpectStatus("unload", kEncodedId, "unloaded");
}

TEST_P(WebServiceModelManagementTest, MatchingNormalizedExpectedPathLoadsAndReusesActualArtifact) {
  const std::filesystem::path path = ExactModel()->GetPath();
  const auto spelling = path.parent_path() / "unused-normalization-component" / ".." / path.filename() / ".";
  for (const auto* status : {"loaded", "already_loaded"}) {
    const auto response = ManageWithExpectedPath("load", kEncodedId, spelling.generic_string());
    ASSERT_TRUE(response);
    ASSERT_EQ(response->status, 200) << response->body;
    const auto body = json::parse(response->body);
    EXPECT_EQ(body.at("status"), status);
    EXPECT_EQ(body.at("model_id"), kExactId);
    EXPECT_EQ(body.at("model_path"), NormalizeModelPath(path.string()));
    EXPECT_EQ(body.at("context_length"), 1024);
  }

  const auto response = ManageWithExpectedPath("unload", kEncodedId, spelling.generic_string());
  ASSERT_TRUE(response);
  EXPECT_EQ(response->status, 200) << response->body;
  EXPECT_EQ(json::parse(response->body).at("status"), "unloaded");
}

#ifdef _WIN32
TEST_P(WebServiceModelManagementTest, WindowsExtendedPathAndCaseDifferencesMatchSameArtifact) {
  const std::filesystem::path path = ExactModel()->GetPath();
  const auto extended = std::filesystem::path(L"\\\\?\\" + path.wstring()).string();
  const auto response = ManageWithExpectedPath("load", kEncodedId, extended);
  ASSERT_TRUE(response);
  ASSERT_EQ(response->status, 200) << response->body;
  EXPECT_EQ(json::parse(response->body).at("model_path"), NormalizeModelPath(path.string()));
  std::string uppercase = path.generic_string();
  std::transform(uppercase.begin(), uppercase.end(), uppercase.begin(),
                 [](unsigned char ch) { return static_cast<char>(std::toupper(ch)); });
  const auto unloaded = ManageWithExpectedPath("unload", kEncodedId, uppercase);
  ASSERT_TRUE(unloaded);
  EXPECT_EQ(unloaded->status, 200) << unloaded->body;
  EXPECT_EQ(json::parse(unloaded->body).at("status"), "unloaded");
}
#endif

TEST_P(WebServiceModelManagementTest, LocalExpectedPathDecodesSpacesPlusPercentAndQueryDelimitersExactlyOnce) {
  auto root = test::TempPath::CreateTempDir("fl_expected_path_");
  const auto path = root.path() / u8"artifact space+%2F & #= \u6f22\U0001f600";
  std::filesystem::copy(test::GetTestDataModelPath("tiny-paged-attention"), path,
                        std::filesystem::copy_options::recursive);
  auto info = test::MakeTestModelInfo("encoded-artifact");
  info.uri = "test://not-the-artifact-path";
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  catalog.AddModel(Model::FromLocalRegistration(std::move(info), PathToUtf8(path), bindings_.download_manager,
                                                bindings_.model_load_manager));
  auto encoded = httplib::encode_uri_component(PathToUtf8(path / "."));
  ASSERT_NE(encoded.find("%252F"), std::string::npos);
  // Form encoders use '+' for spaces, but literal '+' must remain percent-encoded.
  for (auto pos = encoded.find("%20"); pos != std::string::npos; pos = encoded.find("%20")) {
    encoded.replace(pos, 3, "+");
  }

  for (const auto* status : {"loaded", "already_loaded"}) {
    const auto response = client_->Get(prefix_ + "/models/load/encoded-artifact%3A1?expected_model_path=" + encoded);
    ASSERT_TRUE(response);
    ASSERT_EQ(response->status, 200) << response->body;
    const auto body = json::parse(response->body);
    EXPECT_EQ(body.at("status"), status);
    EXPECT_EQ(body.at("model_id"), "encoded-artifact:1");
    EXPECT_EQ(body.at("model_path"), NormalizeModelPath(PathToUtf8(path)));
  }

  const auto response = ManageWithExpectedPath("unload", "encoded-artifact%3A1", PathToUtf8(path));
  ASSERT_TRUE(response);
  EXPECT_EQ(response->status, 200) << response->body;
  EXPECT_EQ(json::parse(response->body).at("status"), "unloaded");
}

TEST_P(WebServiceModelManagementTest, InvalidExpectedPathsAreRejectedBeforeAnyLoadOrUnload) {
  for (const auto* operation : {"load", "unload"}) {
    for (const auto* invalid : {"", "%", "%2", "%GG", "%00", "%0A", "%7f"}) {
      const auto response =
          client_->Get(prefix_ + "/models/" + operation + "/" + kEncodedId + "?expected_model_path=" + invalid);
      ASSERT_TRUE(response);
      EXPECT_EQ(response->status, 400) << response->body;
      EXPECT_EQ(json::parse(response->body).at("error").at("type"), "invalid_request_error");
    }
  }

  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel(kExactId), nullptr);
}

TEST_P(WebServiceModelManagementTest, UnloadPreconditionAndDetailedInventoryWorkAfterArtifactDirectoryRemoval) {
  auto root = test::TempPath::CreateTempDir("fl_missing_artifact_");
  const auto path = root.path() / "removed-artifact";
  std::filesystem::copy(test::GetTestDataModelPath("tiny-paged-attention"), path,
                        std::filesystem::copy_options::recursive);
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  catalog.AddModel(Model::FromLocalRegistration(test::MakeTestModelInfo("removed-artifact"), path.string(),
                                                bindings_.download_manager, bindings_.model_load_manager));
  const auto loaded = ManageWithExpectedPath("load", "removed-artifact%3A1", path.string());
  ASSERT_TRUE(loaded);
  ASSERT_EQ(loaded->status, 200) << loaded->body;
  std::filesystem::remove_all(path);
  ASSERT_FALSE(std::filesystem::exists(path));
  const auto states = client_->Get(prefix_ + "/models/loaded?details=true");
  ASSERT_TRUE(states);
  ASSERT_EQ(states->status, 200) << states->body;
  EXPECT_EQ(json::parse(states->body), json::array({{{"model_id", "removed-artifact:1"},
                                                     {"model_path", NormalizeModelPath(path.string())},
                                                     {"context_length", 1024}}}));
  const auto rejected =
      ManageWithExpectedPath("unload", "removed-artifact%3A1", (root.path() / "replacement").string());
  ASSERT_TRUE(rejected);
  EXPECT_EQ(rejected->status, 409) << rejected->body;
  EXPECT_NE(bindings_.model_load_manager.GetLoadedModel("removed-artifact:1"), nullptr);
  const auto unloaded = ManageWithExpectedPath("unload", "removed-artifact%3A1", (path / ".").string());
  ASSERT_TRUE(unloaded);
  EXPECT_EQ(unloaded->status, 200) << unloaded->body;
  EXPECT_EQ(json::parse(unloaded->body).at("status"), "unloaded");
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel("removed-artifact:1"), nullptr);
}

TEST_P(WebServiceModelManagementTest, DetailedLoadedStatesAreCatalogAndArtifactScopedWithoutCreatingSessions) {
  const auto other_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  auto& other_catalog = GetParam() ? public_catalog_ : local_catalog_;
  auto collision = test::MakeTestModelInfo("collision");
  collision.model_id = kExactId;
  other_catalog.AddModel(Model::FromLocalRegistration(std::move(collision), other_path, bindings_.download_manager,
                                                      bindings_.model_load_manager));
  other_catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo("other-scope"), other_path,
                                              bindings_.download_manager, bindings_.model_load_manager));
  const std::string other_prefix = GetParam() ? "" : "/catalogs/local";
  const auto expect_states = [this](const std::string& prefix, const json& expected) {
    const auto response = client_->Get(prefix + "/models/loaded?details=true");
    ASSERT_TRUE(response);
    ASSERT_EQ(response->status, 200) << response->body;
    EXPECT_EQ(json::parse(response->body), expected);
  };

  expect_states(prefix_, json::array());
  expect_states(other_prefix, json::array());
  ExpectStatus("load", kEncodedId, "loaded");
  const auto own_state = json::array({{{"model_id", kExactId},
                                       {"model_path", NormalizeModelPath(ExactModel()->GetPath())},
                                       {"context_length", 1024}}});
  expect_states(prefix_, own_state);
  expect_states(other_prefix, json::array());
  const auto legacy = client_->Get(prefix_ + "/models/loaded?details=false");
  ASSERT_TRUE(legacy);
  ASSERT_EQ(legacy->status, 200) << legacy->body;
  EXPECT_EQ(json::parse(legacy->body), json::array({kExactId}));

  const auto loaded = client_->Get(other_prefix + "/models/load/other-scope%3A1");
  ASSERT_TRUE(loaded);
  ASSERT_EQ(loaded->status, 200) << loaded->body;
  expect_states(
      other_prefix,
      json::array(
          {{{"model_id", "other-scope:1"}, {"model_path", NormalizeModelPath(other_path)}, {"context_length", 512}}}));
  expect_states(prefix_, own_state);
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel(kExactId)->SessionRefCount(), 0);
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel("other-scope:1")->SessionRefCount(), 0);
  ExpectStatus("unload", kEncodedId, "unloaded");
  const auto unloaded = client_->Get(other_prefix + "/models/unload/other-scope%3A1");
  ASSERT_TRUE(unloaded);
  ASSERT_EQ(unloaded->status, 200) << unloaded->body;
  expect_states(prefix_, json::array());
  expect_states(other_prefix, json::array());
}

TEST_P(WebServiceModelManagementTest, EngineLoadReturnsNativeContextWithoutCreatingSession) {
  for (const auto* status : {"loaded", "already_loaded"}) {
    ExpectStatus("load", kEncodedId, status);
    const auto* instance = bindings_.model_load_manager.GetLoadedModel(kExactId);
    ASSERT_NE(instance, nullptr);
    EXPECT_EQ(instance->SessionRefCount(), 0);
    ASSERT_TRUE(instance->GetGenAIConfig().search.has_value());
    EXPECT_EQ(instance->GetGenAIConfig().search->max_length, 128);
  }

  ExpectStatus("unload", kEncodedId, "unloaded");
}

TEST_P(WebServiceModelManagementTest, GeneratorLoadReturnsConfiguredContextWithoutCreatingSession) {
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  const auto path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  ASSERT_TRUE(std::filesystem::exists(path)) << path;
  catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo("generator-model"), path,
                                        bindings_.download_manager, bindings_.model_load_manager));
  for (const auto* status : {"loaded", "already_loaded"}) {
    const auto response = client_->Get(prefix_ + "/models/load/generator-model%3A1");
    ASSERT_TRUE(response);
    ASSERT_EQ(response->status, 200) << response->body;
    const auto body = json::parse(response->body);
    EXPECT_EQ(body.at("status"), status);
    EXPECT_EQ(body.at("model_id"), "generator-model:1");
    EXPECT_EQ(body.at("context_length"), 512);
    const auto* instance = bindings_.model_load_manager.GetLoadedModel("generator-model:1");
    ASSERT_NE(instance, nullptr);
    EXPECT_EQ(instance->SessionRefCount(), 0);
  }

  ExpectStatus("unload", "generator-model%3A1", "unloaded");
}

TEST_P(WebServiceModelManagementTest, AudioTranscriptionModelSetupFailureIsNotAnInputError) {
  // Advertise ASR but load the bundled text generator, which has no audio processor.
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  auto info = test::MakeTestModelInfo("misconfigured-asr", "microsoft", "automatic-speech-recognition");
  const auto path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  catalog.AddModel(Model::FromModelInfo(std::move(info), path,
                                        bindings_.download_manager, bindings_.model_load_manager));
  const auto loaded = client_->Get(prefix_ + "/models/load/misconfigured-asr%3A1");
  ASSERT_TRUE(loaded);
  ASSERT_EQ(loaded->status, 200) << loaded->body;

  const json body = {{"model", "misconfigured-asr:1"}, {"filename", test::GetTestDataPath("Recording.mp3").string()}};
  auto result = client_->Post(prefix_ + "/v1/audio/transcriptions", body.dump(), "application/json");
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 500) << result->body;
  EXPECT_EQ(json::parse(result->body).at("error").at("type"), "server_error");
  EXPECT_EQ(result->body.find("Recording.mp3"), std::string::npos);
  const auto events = telemetry_.Events();
  ASSERT_FALSE(events.actions.empty());
  EXPECT_EQ(events.actions.back().action, Action::kOpenAIAudioTranscribe);
  EXPECT_EQ(events.actions.back().status, ActionStatus::kFailure);
  EXPECT_EQ(std::count(events.exceptions.begin(), events.exceptions.end(), Action::kOpenAIAudioTranscribe), 1);
  ExpectStatus("unload", "misconfigured-asr%3A1", "unloaded");
}

TEST_P(WebServiceModelManagementTest, UnknownIdsRemainNotFoundAndCatalogScopesStayIsolated) {
  for (const auto* operation : {"load", "unload"}) {
    for (const auto* name : {"missing%3A7", "shared-model%3A99"}) {
      const auto response = client_->Get(prefix_ + "/models/" + operation + "/" + name);
      ASSERT_TRUE(response);
      EXPECT_EQ(response->status, 404) << response->body;
      EXPECT_EQ(json::parse(response->body).at("error").at("type"), "invalid_request_error");
    }

    const std::string other_prefix = GetParam() ? "" : "/catalogs/local";
    const auto response = client_->Get(other_prefix + "/models/" + operation + "/" + kEncodedId);
    ASSERT_TRUE(response);
    EXPECT_EQ(response->status, 404) << response->body;
  }
}

TEST_P(WebServiceModelManagementTest, MalformedEscapesAndControlCharactersReturnBadRequest) {
  for (const auto* operation : {"load", "unload"}) {
    for (const auto* name : {"bad%", "bad%2", "bad%GG", "shared-model%00ignored", "bad%0A", "bad%7f"}) {
      const auto response = client_->Get(prefix_ + "/models/" + operation + "/" + name);
      ASSERT_TRUE(response) << name;
      EXPECT_EQ(response->status, 400) << name << ": " << response->body;
      const auto error = json::parse(response->body).at("error");
      EXPECT_EQ(error.at("type"), "invalid_request_error");
      EXPECT_EQ(error.at("message"), "Invalid model name: Invalid path segment encoding");
    }
  }
}

TEST_P(WebServiceModelManagementTest, EmptyNameDoesNotMatchManagementRoute) {
  for (const auto* operation : {"load", "unload"}) {
    const auto response = client_->Get(prefix_ + "/models/" + operation + "/");
    ASSERT_TRUE(response);
    EXPECT_EQ(response->status, 404);
  }
}

TEST_P(WebServiceModelManagementTest, SameIdAtDifferentArtifactPathsLoadAndUnloadIndependently) {
  auto& other_catalog = GetParam() ? public_catalog_ : local_catalog_;
  auto replacement = test::MakeTestModelInfo("replacement-model");
  replacement.model_id = kExactId;
  const auto other_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  ASSERT_TRUE(std::filesystem::exists(other_path)) << other_path;
  other_catalog.AddModel(Model::FromModelInfo(std::move(replacement), other_path, bindings_.download_manager,
                                              bindings_.model_load_manager));
  ExpectStatus("load", kEncodedId, "loaded");
  auto* const original = ExactModel();
  auto* const alternate = other_catalog.GetModelVariant(kExactId);
  ASSERT_NE(original, nullptr);
  ASSERT_NE(alternate, nullptr);
  EXPECT_NE(NormalizeModelPath(original->GetPath()), NormalizeModelPath(alternate->GetPath()));
  EXPECT_NE(bindings_.model_load_manager.GetLoadedModel(kExactId, original->GetPath()), nullptr);

  const std::string other_prefix = GetParam() ? "" : "/catalogs/local";
  const auto response = client_->Get(other_prefix + "/models/load/" + kEncodedId);
  ASSERT_TRUE(response);
  ASSERT_EQ(response->status, 200) << response->body;
  const auto body = json::parse(response->body);
  EXPECT_EQ(body.at("status"), "loaded");
  EXPECT_EQ(body.at("model_id"), kExactId);
  EXPECT_EQ(body.at("model_path"), NormalizeModelPath(alternate->GetPath()));
  EXPECT_EQ(body.at("context_length"), 512);
  EXPECT_NE(bindings_.model_load_manager.GetLoadedModel(kExactId, alternate->GetPath()), nullptr);

  const auto unload = client_->Get(other_prefix + "/models/unload/" + kEncodedId);
  ASSERT_TRUE(unload);
  ASSERT_EQ(unload->status, 200) << unload->body;
  EXPECT_EQ(json::parse(unload->body).at("status"), "unloaded");
  EXPECT_EQ(bindings_.model_load_manager.GetLoadedModel(kExactId, alternate->GetPath()), nullptr);
  EXPECT_NE(bindings_.model_load_manager.GetLoadedModel(kExactId, original->GetPath()), nullptr);
  EXPECT_TRUE(original->IsLoaded());
  ExpectStatus("load", kEncodedId, "already_loaded");
  ExpectStatus("unload", kEncodedId, "unloaded");
}

TEST_P(WebServiceModelManagementTest, LoadedIdsAreCatalogAndArtifactPathScopedAcrossVariants) {
  auto& other_catalog = GetParam() ? public_catalog_ : local_catalog_;
  const auto other_path = test::GetTestDataModelPath(test::kLoadableTestModelAlias);
  ASSERT_TRUE(std::filesystem::exists(other_path)) << other_path;
  auto collision = test::MakeTestModelInfo("collision");
  collision.model_id = kExactId;
  other_catalog.AddModel(Model::FromModelInfo(std::move(collision), other_path, bindings_.download_manager,
                                              bindings_.model_load_manager));
  other_catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo("other-scope"), other_path,
                                              bindings_.download_manager, bindings_.model_load_manager));
  const std::string other_prefix = GetParam() ? "" : "/catalogs/local";
  const auto expect_loaded = [this](const std::string& prefix, const json& expected) {
    const auto response = client_->Get(prefix + "/models/loaded");
    ASSERT_TRUE(response);
    ASSERT_EQ(response->status, 200) << response->body;
    EXPECT_EQ(json::parse(response->body), expected);
  };

  ExpectStatus("load", kEncodedId, "loaded");
  expect_loaded(prefix_, json::array({kExactId}));
  expect_loaded(other_prefix, json::array());
  auto& catalog = GetParam() ? local_catalog_ : public_catalog_;
  EXPECT_EQ(catalog.GetModel("shared-model")->Id(), "shared-model:1");

  const auto loaded = client_->Get(other_prefix + "/models/load/other-scope%3A1");
  ASSERT_TRUE(loaded);
  ASSERT_EQ(loaded->status, 200) << loaded->body;
  EXPECT_EQ(json::parse(loaded->body).at("model_id"), "other-scope:1");
  expect_loaded(prefix_, json::array({kExactId}));
  expect_loaded(other_prefix, json::array({"other-scope:1"}));

  ExpectStatus("unload", kEncodedId, "unloaded");
  expect_loaded(prefix_, json::array());
  expect_loaded(other_prefix, json::array({"other-scope:1"}));
  const auto unloaded = client_->Get(other_prefix + "/models/unload/other-scope%3A1");
  ASSERT_TRUE(unloaded);
  ASSERT_EQ(unloaded->status, 200) << unloaded->body;
  EXPECT_EQ(json::parse(unloaded->body).at("status"), "unloaded");
  expect_loaded(other_prefix, json::array());
}

TEST_P(WebServiceModelManagementTest, UnloadRefusesLiveNativeSessionAndSucceedsAfterRelease) {
  ExpectStatus("load", kEncodedId, "loaded");
  auto* instance = bindings_.model_load_manager.GetLoadedModel(kExactId);
  ASSERT_NE(instance, nullptr);
  auto session = std::make_unique<ChatSession>(*ExactModel(), *instance, bindings_.logger, telemetry_);
  EXPECT_EQ(instance->SessionRefCount(), 1);
  const auto response = client_->Get(prefix_ + "/models/unload/" + kEncodedId);
  session.reset();
  ASSERT_TRUE(response);
  EXPECT_EQ(response->status, 500) << response->body;
  const auto error = json::parse(response->body).at("error");
  EXPECT_EQ(error.at("type"), "server_error");
  EXPECT_NE(error.at("message").get<std::string>().find("session(s) still using it"), std::string::npos);
  EXPECT_TRUE(ExactModel()->IsLoaded());
  ExpectStatus("unload", kEncodedId, "unloaded");
  EXPECT_FALSE(ExactModel()->IsLoaded());
}

TEST_P(WebServiceModelManagementTest, TelemetryRecordsExactResolvedIdAndExistingOutcomeStatuses) {
  ExpectStatus("load", kEncodedId, "loaded");
  ExpectStatus("load", kEncodedId, "already_loaded");
  ExpectStatus("unload", kEncodedId, "unloaded");
  ExpectStatus("unload", kEncodedId, "not_loaded");
  service_->Stop();

  const auto events = telemetry_.Events();
  ASSERT_EQ(events.actions.size(), 4u);
  const Action expected_actions[] = {
      Action::kModelLoad, Action::kModelLoad, Action::kModelUnload, Action::kModelUnload};
  const ActionStatus expected_statuses[] = {ActionStatus::kSuccess, ActionStatus::kSkipped,
                                            ActionStatus::kSuccess, ActionStatus::kSkipped};
  for (size_t i = 0; i < events.actions.size(); ++i) {
    EXPECT_EQ(events.actions[i].action, expected_actions[i]);
    EXPECT_EQ(events.actions[i].status, expected_statuses[i]);
    EXPECT_EQ(events.actions[i].model_id, kExactId);
    EXPECT_FALSE(events.actions[i].context.indirect);
  }
}

INSTANTIATE_TEST_SUITE_P(CatalogScopes, WebServiceModelManagementTest, ::testing::Bool());

// ========================================================================
// GET /v1/models — OpenAI-compatible
// ========================================================================

TEST_F(WebServiceTest, OpenAIListModelsReturnsAllModels) {
  auto j = Get("/v1/models");

  EXPECT_EQ(j["object"], "list") << "Response: " << j.dump(2);
  ASSERT_TRUE(j["data"].is_array()) << "Response: " << j.dump(2);
  EXPECT_EQ(j["data"].size(), 5u) << "Expected 5 models. Response: " << j.dump(2);
}

TEST_F(WebServiceTest, OpenAIListModelsContainsExpectedFields) {
  auto j = Get("/v1/models");
  const auto& first = j["data"][0];

  EXPECT_TRUE(first.contains("id")) << "Missing 'id'. Response: " << first.dump(2);
  EXPECT_TRUE(first.contains("object")) << "Missing 'object'. Response: " << first.dump(2);
  EXPECT_TRUE(first.contains("created")) << "Missing 'created'. Response: " << first.dump(2);
  EXPECT_TRUE(first.contains("owned_by")) << "Missing 'owned_by'. Response: " << first.dump(2);

  EXPECT_EQ(first["object"], "model") << "Response: " << first.dump(2);
}

TEST_F(WebServiceTest, OpenAIListModelsPopulatesPublisher) {
  auto j = Get("/v1/models");

  // Find alpha-model:1 (model_id) and verify publisher
  bool found = false;
  for (const auto& m : j["data"]) {
    if (m["id"] == "alpha-model:1") {
      EXPECT_EQ(m["owned_by"], "acme-corp") << "Response: " << m.dump(2);
      EXPECT_EQ(m["created"], 1700000000) << "Response: " << m.dump(2);
      found = true;
      break;
    }
  }

  EXPECT_TRUE(found) << "alpha-model:1 not found in response: " << j.dump(2);
}

// ========================================================================
// GET /v1/models/{name} — OpenAI-compatible retrieve
// ========================================================================

TEST_F(WebServiceTest, OpenAIRetrieveModelReturnsModelInfo) {
  auto j = Get("/v1/models/alpha-model:1");

  EXPECT_EQ(j["id"], "alpha-model:1") << "Response: " << j.dump(2);
  EXPECT_EQ(j["object"], "model") << "Response: " << j.dump(2);
  EXPECT_EQ(j["owned_by"], "acme-corp") << "Response: " << j.dump(2);
  EXPECT_EQ(j["created"], 1700000000) << "Response: " << j.dump(2);
}

TEST_F(WebServiceTest, OpenAIRetrieveModelReturnsNotFoundForUnknownModel) {
  EXPECT_THROW(TestHttpGet(base_url_ + "/v1/models/nonexistent"),
               std::exception);
}

TEST_F(WebServiceTest, OpenAIRetrieveSecondModel) {
  auto j = Get("/v1/models/beta-model:1");

  EXPECT_EQ(j["id"], "beta-model:1") << "Response: " << j.dump(2);
  EXPECT_EQ(j["owned_by"], "contoso") << "Response: " << j.dump(2);
}

TEST_F(WebServiceTest, CatalogRoutesKeepDuplicateModelIdsSeparate) {
  const auto public_model = Get("/v1/models/alpha-model:1");
  const auto local_model = Get("/catalogs/local/v1/models/alpha-model:1");

  EXPECT_EQ(public_model["owned_by"], "acme-corp") << public_model.dump(2);
  EXPECT_EQ(local_model["owned_by"], "local-owner") << local_model.dump(2);
  EXPECT_THROW(TestHttpGet(base_url_ + "/v1/models/local-model:1"), std::exception);
  EXPECT_THROW(TestHttpGet(base_url_ + "/catalogs/local/v1/models/beta-model:1"), std::exception);
}

TEST_F(WebServiceTest, LocalModelManagementUsesOnlyLocalCatalog) {
  auto* model = local_catalog_->GetModel("alpha-model");
  ASSERT_NE(model, nullptr);
  ASSERT_TRUE(model->IsCached());

  const auto loaded = Get("/catalogs/local/models/load/alpha-model");
  EXPECT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  EXPECT_TRUE(model->IsLoaded());

  const auto local_models = Get("/catalogs/local/models/loaded");
  ASSERT_EQ(local_models.size(), 1u) << local_models.dump(2);
  EXPECT_EQ(local_models[0], "alpha-model:1") << local_models.dump(2);

  const auto public_models = Get("/models/loaded");
  EXPECT_TRUE(public_models.empty()) << public_models.dump(2);

  const auto unloaded = Get("/catalogs/local/models/unload/alpha-model");
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
  EXPECT_FALSE(model->IsLoaded());
}

// ========================================================================
// POST /v1/chat/completions — validation & stub
// ========================================================================

TEST_F(WebServiceTest, ChatCompletionsRejectsEmptyBody) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", ""),
               std::exception);
}

TEST_F(WebServiceTest, ChatCompletionsRejectsInvalidJson) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", "not json"),
               std::exception);
}

TEST_F(WebServiceTest, ChatCompletionsRejectsMissingModel) {
  json body = {
      {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})}};

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ChatCompletionsRejectsMissingMessages) {
  json body = {{"model", "alpha-model"}};

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, NonGenerativeRoutesRejectInvalidContracts) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/rank", ""),
               std::exception);
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/systemone",
                            R"({"questions":{}})"),
               std::exception);
}

TEST_F(WebServiceTest, NonGenerativeRoutesResolveRequestedCatalogModelAndValidateTask) {
  EXPECT_THROW(
      TestHttpPost(
          base_url_ + "/v1/rank",
          R"({"model":"alpha-model","context":{},"question":"select","answers":["a","b"]})"),
      std::exception);
  EXPECT_THROW(
      TestHttpPost(
          base_url_ + "/v1/systemone",
          R"({"model":"alpha-model","state":{},"questions":{"q":{"type":"noul"}}})"),
      std::exception);
  EXPECT_THROW(
      TestHttpPost(
          base_url_ + "/v1/rank",
          R"({"model":"unknown-explicit-model","context":{},"question":"select","answers":["a","b"]})"),
      std::exception);
}

TEST_F(WebServiceTest, NonGenerativeRoutesRunCatalogSelectedCpuPackagesWhenConfigured) {
  const auto root_value = test::SafeGetEnv("FOUNDRY_LOCAL_NON_GENERATIVE_TEST_ROOT");
  if (root_value.empty()) {
    GTEST_SKIP() << "set FOUNDRY_LOCAL_NON_GENERATIVE_TEST_ROOT to run exported packages";
  }
  const auto root = std::filesystem::path(root_value);
  const auto clm = root / "clm-v0.1-8b-fp32";
  const auto kev = root / "kev-4b-fp32";
  const auto clm_metadata = AddLocalPackage(clm);
  const auto kev_metadata = AddLocalPackage(kev);
  auto ranking = json::parse(TestHttpPost(
      base_url_ + "/catalogs/local/v1/rank",
      json{{"model", clm_metadata.model_id},
           {"context", {{"weather", "heavy rain"}}},
           {"question", "Which activity is more suitable?"},
           {"answers", {"Have a picnic outdoors", "Visit an indoor museum"}}}
          .dump(),
      "", std::chrono::minutes(3)));
  ASSERT_EQ(ranking.at("ranked").size(), 2u);
  EXPECT_EQ(ranking.at("model"), clm_metadata.model_id);
  auto* shared_clm = local_catalog_->GetModelVariant(clm_metadata.model_id);
  ASSERT_NE(shared_clm, nullptr);
  ASSERT_TRUE(shared_clm->IsLoaded());
  {
    fl::NonGenerativeSession sdk_session(
        *shared_clm, *model_load_manager_, *logger_, *telemetry_);
  }
  EXPECT_TRUE(shared_clm->IsLoaded());
  const auto load = json::parse(
      TestHttpGet(base_url_ + "/catalogs/local/models/load/" +
                  clm_metadata.model_id));
  EXPECT_EQ(load.at("status"), "already_loaded");

  auto decision = json::parse(TestHttpPost(
      base_url_ + "/catalogs/local/v1/systemone",
      json{{"model", kev_metadata.alias},
           {"state", {{"weather", "heavy rain"}}},
           {"questions",
            {{"umbrella",
              {{"type", "noul"},
               {"instructions", "Should I take an umbrella?"}}}}}}
          .dump(),
      "", std::chrono::minutes(3)));
  ASSERT_TRUE(decision.at("answers").contains("umbrella"));
  EXPECT_EQ(decision.at("model"), kev_metadata.model_id);
  const auto decision_load = json::parse(
      TestHttpGet(base_url_ + "/catalogs/local/models/load/" +
                  kev_metadata.model_id));
  EXPECT_EQ(decision_load.at("status"), "already_loaded");
  EXPECT_EQ(
      json::parse(TestHttpGet(base_url_ + "/catalogs/local/models/unload/" +
                              clm_metadata.model_id))
          .at("status"),
      "unloaded");
  EXPECT_EQ(
      json::parse(TestHttpGet(base_url_ + "/catalogs/local/models/unload/" +
                              kev_metadata.model_id))
          .at("status"),
      "unloaded");
}

TEST_F(WebServiceTest, NonGenerativeRoutesRunCatalogSelectedCudaPackagesWhenConfigured) {
  const auto enabled = test::SafeGetEnv("FOUNDRY_LOCAL_RUN_CUDA_TESTS");
  const auto root_value = test::SafeGetEnv("FOUNDRY_LOCAL_NON_GENERATIVE_TEST_ROOT");
  if (enabled != "1" || root_value.empty()) {
    GTEST_SKIP() << "set FOUNDRY_LOCAL_RUN_CUDA_TESTS=1 and "
                    "FOUNDRY_LOCAL_NON_GENERATIVE_TEST_ROOT to run CUDA packages";
  }
  const auto root = std::filesystem::path(root_value);
  const auto clm = root / "clm-v0.1-8b-int4-cuda";
  const auto kev = root / "kev-4b-int4-cuda";
  const auto clm_metadata = AddLocalPackage(clm);
  const auto kev_metadata = AddLocalPackage(kev);

  EXPECT_NO_THROW(TestHttpGet(
      base_url_ + "/catalogs/local/models/load/" + clm_metadata.model_id));
  EXPECT_NO_THROW(TestHttpGet(
      base_url_ + "/catalogs/local/models/load/" + kev_metadata.model_id));

  auto ranking = json::parse(TestHttpPost(
      base_url_ + "/catalogs/local/v1/rank",
      json{{"model", clm_metadata.model_id},
           {"context", {{"weather", "heavy rain"}}},
           {"question", "select"},
           {"answers", {"outside", "inside"}}}
          .dump(),
      "", std::chrono::minutes(3)));
  EXPECT_EQ(ranking.at("model"), clm_metadata.model_id);

  auto decision = json::parse(TestHttpPost(
      base_url_ + "/catalogs/local/v1/systemone",
      json{{"model", kev_metadata.model_id},
           {"state", {{"weather", "heavy rain"}}},
           {"questions", {{"umbrella", {{"type", "noul"}}}}}}
          .dump(),
      "", std::chrono::minutes(3)));
  EXPECT_EQ(decision.at("model"), kev_metadata.model_id);
}
TEST_F(WebServiceTest, ChatCompletionsRejectsUnknownModel) {
  json body = {
      {"model", "nonexistent-model"},
      {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})},
  };

  // 404 for unknown model
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ExpectContinueRequestsReceiveAFinalResponse) {
  // curl and httplib send Expect: 100-continue for large bodies such as inline images. The interim response must end
  // its header block, or the client keeps waiting for it while the server waits for the body.
  json body = {
      {"model", "nonexistent-model"},
      {"messages", json::array({{{"role", "user"}, {"content", std::string(4096, 'x')}}})},
  };
  httplib::Client client(base_url_);
  client.set_read_timeout(10, 0);
  const auto result =
      client.Post("/v1/chat/completions", httplib::Headers{{"Expect", "100-continue"}}, body.dump(), "application/json");
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 404) << result->body;
}

TEST_F(WebServiceTest, ChatCompletionsRejectsInvalidMessage) {
  // Message missing "content" field
  json body = {
      {"model", "alpha-model"},
      {"messages", json::array({{{"role", "user"}}})},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

// ========================================================================
// WebService lifecycle tests
// ========================================================================

TEST(WebServiceLifecycleTest, StartAndStopOnEphemeralPort) {
  test::MockCatalog catalog;
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  auto urls = service.Start({"http://127.0.0.1:0"});

  ASSERT_EQ(urls.size(), 1u);
  EXPECT_NE(urls[0].find("http://127.0.0.1:"), std::string::npos)
      << "Bound URL: " << urls[0];

  // Port should not be 0 (it should have been resolved)
  EXPECT_EQ(urls[0].find(":0"), std::string::npos)
      << "Port was not resolved. URL: " << urls[0];

  service.Stop();
}

TEST(WebServiceLifecycleTest, DoubleStartThrows) {
  test::MockCatalog catalog;
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  service.Start({"http://127.0.0.1:0"});

  EXPECT_THROW(service.Start({"http://127.0.0.1:0"}), std::runtime_error);

  service.Stop();
}

TEST(WebServiceLifecycleTest, StopWithoutStartIsNoop) {
  test::MockCatalog catalog;
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  // Should not crash
  service.Stop();
}

TEST(WebServiceLifecycleTest, MultipleEndpoints) {
  test::MockCatalog catalog;
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  auto urls = service.Start({"http://127.0.0.1:0", "http://127.0.0.1:0"});

  EXPECT_EQ(urls.size(), 2u) << "Expected 2 bound URLs";

  // Both should have different ports
  if (urls.size() == 2) {
    EXPECT_NE(urls[0], urls[1])
        << "Two endpoints should bind to different ports";
  }

  service.Stop();
}

// ========================================================================
// Empty catalog tests
// ========================================================================

TEST(WebServiceEmptyCatalogTest, ListModelsReturnsEmptyData) {
  test::MockCatalog catalog;  // No models added
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  auto urls = service.Start({"http://127.0.0.1:0"});

  auto body = TestHttpGet(urls[0] + "/v1/models");
  auto j = json::parse(body);

  EXPECT_EQ(j["object"], "list") << "Response: " << j.dump(2);
  EXPECT_EQ(j["data"].size(), 0u) << "Expected empty list. Response: " << j.dump(2);

  service.Stop();
}

TEST(WebServiceEmptyCatalogTest, LoadedModelsReturnsEmptyArray) {
  test::MockCatalog catalog;
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};

  WebService service(catalog, catalog, logger, "/tmp/test", model_load_manager, session_manager, null_telemetry,
                     []() {});
  auto urls = service.Start({"http://127.0.0.1:0"});

  auto body = TestHttpGet(urls[0] + "/models/loaded");
  auto j = json::parse(body);

  ASSERT_TRUE(j.is_array()) << "Response: " << j.dump(2);
  EXPECT_EQ(j.size(), 0u) << "Response: " << j.dump(2);

  service.Stop();
}

// ========================================================================
// Streaming validation tests — same errors apply with stream=true
// ========================================================================

TEST_F(WebServiceTest, StreamingRejectsEmptyBody) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", ""),
               std::exception);
}

TEST_F(WebServiceTest, StreamingRejectsMissingModel) {
  json body = {
      {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, StreamingRejectsMissingMessages) {
  json body = {
      {"model", "alpha-model"},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, StreamingRejectsUnknownModel) {
  json body = {
      {"model", "nonexistent-model"},
      {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, StreamingRejectsInvalidMessage) {
  json body = {
      {"model", "alpha-model"},
      {"messages", json::array({{{"role", "user"}}})},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/chat/completions", body.dump()),
               std::exception);
}

// ========================================================================
// POST /v1/responses — Responses API validation
// ========================================================================

TEST_F(WebServiceTest, ResponsesRejectsEmptyBody) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", ""),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsInvalidJson) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", "not json"),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsMissingModel) {
  json body = {
      {"input", "hello"},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsMissingInput) {
  json body = {
      {"model", "alpha-model"},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsUnknownModel) {
  json body = {
      {"model", "nonexistent-model"},
      {"input", "hello"},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsInvalidInputType) {
  json body = {
      {"model", "alpha-model"},
      {"input", 42},  // Must be string or array
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsInvalidInputItem) {
  json body = {
      {"model", "alpha-model"},
      {"input", json::array({"not an object"})},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesRejectsInputItemMissingRole) {
  json body = {
      {"model", "alpha-model"},
      {"input", json::array({{{"content", "hello"}}})},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

// ========================================================================
// POST /v1/responses streaming validation
// ========================================================================

TEST_F(WebServiceTest, ResponsesStreamingRejectsMissingModel) {
  json body = {
      {"input", "hello"},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesStreamingRejectsMissingInput) {
  json body = {
      {"model", "alpha-model"},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, ResponsesStreamingRejectsUnknownModel) {
  json body = {
      {"model", "nonexistent-model"},
      {"input", "hello"},
      {"stream", true},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/responses", body.dump()),
               std::exception);
}

// ========================================================================
// GET /v1/responses/{id} — Retrieve stored response
// ========================================================================

TEST_F(WebServiceTest, GetResponseReturnsNotFoundForMissingId) {
  EXPECT_THROW(TestHttpGet(base_url_ + "/v1/responses/resp_nonexistent"),
               std::exception);
}

// ========================================================================
// GET /v1/responses — List stored responses
// ========================================================================

TEST_F(WebServiceTest, ListResponsesReturnsEmptyList) {
  auto j = Get("/v1/responses");

  EXPECT_EQ(j["object"], "list") << "Response: " << j.dump(2);
  ASSERT_TRUE(j["data"].is_array()) << "Response: " << j.dump(2);
  EXPECT_EQ(j["data"].size(), 0u) << "Response: " << j.dump(2);
  EXPECT_FALSE(j["has_more"].get<bool>()) << "Response: " << j.dump(2);
}

TEST_F(WebServiceTest, ListResponsesRespectsLimitParam) {
  auto j = Get("/v1/responses?limit=5&order=asc");

  EXPECT_EQ(j["object"], "list") << "Response: " << j.dump(2);
  ASSERT_TRUE(j["data"].is_array()) << "Response: " << j.dump(2);
}

// ========================================================================
// DELETE /v1/responses/{id} — Delete stored response
// ========================================================================

TEST_F(WebServiceTest, DeleteResponseReturnsNotFoundForMissingId) {
  EXPECT_THROW(TestHttpDelete(base_url_ + "/v1/responses/resp_nonexistent"),
               std::exception);
}

// ========================================================================
// GET /v1/responses/{id}/input_items — Get input items
// ========================================================================

TEST_F(WebServiceTest, GetInputItemsReturnsNotFoundForMissingId) {
  EXPECT_THROW(
      TestHttpGet(base_url_ + "/v1/responses/resp_nonexistent/input_items"),
      std::exception);
}

// ========================================================================
// POST /v1/audio/transcriptions — validation (no real audio model needed)
// ========================================================================

TEST_F(WebServiceTest, AudioTranscriptionRejectsEmptyBody) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/audio/transcriptions", ""),
               std::exception);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsInvalidJson) {
  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/audio/transcriptions", "not json"),
               std::exception);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsMissingModel) {
  json body = {
      {"file", "/some/audio.mp3"},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/audio/transcriptions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsMissingFile) {
  httplib::Client client(base_url_);
  const auto path = "/v1/audio/transcriptions";
  auto result = client.Post(path, R"({"model":"alpha-model"})", "application/json");
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 400);
  EXPECT_NE(result->body.find("filename"), std::string::npos) << result->body;

  httplib::UploadFormDataItems fields = {
      {"model", "alpha-model", "", ""},
      {"filename", test::GetTestDataPath("Recording.mp3").string(), "", ""},
  };

  for (bool empty_file : {false, true}) {
    if (empty_file) {
      fields.push_back({"file", "", "empty.wav", "audio/wav"});
    }

    auto multipart = client.Post(path, fields);
    ASSERT_TRUE(multipart) << httplib::to_string(multipart.error());
    EXPECT_EQ(multipart->status, 400);
    EXPECT_NE(multipart->body.find("'file'"), std::string::npos) << multipart->body;
  }
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsInvalidContentTypeOrBoundary) {
  httplib::Client client(base_url_);
  const auto path = "/v1/audio/transcriptions";
  for (const auto* media : {"audio/wav", "text/plain", "application/x-www-form-urlencoded"}) {
    auto unsupported = client.Post(path, "not a JSON request", media);
    ASSERT_TRUE(unsupported) << httplib::to_string(unsupported.error());
    EXPECT_EQ(unsupported->status, 415) << media;
    EXPECT_NE(unsupported->body.find("multipart/form-data"), std::string::npos) << unsupported->body;
    EXPECT_NE(unsupported->body.find("application/json"), std::string::npos) << unsupported->body;
  }

  auto malformed = client.Post(path, "--missing", "multipart/form-data");
  ASSERT_TRUE(malformed) << httplib::to_string(malformed.error());
  EXPECT_EQ(malformed->status, 400);
  EXPECT_NE(malformed->body.find("boundary"), std::string::npos) << malformed->body;
}

namespace {

// Use the wire directly: httplib adds Expect to large fixed bodies and closes its own socket on Connection: close.
// Neither behavior lets us check that the server actually consumes an in-flight upload and closes its side.
void ExpectRejectedAudio(const std::string& base_url, const std::string& media, size_t size, int status,
                         bool chunked, bool expect_continue, std::string_view incomplete_body = {},
                         std::string_view extra_headers = {}, std::string_view expected_error = {}) {
  SCOPED_TRACE(media + " " + std::to_string(size) + (chunked ? " chunked" : " fixed") +
               (expect_continue ? " Expect" : " no Expect"));
  using Socket = decltype(::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP));
  const Socket client = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
  ASSERT_NE(client, static_cast<Socket>(-1));
  oatpp::network::tcp::Connection connection(client);
  sockaddr_in address{};
  address.sin_family = AF_INET;
  address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
  address.sin_port = htons(static_cast<uint16_t>(std::stoi(base_url.substr(base_url.rfind(':') + 1))));
  ASSERT_EQ(::connect(client, reinterpret_cast<sockaddr*>(&address), sizeof(address)), 0);
#ifdef _WIN32
  const DWORD timeout = 5000;
#else
  const timeval timeout{5, 0};
#endif
  for (int option : {SO_RCVTIMEO, SO_SNDTIMEO}) {
    ASSERT_EQ(::setsockopt(client, SOL_SOCKET, option, reinterpret_cast<const char*>(&timeout), sizeof(timeout)), 0);
  }

  std::string headers = "POST /v1/audio/transcriptions HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: keep-alive\r\n"
                        "Content-Type: " + media + "\r\n";
  headers += chunked ? "Transfer-Encoding: chunked\r\n" : "Content-Length: " + std::to_string(size) + "\r\n";
  headers += extra_headers;
  headers += expect_continue ? "Expect: 100-continue\r\n\r\n" : "\r\n";
  ASSERT_EQ(connection.writeExactSizeDataSimple(headers.data(), headers.size()), headers.size());
  if (!incomplete_body.empty()) {
    const auto count = static_cast<v_buff_size>(incomplete_body.size());
    ASSERT_EQ(connection.writeExactSizeDataSimple(incomplete_body.data(), count), count);
#ifdef _WIN32
    ASSERT_EQ(::shutdown(client, SD_SEND), 0);
#else
    ASSERT_EQ(::shutdown(client, SHUT_WR), 0);
#endif
  } else if (!expect_continue) {
    // A valid, unbuffered form part keeps the multipart parser active through the size limit.
    const std::string prefix = "--audio\r\nContent-Disposition: form-data; name=\"padding\"\r\n\r\n";
    const std::string block(64 * 1024, 'x');
    if (chunked) {
      std::ostringstream chunk;
      chunk << std::hex << size << "\r\n";
      const auto line = chunk.str();
      ASSERT_EQ(connection.writeExactSizeDataSimple(line.data(), line.size()), line.size());
    }
    if (status == 413) {
      ASSERT_EQ(connection.writeExactSizeDataSimple(prefix.data(), prefix.size()), prefix.size());
      size -= prefix.size();
    }
    while (size > 0) {
      const auto count = (std::min)(size, block.size());
      ASSERT_EQ(connection.writeExactSizeDataSimple(block.data(), count), count);
      size -= count;
    }
    if (chunked) {
      ASSERT_EQ(connection.writeExactSizeDataSimple("\r\n0\r\n\r\n", 7), 7);
    }
  }

  std::string response;
  char buffer[4096];
  int received;
  while ((received = static_cast<int>(::recv(client, buffer, sizeof(buffer), 0))) > 0) {
    response.append(buffer, static_cast<size_t>(received));
  }

  EXPECT_EQ(received, 0) << "Expected server EOF, not a timeout or reset: " << response;
  EXPECT_EQ(response.find("HTTP/1.1 " + std::to_string(status) + " "), 0u) << response;
  EXPECT_NE(response.find("Connection: close\r\n"), std::string::npos) << response;
  const auto body = response.find("\r\n\r\n");
  ASSERT_NE(body, std::string::npos) << response;
  const auto error = json::parse(response.substr(body + 4), nullptr, false);
  ASSERT_TRUE(error.is_object()) << response;
  EXPECT_EQ(error.at("error").at("type"), "invalid_request_error");
  const auto message = error.at("error").at("message").get<std::string>();
  const auto* expected = status == 400 ? "boundary" : status == 413 ? "64 MiB" : "multipart/form-data";
  if (expected_error.empty()) {
    expected_error = incomplete_body.empty() ? expected : "Incomplete HTTP request body";
  }
  EXPECT_NE(message.find(expected_error), std::string::npos) << response;
}

}  // namespace

TEST_F(WebServiceTest, AudioTranscriptionReturnsEarlyErrorsWithPendingBody) {
  for (bool chunked : {false, true}) {
    ExpectRejectedAudio(base_url_, "audio/wav", 2 * 1024 * 1024, 415, chunked, false);
    ExpectRejectedAudio(base_url_, "multipart/form-data", 2 * 1024 * 1024, 400, chunked, false);
    ExpectRejectedAudio(base_url_, "multipart/form-data; boundary=audio", 2 * 1024 * 1024, 400, chunked, false);
    ExpectRejectedAudio(base_url_, "multipart/form-data; boundary=audio", 66 * 1024 * 1024, 413, chunked, false);
  }
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsHeadersBeforeContinue) {
  ExpectRejectedAudio(base_url_, "audio/wav", 2 * 1024 * 1024, 415, false, true);
  ExpectRejectedAudio(base_url_, "multipart/form-data", 2 * 1024 * 1024, 400, true, true);
  ExpectRejectedAudio(base_url_, "multipart/form-data; boundary=audio", 66 * 1024 * 1024, 413, false, true);
  const auto media = "multipart/form-data; boundary=audio";
  ExpectRejectedAudio(base_url_, media, 12, 400, false, true, {}, "content-length: 13\r\n", "Content-Length");
  ExpectRejectedAudio(base_url_, media, 0, 400, true, true, {}, "TRANSFER-ENCODING: chunked\r\n", "Transfer-Encoding");
}

TEST_F(WebServiceTest, AudioTranscriptionClosesExplicitKeepAliveAfterRejection) {
  ExpectRejectedAudio(base_url_, "audio/wav", 16, 415, false, false);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsIncompleteHttpBodyAfterClosingBoundary) {
  const std::string form =
      "--audio\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\nunknown-asr\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\nbytes\r\n--audio--\r\n";
  const auto media = "multipart/form-data; boundary=audio";
  // Close only the client's sending direction. The complete form would reach the unknown-model 404 if accepted.
  ExpectRejectedAudio(base_url_, media, form.size() + 1, 400, false, false, form);
  std::ostringstream chunk;
  chunk << std::hex << form.size() << "\r\n" << form << "\r\n";  // Omit the terminal 0 chunk.
  ExpectRejectedAudio(base_url_, media, form.size(), 400, true, false, chunk.str());
  ExpectRejectedAudio(base_url_, media, form.size(), 400, true, false, chunk.str() + "xyz\r\n\r\n", {}, "chunk");
}

TEST_F(WebServiceTest, AudioTranscriptionLimitsTotalMultipartBody) {
  httplib::Client client(base_url_);
  const auto path = "/v1/audio/transcriptions";
  const auto media_type = "multipart/form-data; boundary=audio";
  constexpr size_t limit = 64 * 1024 * 1024;
  const std::string file_header =
      "--audio\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\nunknown-asr\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"file\"; filename=\"clip.wav\"\r\n\r\n";
  const std::string suffix = "\r\n--audio--\r\n";
  const std::string block(64 * 1024, '\0');

  for (const auto size : {limit - 1, limit, limit + 1}) {
    SCOPED_TRACE(size);
    // Fill a real file just below the cap. At and above it, count ignored data toward the aggregate limit too.
    const auto prefix = size < limit ? file_header
                                     : file_header + "bytes\r\n--audio\r\nContent-Disposition: form-data; "
                                                     "name=\"padding\"\r\n\r\n";
    auto write_body = [&](httplib::DataSink& sink) {
      if (!sink.write(prefix.data(), prefix.size())) return false;

      size_t remaining = size - prefix.size() - suffix.size();
      while (remaining > 0) {
        const auto count = (std::min)(remaining, block.size());
        if (!sink.write(block.data(), count)) return false;
        remaining -= count;
      }

      return sink.write(suffix.data(), suffix.size());
    };

    const auto fixed_body = [&](size_t, size_t, httplib::DataSink& sink) { return write_body(sink); };
    const auto chunked_body = [&](size_t, httplib::DataSink& sink) {
      if (!write_body(sink)) return false;
      sink.done();
      return true;
    };

    for (const bool chunked : {false, true}) {
      SCOPED_TRACE(chunked ? "chunked" : "Content-Length");
      auto result = chunked ? client.Post(path, chunked_body, media_type)
                            : client.Post(path, size, fixed_body, media_type);
      ASSERT_TRUE(result) << httplib::to_string(result.error());
      EXPECT_EQ(result->status, size > limit ? 413 : 404) << result->body;
      EXPECT_NE(result->body.find(size > limit ? "64 MiB" : "Model not found"), std::string::npos) << result->body;
    }
  }
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsTruncatedClosingBoundary) {
  httplib::Client client(base_url_);
  // Both fields are complete, but the second '-' of the closing delimiter is missing.
  const std::string body =
      "--audio\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\nunknown-asr\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"file\"; filename=\"clip.wav\"\r\n\r\nbytes\r\n"
      "--audio-";
  auto result = client.Post("/v1/audio/transcriptions", body, "multipart/form-data; boundary=audio");
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 400) << result->body;
  EXPECT_NE(result->body.find("closing boundary"), std::string::npos) << result->body;
}

TEST_F(WebServiceTest, AudioTranscriptionLimitsPartsIncludingIgnoredFields) {
  httplib::Client client(base_url_);
  httplib::UploadFormDataItems fields = {{"model", "unknown-asr", "", ""}, {"file", "bytes", "clip.wav", ""}};
  fields.resize(32, {"ignored", "x", "", ""});
  auto accepted = client.Post("/v1/audio/transcriptions", fields);
  ASSERT_TRUE(accepted) << httplib::to_string(accepted.error());
  EXPECT_EQ(accepted->status, 404) << accepted->body;
  EXPECT_NE(accepted->body.find("Model not found"), std::string::npos);

  fields.resize(256, {"ignored", "x", "", ""});
  auto rejected = client.Post("/v1/audio/transcriptions", fields);
  ASSERT_TRUE(rejected) << httplib::to_string(rejected.error());
  EXPECT_EQ(rejected->status, 400) << rejected->body;
  EXPECT_NE(rejected->body.find("32 parts"), std::string::npos);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsUnsupportedResponseFormatsAndReusesConnection) {
  httplib::Client client(base_url_);
  client.set_keep_alive(true);
  const auto path = "/v1/audio/transcriptions";
  const auto filename = test::GetTestDataPath("Recording.mp3").string();
  auto initial = client.Get("/status");
  ASSERT_TRUE(initial);
  const auto socket = client.socket();
  for (const auto* format : {"text", "verbose_json"}) {
    SCOPED_TRACE(format);
    const json body = {{"model", "unknown-asr"}, {"filename", filename}, {"response_format", format}};
    const httplib::UploadFormDataItems form = {
        {"model", "unknown-asr", "", ""}, {"file", "bytes", "clip.wav", ""}, {"response_format", format, "", ""}};
    for (bool upload : {false, true}) {
      auto response = upload ? client.Post(path, form) : client.Post(path, body.dump(), "application/json");
      ASSERT_TRUE(response) << httplib::to_string(response.error());
      EXPECT_EQ(response->status, 400) << response->body;
      EXPECT_NE(response->body.find("response_format"), std::string::npos);
      EXPECT_NE(response->body.find("json"), std::string::npos);
      EXPECT_NE(response->get_header_value("Connection"), "close");
      EXPECT_EQ(client.socket(), socket);
    }
  }

  auto next = client.Get("/status");
  ASSERT_TRUE(next);
  EXPECT_EQ(next->status, 200);
  EXPECT_EQ(client.socket(), socket);
}

TEST_F(WebServiceTest, AudioTranscriptionBoundsLegacyJsonFallback) {
  httplib::Client client(base_url_);
  const json body = {{"model", "unknown-asr"}, {"filename", test::GetTestDataPath("Recording.mp3").string()}};
  auto payload = body.dump();
  payload.resize(64 * 1024, ' ');
  for (const auto* media : {"text/plain; charset=utf-8", "application/x-www-form-urlencoded"}) {
    auto accepted = client.Post("/v1/audio/transcriptions", payload, media);
    ASSERT_TRUE(accepted) << httplib::to_string(accepted.error());
    EXPECT_EQ(accepted->status, 404) << accepted->body;
    EXPECT_NE(accepted->body.find("Model not found"), std::string::npos);

    auto rejected = client.Post("/v1/audio/transcriptions", payload + " ", media);
    ASSERT_TRUE(rejected) << httplib::to_string(rejected.error());
    EXPECT_EQ(rejected->status, 415) << rejected->body;
  }
}

TEST_F(WebServiceTest, AudioTranscriptionDefaultsToJsonWithoutContentType) {
  httplib::Client client(base_url_);
  const json body = {{"model", "unknown-asr"}, {"filename", test::GetTestDataPath("Recording.mp3").string()}};
  const auto payload = body.dump();
  // The string-body overload adds text/plain; a content provider allows a genuinely absent Content-Type.
  auto result = client.Post("/v1/audio/transcriptions", payload.size(),
                            [&](size_t offset, size_t length, httplib::DataSink& sink) {
                              return sink.write(payload.data() + offset, length);
                            }, "");
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 404) << result->body;
  EXPECT_NE(result->body.find("Model not found"), std::string::npos) << result->body;
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsUnknownModel) {
  httplib::Client client(base_url_);
  const httplib::UploadFormDataItems fields = {
      {"file", std::string("a\0b", 3), "not-on-disk.wav", "application/octet-stream"},
      {"model", "nonexistent-model", "", ""},
      {"language", "en", "", ""},
  };

  auto result = client.Post("/v1/audio/transcriptions", fields);
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 404) << result->body;
  EXPECT_NE(result->body.find("Model not found"), std::string::npos) << result->body;
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsNonAudioModel) {
  // alpha-model has task="chat-completion", not "automatic-speech-recognition"
  auto audio_path = fl::test::GetTestDataPath("Recording.mp3");
  json body = {
      {"model", "alpha-model:1"},
      {"filename", audio_path.string()},
  };

  EXPECT_THROW(TestHttpPost(base_url_ + "/v1/audio/transcriptions", body.dump()),
               std::exception);
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsUnreadablePath) {
  httplib::Client client(base_url_);
  const auto dir = test::GetTestDataPath("Recording.mp3").parent_path();
  for (const auto& path : {dir, dir / "nonexistent-audio.mp3"}) {
    const json body = {{"model", "alpha-model:1"}, {"filename", path.string()}};
    auto result = client.Post("/v1/audio/transcriptions", body.dump(), "application/json; charset=utf-8");
    ASSERT_TRUE(result) << httplib::to_string(result.error());
    EXPECT_EQ(result->status, 400);
    EXPECT_NE(result->body.find("unreadable"), std::string::npos) << result->body;
  }
}

TEST_F(WebServiceTest, AudioTranscriptionRejectsInvalidMultipartOptions) {
  httplib::Client client(base_url_);
  const httplib::UploadFormDataItems fields = {
      {"model", "alpha-model", "", ""},
      {"file", "bytes", "clip.wav", "audio/wav"},
      {"temperature", "0.5oops", "", ""},
  };

  auto result = client.Post("/v1/audio/transcriptions", fields);
  ASSERT_TRUE(result) << httplib::to_string(result.error());
  EXPECT_EQ(result->status, 400);
  EXPECT_NE(result->body.find("temperature"), std::string::npos) << result->body;
}

// ========================================================================
// Tool declarations over HTTP
//
// These exercise the boundary rather than generation: a request is accepted only once its tools
// have been parsed and registered, so "rejected with 400" and "got as far as model loading" are
// exactly the two outcomes that distinguish a declaration this runtime can honour from one it
// cannot.
// ========================================================================

namespace {

struct HttpResult {
  int status = 0;
  json body;
};

/// POST a JSON body and report the status alongside the parsed body.
HttpResult PostJson(const std::string& url, const json& body) {
  http::HttpRequestOptions options;
  options.close_connection = true;

  auto response = http::HttpPostWithResponse(url, body.dump(), options);
  EXPECT_NE(response.status, 0) << "transport failure: " << response.body;

  HttpResult result;
  result.status = response.status;
  result.body = json::parse(response.body, nullptr, /*allow_exceptions=*/false);
  return result;
}

HttpResult GetJson(const std::string& url) {
  http::HttpRequestOptions options;
  options.close_connection = true;

  auto response = http::HttpGetWithResponse(url, options);
  EXPECT_NE(response.status, 0) << "transport failure: " << response.body;

  HttpResult result;
  result.status = response.status;
  result.body = json::parse(response.body, nullptr, /*allow_exceptions=*/false);
  return result;
}

/// The `message` of an OpenAI-style error body, or the failed response's error message.
std::string ErrorMessageOf(const json& body) {
  if (body.contains("error") && body["error"].is_object()) {
    return body["error"].value("message", "");
  }

  return "";
}

}  // namespace

TEST_F(WebServiceTest, CodingSupportsChatAndResponsesIncludingStreaming) {
  for (const std::string prefix : {"", "/catalogs/local"}) {
    SCOPED_TRACE(prefix);
    const auto listed = Get(prefix + "/v1/models/" + kCodingTestModelAlias + ":1");
    EXPECT_EQ(listed["id"], std::string(kCodingTestModelAlias) + ":1");
    const auto loaded = Get(prefix + "/models/load/" + kCodingTestModelAlias);
    ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);

    for (const bool responses : {false, true}) {
      SCOPED_TRACE(responses);
      const auto endpoint = prefix + (responses ? "/v1/responses" : "/v1/chat/completions");
      json body = {{"model", std::string(kCodingTestModelAlias) + ":1"}, {"temperature", 0}};
      if (responses) {
        body["input"] = "Write a function.";
        body["max_output_tokens"] = 4;
        body["store"] = false;
      } else {
        body["messages"] = json::array({{{"role", "user"}, {"content", "Write a function."}}});
        body["max_tokens"] = 4;
      }

      const auto result = PostJson(base_url_ + endpoint, body);
      ASSERT_EQ(result.status, 200) << result.body.dump(2);
      if (responses) {
        EXPECT_FALSE(result.body.at("output").empty()) << result.body.dump(2);
      } else {
        EXPECT_FALSE(result.body.at("choices").at(0).at("message").at("content").get<std::string>().empty());
      }

      body["stream"] = true;
      httplib::Client client(base_url_);
      const auto streamed = client.Post(endpoint, body.dump(), "application/json");
      ASSERT_TRUE(streamed) << httplib::to_string(streamed.error());
      ASSERT_EQ(streamed->status, 200) << streamed->body;
      if (responses) {
        EXPECT_NE(streamed->body.find("event: response.output_text.delta"), std::string::npos);
        EXPECT_TRUE(streamed->body.find("event: response.completed") != std::string::npos ||
                    streamed->body.find("event: response.incomplete") != std::string::npos)
            << streamed->body;
      } else {
        EXPECT_NE(streamed->body.find("chat.completion.chunk"), std::string::npos);
        EXPECT_NE(streamed->body.find("data: [DONE]"), std::string::npos);
      }
    }

    const auto unloaded = Get(prefix + "/models/unload/" + kCodingTestModelAlias);
    EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
  }
}

TEST_F(WebServiceTest, CodingResponsesRejectImageInput) {
  const auto loaded = Get(std::string("/models/load/") + kCodingTestModelAlias);
  ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  const auto result = PostJson(
      base_url_ + "/v1/responses",
      {{"model", std::string(kCodingTestModelAlias) + ":1"},
       {"input", json::array({{{"role", "user"},
                               {"content", json::array({{{"type", "input_image"},
                                                         {"image_url", "data:image/png;base64,AA=="}}})}}})},
       {"max_output_tokens", 4}});

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("IMAGE input is not supported by model task 'coding'"),
            std::string::npos)
      << result.body.dump(2);
  const auto unloaded = Get(std::string("/models/unload/") + kCodingTestModelAlias);
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsDoesNotSilentlyIgnoreImagesOnATextModel) {
  const auto loaded = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  const json body = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"messages",
       json::array({{{"role", "user"},
                     {"content", json::array({
                                     {{"type", "text"}, {"text", "Describe the image."}},
                                     {{"type", "image_url"}, {"image_url", {{"url", "data:image/png;base64,AA=="}}}},
                                 })}}})},
      {"max_completion_tokens", 4},
  };

  const auto result = PostJson(base_url_ + "/v1/chat/completions", body);
  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("multimodal model"), std::string::npos) << result.body.dump(2);

  auto text_body = body;
  text_body["messages"][0]["content"] = "Say hello.";
  const auto healthy = PostJson(base_url_ + "/v1/chat/completions", text_body);
  EXPECT_EQ(healthy.status, 200) << healthy.body.dump(2);
  const auto unloaded = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsRemoteImageUrlsAreClientErrorsIncludingStreaming) {
  const auto loaded = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  httplib::Client client(base_url_);
  client.set_read_timeout(60, 0);
  for (const bool streaming : {false, true}) {
    SCOPED_TRACE(streaming ? "streaming" : "nonstreaming");
    const json body = {
        {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
        {"messages", json::array({{{"role", "user"},
                                   {"content", json::array({{{"type", "image_url"},
                                                             {"image_url", {{"url", "https://example.com/image.png"}}}}})}}})},
        {"stream", streaming},
    };
    const auto result = client.Post("/v1/chat/completions", body.dump(), "application/json");
    ASSERT_TRUE(result) << httplib::to_string(result.error());
    json error;
    if (streaming) {
      ASSERT_EQ(result->status, 200) << result->body;
      std::istringstream stream(result->body);
      std::string line;
      while (std::getline(stream, line)) {
        if (line.rfind("data: ", 0) == 0 && line.find("[DONE]") == std::string::npos) {
          const auto chunk = json::parse(line.substr(6));
          if (chunk.contains("error")) {
            error = chunk["error"];
          }
        }
      }
    } else {
      ASSERT_EQ(result->status, 400) << result->body;
      error = json::parse(result->body)["error"];
    }

    ASSERT_TRUE(error.is_object()) << result->body;
    EXPECT_EQ(error.value("type", ""), "invalid_request_error") << error.dump(2);
    EXPECT_NE(error.value("message", "").find("remote http(s) URLs are not supported"), std::string::npos)
        << error.dump(2);
  }

  const auto unloaded = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsAppliesMediaPolicyBeforeInference) {
  const auto loaded = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  const json image_message = {
      {"role", "user"},
      {"content", json::array({{{"type", "image_url"}, {"image_url", {{"url", "data:image/png;base64,AA=="}}}}})},
  };
  for (const bool with_tools : {false, true}) {
    json body = {
        {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
        {"messages", json::array({image_message})},
        {"max_completion_tokens", 4},
    };
    if (with_tools) {
      body["tools"] = json::array(
          {{{"type", "function"}, {"function", {{"name", "look_up"}, {"parameters", {{"type", "object"}}}}}}});
    } else {
      body["messages"] = json::array(
          {{{"role", "user"}, {"content", "Hello."}}, {{"role", "assistant"}, {"content", "Hi."}}, image_message});
    }

    const auto result = PostJson(base_url_ + "/v1/chat/completions", body);
    EXPECT_EQ(result.status, 400) << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find(with_tools ? "tool definitions" : "first turn"), std::string::npos)
        << result.body.dump(2);
  }

  const auto unloaded = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
}

TEST_F(WebServiceTest, CodingChatCompletionsRejectImageAndAudioInput) {
  const auto loaded = Get(std::string("/models/load/") + kCodingTestModelAlias);
  ASSERT_EQ(loaded["status"], "loaded") << loaded.dump(2);
  const json media_parts = {
      {{"type", "image_url"}, {"image_url", {{"url", "data:image/png;base64,AA=="}}}},
      {{"type", "input_audio"}, {"input_audio", {{"data", "AA=="}, {"format", "wav"}}}},
  };
  for (const std::string prefix : {"", "/catalogs/local"}) {
    for (const auto& media : media_parts) {
      const auto expected = std::string(media.at("type") == "image_url" ? "IMAGE" : "AUDIO") +
                            " input is not supported by model task 'coding'";
      for (const bool stream : {false, true}) {
        SCOPED_TRACE(prefix + media.dump() + (stream ? " streaming" : " non-streaming"));
        const json body = {
            {"model", std::string(kCodingTestModelAlias) + ":1"},
            {"messages", {{{"role", "user"}, {"content", {{{"type", "text"}, {"text", "Write a function."}}, media}}}}},
            {"max_tokens", 4},
            {"stream", stream},
        };
        httplib::Client client(base_url_);
        const auto result = client.Post(prefix + "/v1/chat/completions", body.dump(), "application/json");
        ASSERT_TRUE(result) << httplib::to_string(result.error());
        if (stream) {
          EXPECT_EQ(result->status, 200) << result->body;
          EXPECT_NE(result->body.find("invalid_request_error"), std::string::npos) << result->body;
          EXPECT_NE(result->body.find(expected), std::string::npos) << result->body;
          EXPECT_EQ(result->body.find("chat.completion.chunk"), std::string::npos) << result->body;
        } else {
          EXPECT_EQ(result->status, 400) << result->body;
          EXPECT_NE(ErrorMessageOf(json::parse(result->body)).find(expected), std::string::npos) << result->body;
        }
      }
    }
  }

  const auto unloaded = Get(std::string("/models/unload/") + kCodingTestModelAlias);
  EXPECT_EQ(unloaded["status"], "unloaded") << unloaded.dump(2);
}

TEST_F(WebServiceTest, LocalInferenceRoutesResolveOnlyLocalModels) {
  const auto audio_path = fl::test::GetTestDataPath("Recording.mp3");
  const std::vector<std::pair<std::string, json>> requests = {
      {"/catalogs/local/v1/chat/completions",
       {
           {"model", "local-model:1"},
           {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})},
       }},
      {"/catalogs/local/v1/responses",
       {
           {"model", "local-model:1"},
           {"input", "hello"},
       }},
      {"/catalogs/local/v1/embeddings",
       {
           {"model", "local-model:1"},
           {"input", "hello"},
       }},
      {"/catalogs/local/v1/audio/transcriptions",
       {
           {"model", "local-model:1"},
           {"filename", audio_path.string()},
       }},
  };

  for (const auto& [endpoint, body] : requests) {
    SCOPED_TRACE(endpoint);
    const auto result = PostJson(base_url_ + endpoint, body);

    EXPECT_EQ(result.status, 400) << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find("not loaded"), std::string::npos)
        << result.body.dump(2);
  }

  const auto public_result = PostJson(
      base_url_ + "/v1/chat/completions",
      {
          {"model", "local-model:1"},
          {"messages", json::array({{{"role", "user"}, {"content", "hello"}}})},
      });
  EXPECT_EQ(public_result.status, 404) << public_result.body.dump(2);
}

TEST_F(WebServiceTest, LocalStoredResponsesRemainIsolatedFromPublicRoutes) {
  auto* model = local_catalog_->GetModel(kResponseStoreTestModelAlias);
  ASSERT_NE(model, nullptr);

  const auto load_result = Get(std::string("/catalogs/local/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << load_result.dump(2);

  const std::string model_id = std::string(kResponseStoreTestModelAlias) + ":1";
  const auto first = PostJson(
      base_url_ + "/catalogs/local/v1/responses",
      {
          {"model", model_id},
          {"input", "first turn"},
          {"store", true},
          {"max_output_tokens", 4},
          {"temperature", 0},
      });
  ASSERT_EQ(first.status, 200) << first.body.dump(2);
  const auto first_id = first.body.at("id").get<std::string>();

  const auto local_list = Get("/catalogs/local/v1/responses");
  ASSERT_EQ(local_list["data"].size(), 1u) << local_list.dump(2);
  EXPECT_EQ(local_list["data"][0]["id"], first_id) << local_list.dump(2);
  EXPECT_TRUE(Get("/v1/responses")["data"].empty());

  const auto local_retrieved = GetJson(base_url_ + "/catalogs/local/v1/responses/" + first_id);
  EXPECT_EQ(local_retrieved.status, 200) << local_retrieved.body.dump(2);
  EXPECT_EQ(local_retrieved.body["id"], first_id) << local_retrieved.body.dump(2);

  const auto public_retrieved = GetJson(base_url_ + "/v1/responses/" + first_id);
  EXPECT_EQ(public_retrieved.status, 404) << public_retrieved.body.dump(2);

  const json continuation_body = {
      {"model", model_id},
      {"previous_response_id", first_id},
      {"input", "second turn"},
      {"store", true},
      {"max_output_tokens", 4},
      {"temperature", 0},
  };
  const auto local_continuation = PostJson(base_url_ + "/catalogs/local/v1/responses", continuation_body);
  ASSERT_EQ(local_continuation.status, 200) << local_continuation.body.dump(2);
  const auto continuation_id = local_continuation.body.at("id").get<std::string>();
  EXPECT_EQ(local_continuation.body["previous_response_id"], first_id)
      << local_continuation.body.dump(2);

  const auto public_continuation = PostJson(base_url_ + "/v1/responses", continuation_body);
  EXPECT_EQ(public_continuation.status, 404) << public_continuation.body.dump(2);
  EXPECT_NE(ErrorMessageOf(public_continuation.body).find("Previous response not found"), std::string::npos)
      << public_continuation.body.dump(2);

  const auto deleted =
      json::parse(TestHttpDelete(base_url_ + "/catalogs/local/v1/responses/" + first_id));
  EXPECT_TRUE(deleted["deleted"].get<bool>()) << deleted.dump(2);
  EXPECT_EQ(GetJson(base_url_ + "/catalogs/local/v1/responses/" + first_id).status, 404);
  EXPECT_EQ(GetJson(base_url_ + "/catalogs/local/v1/responses/" + continuation_id).status, 404);
  EXPECT_TRUE(Get("/catalogs/local/v1/responses")["data"].empty());

  const auto unload_result = Get(std::string("/catalogs/local/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unload_result["status"], "unloaded") << unload_result.dump(2);
}

#ifndef _WIN32
TEST_F(WebServiceTest, HalfClosedNonStreamingChatConnectionReceivesCompletion) {
  const auto load_result = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << load_result.dump(2);
  const int client = ::socket(AF_INET, SOCK_STREAM, 0);
  ASSERT_GE(client, 0);
  auto connection = std::make_shared<oatpp::network::tcp::Connection>(client);
  sockaddr_in address{};
  address.sin_family = AF_INET;
  address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
  address.sin_port = htons(static_cast<uint16_t>(std::stoi(base_url_.substr(base_url_.rfind(':') + 1))));
  ASSERT_EQ(::connect(client, reinterpret_cast<sockaddr*>(&address), sizeof(address)), 0);
  timeval timeout{5, 0};
  ASSERT_EQ(::setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof(timeout)), 0);
  const json body = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"messages", json::array({{{"role", "user"}, {"content", "Hello"}}})},
      {"max_tokens", 4},
  };
  const std::string payload = body.dump();
  const std::string message =
      "POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\n"
      "Content-Type: application/json\r\nContent-Length: " +
      std::to_string(payload.size()) + "\r\nConnection: close\r\n\r\n" + payload;
  ASSERT_EQ(::send(client, message.data(), message.size(), 0), static_cast<ssize_t>(message.size()));
  ASSERT_EQ(::shutdown(client, SHUT_WR), 0);
  std::string response;
  char buffer[4096];
  ssize_t received;
  while ((received = ::recv(client, buffer, sizeof(buffer), 0)) > 0) {
    response.append(buffer, static_cast<size_t>(received));
  }

  EXPECT_EQ(received, 0) << "Timed out reading the completion";
  EXPECT_EQ(response.find("HTTP/1.1 200 "), 0u) << response;
  const auto body_start = response.find("\r\n\r\n");
  ASSERT_NE(body_start, std::string::npos) << response;
  EXPECT_TRUE(json::parse(response.substr(body_start + 4)).contains("choices")) << response;
  const auto unload_result = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unload_result["status"], "unloaded") << unload_result.dump(2);
}
#endif

TEST_F(WebServiceTest, ClosingNonStreamingChatConnectionCancelsInferenceAndReleasesSession) {
  const auto load_result = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << load_result.dump(2);
  const auto prior_action_count = telemetry_->Events().actions.size();

  using Socket = decltype(::socket(AF_INET, SOCK_STREAM, 0));
  const Socket client = ::socket(AF_INET, SOCK_STREAM, 0);
  ASSERT_NE(client, static_cast<Socket>(-1));
  auto connection = std::make_shared<oatpp::network::tcp::Connection>(client);
  sockaddr_in address{};
  address.sin_family = AF_INET;
  address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
  address.sin_port = htons(static_cast<uint16_t>(std::stoi(base_url_.substr(base_url_.rfind(':') + 1))));
  ASSERT_EQ(::connect(client, reinterpret_cast<sockaddr*>(&address), sizeof(address)), 0);

  const json body = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"messages", json::array({{{"role", "user"}, {"content", "Hello"}}})},
      {"max_tokens", 1},
  };
  const std::string payload = body.dump();
  const std::string message =
      "POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1\r\n"
      "Content-Type: application/json\r\nContent-Length: " +
      std::to_string(payload.size()) + "\r\nConnection: close\r\n\r\n" + payload;
  linger abortive_close{1, 0};
  ASSERT_EQ(::setsockopt(client, SOL_SOCKET, SO_LINGER, reinterpret_cast<const char*>(&abortive_close),
                         sizeof(abortive_close)),
            0);
  // Reset after HTTP parsing but before inference can finish, independently of the tiny model's generation speed.
  session_manager_->ResetClientOnNextRegistration(std::move(connection));
  ScopeGuard clear_disconnect([&]() noexcept { session_manager_->ResetClientOnNextRegistration(nullptr); });
  ASSERT_EQ(::send(client, message.data(), static_cast<int>(message.size()), 0), static_cast<int>(message.size()));

  bool canceled = false;
  const auto telemetry_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
  while (!canceled && std::chrono::steady_clock::now() < telemetry_deadline) {
    const auto actions = telemetry_->Events().actions;
    for (size_t i = prior_action_count; i < actions.size(); ++i) {
      canceled |= actions[i].action == Action::kOpenAIChatCompletions && actions[i].status == ActionStatus::kCanceled;
    }
    if (!canceled) {
      std::this_thread::sleep_for(std::chrono::milliseconds(10));
    }
  }
  EXPECT_TRUE(canceled) << "The disconnected request completed instead of being canceled";

  const auto stop_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
  while (session_manager_->ActiveCount() > 0 && std::chrono::steady_clock::now() < stop_deadline) {
    std::this_thread::sleep_for(std::chrono::milliseconds(10));
  }
  EXPECT_EQ(session_manager_->ActiveCount(), 0u) << "Disconnected inference did not stop";

  const auto recovered = PostJson(base_url_ + "/v1/chat/completions",
                                  {{"model", std::string(kResponseStoreTestModelAlias) + ":1"},
                                   {"messages", json::array({{{"role", "user"}, {"content", "Hello"}}})},
                                   {"max_tokens", 4}});
  EXPECT_EQ(recovered.status, 200) << recovered.body.dump(2);
  const auto unload_result = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unload_result["status"], "unloaded") << unload_result.dump(2);
}

TEST_F(WebServiceTest, ClosingResponsesStreamCancelsInferenceAndPreservesConversation) {
  const auto load_result = Get(std::string("/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << load_result.dump(2);

  const auto root = PostJson(base_url_ + "/v1/responses",
                             {{"model", std::string(kResponseStoreTestModelAlias) + ":1"},
                              {"input", "Start a conversation"},
                              {"store", true},
                              {"max_output_tokens", 4}});
  ASSERT_EQ(root.status, 200) << root.body.dump(2);
  const auto root_id = root.body.at("id").get<std::string>();

  httplib::Client client(base_url_);
  client.set_read_timeout(10, 0);
  bool received_delta = false;
  const json streaming_request = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"previous_response_id", root_id},
      {"input", "Continue the conversation"},
      {"store", true},
      {"max_output_tokens", 512},
      {"stream", true},
  };

  std::string created_response_id;
  std::string events;
  const auto result = client.Post(
      "/v1/responses", httplib::Headers{}, streaming_request.dump(), "application/json",
      [&](const char* data, size_t length) {
        events.append(data, length);
        const auto event_pos = events.find("event: response.created\ndata: ");
        if (event_pos == std::string::npos) {
          return true;
        }

        const auto json_start = event_pos + std::string("event: response.created\ndata: ").size();
        const auto json_end = events.find('\n', json_start);
        if (json_end == std::string::npos) {
          return true;
        }

        created_response_id = json::parse(events.substr(json_start, json_end - json_start)).at("response").at("id");
        if (events.find("event: response.output_text.delta\ndata: ") == std::string::npos) {
          return true;
        }

        received_delta = true;
        return false;  // close the socket before the generation completes
      });

  EXPECT_FALSE(result);
  ASSERT_TRUE(received_delta) << "The SSE connection closed before a generated event";

  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
  while (session_manager_->ActiveCount() > 0 && std::chrono::steady_clock::now() < deadline) {
    std::this_thread::sleep_for(std::chrono::milliseconds(10));
  }

  EXPECT_EQ(session_manager_->ActiveCount(), 0u) << "Disconnected inference did not stop";
  ASSERT_FALSE(created_response_id.empty());
  EXPECT_EQ(GetJson(base_url_ + "/v1/responses/" + created_response_id).status, 404)
      << "Canceled inference must not publish a completed response";

  const auto recovered = PostJson(base_url_ + "/v1/responses",
                                  {{"model", std::string(kResponseStoreTestModelAlias) + ":1"},
                                   {"previous_response_id", root_id},
                                   {"input", "A fresh continuation"},
                                   {"max_output_tokens", 4}});
  EXPECT_EQ(recovered.status, 200) << recovered.body.dump(2);
  EXPECT_EQ(recovered.body.value("status", ""), "incomplete");
  EXPECT_EQ(recovered.body["incomplete_details"]["reason"], "max_output_tokens");

  const json followup_stream = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"input", "Another conversation"},
      {"max_output_tokens", 4},
      {"stream", true},
  };
  const auto followup = client.Post("/v1/responses", followup_stream.dump(), "application/json");
  ASSERT_TRUE(followup) << httplib::to_string(followup.error());
  EXPECT_EQ(followup->status, 200);
  EXPECT_NE(followup->body.find("event: response.incomplete"), std::string::npos);
  EXPECT_NE(followup->body.find("data: [DONE]"), std::string::npos);

  const auto deleted = json::parse(TestHttpDelete(base_url_ + "/v1/responses/" + root_id));
  EXPECT_TRUE(deleted["deleted"].get<bool>()) << deleted.dump(2);

  const auto unload_result = Get(std::string("/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unload_result["status"], "unloaded") << unload_result.dump(2);
}

TEST_F(WebServiceTest, ResponsesLengthFinishIsIncompleteForStreamingAndNonStreaming) {
  const auto load_result = Get(std::string("/catalogs/local/models/load/") + kResponseStoreTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << load_result.dump(2);

  const json request = {
      {"model", std::string(kResponseStoreTestModelAlias) + ":1"},
      {"input", "Write a long answer."},
      {"max_output_tokens", 1},
  };

  const auto non_streaming = PostJson(base_url_ + "/catalogs/local/v1/responses", request);
  ASSERT_EQ(non_streaming.status, 200) << non_streaming.body.dump(2);
  EXPECT_EQ(non_streaming.body["status"], "incomplete");
  EXPECT_TRUE(non_streaming.body["completed_at"].is_null());
  EXPECT_EQ(non_streaming.body["incomplete_details"]["reason"], "max_output_tokens");
  ASSERT_FALSE(non_streaming.body["output"].empty());
  EXPECT_EQ(non_streaming.body["output"].back()["status"], "incomplete");

  auto streaming_request = request;
  streaming_request["stream"] = true;
  httplib::Client client(base_url_);
  const auto streaming =
      client.Post("/catalogs/local/v1/responses", streaming_request.dump(), "application/json");
  ASSERT_TRUE(streaming) << httplib::to_string(streaming.error());
  ASSERT_EQ(streaming->status, 200) << streaming->body;
  EXPECT_NE(streaming->body.find("event: response.incomplete"), std::string::npos);
  EXPECT_EQ(streaming->body.find("event: response.completed"), std::string::npos);

  json terminal_response;
  json final_output_item;
  std::istringstream events(streaming->body);
  for (std::string line; std::getline(events, line);) {
    if (!line.starts_with("data: ") || line == "data: [DONE]") {
      continue;
    }

    const auto event = json::parse(line.substr(6));
    if (event["type"] == "response.output_item.done") {
      final_output_item = event["item"];
    } else if (event["type"] == "response.incomplete") {
      terminal_response = event["response"];
    }
  }

  ASSERT_FALSE(final_output_item.is_null());
  EXPECT_EQ(final_output_item["status"], "incomplete");
  ASSERT_FALSE(terminal_response.is_null());
  EXPECT_EQ(terminal_response["status"], "incomplete");
  EXPECT_TRUE(terminal_response["completed_at"].is_null());
  EXPECT_EQ(terminal_response["incomplete_details"]["reason"], "max_output_tokens");
  ASSERT_FALSE(terminal_response["output"].empty());
  EXPECT_EQ(terminal_response["output"].back()["status"], "incomplete");

  const auto unload_result = Get(std::string("/catalogs/local/models/unload/") + kResponseStoreTestModelAlias);
  EXPECT_EQ(unload_result["status"], "unloaded") << unload_result.dump(2);
}

TEST_F(WebServiceTest, StreamingChatCompletionsRejectsModifiedStockLarkGrammarBeforeModelResolution) {
  json body = {
      {"model", "alpha-model"},  // in the catalog, never loadable in this fixture
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"tools", json::parse(test::kCodingAgentChatToolsJson)},
      {"stream", true},
  };
  body["tools"][0]["custom"]["format"]["grammar"]["definition"] =
      std::string(tools::kStockGhcpApplyPatchLarkGrammar) + "\n";

  auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("stock GHCP apply-patch"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsStrictContractIsValidatedBeforeModelResolution) {
  for (const bool stream : {false, true}) {
    for (const auto& [strict, expected_status] :
         std::vector<std::pair<json, int>>{{nullptr, 404}, {false, 404}, {true, 400}}) {
      const json body = {
          {"model", "alpha-model"},
          {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
          {"tools",
           json::array({{{"type", "function"},
                         {"function",
                          {{"name", "lookup"},
                           {"parameters", json::object()},
                           {"strict", strict}}}}})},
          {"stream", stream},
      };

      const auto result = PostJson(base_url_ + "/v1/chat/completions", body);
      EXPECT_EQ(result.status, expected_status) << body.dump() << '\n'
                                                << result.body.dump(2);
      if (strict == true) {
        EXPECT_NE(ErrorMessageOf(result.body).find("constrained decoding"), std::string::npos)
            << result.body.dump(2);
      }
    }
  }
}

TEST_F(WebServiceTest, ResponsesStrictContractIsValidatedBeforeModelResolution) {
  for (const bool stream : {false, true}) {
    for (const auto& [strict, expected_status] :
         std::vector<std::pair<json, int>>{{nullptr, 404}, {false, 404}, {true, 400}}) {
      const json body = {
          {"model", "alpha-model"},
          {"input", "hi"},
          {"tools",
           json::array({{{"type", "function"},
                         {"name", "lookup"},
                         {"parameters", json::object()},
                         {"strict", strict}}})},
          {"stream", stream},
      };

      const auto result = PostJson(base_url_ + "/v1/responses", body);
      EXPECT_EQ(result.status, expected_status) << body.dump() << '\n'
                                                << result.body.dump(2);
      if (strict == true) {
        EXPECT_NE(ErrorMessageOf(result.body).find("constrained decoding"), std::string::npos)
            << result.body.dump(2);
      }
    }
  }
}

TEST_F(WebServiceTest, ChatCompletionsRejectsNonBooleanParallelToolCalls) {
  const json body = {
      {"model", "alpha-model"},
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"parallel_tool_calls", "false"},
  };

  const auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("boolean"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsNonBooleanParallelToolCalls) {
  const json body = {
      {"model", "alpha-model"},
      {"input", "hi"},
      {"parallel_tool_calls", "false"},
  };

  const auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("boolean"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsAcceptsTextCustomToolDeclaration) {
  json body = {
      {"model", "alpha-model"},  // in the catalog, never loadable in this fixture
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"tools", json::array({{{"type", "custom"},
                              {"custom", {{"name", "apply_patch"}, {"format", {{"type", "text"}}}}}}})},
  };

  auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  // The declaration was accepted: the request got as far as model resolution, and the only
  // complaint is the model, not the tools.
  EXPECT_EQ(result.status, 404) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("No model matching"), std::string::npos) << result.body.dump(2);
}

TEST_F(WebServiceTest, StreamingChatCompletionsRejectsRequiredChoiceWithoutToolsBeforeSse) {
  const json body = {
      {"model", "alpha-model"},
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"tool_choice", "required"},
      {"stream", true},
  };

  const auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("at least one declared tool"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsModifiedStockCustomToolGrammarFormat) {
  json body = {
      {"model", "alpha-model"},  // in the catalog, never loadable in this fixture
      {"input", "hi"},
      {"tools", json::parse(test::kCodingAgentResponsesToolsJson)},
  };
  body["tools"][0]["format"]["definition"] = std::string(tools::kStockGhcpApplyPatchLarkGrammar) + "\n";

  auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("stock GHCP apply-patch"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, MalformedRawEnvelopeDescriptorIsRejectedBeforeModelResolutionOrSse) {
  for (const bool chat : {false, true}) {
    for (const bool stream : {false, true}) {
      json body = chat
                      ? json{{"model", "alpha-model"},
                             {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})}}
                      : json{{"model", "alpha-model"}, {"input", "hi"}};
      body["stream"] = stream;
      body["metadata"] = {
          {tools::kRawEnvelopeMetadataKey,
           R"({"type":"raw_envelope","tool_name":"edit","start_marker":"BEGIN"})"}};

      const auto endpoint = chat ? "/v1/chat/completions" : "/v1/responses";
      const auto result = PostJson(base_url_ + endpoint, body);

      EXPECT_EQ(result.status, 400) << body.dump() << '\n'
                                    << result.body.dump(2);
      EXPECT_NE(ErrorMessageOf(result.body).find(tools::kRawEnvelopeMetadataKey),
                std::string::npos)
          << result.body.dump(2);
    }
  }
}

TEST_F(WebServiceTest, ResponsesRejectsNonStringRawEnvelopeDescriptorBeforeModelResolutionOrSse) {
  for (const bool stream : {false, true}) {
    const json body = {
        {"model", "alpha-model"},
        {"input", "hi"},
        {"stream", stream},
        {"metadata", {{tools::kRawEnvelopeMetadataKey, {{"type", "raw_envelope"}}}}},
    };

    const auto result = PostJson(base_url_ + "/v1/responses", body);

    EXPECT_EQ(result.status, 400) << body.dump() << '\n'
                                  << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find(tools::kRawEnvelopeMetadataKey),
              std::string::npos)
        << result.body.dump(2);
  }
}

TEST_F(WebServiceTest, RawEnvelopeDescriptorMustReferenceEffectiveCustomTool) {
  const std::string descriptor =
      R"({"type":"raw_envelope","tool_name":"edit","start_marker":"BEGIN","end_marker":"END"})";
  for (const bool chat : {false, true}) {
    for (const bool stream : {false, true}) {
      json body = chat
                      ? json{{"model", "alpha-model"},
                             {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
                             {"tools",
                              json::array({
                                  {{"type", "custom"},
                                   {"custom", {{"name", "edit"}, {"format", {{"type", "text"}}}}}},
                                  {{"type", "custom"},
                                   {"custom", {{"name", "other"}, {"format", {{"type", "text"}}}}}},
                              })},
                             {"tool_choice",
                              {{"type", "custom"}, {"custom", {{"name", "other"}}}}}}
                      : json{{"model", "alpha-model"},
                             {"input", "hi"},
                             {"tools",
                              json::array({
                                  {{"type", "custom"}, {"name", "edit"}},
                                  {{"type", "custom"}, {"name", "other"}},
                              })},
                             {"tool_choice", {{"type", "custom"}, {"name", "other"}}}};
      body["stream"] = stream;
      body["metadata"] = {{tools::kRawEnvelopeMetadataKey, descriptor}};

      const auto endpoint = chat ? "/v1/chat/completions" : "/v1/responses";
      const auto result = PostJson(base_url_ + endpoint, body);

      EXPECT_EQ(result.status, 400) << body.dump() << '\n'
                                    << result.body.dump(2);
      EXPECT_NE(ErrorMessageOf(result.body).find("effective declared custom tool"),
                std::string::npos)
          << result.body.dump(2);
    }
  }
}

TEST_F(WebServiceTest, ConflictingStockRawEnvelopeDescriptorIsRejectedBeforeModelResolutionOrSse) {
  const std::vector<std::string> descriptors{
      R"({"type":"raw_envelope","tool_name":"apply_patch","start_marker":"BEGIN","end_marker":"END"})",
      R"({"type":"raw_envelope","tool_name":"edit","start_marker":"BEGIN","end_marker":"END"})",
  };
  for (const auto& descriptor : descriptors) {
    for (const bool chat : {false, true}) {
      for (const bool stream : {false, true}) {
        json body = chat
                        ? json{{"model", "alpha-model"},
                               {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
                               {"tools", json::parse(test::kCodingAgentChatToolsJson)}}
                        : json{{"model", "alpha-model"},
                               {"input", "hi"},
                               {"tools", json::parse(test::kCodingAgentResponsesToolsJson)}};
        body["tools"].push_back(
            chat ? json{{"type", "custom"},
                        {"custom", {{"name", "edit"}, {"format", {{"type", "text"}}}}}}
                 : json{{"type", "custom"}, {"name", "edit"}});
        body["stream"] = stream;
        body["metadata"] = {{tools::kRawEnvelopeMetadataKey, descriptor}};

        const auto endpoint = chat ? "/v1/chat/completions" : "/v1/responses";
        const auto result = PostJson(base_url_ + endpoint, body);

        EXPECT_EQ(result.status, 400) << body.dump() << '\n'
                                      << result.body.dump(2);
        EXPECT_NE(ErrorMessageOf(result.body).find("conflicts with the stock apply_patch grammar"),
                  std::string::npos)
            << result.body.dump(2);
      }
    }
  }
}

TEST_F(WebServiceTest, GenericRawEnvelopeDescriptorIsAcceptedForAutoAndForcedCustomTool) {
  const std::string descriptor =
      R"({"type":"raw_envelope","tool_name":"edit","start_marker":"BEGIN","end_marker":"END"})";
  for (const bool forced : {false, true}) {
    json body = {
        {"model", "alpha-model"},
        {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
        {"tools",
         json::array({{{"type", "custom"},
                       {"custom", {{"name", "edit"}, {"format", {{"type", "text"}}}}}}})},
        {"metadata", {{tools::kRawEnvelopeMetadataKey, descriptor}}},
    };
    if (forced) {
      body["tool_choice"] = {
          {"type", "custom"}, {"custom", {{"name", "edit"}}}};
    }

    const auto result = PostJson(base_url_ + "/v1/chat/completions", body);

    EXPECT_EQ(result.status, 404) << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find("No model matching"), std::string::npos)
        << result.body.dump(2);
  }
}

TEST_F(WebServiceTest, ResponsesRejectsForcedToolRemovedByAllowedFilter) {
  const json body = {
      {"model", "alpha-model"},
      {"input", "hi"},
      {"tools", json::array({{{"type", "function"}, {"name", "a"}, {"parameters", json::object()}},
                             {{"type", "function"}, {"name", "b"}, {"parameters", json::object()}}})},
      {"tool_choice", {{"type", "function"}, {"name", "a"}}},
      {"allowed_tools", json::array({"b"})},
  };

  const auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("at least one effective tool"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsRequiredAllowedToolsWithNoEffectiveTools) {
  const json body = {
      {"model", "alpha-model"},
      {"input", "hi"},
      {"tools", json::array({{{"type", "function"}, {"name", "a"}, {"parameters", json::object()}}})},
      {"tool_choice",
       {{"type", "allowed_tools"},
        {"mode", "required"},
        {"tools", json::array({{{"type", "custom"}, {"name", "a"}}})}}},
  };

  const auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("wrong tool kind"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsMalformedToolItemsBeforeModelResolution) {
  for (const auto& item : {
           json{{"type", "function_call"}, {"call_id", ""}, {"name", "f"}, {"arguments", "{}"}},
           json{{"type", "function_call"}, {"call_id", "c"}, {"name", ""}, {"arguments", "{}"}},
           json{{"type", "custom_tool_call"}, {"call_id", ""}, {"name", "c"}, {"input", "raw"}},
           json{{"type", "custom_tool_call"}, {"call_id", "c"}, {"name", ""}, {"input", "raw"}},
           json{{"type", "custom_tool_call"}, {"call_id", "c"}, {"name", "c"}},
           json{{"type", "custom_tool_call"}, {"call_id", "c"}, {"name", "c"}, {"input", nullptr}},
           json{{"type", "function_call_output"}, {"call_id", ""}, {"output", "done"}},
           json{{"type", "custom_tool_call_output"}, {"call_id", ""}, {"output", "done"}}}) {
    const json body = {
        {"model", "alpha-model"},
        {"input", json::array({item})},
    };

    const auto result = PostJson(base_url_ + "/v1/responses", body);
    const auto expects_input_error =
        item.at("type") == "custom_tool_call" &&
        (!item.contains("input") || item.at("input").is_null());
    const auto expected_error =
        expects_input_error ? "required and must be a string" : "non-empty string";

    EXPECT_EQ(result.status, 400) << item.dump() << '\n'
                                  << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find(expected_error), std::string::npos)
        << item.dump() << '\n'
        << result.body.dump(2);
  }
}

TEST_F(WebServiceTest, ChatCompletionsCustomCallRequiresStringInputButAcceptsEmptyString) {
  const auto make_body = [](const json& custom) {
    return json{
        {"model", "alpha-model"},
        {"messages",
         json::array({
             {{"role", "assistant"},
              {"tool_calls",
               json::array({{{"id", "call_1"}, {"type", "custom"}, {"custom", custom}}})}},
             {{"role", "tool"}, {"tool_call_id", "call_1"}, {"content", "done"}},
         })},
    };
  };

  for (const auto& custom : {json{{"name", "apply_patch"}},
                             json{{"name", "apply_patch"}, {"input", nullptr}}}) {
    const auto result = PostJson(base_url_ + "/v1/chat/completions", make_body(custom));
    EXPECT_EQ(result.status, 400) << result.body.dump(2);
  }

  const auto accepted = PostJson(
      base_url_ + "/v1/chat/completions",
      make_body(json{{"name", "apply_patch"}, {"input", ""}}));
  EXPECT_EQ(accepted.status, 404) << accepted.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsUnknownOfficialAllowedToolBeforeModelResolution) {
  const json body = {
      {"model", "alpha-model"},
      {"input", "hi"},
      {"tools", json::array({{{"type", "function"}, {"name", "a"}, {"parameters", json::object()}}})},
      {"tool_choice",
       {{"type", "allowed_tools"},
        {"mode", "auto"},
        {"tools", json::array({{{"type", "function"}, {"name", "missing"}}})}}},
  };

  const auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("undeclared tool"), std::string::npos)
      << result.body.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsRejectsMalformedCustomToolGrammarFormat) {
  json body = {
      {"model", test::kLoadableTestModelAlias},
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"tools",
       json::array({{{"type", "custom"},
                     {"custom",
                      {{"name", "apply_patch"},
                       {"format", {{"type", "grammar"}, {"grammar", {{"syntax", "lark"}}}}}}}}})},
  };

  auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("apply_patch"), std::string::npos) << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsMalformedCustomToolGrammarFormat) {
  json body = {
      {"model", test::kLoadableTestModelAlias},
      {"input", "hi"},
      {"tools", json::array({{{"type", "custom"},
                              {"name", "apply_patch"},
                              {"format", {{"type", "grammar"}, {"syntax", "lark"}}}}})},
  };

  auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("apply_patch"), std::string::npos) << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesRejectsUnknownToolTypeAsBadRequest) {
  // An unsupported tool type is a client mistake and must surface as a 400 naming the type, not be silently
  // accepted as a function tool. Mirrors the Chat Completions surface.
  json body = {
      {"model", test::kLoadableTestModelAlias},
      {"input", "hi"},
      {"tools", json::array({{{"type", "web_search"}}})},
  };

  auto result = PostJson(base_url_ + "/v1/responses", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("web_search"), std::string::npos) << result.body.dump(2);
}

TEST_F(WebServiceTest, ChatCompletionsRejectsUnknownToolTypeAsBadRequest) {
  json body = {
      {"model", test::kLoadableTestModelAlias},
      {"messages", json::array({{{"role", "user"}, {"content", "hi"}}})},
      {"tools", json::array({{{"type", "web_search"}}})},
  };

  auto result = PostJson(base_url_ + "/v1/chat/completions", body);

  EXPECT_EQ(result.status, 400) << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("web_search"), std::string::npos) << result.body.dump(2);
}

TEST_F(WebServiceTest, ResponsesAcceptsCustomToolCallTranscriptItems) {
  for (const auto& input : {json("PATCH BODY"), json("")}) {
    json body = {
        {"model", "alpha-model"},  // in the catalog, never loadable in this fixture
        {"input", json::array({
                      {{"type", "message"}, {"role", "user"}, {"content", "patch it"}},
                      {{"type", "custom_tool_call"},
                       {"call_id", "call_2"},
                       {"name", "apply_patch"},
                       {"input", input}},
                      {{"type", "custom_tool_call_output"}, {"call_id", "call_2"}, {"output", "applied"}},
                  })},
        {"tools", json::array({{{"type", "custom"}, {"name", "apply_patch"}}})},
    };

    const auto result = PostJson(base_url_ + "/v1/responses", body);

    // Parsed fine — the only complaint is the model, not the transcript items.
    EXPECT_EQ(result.status, 404) << result.body.dump(2);
    EXPECT_NE(ErrorMessageOf(result.body).find("No model matching"), std::string::npos)
        << result.body.dump(2);
  }
}

TEST_F(WebServiceTest, ResponsesRejectedToolDeclarationIsAClientErrorAndStoresNothing) {
  // Declaring the same tool name twice is rejected by the registry, which happens after the request has been
  // accepted and a response id minted. It is the caller's mistake, so it comes back as a 400 error envelope rather
  // than a stored `failed` response — and nothing about the turn may reach the store.
  auto load_result = Get(std::string("/models/load/") + test::kLoadableTestModelAlias);
  ASSERT_EQ(load_result["status"], "loaded") << "Response: " << load_result.dump(2);

  const auto before = Get("/v1/responses")["data"].size();

  json body = {
      {"model", std::string(test::kLoadableTestModelAlias) + ":1"},
      {"input", "hi"},
      {"store", true},
      {"tools", json::array({{{"type", "custom"}, {"name", "apply_patch"}},
                             {{"type", "function"}, {"name", "apply_patch"}, {"parameters", json::object()}}})},
  };

  auto result = PostJson(base_url_ + "/v1/responses", body);

  ASSERT_EQ(result.status, 400) << result.body.dump(2);
  ASSERT_TRUE(result.body.contains("error")) << result.body.dump(2);
  EXPECT_EQ(result.body["error"].value("type", ""), "invalid_request_error") << result.body.dump(2);
  EXPECT_NE(ErrorMessageOf(result.body).find("apply_patch"), std::string::npos) << result.body.dump(2);

  // A rejected turn leaves the store exactly as it was.
  EXPECT_EQ(Get("/v1/responses")["data"].size(), before);
}

// ========================================================================
// Shutdown with keep-alive client
//
// Regression test for the ~120s stall in WebService::Stop() when a client is holding the connection open with
// HTTP keep-alive (default for httplib::Client, Node's OpenAI/LangChain SDKs, browsers, etc.).
//
// Without the ForceCloseConnectionProvider workaround, oatpp's HttpConnectionHandler::stop() would block in its
// polling loop until the per-connection worker thread's blocking recv() unblocks on its own — which on Windows
// only happens when the TCP keep-alive timer fires (~120s by default).
//
// This test uses its OWN WebService instance (not the shared fixture) so it can exercise Stop() in isolation.
// ========================================================================

class ManagerShutdownEndpointTest : public ::testing::Test {
 protected:
  void SetUp() override {
    Configuration config;
    config.app_name = "shutdown-request-test";
    config.app_data_dir = temp_.string();
    config.model_cache_dir = (temp_.path() / "models").string();
    config.logs_dir = (temp_.path() / "logs").string();
    config.disable_nonessential_telemetry = true;
    config.web_service_endpoints = {"http://127.0.0.1:0"};
    Manager::Create(config).StartWebService();
  }

  void TearDown() override {
    Manager::Destroy();
  }

  test::TempPath temp_ = test::TempPath::CreateTempDir("fl_shutdown_request_");
};

TEST_F(ManagerShutdownEndpointTest, ReturnsBeforeOwnerDestroysService) {
  auto& manager = Manager::Instance();
  ASSERT_EQ(manager.GetWebServiceUrls().size(), 1u);
  httplib::Client client(manager.GetWebServiceUrls()[0]);
  client.set_read_timeout(5, 0);
  EXPECT_FALSE(manager.IsShutdownRequested());

  for (int i = 0; i < 2; ++i) {
    const auto response = client.Post("/shutdown", "", "application/json");
    ASSERT_TRUE(response) << httplib::to_string(response.error());
    EXPECT_EQ(response->status, 200) << response->body;
    EXPECT_EQ(json::parse(response->body).at("status"), "shutting_down");
    EXPECT_TRUE(manager.IsShutdownRequested());
  }

  EXPECT_THROW(manager.GetModelLoadManager().LoadModel("unused-path", "new-model:1"), fl::Exception);

  // Match a standalone host: observe the request, then release the manager on the owner thread.
  Manager::Destroy();
}

TEST_F(ManagerShutdownEndpointTest, ExplicitShutdownStillStopsServiceAfterHttpRequest) {
  auto& manager = Manager::Instance();
  ASSERT_EQ(manager.GetWebServiceUrls().size(), 1u);
  httplib::Client client(manager.GetWebServiceUrls()[0]);
  client.set_read_timeout(5, 0);
  const auto response = client.Post("/shutdown", "", "application/json");
  ASSERT_TRUE(response) << httplib::to_string(response.error());
  ASSERT_EQ(response->status, 200) << response->body;

  manager.Shutdown();
  EXPECT_TRUE(manager.IsShutdownRequested());
  EXPECT_TRUE(manager.GetWebServiceUrls().empty());
  EXPECT_NO_THROW(manager.Shutdown());
}

TEST(WebServiceShutdownTest, StopReturnsQuicklyWithKeepAliveClient) {
  StderrLogger logger;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager model_load_manager(ep_detector, logger);
  SessionManager session_manager(logger);
  TelemetryLogger null_telemetry{"test", fl::test::NullLog()};
  test::MockCatalog catalog;

  WebService service(catalog, catalog, logger, "/tmp/test-cache", model_load_manager, session_manager, null_telemetry,
                     []() {});

  auto urls = service.Start({"http://127.0.0.1:0"});
  ASSERT_EQ(urls.size(), 1u);
  const std::string& base_url = urls[0];

  // httplib::Client uses HTTP keep-alive by default and reuses the underlying TCP connection between requests,
  // which is exactly the case that triggers the stall: after the response, oatpp's per-connection worker is
  // blocked in recv() waiting for the next pipelined request.
  httplib::Client client(base_url);
  client.set_connection_timeout(10, 0);
  client.set_read_timeout(10, 0);
  client.set_keep_alive(true);

  auto res = client.Get("/status");
  ASSERT_TRUE(res) << "GET /status failed: " << httplib::to_string(res.error());
  EXPECT_EQ(res->status, 200);

  // Intentionally do NOT close the client — leave the keep-alive connection open so the server-side worker is
  // sitting in a blocking recv() when Stop() runs.
  const auto stop_start = std::chrono::steady_clock::now();
  service.Stop();
  const auto stop_elapsed = std::chrono::steady_clock::now() - stop_start;
  const auto stop_seconds = std::chrono::duration_cast<std::chrono::seconds>(stop_elapsed).count();

  // Pre-fix behavior was ~120s on Windows (TCP keep-alive default). Allow generous headroom for slow CI while
  // still catching any regression to the old behavior.
  EXPECT_LT(stop_seconds, 30)
      << "WebService::Stop() took " << stop_seconds
      << "s with a keep-alive client connected. Expected <30s; pre-fix this was ~120s on Windows.";
}

namespace {

struct RouteTelemetryCase {
  const char* method;
  const char* path;
  const char* body;
  Action action;
  int status;
};

class WebServiceTelemetryTest : public ::testing::TestWithParam<RouteTelemetryCase> {};

}  // namespace

TEST_P(WebServiceTelemetryTest, ClientErrorRetainsHttpResponseAndRecordsDirectAttribution) {
  test::MockCatalog catalog;
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager load_manager(ep_detector, fl::test::NullLog());
  SessionManager sessions(fl::test::NullLog());
  WebUsageTelemetry telemetry;
  auto cache = test::TempPath::CreateTempDir("fl_route_telemetry_");
  WebService service(catalog, catalog, fl::test::NullLog(), cache.string(), load_manager, sessions, telemetry,
                     []() {});
  const auto urls = service.Start({"http://127.0.0.1:0"});
  ASSERT_EQ(urls.size(), 1u);
  httplib::Client client(urls[0]);
  client.set_read_timeout(10, 0);
  const auto& scenario = GetParam();
  const httplib::Headers headers{{"User-Agent", "telemetry-test-client"}};
  const auto response = std::string(scenario.method) == "POST"
                            ? client.Post(scenario.path, headers, scenario.body, "application/json")
                        : std::string(scenario.method) == "DELETE" ? client.Delete(scenario.path, headers)
                                                                   : client.Get(scenario.path, headers);
  ASSERT_TRUE(response) << httplib::to_string(response.error());
  EXPECT_EQ(response->status, scenario.status);
  const auto body = json::parse(response->body);
  EXPECT_EQ(body.at("error").at("type"), "invalid_request_error");
  service.Stop();

  const auto events = telemetry.Events();
  ASSERT_EQ(events.actions.size(), 1u);
  const auto& action = events.actions[0];
  EXPECT_EQ(action.action, scenario.action);
  EXPECT_EQ(action.status, ActionStatus::kClientError);
  EXPECT_EQ(action.context.user_agent, "unknown-http-client");
  EXPECT_EQ(action.context.correlation_id.size(), 36u);
  EXPECT_FALSE(action.context.indirect);
  EXPECT_TRUE(events.models.empty());
}

TEST(WebServiceTelemetryTest, KnownModelManagementOutcomesRecordResolvedModelId) {
  test::FakeServiceBindings bindings;
  test::MockCatalog catalog;
  catalog.AddModel(Model::FromModelInfo(test::MakeTestModelInfo("alpha-model"), "", bindings.download_manager,
                                        bindings.model_load_manager));
  SessionManager sessions(bindings.logger);
  WebUsageTelemetry telemetry;
  auto cache = test::TempPath::CreateTempDir("fl_model_telemetry_");
  WebService service(catalog, catalog, fl::test::NullLog(), cache.string(), bindings.model_load_manager, sessions,
                     telemetry, []() {});
  const auto urls = service.Start({"http://127.0.0.1:0"});
  ASSERT_EQ(urls.size(), 1u);
  httplib::Client client(urls[0]);
  client.set_read_timeout(10, 0);

  const auto load_response = client.Get("/models/load/alpha-model");
  ASSERT_TRUE(load_response);
  EXPECT_EQ(load_response->status, 400);
  const auto unload_response = client.Get("/models/unload/alpha-model");
  ASSERT_TRUE(unload_response);
  EXPECT_EQ(unload_response->status, 200);
  service.Stop();

  const auto events = telemetry.Events();
  ASSERT_EQ(events.actions.size(), 2u);
  EXPECT_EQ(events.actions[0].action, Action::kModelLoad);
  EXPECT_EQ(events.actions[0].status, ActionStatus::kClientError);
  EXPECT_EQ(events.actions[0].model_id, "alpha-model:1");
  EXPECT_EQ(events.actions[1].action, Action::kModelUnload);
  EXPECT_EQ(events.actions[1].status, ActionStatus::kSkipped);
  EXPECT_EQ(events.actions[1].model_id, "alpha-model:1");
}

INSTANTIATE_TEST_SUITE_P(
    RejectedRequests, WebServiceTelemetryTest,
    ::testing::Values(
        RouteTelemetryCase{"POST", "/v1/chat/completions", "", Action::kOpenAIChatCompletions, 400},
        RouteTelemetryCase{"POST", "/v1/chat/completions", "{", Action::kOpenAIChatCompletions, 400},
        RouteTelemetryCase{"POST", "/v1/audio/transcriptions", "", Action::kOpenAIAudioTranscribe, 400},
        RouteTelemetryCase{"POST", "/v1/embeddings", "", Action::kOpenAIEmbeddings, 400},
        RouteTelemetryCase{"POST", "/v1/responses", "", Action::kOpenAIResponsesCreate, 400},
        RouteTelemetryCase{"GET", "/v1/responses/missing", "", Action::kOpenAIResponsesGet, 404},
        RouteTelemetryCase{"GET", "/v1/responses/missing/input_items", "", Action::kOpenAIResponsesGetInputItems, 404},
        RouteTelemetryCase{"DELETE", "/v1/responses/missing", "", Action::kOpenAIResponsesDelete, 404},
        RouteTelemetryCase{"GET", "/v1/models/missing", "", Action::kOpenAIModelRetrieve, 404}));

TEST(WebServiceTelemetryStatusTest, HttpStatusMapsWithoutMaskingFailures) {
  EXPECT_EQ(ResponseToActionStatus(nullptr), ActionStatus::kFailure);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_200, json::object())), ActionStatus::kSuccess);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_400, json::object())), ActionStatus::kClientError);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_404, json::object())), ActionStatus::kClientError);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_408, json::object())), ActionStatus::kTimeout);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_504, json::object())), ActionStatus::kTimeout);
  EXPECT_EQ(ResponseToActionStatus(JsonResponse(Status::CODE_500, json::object())), ActionStatus::kFailure);
}

class AudioHandlerTest : public ::testing::Test {
 protected:
  test::FakeServiceBindings bindings;
  test::MockCatalog catalog;
  WebUsageTelemetry telemetry;
  SessionManager sessions{bindings.logger};
  ResponseStore store;
  StreamingThreadTracker threads;
  ServiceContext context{catalog, bindings.logger, "", {}, bindings.model_load_manager, sessions, store,
                         telemetry, threads};
  AudioTranscriptionsHandler handler{context};

  void TearDown() override { threads.JoinAll(); }

  static std::shared_ptr<HttpRequestHandler::IncomingRequest> MakeRequest(
      const oatpp::web::protocol::http::Headers& headers, const oatpp::String& body,
      const std::shared_ptr<oatpp::data::stream::IOStream>& connection = nullptr) {
    return HttpRequestHandler::IncomingRequest::createShared(
        connection, {"POST", "/v1/audio/transcriptions", "HTTP/1.1"}, headers,
        std::make_shared<oatpp::data::stream::BufferInputStream>(body),
        std::make_shared<oatpp::web::protocol::http::incoming::SimpleBodyDecoder>());
  }
};

TEST_F(AudioHandlerTest, RejectsInvalidChunkFramingAfterCompleteForm) {
  oatpp::web::protocol::http::Headers headers;
  headers.put("Content-Type", "multipart/form-data; boundary=audio");
  headers.put("Transfer-Encoding", "chunked");
  const std::string form =
      "--audio\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\nunknown-asr\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\nbytes\r\n--audio--\r\n";
  std::ostringstream chunk;
  chunk << std::hex << form.size() << "\r\n" << form;

  // The same complete form with a valid ending reaches the unknown-model lookup.
  EXPECT_EQ(handler.handle(MakeRequest(headers, chunk.str() + "\r\n0\r\n\r\n"))->getStatus().code, 404);
  for (const auto* tail : {"\r\nxyz\r\n\r\n", "\r\n0invalid\r\n\r\n", "\r\n+0\r\n\r\n", "\r\n0;\r\n\r\n",
                           "\r\n0x0\r\n\r\n", "\r\n0;note=\"unfinished\r\n\r\n", "\r\n0\r\n\r",
                           "\r\n10000000000000000\r\n", "xx0\r\n\r\n", "\r\n0\n\r\n", "\r\n0\r\nBad trailer\r\n\r\n",
                           "\r\n0\r\nContent-Length: 1\r\n\r\n", "\r\n0\r\nX-Final: yes\r\n"}) {
    SCOPED_TRACE(tail);
    const auto response = handler.handle(MakeRequest(headers, chunk.str() + tail));
    EXPECT_EQ(response->getStatus().code, 400);
    EXPECT_EQ(response->getHeaders().get("Connection"), "close");
  }
}

TEST_F(AudioHandlerTest, ChunkedJsonConsumesExtensionsAndTrailersButNotTheNextRequest) {
  oatpp::web::protocol::http::Headers headers;
  headers.put("Content-Type", "application/json");
  headers.put("Transfer-Encoding", "Chunked");
  const json body = {{"model", "unknown-asr"}, {"filename", test::GetTestDataPath("Recording.wav").string()}};
  const auto text = body.dump();
  std::ostringstream wire;
  wire << "1;part=first\r\n" << text.front() << "\r\n" << std::hex << std::uppercase << text.size() - 1
       << ";note=\"two; parts\"\r\n" << text.substr(1) << "\r\n00;end\r\nX-Final: yes\r\n\r\nGET /status HTTP/1.1\r\n";
  const auto request = MakeRequest(headers, wire.str());
  EXPECT_EQ(handler.handle(request)->getStatus().code, 404);
  char next[3];
  ASSERT_EQ(request->getBodyStream()->readExactSizeDataSimple(next, sizeof(next)), 3);
  EXPECT_EQ(std::string_view(next, sizeof(next)), "GET");
}

TEST_F(AudioHandlerTest, ChunkedBodyBoundsMetadataAndPayloadSeparately) {
  oatpp::web::protocol::http::Headers headers;
  headers.put("Content-Type", "application/json");
  headers.put("Transfer-Encoding", "chunked");
  const std::string padding(4096, 'x');
  const std::string extension = "1;tag=" + padding + "\r\n";
  const std::string trailer = "X-Tag: " + padding + "\r\n";
  const auto extended = extension + "{\r\n" + extension + "}\r\n0\r\n\r\n";
  const auto trailers = "2\r\n{}\r\n0\r\n" + trailer + trailer + "\r\n";
  for (const auto& wire : {extended, trailers}) {
    const auto response = handler.handle(MakeRequest(headers, wire));
    EXPECT_EQ(response->getStatus().code, 400);
    EXPECT_EQ(response->getHeaders().get("Connection"), "close");
  }

  // Reject a declared over-limit chunk without waiting for its payload.
  const auto response = handler.handle(MakeRequest(headers, "4000001\r\n"));
  EXPECT_EQ(response->getStatus().code, 413);
  EXPECT_EQ(response->getHeaders().get("Connection"), "close");
}

TEST_F(AudioHandlerTest, RejectsAmbiguousFramingBeforeContinueOrBodyRead) {
  using oatpp::network::virtual_::Pipe;
  using oatpp::network::virtual_::Socket;
  for (const auto& [name, first, other_name, second] : {
           std::tuple{"content-length", "1", "Content-Length", "2"},
           std::tuple{"content-length", "0", "Content-Length", "1"},
           std::tuple{"content-length", "1", "Content-Length", "1, 2"},
           std::tuple{"content-length", "1", "Content-Length", "1,"},
           std::tuple{"content-length", "0", "Transfer-Encoding", "chunked"},
           std::tuple{"transfer-encoding", "chunked", "Transfer-Encoding", "CHUNKED"},
           std::tuple{"transfer-encoding", "chunked", "Transfer-Encoding", "gzip"},
           std::tuple{"transfer-encoding", "chunked", "Transfer-Encoding", "gzip, chunked"}}) {
    SCOPED_TRACE(std::string(name) + ": " + first + " / " + other_name + ": " + second);
    oatpp::web::protocol::http::Headers headers;
    headers.put("Content-Type", "application/json");
    headers.put("Expect", "100-continue");
    headers.put(name, first);
    headers.put(other_name, second);
    const auto output = Pipe::createShared();
    const auto connection = Socket::createShared(Pipe::createShared(), output);
    auto request = MakeRequest(headers, "unread", connection);
    const auto response = handler.handle(request);
    EXPECT_EQ(response->getStatus().code, 400);
    EXPECT_EQ(response->getHeaders().get("Connection"), "close");
    output->close();
    char byte = 0;
    EXPECT_LE(output->getReader()->readSimple(&byte, 1), 0) << "Sent 100 Continue";
    EXPECT_EQ(request->getBodyStream()->readSimple(&byte, 1), 1);
    EXPECT_EQ(byte, 'u');
  }
}

TEST_F(AudioHandlerTest, IdenticalContentLengthsConsumeOneJsonBody) {
  const json body = {{"model", "unknown-asr"}, {"filename", test::GetTestDataPath("Recording.wav").string()}};
  const auto text = body.dump();
  const auto length = std::to_string(text.size());
  oatpp::web::protocol::http::Headers headers;
  headers.put("Content-Type", "application/json");
  headers.put("Content-Length", oatpp::String(length));
  headers.put("content-length", oatpp::String(length + ", \t0" + length));
  const auto request = MakeRequest(headers, text + "GET");
  EXPECT_EQ(handler.handle(request)->getStatus().code, 404);
  char next[3];
  ASSERT_EQ(request->getBodyStream()->readExactSizeDataSimple(next, sizeof(next)), 3);
  EXPECT_EQ(std::string_view(next, sizeof(next)), "GET");
}

TEST_F(AudioHandlerTest, HeaderRejectionsDoNotConsumeInputOrReuseTheConnection) {
  using Communication = oatpp::web::protocol::http::utils::CommunicationUtils;
  for (const auto& [type, status] : {std::pair{"audio/wav", 415}, std::pair{"multipart/form-data", 400},
                                     std::pair{"multipart/form-data; boundary=audio", 413}}) {
    SCOPED_TRACE(type);
    oatpp::web::protocol::http::Headers headers;
    headers.put("Content-Type", type);
    headers.put("Content-Length", "67108865");
    headers.put("Connection", "keep-alive");
    auto request = MakeRequest(headers, "unread");
    auto response = handler.handle(request);
    EXPECT_EQ(response->getStatus().code, status);
    char byte = 0;
    ASSERT_EQ(request->getBodyStream()->readSimple(&byte, 1), 1);
    EXPECT_EQ(byte, 'u');
    auto state = Communication::ConnectionState::ALIVE;
    Communication::considerConnectionState(request, response, state);
    EXPECT_EQ(state, Communication::ConnectionState::CLOSING);
  }
}

TEST_F(AudioHandlerTest, RejectsDuplicatesAtPartHeadersBeforeReadingAnotherPayload) {
  for (const auto* name : {"file", "model", "language"}) {
    SCOPED_TRACE(name);
    const std::string header = "--audio\r\nContent-Disposition: form-data; name=\"" + std::string(name) + "\"\r\n\r\n";
    const auto body = header + "one\r\n" + header + std::string(64 * 1024, 'x') + "\r\n--audio--\r\n";
    oatpp::web::protocol::http::Headers headers;
    headers.put("Content-Type", "multipart/form-data; boundary=audio");
    headers.put("Content-Length", oatpp::String(std::to_string(body.size())));
    auto request = MakeRequest(headers, body);
    auto response = handler.handle(request);
    ASSERT_EQ(response->getStatus().code, 400);
    const auto payload = response->getBody();
    const std::string message(reinterpret_cast<const char*>(payload->getKnownData()), payload->getKnownSize());
    EXPECT_NE(message.find("Duplicate multipart field: " + std::string(name)), std::string::npos) << message;
    char byte;
    EXPECT_EQ(request->getBodyStream()->readSimple(&byte, 1), 1) << "Second payload was fully consumed";
  }
}

TEST_F(AudioHandlerTest, StreamingAudioDecoderFailureIsAClientError) {
  if (test::SafeGetEnv("FOUNDRY_TEST_DATA_DIR").empty()) {
    GTEST_SKIP() << "No pre-cached Whisper fixture configured";
  }

  const auto model_path = test::GetTestModelPath(test::kTestAudioModelAlias).string();
  auto info = test::MakeTestModelInfo("telemetry-audio", "microsoft", "automatic-speech-recognition");
  const auto loaded = bindings.model_load_manager.LoadModel(model_path, info.model_id);
  ASSERT_EQ(loaded.status, ModelLoadManager::LoadStatus::kSuccess);
  catalog.AddModel(Model::FromModelInfo(std::move(info), model_path, bindings.download_manager,
                                        bindings.model_load_manager));
  const std::string body =
      "--audio\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\ntelemetry-audio:1\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"file\"; filename=\"private.wav\"\r\n\r\nnot audio\r\n"
      "--audio\r\nContent-Disposition: form-data; name=\"stream\"\r\n\r\ntrue\r\n--audio--\r\n";
  oatpp::web::protocol::http::Headers headers;
  headers.put("Content-Type", "multipart/form-data; boundary=audio");
  headers.put("Content-Length", oatpp::String(std::to_string(body.size())));
  auto response = handler.handle(MakeRequest(headers, body));
  ASSERT_EQ(response->getStatus().code, 200);
  std::string wire;
  char buffer[1024];
  while (const auto count = response->getBody()->readSimple(buffer, sizeof(buffer))) {
    ASSERT_GT(count, 0);
    wire.append(buffer, static_cast<size_t>(count));
  }

  threads.JoinAll();
  EXPECT_NE(wire.find("invalid_request_error"), std::string::npos) << wire;
  EXPECT_EQ(wire.find("private.wav"), std::string::npos);
  EXPECT_EQ(wire.find("not audio"), std::string::npos);

  const auto events = telemetry.Events();
  ASSERT_FALSE(events.actions.empty());
  EXPECT_EQ(events.actions.back().action, Action::kOpenAIAudioTranscribe);
  EXPECT_EQ(events.actions.back().status, ActionStatus::kClientError);
  EXPECT_EQ(std::count(events.exceptions.begin(), events.exceptions.end(), Action::kOpenAIAudioTranscribe), 0);
}

class WebServiceTelemetryInferenceTest : public ::testing::TestWithParam<std::tuple<bool, bool>> {};

TEST_P(WebServiceTelemetryInferenceTest, RouteAndNestedInferenceShareOneOperationContext) {
  test::CpuOnlyEpDetector ep_detector;
  ModelLoadManager load_manager(ep_detector, fl::test::NullLog());
  SessionManager sessions(fl::test::NullLog());
  WebUsageTelemetry telemetry;
  test::FakeServiceBindings bindings;
  test::MockCatalog catalog;
  const auto model_path = test::GetTestModelPath(test::kTestChatModelAlias);
  auto loaded = load_manager.LoadModel(model_path.string(), "telemetry-chat");
  ASSERT_EQ(loaded.status, ModelLoadManager::LoadStatus::kSuccess);

  ModelInfo model_info;
  model_info.model_id = "telemetry-chat";
  model_info.name = "telemetry-chat";
  model_info.task = "chat-completion";
  catalog.AddModel(Model::FromModelInfo(std::move(model_info), model_path.string(),
                                        bindings.download_manager, load_manager));
  auto cache = test::TempPath::CreateTempDir("fl_inference_telemetry_");
  WebService service(catalog, catalog, fl::test::NullLog(), cache.string(), load_manager, sessions, telemetry,
                     []() {});
  const auto urls = service.Start({"http://127.0.0.1:0"});
  ASSERT_EQ(urls.size(), 1u);
  httplib::Client client(urls[0]);
  client.set_read_timeout(60, 0);
  const auto [streaming, responses] = GetParam();
  const auto route_action = responses ? Action::kOpenAIResponsesCreate : Action::kOpenAIChatCompletions;
  json request = {
      {"model", "telemetry-chat"},
      {"stream", streaming},
  };
  if (responses) {
    request["input"] = "Say hello.";
    request["max_output_tokens"] = 2;
  } else {
    request["messages"] = {{{"role", "user"}, {"content", "Say hello."}}};
    request["max_tokens"] = 2;
  }

  const auto response = client.Post(responses ? "/v1/responses" : "/v1/chat/completions",
                                    {{"User-Agent", "telemetry-test-client"}},
                                    request.dump(), "application/json");
  ASSERT_TRUE(response) << httplib::to_string(response.error());
  EXPECT_EQ(response->status, 200) << response->body;
  if (streaming) {
    EXPECT_NE(response->body.find("data: [DONE]"), std::string::npos);
  }

  service.Stop();  // Joins the stream before inspecting its terminal route action.
  const auto events = telemetry.Events();
  ASSERT_EQ(events.actions.size(), 3u);
  ASSERT_EQ(events.models.size(), 1u);
  const auto& usage = events.models[0];
  EXPECT_EQ(usage.model_id, "telemetry-chat");
  EXPECT_EQ(usage.execution_provider, "CPUExecutionProvider");
  EXPECT_EQ(usage.user_agent, "unknown-http-client");
  EXPECT_EQ(usage.num_messages, 1u);
  EXPECT_EQ(usage.stream, streaming);
  EXPECT_TRUE(usage.indirect);
  EXPECT_EQ(usage.correlation_id.size(), 36u);
  std::vector<Action> action_ids;
  for (const auto& action : events.actions) {
    action_ids.push_back(action.action);
    EXPECT_EQ(action.status, ActionStatus::kSuccess);
    EXPECT_EQ(action.model_id, "telemetry-chat");
    EXPECT_EQ(action.context.correlation_id, usage.correlation_id);
    EXPECT_EQ(action.context.user_agent, "unknown-http-client");
    EXPECT_EQ(action.context.indirect, action.action != route_action);
  }

  EXPECT_EQ(action_ids, (std::vector<Action>{Action::kSessionCreate, Action::kSessionProcessRequest,
                                             route_action}));
}

INSTANTIATE_TEST_SUITE_P(StreamingAndNonStreaming, WebServiceTelemetryInferenceTest,
                         ::testing::Combine(::testing::Bool(), ::testing::Bool()));

#endif  // FOUNDRY_LOCAL_HAS_WEB_SERVICE
