// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#include "telemetry/telemetry_logger.h"

#include "telemetry/telemetry_redaction.h"

#include <fmt/format.h>

namespace fl {

namespace {

std::string Text(std::string_view value) {
  return TelemetryInternal::SanitizeTelemetryValue(value);
}

std::string Id(std::string_view value) {
  return TelemetryInternal::SanitizeTelemetryIdentifier(value);
}

}  // namespace

TelemetryLogger::TelemetryLogger(const std::string& app_name, ILogger& logger)
    : app_name_(Text(app_name)), logger_(logger) {
}

void TelemetryLogger::RecordAction(Action action, ActionStatus status, const InvocationContext& context,
                                   int64_t duration_ms, const std::string& model_id) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] Action AppName={} UserAgent={} CorrelationId={} Action={} Status={} "
                          "Direct={} TimeMs={} ModelId={}",
                          app_name_, Text(context.user_agent), Id(context.correlation_id), ActionToString(action),
                          ActionStatusToString(status), !context.indirect, duration_ms, Id(model_id)));
}

void TelemetryLogger::RecordException(Action action, const std::exception& exception,
                                      const InvocationContext& context) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] Error AppName={} UserAgent={} CorrelationId={} Action={} Exception={}",
                          app_name_, Text(context.user_agent), Id(context.correlation_id), ActionToString(action),
                          Text(BoundedTelemetryCString(exception.what()))));
}

void TelemetryLogger::RecordModelUsage(const ModelUsageInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] Model AppName={} UserAgent={} CorrelationId={} ModelId={} EP={} "
                          "Stream={} Direct={} TimeToFirstTokenMs={} "
                          "TotalTimeMs={} TotalTokens={} InputTokenCount={} NumMessages={} "
                          "TelemetryLayer=foundry_local TimingScope=foundry_request",
                          app_name_, Text(info.user_agent), Id(info.correlation_id), Id(info.model_id),
                          Id(info.execution_provider), info.stream, !info.indirect,
                          info.time_to_first_token_ms, info.total_time_ms, info.total_tokens,
                          info.input_token_count, info.num_messages));
}

void TelemetryLogger::RecordAudioUsage(const AudioUsageInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] AudioModel AppName={} UserAgent={} CorrelationId={} ModelId={} EP={} "
                          "AudioSource={} Language={} Stream={} Direct={} TotalTimeMs={} TotalTokens={} "
                          "InputTokenCount={} CompletionTokenCount={} AudioDurationMs={} SampleRate={} Channels={} "
                          "TelemetryLayer=foundry_local TimingScope=foundry_request",
                          app_name_, Text(info.user_agent), Id(info.correlation_id), Id(info.model_id),
                          Id(info.execution_provider), Text(info.audio_source), Text(info.language),
                          info.stream, !info.indirect, info.total_time_ms,
                          info.total_tokens, info.input_token_count, info.completion_token_count,
                          info.audio_duration_ms, info.sample_rate, info.channels));
}

void TelemetryLogger::RecordEpDownloadAttempt(const EpDownloadAttemptInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] EPDownloadAttempt AppName={} UserAgent={} CorrelationId={} Attempts={} "
                          "NumProviders={} Succeeded={} Failed={} Resolved={} Status={} TimeMs={}",
                          app_name_, Text(info.user_agent), Id(info.correlation_id), info.attempts, info.num_providers,
                          info.succeeded, info.failed, info.resolved,
                          ActionStatusToString(info.status), info.duration_ms));
}

void TelemetryLogger::RecordEpDownloadAndRegister(const EpDownloadAndRegisterInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] EPDownloadAndRegister AppName={} UserAgent={} CorrelationId={} Provider={} "
                          "InitReadyState={} DownloadReadyState={} DownloadStatus={} DownloadTimeMs={} "
                          "RegisterReadyState={} RegisterStatus={} RegisterTimeMs={}",
                          app_name_, Text(info.user_agent), Id(info.correlation_id), Id(info.provider_name),
                          Text(info.init_ready_state), Text(info.download_ready_state),
                          ActionStatusToString(info.download_status), info.download_duration_ms,
                          Text(info.register_ready_state), ActionStatusToString(info.register_status),
                          info.register_duration_ms));
}

void TelemetryLogger::RecordDownload(const DownloadInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] Download AppName={} UserAgent={} CorrelationId={} ModelId={} Status={} "
                          "LockWaitMs={} EnumerationMs={} DownloadMs={} TotalSizeBytes={} "
                          "AlreadyCachedBytes={} FileCount={} SkippedFileCount={} "
                          "DownloadWaitResult={} MaxConcurrency={}",
                          app_name_, Text(info.user_agent), Id(info.correlation_id), Id(info.model_id),
                          ActionStatusToString(info.status), info.lock_wait_ms,
                          info.enumeration_ms, info.download_ms, info.total_size_bytes,
                          info.already_cached_bytes, info.file_count, info.skipped_file_count,
                          Text(info.download_wait_result), info.max_concurrency));
}

void TelemetryLogger::RecordCatalogFetch(const CatalogFetchInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] CatalogFetch AppName={} Operation={} Endpoint={} Region={} Format={} "
                          "Status={} TimeMs={} ModelCount={} Error={} UserAgent={} CorrelationId={}",
                          app_name_, Text(info.operation), Text(info.endpoint), Text(info.region),
                          TelemetryInternal::SanitizeTelemetryCatalogFormat(info.format),
                          ActionStatusToString(info.status), info.duration_ms, info.model_count,
                          Text(info.error_message), Text(info.user_agent), Id(info.correlation_id)));
}

void TelemetryLogger::RecordProcessInfo(const ProcessInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] ProcessInfo AppName={} AppVersion={} Publisher={} OsName={} "
                          "OsVersion={} CpuArch={} ProcessName={} DeviceIdStatus={} IsContainer={} "
                          "ContainerType={} IsVirtualMachine={} VirtualizationType={} IsEmulator={} "
                          "HostEnvironment={} EnvironmentDetectionConfidence={} "
                          "DeviceIdScope={} CpuCount={} TotalMemoryMB={} AppDataDir={} ModelCacheDir={} LogsDir={} "
                          "LogLevel={} WebServiceUrlCount={} ExternalUrlCount={}",
                          app_name_, Text(info.app_version), Text(info.publisher), Text(info.os_name),
                          Text(info.os_version),
                          Text(info.cpu_arch), Text(info.process_name), Text(info.device_id_status), info.is_container,
                          Text(info.container_type), info.is_virtual_machine, Text(info.virtualization_type),
                          info.is_emulator, Text(info.host_environment), Text(info.environment_detection_confidence),
                          Text(info.device_id_scope), info.cpu_count, info.total_memory_mb,
                          TelemetryInternal::SanitizeTelemetryPath(info.app_data_dir),
                          TelemetryInternal::SanitizeTelemetryPath(info.model_cache_dir),
                          TelemetryInternal::SanitizeTelemetryPath(info.logs_dir),
                          static_cast<int64_t>(info.log_level), info.web_service_url_count, info.external_url_count));
}

void TelemetryLogger::RecordHardwareInfo(const HardwareInfo& info) {
  logger_.Log(LogLevel::Debug,
              fmt::format("[Telemetry] HardwareInfo AppName={} DeviceTypes={} ExecutionProviders={} "
                          "DeviceTypeCount={} ExecutionProviderCount={} HasCPU={} HasGPU={} HasNPU={} "
                          "TelemetryLayer=foundry_local",
                          app_name_, Text(info.device_types), Text(info.execution_providers), info.device_type_count,
                          info.execution_provider_count, info.has_cpu, info.has_gpu, info.has_npu));
}

void TelemetryLogger::StartSession() {
  logger_.Log(LogLevel::Debug, fmt::format("[Telemetry] SessionStart AppName={}", app_name_));
}

void TelemetryLogger::EndSession() {
  logger_.Log(LogLevel::Debug, fmt::format("[Telemetry] SessionEnd AppName={}", app_name_));
}

}  // namespace fl
