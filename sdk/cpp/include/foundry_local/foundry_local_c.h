// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.
#pragma once

#include <float.h>
#include <stddef.h>
#include <stdint.h>

#ifndef __cplusplus
#include <stdbool.h>
#endif

// SAL2 Definitions
#ifndef _MSC_VER
#define _In_
#define _In_z_
#define _In_opt_
#define _In_opt_z_
#define _Out_
#define _Out_opt_
#define _Outptr_
#define _Outptr_opt_
#define _Inout_
#define _Inout_opt_
#define _Frees_ptr_opt_
#define _Ret_maybenull_
#define _Ret_notnull_
#define _Check_return_
#define _Outptr_result_maybenull_
#define _Outptr_result_maybenull_z_
#define _In_reads_(X)
// ORT's onnxruntime_c_api.h defines `_In_reads_opt_` as a bare token (with no
// parameter form), which is a bug in ORT's SAL fallback block — the macro is
// always invoked as `_In_reads_opt_(len)` so the function-like form below is
// the correct one. If ORT's header was included first (detectable via its
// ORT_API_VERSION sentinel), undef its definition so our redefinition does
// not trip -Wmacro-redefined / -Werror.
#ifdef ORT_API_VERSION
#undef _In_reads_opt_
#endif
#define _In_reads_opt_(X)
#define _Inout_updates_(X)
#define _Out_writes_(X)
#define _Out_writes_opt_(X)
#define _Inout_updates_all_(X)
#define _Out_writes_bytes_all_(X)
#define _Out_writes_all_(X)
#define _Outptr_result_buffer_(X)
#define _Outptr_result_buffer_maybenull_(X)
#define _Success_(X)
#define _Return_type_success_(X)
#define ORT_ALL_ARGS_NONNULL __attribute__((nonnull))
#else
#include <specstrings.h>
#define ORT_ALL_ARGS_NONNULL
#endif

/* -----------------------------------------------------------------------
 * Foundry Local SDK API Version
 * Incremented with each release.
 * Used to request the API function table via FoundryLocalGetApi.
 * ----------------------------------------------------------------------- */
#define FOUNDRY_LOCAL_API_VERSION 5

// Payload schemas evolve independently of the function-table ABI.
#define FOUNDRY_LOCAL_DATA_VERSION 2
#define FOUNDRY_LOCAL_TOOL_DEFINITION_VERSION 2
#define FOUNDRY_LOCAL_REQUEST_PREFLIGHT_RESULT_VERSION 2
#define FOUNDRY_LOCAL_HTTP_TRANSPORT_VERSION 1

/* -----------------------------------------------------------------------
 * Platform export macros (C version)
 * ----------------------------------------------------------------------- */
#if defined(_WIN32)
#if defined(FL_BUILDING_SHARED_LIBRARY)
#define FL_EXPORT __declspec(dllexport)
#elif defined(FL_STATIC_LIBRARY)
#define FL_EXPORT
#else
#define FL_EXPORT __declspec(dllimport)
#endif

#define FL_API_CALL __stdcall
#define FL_MUST_USE_RESULT
#else
// GCC/Clang: mark exported symbols with default visibility so they remain
// exported even when the library is built with -fvisibility=hidden.
#define FL_EXPORT __attribute__((visibility("default")))

#define FL_API_CALL
#define FL_MUST_USE_RESULT __attribute__((warn_unused_result))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#ifdef __cplusplus
#define FL_NO_EXCEPTION noexcept
#else
#define FL_NO_EXCEPTION
#endif

#define FL_TYPE(X) \
  struct fl##X;    \
  typedef struct fl##X fl##X

// Opaque type declarations
FL_TYPE(Api);
FL_TYPE(Catalog);

// Session input/output types
// Need to support generative and predictive, including scenarios where model package provides pre/post processing to a
// predictive model.
// Tensor, text, audio, image. Possibly bytes for realtime audio.
// C++ API can wrap this and provide InputItem/OutputItem/etc. if needed
FL_TYPE(Configuration);
FL_TYPE(Item);
// Queue of items for use in a callback. The producer and consumer threads may differ and change, so we need a queue
// to synchronize. The queue is thread safe and supports multiple producers and consumers.
FL_TYPE(ItemQueue);

FL_TYPE(KeyValuePairs);  // generic key/value pairs. value is optional
FL_TYPE(Manager);
FL_TYPE(Model);
FL_TYPE(ModelInfo);
FL_TYPE(ModelList);

// Generic opaque request/response at this level. Can add more specific things similar to Item if needed.
// C++ API can provide scenario specific types for the user by wrapping these.
// e.g. C++ could have a ChatRequest type that wraps the opaque Request and adds requirements to input/output items and parameters.
// Request accumulates parameters and input items
// Response accumulates output items
FL_TYPE(Request);
FL_TYPE(RequestPreflight);
FL_TYPE(Response);

// Opaque type for a session. Create with loaded Model so Model:Session is 1:M
// The FL Session contains state as needed.
// A FL session with a GenAI model can cache the generator for continuous decoding, and maintain previous input/output
// messages for Responses API usage.
FL_TYPE(Session);

FL_TYPE(Status);

#define FL_TYPE_RELEASE(X) void(FL_API_CALL * X##_Release)(_Frees_ptr_opt_ fl##X * instance) FL_NO_EXCEPTION

#ifdef _MSC_VER
typedef _Return_type_success_(return == 0) flStatus* flStatusPtr;
#else
typedef flStatus* flStatusPtr;
#endif

// Usage: return_type FL_API_T(Name, param0, ...)
// Defines a function pointer returning an arbitrary type.
// API functions should never throw. Exception must be caught in the implementation and returned as a status.
#define FL_API_T(NAME, ...) (FL_API_CALL * NAME)(__VA_ARGS__) FL_NO_EXCEPTION

// Defines a function pointer returning a FoundryLocalStatus*. Result must be checked. Non-null is an error.
#define FL_API_STATUS(NAME, ...) \
  _Check_return_ _Ret_maybenull_ flStatusPtr(FL_API_CALL* NAME)(__VA_ARGS__) FL_NO_EXCEPTION FL_MUST_USE_RESULT

// Used in *.cc files to match the FL_API_STATUS from the declaration.
#define FL_API_STATUS_IMPL(NAME, ...) \
  _Success_(return == 0) _Check_return_ _Ret_maybenull_ flStatusPtr FL_API_CALL NAME(__VA_ARGS__) FL_NO_EXCEPTION

#ifdef __DOXYGEN__
#undef FL_API_STATUS
#define FL_API_STATUS(NAME, ...) flStatus* NAME(__VA_ARGS__)
#undef FL_TYPE_RELEASE
#define FL_TYPE_RELEASE(X) void Release##X(FL##X* input)
#undef NO_EXCEPTION
#define NO_EXCEPTION
#endif

/* -----------------------------------------------------------------------
 * Exported symbols — these are the ONLY symbols the library exports
 * ----------------------------------------------------------------------- */

/** Get the API function table for the requested version. Returns NULL if unsupported.
 *  A binding that needs a feature added in a later version must request that version and fail
 *  when NULL is returned rather than silently downgrading. */
FL_EXPORT const flApi* FL_API_CALL FoundryLocalGetApi(uint32_t version) FL_NO_EXCEPTION;

/** Returns the library version string. */
FL_EXPORT const char* FL_API_CALL FoundryLocalGetVersionString(void) FL_NO_EXCEPTION;

typedef enum flErrorCode {
  FOUNDRY_LOCAL_OK = 0,
  FOUNDRY_LOCAL_ERROR_NOT_IMPLEMENTED = 1,
  FOUNDRY_LOCAL_ERROR_INTERNAL = 2,
  FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT = 3,
  FOUNDRY_LOCAL_ERROR_INVALID_USAGE = 4,
  FOUNDRY_LOCAL_ERROR_OPERATION_CANCELLED = 5,
  FOUNDRY_LOCAL_ERROR_NETWORK = 6,
} flErrorCode;

typedef enum flLogLevel {
  FOUNDRY_LOCAL_LOG_VERBOSE = 0,
  FOUNDRY_LOCAL_LOG_DEBUG = 1,
  FOUNDRY_LOCAL_LOG_INFO = 2,
  FOUNDRY_LOCAL_LOG_WARNING = 3,
  FOUNDRY_LOCAL_LOG_ERROR = 4,
  FOUNDRY_LOCAL_LOG_FATAL = 5
} flLogLevel;

typedef enum flDeviceType {
  FOUNDRY_LOCAL_DEVICE_NOTSET = 0,
  FOUNDRY_LOCAL_DEVICE_CPU = 1,
  FOUNDRY_LOCAL_DEVICE_GPU = 2,
  FOUNDRY_LOCAL_DEVICE_NPU = 3
} flDeviceType;

typedef enum flCatalogType {
  FOUNDRY_LOCAL_CATALOG_PUBLIC = 0,
  FOUNDRY_LOCAL_CATALOG_LOCAL = 1,
  FOUNDRY_LOCAL_CATALOG_AZURE_REGISTRY = 2,
} flCatalogType;

/// Tensor element data types. Values match ONNX TensorProto.DataType.
typedef enum flTensorDataType {
  FOUNDRY_LOCAL_TENSOR_UNDEFINED = 0,
  FOUNDRY_LOCAL_TENSOR_FLOAT = 1,
  FOUNDRY_LOCAL_TENSOR_UINT8 = 2,
  FOUNDRY_LOCAL_TENSOR_INT8 = 3,
  FOUNDRY_LOCAL_TENSOR_UINT16 = 4,
  FOUNDRY_LOCAL_TENSOR_INT16 = 5,
  FOUNDRY_LOCAL_TENSOR_INT32 = 6,
  FOUNDRY_LOCAL_TENSOR_INT64 = 7,
  FOUNDRY_LOCAL_TENSOR_STRING = 8,
  FOUNDRY_LOCAL_TENSOR_BOOL = 9,
  FOUNDRY_LOCAL_TENSOR_FLOAT16 = 10,
  FOUNDRY_LOCAL_TENSOR_DOUBLE = 11,
  FOUNDRY_LOCAL_TENSOR_UINT32 = 12,
  FOUNDRY_LOCAL_TENSOR_UINT64 = 13,
  FOUNDRY_LOCAL_TENSOR_COMPLEX64 = 14,
  FOUNDRY_LOCAL_TENSOR_COMPLEX128 = 15,
  FOUNDRY_LOCAL_TENSOR_BFLOAT16 = 16,
  FOUNDRY_LOCAL_TENSOR_FLOAT8E4M3FN = 17,
  FOUNDRY_LOCAL_TENSOR_FLOAT8E4M3FNUZ = 18,
  FOUNDRY_LOCAL_TENSOR_FLOAT8E5M2 = 19,
  FOUNDRY_LOCAL_TENSOR_FLOAT8E5M2FNUZ = 20,
  FOUNDRY_LOCAL_TENSOR_UINT4 = 21,
  FOUNDRY_LOCAL_TENSOR_INT4 = 22,
  FOUNDRY_LOCAL_TENSOR_FLOAT4E2M1 = 23,
  FOUNDRY_LOCAL_TENSOR_FLOAT8E8M0 = 24,
} flTensorDataType;

/* -----------------------------------------------------------------------
 * Well-known property key constants for ModelInfo string/int properties.
 * The underlying storage is string-keyed, so arbitrary keys can also be used.
 *
 * _STR suffix = string property (use Info_GetStringProperty)
 * _INT suffix = int64_t property (use Info_GetIntProperty)
 *
 * "optional" means the property may not be present (nullptr / default_value).
 * Bool properties use int64_t: 0 = false, 1 = true.
 * ----------------------------------------------------------------------- */

/* flModelInfo String properties */
#define FOUNDRY_LOCAL_MODEL_PROP_DISPLAY_NAME_STR "display_name"                ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_MODEL_TYPE_STR "type"                          ///< e.g. "onnx"
#define FOUNDRY_LOCAL_MODEL_PROP_PUBLISHER_STR "publisher"                      ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_LICENSE_STR "license"                          ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_LICENSE_DESCRIPTION_STR "license_description"  ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_TASK_STR "task"                                ///< e.g. "chat-completion", "coding"
#define FOUNDRY_LOCAL_MODEL_PROP_MODEL_PROVIDER_STR "model_provider"            ///< e.g. "FoundryLocal"
#define FOUNDRY_LOCAL_MODEL_PROP_MIN_FL_VERSION_STR "min_fl_version"            ///< minimum Foundry Local version required
#define FOUNDRY_LOCAL_MODEL_PROP_PARENT_URI_STR "parent_uri"                    ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_TOOL_CALL_START_STR "tool_call_start"          ///< optional tool call start marker token
#define FOUNDRY_LOCAL_MODEL_PROP_TOOL_CALL_END_STR "tool_call_end"              ///< optional tool call end marker token
#define FOUNDRY_LOCAL_MODEL_PROP_REASONING_START_STR "reasoning_start"          ///< optional reasoning/think start marker token
#define FOUNDRY_LOCAL_MODEL_PROP_REASONING_END_STR "reasoning_end"              ///< optional reasoning/think end marker token
#define FOUNDRY_LOCAL_MODEL_PROP_DEVICE_TYPE_STR "device_type"                  ///< CPU, GPU, or NPU
#define FOUNDRY_LOCAL_MODEL_PROP_EP_STR "execution_provider"                    ///< optional execution provider
#define FOUNDRY_LOCAL_MODEL_PROP_ENTITY_TYPE_STR "entity_type"                  ///< fixed to "Model" for BYOM
#define FOUNDRY_LOCAL_MODEL_PROP_AUTHOR_STR "author"                            ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_QUANTIZATION_STR "quantization"                ///< optional
#define FOUNDRY_LOCAL_MODEL_PROP_CREATION_TIME_STR "creation_time"              ///< ISO-8601 UTC timestamp

/* flModelInfo Int properties. Comments provide details on the type and expected values. */
#define FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_TOOL_CALLING_INT "supports_tool_calling"          ///< optional bool (not set or -1=unknown, 0=false, 1=true)
#define FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_REASONING_INT "supports_reasoning"                ///< optional bool (not set or -1=unknown, 0=false, 1=true)
#define FOUNDRY_LOCAL_MODEL_PROP_FILESIZE_MB_INT "filesize_mb"                              ///< optional int32_t
#define FOUNDRY_LOCAL_MODEL_PROP_MIN_VRAM_BYTES_INT "min_vram_bytes"                        ///< optional int64_t
#define FOUNDRY_LOCAL_MODEL_PROP_MAX_OUTPUT_TOKENS_INT "max_output_tokens"                  ///< optional int32_t
#define FOUNDRY_LOCAL_MODEL_PROP_CREATED_AT_UNIX_INT "created_at_unix"                      ///< Unix timestamp. default=0
#define FOUNDRY_LOCAL_MODEL_PROP_IS_TEST_MODEL_INT "is_test_model"                          ///< bool (0=false, 1=true)
#define FOUNDRY_LOCAL_MODEL_PROP_CONTEXT_LENGTH_INT "context_length"                        ///< optional int64_t
#define FOUNDRY_LOCAL_MODEL_PROP_SUPPORTS_HYBRID_REASONING_INT "supports_hybrid_reasoning"  ///< optional bool

#define FOUNDRY_LOCAL_MODEL_PROP_INPUT_MODALITIES_STR "input_modalities"    ///< optional, comma-separated
#define FOUNDRY_LOCAL_MODEL_PROP_OUTPUT_MODALITIES_STR "output_modalities"  ///< optional, comma-separated
#define FOUNDRY_LOCAL_MODEL_PROP_CAPABILITIES_STR "capabilities"            ///< optional, comma-separated

/* -----------------------------------------------------------------------
 * Well-known parameter keys for Request_SetOptions / Session_SetOptions.
 * Values are JSON-typed strings: floats as "0.7", ints as "256", bools as "true"/"false",
 * strings as their literal value, objects/arrays as JSON text.
 * Arbitrary keys beyond these are allowed — the implementation passes them through.
 * ----------------------------------------------------------------------- */

/* Sampling / generation parameters that can be specified as options for generative sessions. */
#define FOUNDRY_LOCAL_PARAM_TEMPERATURE "temperature"              ///< float [0.0, 2.0]. default model-specific
#define FOUNDRY_LOCAL_PARAM_TOP_P "top_p"                          ///< float [0.0, 1.0]. nucleus sampling
#define FOUNDRY_LOCAL_PARAM_TOP_K "top_k"                          ///< int. top-k sampling
#define FOUNDRY_LOCAL_PARAM_MAX_OUTPUT_TOKENS "max_output_tokens"  ///< int. max tokens to generate
/// Float frequency penalty. Currently only the neutral value 0 is supported.
#define FOUNDRY_LOCAL_PARAM_FREQUENCY_PENALTY "frequency_penalty"
/// Float presence penalty. Currently only the neutral value 0 is supported.
#define FOUNDRY_LOCAL_PARAM_PRESENCE_PENALTY "presence_penalty"
#define FOUNDRY_LOCAL_PARAM_SEED "seed"                      ///< int. for reproducible outputs
#define FOUNDRY_LOCAL_PARAM_EARLY_STOPPING "early_stopping"  ///< bool. whether to stop on stop sequence or only at max tokens
#define FOUNDRY_LOCAL_PARAM_DO_SAMPLE "do_sample"            ///< bool. whether to sample (false = greedy decoding)

/* Request options */
#define FOUNDRY_LOCAL_PARAM_TOOL_CHOICE "tool_choice"  ///< string: See flToolChoice for the typed enum.

// Types supported in request input and response output
// The Item type is opaque and supports various usages. The flItemType determines the operations that can be performed.
// the C++ API provides the logical view of the different usages.
// e.g. Messages, Audio, Tool Call, Tool Call Output, etc. are likely to be required for generative. Types need to
//      support usage via OAI Chat Completions and Responses APIs.
// Tensor and possibly other ONNX types (sparse tensor, optional, opaque) for predictive
//  - TBD if we really need to support the additional ones in FL.
//    are there real use cases or is that a 'use ORT directly' scenario?
//
// We leave some space between the different categories of types to allow for future additions
typedef enum flItemType {
  FOUNDRY_LOCAL_ITEM_UNKNOWN = 0,
  FOUNDRY_LOCAL_ITEM_BYTES = 1,  // Raw bytes with an item type tag.
  FOUNDRY_LOCAL_ITEM_TENSOR = 10,
  FOUNDRY_LOCAL_ITEM_TEXT = 20,
  FOUNDRY_LOCAL_ITEM_MESSAGE = 21,         // role + content string.
  FOUNDRY_LOCAL_ITEM_IMAGE = 25,           // Image input/output. Could be bytes or URI (file, memory address, url, etc.)
  FOUNDRY_LOCAL_ITEM_AUDIO = 30,           // Audio input/output. Could be bytes or URI.
  FOUNDRY_LOCAL_ITEM_SPEECH_SEGMENT = 31,  // Output-only. Recognized/translated speech segment.
                                           // Pushed via streaming callback during AudioSession.
  FOUNDRY_LOCAL_ITEM_SPEECH_RESULT = 32,   // Output-only. Final aggregate from AudioSession.
  FOUNDRY_LOCAL_ITEM_TOOL_CALL = 100,      // request to call tool: call id, tool name, arguments
  FOUNDRY_LOCAL_ITEM_TOOL_RESULT = 101,    // response from tool: call id, result
  FOUNDRY_LOCAL_ITEM_QUEUE = 200,          // An item containing an flItemQueue of sub-items. Turtles all the way down.
} flItemType;

typedef enum flTextItemType {
  FOUNDRY_LOCAL_TEXT_ITEM_TYPE_DEFAULT = 0,      ///< Ordinary text (e.g. assistant response). Default for `flTextData`.
  FOUNDRY_LOCAL_TEXT_ITEM_TYPE_REASONING = 1,    ///< Chain-of-thought / `<think>` content from reasoning models.
  FOUNDRY_LOCAL_TEXT_ITEM_TYPE_OPENAI_JSON = 2,  ///< Opaque OpenAI REST JSON payload (chat completions / audio
                                                 ///< transcription request or response). Carried as text so the
                                                 ///< runtime can route it without owning a separate item type.
} flTextItemType;

typedef enum flMessageRole {
  FOUNDRY_LOCAL_ROLE_NONE = 0,
  FOUNDRY_LOCAL_ROLE_SYSTEM = 1,
  FOUNDRY_LOCAL_ROLE_USER = 2,
  FOUNDRY_LOCAL_ROLE_ASSISTANT = 3,
  FOUNDRY_LOCAL_ROLE_TOOL = 4,
  FOUNDRY_LOCAL_ROLE_DEVELOPER = 5,
} flMessageRole;

typedef enum flFinishReason {
  FOUNDRY_LOCAL_FINISH_NONE = 0,        ///< Not finished yet (streaming in progress).
  FOUNDRY_LOCAL_FINISH_ERROR = 1,       ///< Generation stopped due to an error.
  FOUNDRY_LOCAL_FINISH_STOP = 2,        ///< Model finished naturally or hit a stop sequence.
  FOUNDRY_LOCAL_FINISH_LENGTH = 3,      ///< Hit max_tokens / max_completion_tokens limit.
  FOUNDRY_LOCAL_FINISH_TOOL_CALLS = 4,  ///< Model is requesting tool calls.
} flFinishReason;

/// Tool-choice mode for tool-enabled chat requests. Maps to the OpenAI `tool_choice` string
/// values "auto" / "none" / "required". Use via `SearchOptions::tool_choice` for a typed,
/// compile-time-checked field; the raw string form remains available via
/// `FOUNDRY_LOCAL_PARAM_TOOL_CHOICE` for passthrough/advanced use.
typedef enum flToolChoice {
  FOUNDRY_LOCAL_TOOL_CHOICE_AUTO = 0,      ///< Model decides whether to call a tool (default).
  FOUNDRY_LOCAL_TOOL_CHOICE_NONE = 1,      ///< Model must not call a tool; respond with text only.
  FOUNDRY_LOCAL_TOOL_CHOICE_REQUIRED = 2,  ///< Model must call a tool.
} flToolChoice;

/// A borrowed HTTP header. name and value are required, null-terminated HTTP field strings, not necessarily UTF-8.
typedef struct flHttpHeader {
  const char* name;
  const char* value;
} flHttpHeader;

/// One HTTP request. The SDK keeps this structure and all referenced storage valid through ReleaseOperation.
typedef struct flHttpRequestData {
  uint32_t version;             ///< FOUNDRY_LOCAL_HTTP_TRANSPORT_VERSION.
  const char* method;           ///< Required, null-terminated HTTP method.
  const char* url;              ///< Required, null-terminated UTF-8 URL.
  const flHttpHeader* headers;  ///< May be null only when header_count is zero.
  size_t header_count;
  const uint8_t* body;  ///< May be null only when body_size is zero.
  size_t body_size;
  /// Total timeout budget in milliseconds for Send and subsequent Reads, starting at Send; zero means no deadline.
  /// The transport must enforce this budget across calls, not restart it for each Read.
  uint64_t timeout_ms;
} flHttpRequestData;

/// Response status and headers only; the body is obtained with Read.
typedef struct flHttpResponseData {
  uint32_t version;  ///< Initialized by the SDK to FOUNDRY_LOCAL_HTTP_TRANSPORT_VERSION before Send.
  uint32_t status_code;
  const flHttpHeader* headers;  ///< May be null only when header_count is zero.
  size_t header_count;
} flHttpResponseData;

/// Synchronous, streaming HTTP transport for model HTTP requests. All callbacks are required and must not throw.
/// Callbacks may run on SDK worker threads; distinct operations may run concurrently. user_data may be null.
/// The SDK copies this table and retains its context. Retain/Release must be thread-safe and balanced; callback code
/// and user_data must remain valid until the final Release, after all operations have been released.
/// Each operation performs exactly one request: callbacks must not retry, follow redirects, or decompress responses.
/// The SDK's callers own HTTP policy; this contract does not grant automatic redirect or content-decoding support.
/// Fallible callbacks return null on success. On failure, return an owned flStatus created by Status_Create from the
/// same SDK instance; ownership transfers to the SDK, which releases it. HTTP error status codes are not callback
/// failures: Send succeeds with the received status_code. Use error statuses for transport failures or cancellation.
typedef struct flHttpTransport {
  uint32_t version;  ///< Set to FOUNDRY_LOCAL_HTTP_TRANSPORT_VERSION.
  void* user_data;

  void FL_API_T(Retain, _In_opt_ void* user_data);
  void FL_API_T(Release, _In_opt_ void* user_data);

  /// Create local operation state only: no network I/O and no blocking on network activity.
  /// On success, return a non-null operation owned by the SDK until ReleaseOperation; on failure, leave it null.
  FL_API_STATUS(CreateOperation, _In_opt_ void* user_data, _In_ const flHttpRequestData* request,
                _Outptr_ void** out_operation);

  /// Send the request and return once response status and headers are available; do not buffer the entire body.
  /// Response header arrays and strings remain valid until ReleaseOperation. The SDK copies them after Send.
  FL_API_STATUS(Send, _In_ void* operation, _Inout_ flHttpResponseData* response);

  /// Read at most buffer_size bytes into buffer and set out_bytes_read (never greater than buffer_size).
  /// The SDK supplies a non-null buffer and positive buffer_size. A successful zero-byte read means permanent EOF,
  /// not "try again"; successful short reads are allowed. Read is called only after Send succeeds.
  /// Send and Read are serialized for each operation.
  FL_API_STATUS(Read, _In_ void* operation, _Out_writes_(buffer_size) uint8_t* buffer, _In_ size_t buffer_size,
                _Out_ size_t* out_bytes_read);

  /// Thread-safe, non-blocking, idempotent and sticky: may race Send/Read or precede Send. Interrupt pending I/O;
  /// subsequent Send/Read calls must fail with FOUNDRY_LOCAL_ERROR_OPERATION_CANCELLED, even without pending I/O.
  void FL_API_T(Cancel, _In_ void* operation);

  /// Release operation state exactly once, including after cancellation or Send/Read failure.
  /// The SDK waits for Send, Read and Cancel to finish before calling this; no callbacks race on the same operation.
  void FL_API_T(ReleaseOperation, _Frees_ptr_opt_ void* operation);
} flHttpTransport;

/// Token usage statistics returned with a completed response.
typedef struct flUsage {
  uint32_t version;  ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  int64_t prompt_tokens;
  int64_t completion_tokens;
  int64_t total_tokens;
  /* V3 fields go here. Read only when version >= 3. */
} flUsage;

/// Exact token-budget preflight result for a request in the captured session state.
typedef struct flRequestPreflightResult {
  uint32_t version;               ///< Set to FOUNDRY_LOCAL_REQUEST_PREFLIGHT_RESULT_VERSION.
  int64_t prompt_tokens;          ///< Exact number of prompt tokens after request preparation.
  int64_t output_reserve_tokens;  ///< Tokens reserved for generated output.
  int64_t required_tokens;        ///< Total tokens required: prompt plus output reserve.
  int64_t context_limit_tokens;   ///< Effective structural request limit (Engine capacity or Generator context).
  bool fits;                      ///< Structural fit only; does not reserve cache or guarantee live admission.
  int64_t deficit_tokens;         ///< Tokens over budget, or 0 when fits is true.
  /* V3 fields go here. Read only when version >= 3. */
} flRequestPreflightResult;

/// Information about a discoverable execution provider.
/// Returned by Manager_GetDiscoverableEps. Storage is owned by the Manager; the
/// returned pointers and `name` strings are stable for the Manager's lifetime.
/// `is_registered` may be updated by a concurrent Manager_DownloadAndRegisterEps;
/// readers see a recent snapshot.
typedef struct flEpInfo {
  uint32_t version;    ///< Set by impl to FOUNDRY_LOCAL_DATA_VERSION.
  const char* name;    ///< UTF-8 EP name. Stable for Manager lifetime.
  bool is_registered;  ///< Whether the EP is currently registered with ORT.
  /* V3 fields go here. Read only when version >= 3. */
} flEpInfo;

/* -----------------------------------------------------------------------
 * Versioned data structs for item types.
 * Each struct carries a `version` field so the implementation can handle
 * older callers gracefully and new fields can be appended without adding
 * new API functions.
 *
 * Callers set `version` to the compile-time *_VERSION constant.
 * - For Set: tells the implementation which fields are populated.
 * - For Get: tells the implementation how many fields the caller expects.
 * ----------------------------------------------------------------------- */

// Forward declarations for per-type deleter typedefs (defined after each struct).
typedef struct flBytesData flBytesData;
typedef struct flTensorData flTensorData;
typedef struct flImageData flImageData;
typedef struct flAudioData flAudioData;

/// Per-type deleter typedefs. Called when the item is destroyed to free data it owns.
/// The deleter receives a const pointer to the data struct (providing direct access to
/// all fields) plus an optional user_data context. The `mutable_data` field is always
/// populated in the struct passed to the deleter, providing a non-const pointer to free.
/// When setting data with a deleter, `mutable_data` must be non-NULL.
typedef void (*flBytesDataDeleter)(const flBytesData* data, void* user_data);
typedef void (*flTensorDataDeleter)(const flTensorData* data, void* user_data);
typedef void (*flImageDataDeleter)(const flImageData* data, void* user_data);
typedef void (*flAudioDataDeleter)(const flAudioData* data, void* user_data);

/// Versioned struct for TEXT item content.
typedef struct flTextData {
  uint32_t version;     ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const char* text;     ///< UTF-8 text. Borrowed by caller; copied on Set. Pointer into item storage on Get.
  flTextItemType type;  ///< Text type tag. Defaults to FOUNDRY_LOCAL_TEXT_ITEM_TYPE_DEFAULT.
  /* V3 fields go here. Read only when version >= 3. */
} flTextData;

/// Versioned struct for raw bytes data.
struct flBytesData {
  uint32_t version;            ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  flItemType item_type;        ///< The type of item these bytes are from, e.g. AUDIO
  const void* data;            ///< Read-only data pointer. Always populated on Get.
  void* mutable_data;          ///< Writable data pointer. NULL for read-only data. NULL on Get.
  size_t data_size;            ///< Byte count.
  flBytesDataDeleter deleter;  ///< Optional. Called on item destruction to free owned data.
  void* deleter_user_data;     ///< Context for deleter. Ignored if deleter is NULL.
  /* V3 fields go here. Read only when version >= 3. */
};

/// Versioned struct for tensor data.
struct flTensorData {
  uint32_t version;             ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  flTensorDataType data_type;   ///< Element data type.
  const void* data;             ///< Read-only data pointer. Always populated on Get.
  void* mutable_data;           ///< Writable data pointer. NULL for read-only data. NULL on Get.
  const int64_t* shape;         ///< Array of dimension sizes. Length is `rank`.
  size_t rank;                  ///< Number of dimensions.
  flTensorDataDeleter deleter;  ///< Optional. Called on item destruction to free owned data.
  void* deleter_user_data;      ///< Context for deleter. Ignored if deleter is NULL.
  /* V3 fields go here. Read only when version >= 3. */
};

/// Versioned struct for message data.
///
/// Message content is a typed array of part items. Each entry in `content_items`
/// MUST be a `flItem*` whose `flItemType` is one of:
///   - FOUNDRY_LOCAL_ITEM_TEXT
///   - FOUNDRY_LOCAL_ITEM_IMAGE
///   - FOUNDRY_LOCAL_ITEM_AUDIO
/// Other item types are rejected with FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT.
///
/// Single-text messages are expressed as a one-element array containing a TEXT item.
/// Language bindings provide single-string convenience overloads.
typedef struct flMessageData {
  uint32_t version;                    ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  flMessageRole role;                  ///< Message role (FOUNDRY_LOCAL_ROLE_NONE to omit).
  const flItem* const* content_items;  ///< Array of content part items (TEXT/IMAGE/AUDIO).
  size_t content_items_count;          ///< Number of entries in `content_items`.
  const char* name;                    ///< Optional participant name within a role. NULL to omit.
  /* V3 fields go here. Read only when version >= 3. */
} flMessageData;

/// Versioned struct for image data.
/// Set `data`+`data_size` for byte-based images, or `uri` for URI-based images.
struct flImageData {
  uint32_t version;            ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const void* data;            ///< Read-only data pointer. Always populated on Get.
  void* mutable_data;          ///< Writable data pointer. NULL for read-only data. NULL on Get.
  size_t data_size;            ///< Byte count. 0 for URI-based images.
  const char* format;          ///< Image format, e.g. "png". May be NULL for URI-based images.
  const char* uri;             ///< File path, URL, etc. NULL for byte-based images.
  flImageDataDeleter deleter;  ///< Optional. Called on item destruction to free owned data.
  void* deleter_user_data;     ///< Context for deleter. Ignored if deleter is NULL.
  /* V3 fields go here. Read only when version >= 3. */
};

struct flAudioData {
  uint32_t version;            ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const void* data;            ///< Read-only data pointer. Always populated on Get.
  void* mutable_data;          ///< Writable data pointer. NULL for read-only data. NULL on Get.
  size_t data_size;            ///< Byte count. 0 for URI-based audio.
  const char* format;          ///< Audio format, e.g. "mp3", "pcm". May be NULL for URI-based audio.
  const char* uri;             ///< File path, URL, etc. NULL for byte-based audio.
  int sample_rate;             ///< Sample rate in Hz (e.g. 16000). 0 = unspecified.
  int channels;                ///< Channel count: 1 = mono, 2 = stereo. 0 = unspecified.
  flAudioDataDeleter deleter;  ///< Optional. Called on item destruction to free owned data.
  void* deleter_user_data;     ///< Context for deleter. Ignored if deleter is NULL.
};

/// Versioned struct for tool call data.
typedef struct flToolCallData {
  uint32_t version;     ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const char* call_id;  ///< Tool call identifier.
  const char* name;     ///< Tool name.
  /// Arguments for the call, shaped by the registered flToolDefinition with the same `name`:
  /// JSON for FOUNDRY_LOCAL_TOOL_KIND_FUNCTION, raw text for FOUNDRY_LOCAL_TOOL_KIND_CUSTOM.
  /// This C field is a NUL-terminated UTF-8 string and therefore cannot represent embedded NUL
  /// bytes. SetToolCall validates the observable prefix through the first NUL; bytes after that
  /// terminator are outside the value supplied to the API.
  const char* arguments;
  /* V3 fields go here. Read only when version >= 3. */
} flToolCallData;

/// Versioned struct for tool result data.
typedef struct flToolResultData {
  uint32_t version;     ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const char* call_id;  ///< Tool call identifier this result is for.
  const char* result;   ///< Result content.
  /* V3 fields go here. Read only when version >= 3. */
} flToolResultData;

/* -----------------------------------------------------------------------
 * Speech recognition output types.
 *
 * SPEECH_SEGMENT and SPEECH_RESULT items are produced by AudioSession and
 * delivered via the streaming callback / final Response. Callers never
 * construct them — the ABI exposes only Get accessors.
 *
 * Streaming model: zero-or-more kPartial segments for the current utterance,
 * then exactly one kFinal closes it. Segment identity is implicit in stream
 * order; there is no segment id.
 *
 * kPartial text is the cumulative current hypothesis for the segment, not a
 * delta-since-last-event. Consumers replace by stream position.
 * ----------------------------------------------------------------------- */

/// Sentinel for absent flSpeechWord / flSpeechSegmentData / flSpeechResultData time fields.
#define FOUNDRY_LOCAL_DURATION_UNSET INT64_MIN

/// Sentinel for absent confidence value in flSpeechWord. Uses the most-negative finite float
/// (mirrors FOUNDRY_LOCAL_DURATION_UNSET = INT64_MIN). -FLT_MAX is chosen over an in-range value
/// like -1.0f so the sentinel never collides with a legitimate score if "confidence" is ever used
/// for a non-probability metric (e.g. log-probabilities or logits, which can be negative).
#define FOUNDRY_LOCAL_CONFIDENCE_UNSET (-FLT_MAX)

typedef enum flSpeechSegmentKind {
  FOUNDRY_LOCAL_SPEECH_SEGMENT_NONE = 0,     ///< Entry in a final aggregate result.
  FOUNDRY_LOCAL_SPEECH_SEGMENT_PARTIAL = 1,  ///< Streaming: hypothesis for the current segment; may change.
  FOUNDRY_LOCAL_SPEECH_SEGMENT_FINAL = 2,    ///< Streaming: segment is stable, or entry in the final result.
} flSpeechSegmentKind;

/// Versioned struct for a single word within a speech segment.
/// All optional fields use sentinels (FOUNDRY_LOCAL_DURATION_UNSET / FOUNDRY_LOCAL_CONFIDENCE_UNSET / NULL) when absent.
typedef struct flSpeechWord {
  uint32_t version;        ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const char* text;        ///< UTF-8 word text. Always populated.
  int64_t start_time_ms;   ///< Milliseconds from audio start. FOUNDRY_LOCAL_DURATION_UNSET if absent.
  int64_t end_time_ms;     ///< Milliseconds from audio start. FOUNDRY_LOCAL_DURATION_UNSET if absent.
  float confidence;        ///< 0..1 model posterior. FOUNDRY_LOCAL_CONFIDENCE_UNSET if absent.
  const char* speaker_id;  ///< Diarization label. NULL if absent.
  /* V3 fields go here. Read only when version >= 3. */
} flSpeechWord;

/// Versioned struct for SPEECH_SEGMENT item content (output-only).
typedef struct flSpeechSegmentData {
  uint32_t version;           ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  flSpeechSegmentKind kind;   ///< NONE / PARTIAL / FINAL.
  const char* text;           ///< UTF-8. For PARTIAL: cumulative current hypothesis. May be NULL/"".
  int64_t start_time_ms;      ///< Milliseconds from audio start. FOUNDRY_LOCAL_DURATION_UNSET if absent.
  int64_t end_time_ms;        ///< Milliseconds from audio start. FOUNDRY_LOCAL_DURATION_UNSET if absent.
  bool utterance_start;       ///< True on the first PARTIAL of a new utterance. End is implicit.
  const flSpeechWord* words;  ///< Borrowed array. Length = words_count.
  size_t words_count;
  const char* language;  ///< Per-segment language for code-switching. NULL if absent.
  /* V3 fields go here. Read only when version >= 3. */
} flSpeechSegmentData;

/// Versioned struct for SPEECH_RESULT item content (output-only).
/// `segments` entries are SPEECH_SEGMENT items with kind = FINAL or NONE.
typedef struct flSpeechResultData {
  uint32_t version;               ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  const char* text;               ///< UTF-8 concatenated final transcript. May be NULL/"".
  const char* language;           ///< Detected source language. NULL if absent.
  int64_t duration_ms;            ///< Total audio duration. FOUNDRY_LOCAL_DURATION_UNSET if absent.
  const flItem* const* segments;  ///< Borrowed array of SPEECH_SEGMENT items. Length = segments_count.
  size_t segments_count;
  /* V3 fields go here. Read only when version >= 3. */
} flSpeechResultData;

/// Versioned struct that we pass to a callback during Session::ProcessRequest.
/// Guarantees ordering and synchronization via the flItemQueue.
typedef struct flStreamingCallbackData {
  uint32_t version;         ///< Set to FOUNDRY_LOCAL_DATA_VERSION.
  flItemQueue* item_queue;  // One item is added to the queue for each callback.
  // TBD if we need output_index of content_index values at the Session.Run callback level or whether that is
  // handled above when converting to chat completions or responses api events.
} flStreamingCallbackData;

/// The kind of a registered tool. A fixed-width integer rather than a C enum: an enum's underlying
/// type is implementation-defined, so only this makes the field's width part of the ABI contract.
typedef uint32_t flToolKind;

/// Arguments are a JSON object conforming to the definition's `json_schema`, which is required.
#define FOUNDRY_LOCAL_TOOL_KIND_FUNCTION 0u
/// Arguments are NUL-free UTF-8 text. `json_schema` must be NULL or empty — the implementation
/// synthesizes the schema the model is prompted with and delivers the model's payload verbatim.
/// Supplied or generated payloads containing an embedded NUL are invalid and are never truncated.
#define FOUNDRY_LOCAL_TOOL_KIND_CUSTOM 1u

/// Versioned struct for a tool definition registered on a session.
///
/// Version 1 is the short prefix through `json_schema`. It retains its released compatibility:
/// FUNCTION definitions may have an empty but non-NULL `name` for pre-serialized usage. A caller
/// compiled against the 2.0 header allocates only that prefix, so the implementation reads nothing
/// past it unless `version` is 2 or greater.
///
/// Version 2 appends `kind`. Public FUNCTION and CUSTOM definitions using version 2 must have a
/// non-empty `name`.
typedef struct flToolDefinition {
  uint32_t version;         ///< Set to FOUNDRY_LOCAL_TOOL_DEFINITION_VERSION. 0 is invalid.
  const char* name;         ///< Tool name. Case-sensitive; v2 names must be non-empty and unique across kinds.
  const char* description;  ///< Tool description for model context.
  /// JSON schema defining the tool's arguments. FUNCTION: required, must be valid JSON text.
  /// CUSTOM: must be NULL or empty.
  const char* json_schema;
  /* V2 fields go here. Read only when version >= 2. */
  flToolKind kind;  ///< Tool kind. Treated as FOUNDRY_LOCAL_TOOL_KIND_FUNCTION when version < 2.
  /* V3 fields go here. */
} flToolDefinition;

/* -----------------------------------------------------------------------
 * Callback types
 * ----------------------------------------------------------------------- */

/** Progress callback for model downloads. value is 0.0 to 100.0.
 *  Return 0 to continue, non-zero to cancel the operation reporting progress. */
typedef int (*flProgressCallback)(float value, void* user_data);

/** Streaming response event callback. Return 0 to continue, non-zero to cancel. */
typedef int (*flStreamingCallback)(flStreamingCallbackData event, void* user_data);

/** EP download progress callback. ep_name identifies the EP being processed.
 *  value is 0.0 to 100.0.
 *  Return 0 to continue, non-zero to cancel the download. */
typedef int (*flEpProgressCallback)(_In_z_ const char* ep_name, float value, _In_opt_ void* user_data);

/* -----------------------------------------------------------------------
 * API function tables
 *
 * The library exposes its functionality through versioned structs of
 * function pointers. Only three symbols are exported from the shared
 * library; everything else is accessed through these tables.
 *
 * To maintain ABI compatibility, append new entries at the end of each
 * struct. Never remove or reorder existing entries.
 * ----------------------------------------------------------------------- */

// Forward declarations for sub-API structs defined after flApi.
typedef struct flCatalogApi flCatalogApi;
typedef struct flConfigurationApi flConfigurationApi;
typedef struct flItemApi flItemApi;
typedef struct flInferenceApi flInferenceApi;
typedef struct flModelApi flModelApi;

/* --- Root API ---------------------------------------------------------- */
typedef struct flApi {
  /* Status */
  FL_API_STATUS(Status_Create, flErrorCode error_code, _In_ const char* error_msg);
  FL_TYPE_RELEASE(Status);
  flErrorCode FL_API_T(Status_GetErrorCode, _In_ const flStatus* status);
  /// Returned UTF-8 string is owned by the status and valid until Status_Release is called.
  const char* FL_API_T(Status_GetErrorMessage, _In_ const flStatus* status);

  /* Manager lifecycle */
  FL_API_STATUS(Manager_Create, _In_ const flConfiguration* config, _Outptr_ flManager** out_manager);
  FL_TYPE_RELEASE(Manager);

  FL_API_STATUS(Manager_GetCatalog, _In_ const flManager* manager, _Outptr_ flCatalog** out_catalog);
  FL_API_STATUS(Manager_WebServiceStart, _In_ flManager* manager);
  // Get the bound service urls. Returns success with *out_num_urls == 0 when the web service is not running;
  // callers can use that as an "is running" check without a separate API.
  // The returned array and its strings are immutable snapshots owned by the Manager and remain valid
  // until the Manager is released, including across subsequent queries and service start/stop.
  FL_API_STATUS(Manager_WebServiceUrls, _In_ const flManager* manager,
                _Out_ const char* const** out_urls, _Out_ size_t* out_num_urls);
  FL_API_STATUS(Manager_WebServiceStop, _In_ flManager* manager);

  /* Sub-API accessors. Returned pointers are valid for the lifetime of the library. */
  const flCatalogApi* FL_API_T(GetCatalogApi, void);
  const flConfigurationApi* FL_API_T(GetConfigurationApi, void);
  const flItemApi* FL_API_T(GetItemApi, void);
  const flInferenceApi* FL_API_T(GetInferenceApi, void);
  const flModelApi* FL_API_T(GetModelApi, void);

  /* KeyValuePairs */
  void FL_API_T(CreateKeyValuePairs, _Outptr_ flKeyValuePairs** out);
  // add/replace
  void FL_API_T(AddKeyValuePair, _In_ flKeyValuePairs* kvps, _In_ const char* key, _In_ const char* value);
  // get. returns nullptr for not found.
  // Returned string is owned by the kvps. It is invalidated by any subsequent Add/Remove on the same
  // kvps or by KeyValuePairs_Release. Copy it if you need to retain it across such calls.
  const char* FL_API_T(GetKeyValue, _In_ const flKeyValuePairs* kvps, _In_ const char* key);
  /// Returned arrays and their strings are owned by the kvps. They are invalidated by any subsequent
  /// Add/Remove on the same kvps or by KeyValuePairs_Release.
  void FL_API_T(GetKeyValuePairs, _In_ const flKeyValuePairs* kvps,
                _Outptr_ const char* const** keys, _Outptr_ const char* const** values,
                _Out_ size_t* num_entries);
  void FL_API_T(RemoveKeyValuePair, _In_ flKeyValuePairs* kvps, _In_ const char* key);
  FL_TYPE_RELEASE(KeyValuePairs);

  // flModelList is opaque so we can do some optimizations, especially when returning the full list of models
  // in the catalog. we can cache that info in the implementation and avoid creating an array of pointers every time.
  // Cost is iteration is slightly harder, but we can simplify that at the C++ level.
  FL_TYPE_RELEASE(ModelList);
  size_t FL_API_T(ModelList_Size, _In_ const flModelList* models);
  flModel* FL_API_T(ModelList_GetAt, _In_ const flModelList* models, size_t idx);

  /* EP detection */

  /// Get discoverable execution providers. Returns a pointer to an internal
  /// array of versioned flEpInfo structs. The array, the structs, and the
  /// `name` strings are owned by the Manager and remain valid for its lifetime.
  /// `is_registered` values reflect a recent snapshot; concurrent calls to
  /// Manager_DownloadAndRegisterEps may update them in place.
  FL_API_STATUS(Manager_GetDiscoverableEps, _In_ const flManager* manager,
                _Outptr_result_buffer_(*out_count) const flEpInfo** out_eps,
                _Out_ size_t* out_count);

  /// Download and register execution providers. Blocking.
  /// ep_names is an optional array of EP names to download. NULL = all discoverable EPs.
  /// num_ep_names is the number of entries in ep_names. Ignored when ep_names is NULL.
  /// A failure to download or register an optional EP is non-fatal: the SDK continues with the
  /// remaining execution providers (CPU is always available), and per-EP status is observable via
  /// Manager_GetDiscoverableEps (is_registered == false). Returns nullptr on success, including
  /// such partial failures; returns a non-null flStatus* only if the operation was cancelled.
  FL_API_STATUS(Manager_DownloadAndRegisterEps, _In_ flManager* manager,
                _In_opt_ const char* const* ep_names,
                size_t num_ep_names,
                _In_opt_ flEpProgressCallback callback,
                _In_opt_ void* user_data);

  /// Whether an EP download/registration operation is currently in progress.
  /// In shared-host mode observes the running host without starting it. Returns false if the host is unavailable.
  bool FL_API_T(Manager_IsEpDownloadInProgress, _In_ const flManager* manager);

  /// Begin graceful shutdown. Safe to call from any thread. Idempotent.
  /// This signals all ongoing operations to stop and prevents new ones from starting.
  /// If running the web service will be stopped.
  /// Model loads will be prevented.
  /// Existing sessions will be stopped.
  /// Models will be unloaded once that completes.
  /// In shared-host mode this closes only this client's ownership and dependent work; other clients are unaffected.
  /// User must call Manager_Release free the manager instance.
  FL_API_STATUS(Manager_Shutdown, _In_ flManager* manager);

  /// Check if Shutdown has been called.
  bool FL_API_T(Manager_IsShutdownRequested, _In_ const flManager* manager);

  // End V1
  FL_API_STATUS(Manager_GetCatalogByType, _In_ const flManager* manager, flCatalogType catalog_type,
                _Outptr_ flCatalog** out_catalog);

  // End V2
  // V3 adds versioned inference structures without extending this table.
  FL_API_STATUS(Manager_GetCatalogWithOptions, _In_ const flManager* manager, flCatalogType catalog_type,
                _In_opt_ const flKeyValuePairs* options, _Outptr_ flCatalog** out_catalog);
  // End V4
  /* Append new function pointers at the end for future versions and add marker for the end of each version */
} flApi;

struct flItemApi {
  /* Item lifecycle */
  FL_API_STATUS(Create, flItemType type, _Outptr_ flItem** out_item);
  FL_TYPE_RELEASE(Item);

  /// Get the type of an item.
  flItemType FL_API_T(GetType, _In_ const flItem* item);

  /* Setters — must be valid for the flItemType the item was created with, otherwise returns an error.
   */

  /// Set raw bytes data from a versioned struct.
  FL_API_STATUS(SetBytes, _In_ flItem* item, _In_ const flBytesData* bytes);

  /// Set TENSOR data from a versioned struct.
  FL_API_STATUS(SetTensor, _In_ flItem* item, _In_ const flTensorData* tensor);

  /// Set TEXT item content from a versioned struct (text + subtype). Input is copied.
  /// `text_data->text` must be non-NULL.
  FL_API_STATUS(SetText, _In_ flItem* item, _In_ const flTextData* text_data);

  /// Set content for a MESSAGE item from a versioned struct.
  ///
  /// Lifetime: the part flItem*s referenced by `message->content_items` are
  /// borrowed by the MESSAGE item. They must remain valid as long as the
  /// MESSAGE item is used in its current form. Once the runtime retains the
  /// MESSAGE (e.g. into chat history), it deep-copies every part — including
  /// duplicating any IMAGE/AUDIO byte buffers — so the cached message is
  /// fully independent of the caller's storage.
  FL_API_STATUS(SetMessage, _In_ flItem* item, _In_ const flMessageData* message);

  /// Set IMAGE data from a versioned struct. Set data+data_size for bytes, or uri for URI-based.
  FL_API_STATUS(SetImage, _In_ flItem* item, _In_ const flImageData* image);

  /// Set AUDIO data from a versioned struct. Set data+data_size for bytes, or uri for URI-based.
  FL_API_STATUS(SetAudio, _In_ flItem* item, _In_ const flAudioData* audio);

  /// Set content for a TOOL_CALL item from a versioned struct. String fields are NUL-terminated;
  /// `arguments` must contain valid UTF-8 through its first NUL.
  FL_API_STATUS(SetToolCall, _In_ flItem* item, _In_ const flToolCallData* tool_call);
  /// Set content for a TOOL_RESULT item from a versioned struct.
  FL_API_STATUS(SetToolResult, _In_ flItem* item, _In_ const flToolResultData* tool_result);

  /* Getters — must be valid for the flItemType the item was created with, otherwise returns an error. */

  /// Get raw bytes data into a versioned struct. Returned pointer is valid until the item is released.
  FL_API_STATUS(GetBytes, _In_ const flItem* item, _Out_ flBytesData* out_bytes);
  /// Get TEXT item content into a versioned struct. Returned pointer is valid until the item is released.
  FL_API_STATUS(GetText, _In_ const flItem* item, _Out_ flTextData* out_text_data);
  /// Get content of a MESSAGE item into a versioned struct.
  /// Borrowed pointers in the returned struct (content_items array, name, etc.) are owned by the item and
  /// valid until the item is released.
  FL_API_STATUS(GetMessage, _In_ const flItem* item, _Out_ flMessageData* out_message);
  /// Get tensor data into a versioned struct. Returned pointers are valid until the item is released.
  FL_API_STATUS(GetTensor, _In_ const flItem* item, _Out_ flTensorData* out_tensor);
  /// Get image data into a versioned struct. Check data vs uri to determine the image source type.
  /// Borrowed pointers in the returned struct (data, format, uri) are owned by the item and valid until
  /// the item is released.
  FL_API_STATUS(GetImage, _In_ const flItem* item, _Out_ flImageData* out_image);
  /// Get audio data into a versioned struct. Check data vs uri to determine the audio source type.
  /// Borrowed pointers in the returned struct (data, format, uri) are owned by the item and valid until
  /// the item is released.
  FL_API_STATUS(GetAudio, _In_ const flItem* item, _Out_ flAudioData* out_audio);

  /// Get content of a TOOL_CALL item into a versioned struct.
  /// Borrowed pointers in the returned struct (call_id, name, arguments) are owned by the item and valid
  /// until the item is released.
  FL_API_STATUS(GetToolCall, _In_ const flItem* item, _Out_ flToolCallData* out_tool_call);
  /// Get content of a TOOL_RESULT item into a versioned struct.
  /// Borrowed pointers in the returned struct are owned by the item and valid until the item is released.
  FL_API_STATUS(GetToolResult, _In_ const flItem* item, _Out_ flToolResultData* out_tool_result);

  /// Get content of a SPEECH_SEGMENT item into a versioned struct.
  /// Output-only type — there is no SetSpeechSegment. Item_Create with
  /// FOUNDRY_LOCAL_ITEM_SPEECH_SEGMENT returns FOUNDRY_LOCAL_ERROR_INVALID_USAGE.
  /// Borrowed pointers in the returned struct (text, words array, language) are owned by the item and
  /// valid until the item is released.
  FL_API_STATUS(GetSpeechSegment, _In_ const flItem* item, _Out_ flSpeechSegmentData* out_segment);

  /// Get content of a SPEECH_RESULT item into a versioned struct.
  /// Output-only type — there is no SetSpeechResult. Item_Create with
  /// FOUNDRY_LOCAL_ITEM_SPEECH_RESULT returns FOUNDRY_LOCAL_ERROR_INVALID_USAGE.
  /// Borrowed pointers in the returned struct (text, language, segments array) are owned by the item and
  /// valid until the item is released. Each entry of `segments` is a SPEECH_SEGMENT item.
  FL_API_STATUS(GetSpeechResult, _In_ const flItem* item, _Out_ flSpeechResultData* out_result);

  /// Get metadata from the item (read-only).
  /// Returned flKeyValuePairs is owned by the item and valid until the item is released — do not release it.
  FL_API_STATUS(GetMetadata, _In_ const flItem* item, _Outptr_ const flKeyValuePairs** out_metadata);

  /// Get mutable metadata from the item. Returned pairs are owned by the item.
  FL_API_STATUS(GetMutableMetadata, _In_ flItem* item, _Outptr_ flKeyValuePairs** out_metadata);

  /// Get the queue from a QUEUE item. Returned queue is owned by the item — do not release it.
  FL_API_STATUS(GetQueue, _In_ flItem* item, _Outptr_ flItemQueue** out_queue);

  /// ItemQueue
  FL_API_STATUS(ItemQueue_Create, _Outptr_ flItemQueue** out_queue);
  FL_TYPE_RELEASE(ItemQueue);
  FL_API_STATUS(ItemQueue_Push, _In_ flItemQueue* queue, _In_ flItem* item);
  // Remove item from front of queue and return it. Returns false if queue is empty.
  // Caller takes ownership of the item and must call Item_Release when done
  bool FL_API_T(ItemQueue_TryPop, _In_ flItemQueue* queue, _Out_opt_ flItem** out_item);
  size_t FL_API_T(ItemQueue_Size, _In_ const flItemQueue* queue);

  void FL_API_T(ItemQueue_MarkFinished, _In_ flItemQueue* queue);  ///< Producer is done
  bool FL_API_T(ItemQueue_IsFinished, _In_ const flItemQueue* queue);

  // End V1
};

struct flInferenceApi {
  /* Request */
  FL_API_STATUS(Request_Create, _Outptr_ flRequest** out_request);
  FL_TYPE_RELEASE(Request);
  /// Add an item to the request. Request takes ownership of the item if take_ownership is true — caller must keep valid
  /// until the request is finished.
  FL_API_STATUS(Request_AddItem, _In_ flRequest* request, _In_ flItem* item, _In_ bool take_ownership);
  size_t FL_API_T(Request_GetItemCount, _In_ const flRequest* request);
  /// Returned item is owned by the request and valid until the request is released — do not release it.
  FL_API_STATUS(Request_GetItem, _In_ const flRequest* request, size_t idx, _Outptr_ const flItem** out_item);
  /// Set inference options from key/value pairs. Use FOUNDRY_LOCAL_PARAM_* constants for well-known keys.
  /// Values are string representations; the implementation parses them for the appropriate type.
  /// The request copies the data — the caller may release the pairs after this call.
  FL_API_STATUS(Request_SetOptions, _In_ flRequest* request, _In_ const flKeyValuePairs* options);
  /// Cancel the in-flight invocation of a request. This is a no-op while idle or after completion.
  FL_API_STATUS(Request_Cancel, _In_ flRequest* request);

  /* Response */
  FL_API_STATUS(Response_Create, _Outptr_ flResponse** out_response);
  FL_TYPE_RELEASE(Response);
  /// Get output items from the response after Session_Run completes.
  size_t FL_API_T(Response_GetItemCount, _In_ const flResponse* response);
  /// Returned item is owned by the response and valid until the response is released — do not release it.
  FL_API_STATUS(Response_GetItem, _In_ const flResponse* response, size_t idx, _Outptr_ const flItem** out_item);
  /// Get the finish reason after Session_Run completes.
  flFinishReason FL_API_T(Response_GetFinishReason, _In_ const flResponse* response);
  /// Get token usage statistics after Session_Run completes.
  FL_API_STATUS(Response_GetUsage, _In_ const flResponse* response, _Out_ flUsage* out_usage);

  /* Session */
  FL_API_STATUS(Session_Create, _In_ const flModel* model, _Outptr_ flSession** out_session);
  FL_TYPE_RELEASE(Session);

  /// Set streaming callback for the session. Used for subsequent calls to Session_Run. Provide nullptr to unset.
  FL_API_STATUS(Session_SetStreamingCallback, _In_ flSession* session,
                _In_ flStreamingCallback callback, _In_opt_ void* user_data);

  /// Set session-level inference options from key/value pairs. Use FOUNDRY_LOCAL_PARAM_* constants for well-known keys.
  /// Session options apply to all subsequent ProcessRequest calls unless overridden per-request.
  /// The session copies the data — the caller may release the pairs after this call.
  /// For serialized sessions, returns INVALID_USAGE while the session is busy; options remain unchanged.
  FL_API_STATUS(Session_SetOptions, _In_ flSession* session, _In_ const flKeyValuePairs* options);

  /// Process a request for the session.
  /// Provide a pre-allocated response is optional. Use Response_Create.
  /// Intended usage is for pre-allocated on-device outputs.
  /// Response will be allocated otherwise. Caller owns and must call Response_Release.
  /// For streaming, set the event callback on the session before calling this.
  FL_API_STATUS(Session_ProcessRequest, _In_ flSession* session, _In_ const flRequest* request,
                _Inout_ flResponse** response);

  /* Chat-session features — these operate on the conversation state maintained
     by chat sessions. For non-chat session types, tool definitions are ignored,
     turn count returns 0, and UndoTurns returns an error. */

  /// Add a tool definition to the session. The session copies the data — the caller may free the
  /// strings after this call.
  ///
  /// Names are case-sensitive and must be unique within the session across kinds; re-registering a
  /// live name returns FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT. Remove it first to re-register it.
  ///
  /// Only the fields guaranteed by `tool_def->version` are read: version 1 definitions end at
  /// `json_schema` and behave as FOUNDRY_LOCAL_TOOL_KIND_FUNCTION; version 2 and later also read
  /// `kind`. Version 0, versions newer than the implementation, and unknown `kind` values are
  /// rejected with FOUNDRY_LOCAL_ERROR_INVALID_ARGUMENT.
  FL_API_STATUS(Session_AddToolDefinition, _In_ flSession* session, _In_ const flToolDefinition* tool_def);

  /// Remove a previously-added tool definition by name.
  /// `*out_removed` is set to true if a matching tool was found and removed, false otherwise.
  /// An empty name removes nothing; unnamed pre-serialized entries are not registered by name.
  /// A missing tool is NOT an error — only real failures (e.g. null arguments) return a non-null flStatus*.
  FL_API_STATUS(Session_RemoveToolDefinition, _In_ flSession* session, _In_ const char* tool_name,
                _Out_ bool* out_removed);

  /// Get the number of completed turns in the session.
  size_t FL_API_T(Session_GetTurnCount, _In_ const flSession* session);

  /// Undo the last `count` turns. Rewinds the generator and removes the turns' messages from history.
  /// If all turns are undone, the cached generator is destroyed.
  FL_API_STATUS(Session_UndoTurns, _In_ flSession* session, size_t count);

  // End V1

  /// Capture the request and current chat-session state for an exact token-budget preflight.
  /// The returned one-shot handle remains valid after the source request and session are released. The Manager and
  /// its model runtime must remain alive until the handle is executed and released. Execute may run on another
  /// thread; callers must not execute and release the same handle concurrently. Capture fails if the session is
  /// processing a request, including when called from that request's streaming callback.
  FL_API_STATUS(Session_CreateRequestPreflight, _In_ const flSession* session, _In_ const flRequest* request,
                _Outptr_ flRequestPreflight** out_preflight);

  /// Synchronously execute a preflight. This operation may be expensive.
  /// The caller must initialize out_result->version to FOUNDRY_LOCAL_REQUEST_PREFLIGHT_RESULT_VERSION.
  FL_API_STATUS(RequestPreflight_Execute, _In_ flRequestPreflight* preflight,
                _Inout_ flRequestPreflightResult* out_result);

  /// Release a preflight handle. Passing nullptr is allowed.
  FL_TYPE_RELEASE(RequestPreflight);

  // End V2
};

/* --- Configuration API ------------------------------------------------- */
struct flConfigurationApi {
  /// Directory paths passed to this API are UTF-8, including on Windows.
  /// Create a configuration. app_name is required and must not be null/empty.
  FL_API_STATUS(Create, _In_ const char* app_name, _Outptr_ flConfiguration** out_config);
  FL_TYPE_RELEASE(Configuration);
  /// Optional. Default log level. Defaults to Warning.
  FL_API_STATUS(SetDefaultLogLevel, _In_ flConfiguration* config, flLogLevel level);
  /// Optional. Directory for app data. Defaults to ~/.<app_name>.
  /// `{home}` can be used as a placeholder for the user's home directory.
  FL_API_STATUS(SetAppDataDir, _In_ flConfiguration* config, _In_ const char* dir);
  /// Optional. Directory for log files. Defaults to <app_data_dir>/logs.
  FL_API_STATUS(SetLogsDir, _In_ flConfiguration* config, _In_ const char* dir);
  /// Optional. Directory for cached models. Defaults to <app_data_dir>/cache/models.
  FL_API_STATUS(SetModelCacheDir, _In_ flConfiguration* config, _In_ const char* dir);
  /// Optional. Add a catalog URL. Defaults to the Azure Foundry Local Catalog if none added.
  /// Multiple catalogs can be added. Catalogs priority is determined by the order they were added.
  /// Legacy Azure `https://ai.azure.com/.../ux/v1.0` URLs are unsupported. Compatible custom
  /// catalog endpoints may use a different path.
  /// @param filter_override Optional filter string for this catalog. Pass NULL, an empty string,
  /// or `''` for the default `Foundry Local on Devices` deployment option. Prefix catalog-v2
  /// deployment-option values with `deploymentOptions=`. Unqualified values retain the legacy
  /// `foundryLocal` tag semantics.
  FL_API_STATUS(AddCatalogUrl, _In_ flConfiguration* config, _In_ const char* url,
                _In_opt_ const char* filter_override);
  /// Optional. Azure region for the model registry download endpoint
  /// (https://{region}.api.azureml.ms/modelregistry/...). Resolves a model's
  /// asset_id to a downloadable blob storage URL. Defaults to "centralus" when not set.
  FL_API_STATUS(SetCatalogRegion, _In_ flConfiguration* config, _In_ const char* region);
  /// Optional. Add a web service endpoint to bind to.
  /// Defaults to "http://127.0.0.1:0" (ephemeral port) if none added.
  /// Multiple endpoints can be added. Service will bind to all provided endpoints on StartService.
  FL_API_STATUS(AddWebServiceEndpoint, _In_ flConfiguration* config, _In_ const char* url);

  /// Optional. URL of an external Foundry Local service for client-only mode.
  /// When set, the catalog reads only from the local disk cache and local-only
  /// operations (StartWebService, session creation) return errors.
  FL_API_STATUS(SetExternalServiceUrl, _In_ flConfiguration* config, _In_ const char* url);

  /// Optional. Set additional/undocumented options as key/value pairs.
  /// These are passed through to the core implementation. The configuration copies the data.
  FL_API_STATUS(SetAdditionalOptions, _In_ flConfiguration* config, _In_ const flKeyValuePairs* options);

  // End V1

  /// Optional. Route existing execution APIs to the packaged native shared host. Defaults to false (in-process).
  /// Execution, cache removal, EP download/registration or web-service Start starts or joins a compatible host;
  /// metadata, discovery and model downloads do not. Compatibility includes the native build, IPC protocol, platform
  /// and effective catalog/data/cache/provider/web/log/telemetry/additional settings (except UserAgent), not dependency
  /// hashes or packaging paths. The first starter's verified runtime serves all attached clients. Releasing a manager
  /// closes only that client's ownership. The last owner's drained work and reconnect grace precede host exit.
  /// Cannot be combined with SetExternalServiceUrl. Requires API version 3.
  FL_API_STATUS(SetUseSharedHost, _In_ flConfiguration* config, _In_ bool enabled);

  // End V3

  /// Optional. Override model HTTP transport; pass null to restore the default transport. Requires API version 5.
  /// Validates version and all callbacks, copies the table, and retains user_data before returning success.
  /// The caller may then discard the table itself. Replacement/clearing releases the configuration's previous context.
  /// Managers retain their own transport snapshot: this setter does not change any already-created manager.
  /// Validation failure leaves the existing configuration unchanged. Request/response lifetimes are in flHttpTransport.
  /// Manager_Create returns NOT_IMPLEMENTED with shared hosting; host catalog requests cannot use these callbacks.
  FL_API_STATUS(SetModelHttpTransport, _In_ flConfiguration* config, _In_opt_ const flHttpTransport* transport);

  // End V5
};

/* --- Catalog API ------------------------------------------------------- */
struct flCatalogApi {
  /// Get the catalog name. For Azure catalogs this is the catalog URI.
  /// Returned string is owned by the catalog and valid for the catalog's lifetime.
  FL_API_STATUS(GetName, _In_ const flCatalog* catalog, _Out_ const char** out_name);

  /// The caller owns each returned model list and must release it with ModelList_Release. The model handles in a list
  /// are borrowed from the catalog and remain address-valid until the owning manager is destroyed. Releasing a list
  /// does not invalidate its model handles. Models are mutable for load/unload/remove operations; model info is
  /// immutable.
  FL_API_STATUS(GetModels, _In_ const flCatalog* catalog, _Outptr_ flModelList** out_models);
  FL_API_STATUS(GetModel, _In_ const flCatalog* catalog, _In_ const char* alias,
                _Outptr_ flModel** out_model);

  /// Lookup a specific model variant by its unique model ID.
  FL_API_STATUS(GetModelVariant, _In_ const flCatalog* catalog, _In_ const char* model_id,
                _Outptr_ flModel** out_model);

  /// Get the latest version of a model from the catalog.
  FL_API_STATUS(GetLatestVersion, _In_ const flCatalog* catalog, _In_ const flModel* model,
                _Outptr_ flModel** out_model);

  FL_API_STATUS(GetCachedModels, _In_ const flCatalog* catalog, _Outptr_ flModelList** out_models);
  FL_API_STATUS(GetLoadedModels, _In_ const flCatalog* catalog, _Outptr_ flModelList** out_models);

  /// Get all versions of a model alias, optionally narrowed to a specific model name.
  /// @param model_alias Alias of the model (e.g. "phi-4-mini"). Must be non-NULL and non-empty.
  /// @param model_name Optional model name (ModelInfo.Name, e.g. "Phi-4-generic-gpu"). NULL returns
  ///        every model name.
  /// @param max_versions Select latest X versions per model name. Pass 0 (or any
  ///        negative value) for no per-model-name cap.
  /// Each call performs a fresh catalog query; results are not integrated into the
  /// catalog's main lookup indices. Returned handles are owned by the catalog and remain
  /// valid for the catalog's lifetime — repeated queries never invalidate prior results.
  /// Releasing the list does not invalidate the underlying model handles.
  FL_API_STATUS(GetModelVersions, _In_ const flCatalog* catalog, _In_ const char* model_alias,
                _In_opt_ const char* model_name, int32_t max_versions, _Outptr_ flModelList** out_models);

  // End V1
  /// Register a model in a local catalog without taking ownership of its assets.
  /// `model_path` is UTF-8 and must identify a model directory containing genai_config.json.
  /// `model_id` must use the canonical `<name>:<version>` format and be unique in the local catalog.
  /// `metadata.task` is required. The metadata is copied; model identity and location come from the explicit arguments.
  /// Missing display name and modalities receive defaults, while context length comes from model.context_length, then
  /// search.max_length, when positive. A caller-supplied provider remains the default Load override; when omitted,
  /// runtime metadata remains unset and genai_config.json selects the provider during loading.
  FL_API_STATUS(RegisterModel, _In_ flCatalog* catalog, _In_ const char* model_path,
                _In_ const char* model_id, _In_ const flModelInfo* metadata,
                _Outptr_ flModel** out_model);
  /// Unregister by alias or model ID without deleting model assets. A model ID removes only that version/variant;
  /// an alias removes all registered versions and variants in the alias group.
  /// Future catalog queries exclude the registration, but outstanding model handles and their immutable metadata remain
  /// valid until the owning manager is destroyed. Operations that require the retired registration, including Download
  /// and Load, return FOUNDRY_LOCAL_ERROR_INVALID_USAGE; query and cleanup operations such as Unload remain valid.
  FL_API_STATUS(UnregisterModel, _In_ flCatalog* catalog, _In_ const char* alias_or_model_id);

  // End V2
};

/* --- Model API --------------------------------------------------------- */
struct flModelApi {
  /* ModelInfo accessors. flModelInfo is owned by the Model — do not release. */
  FL_API_STATUS(GetInfo, _In_ const flModel* model, _Outptr_ const flModelInfo** out_info);

  /// Get the model input and output information.
  /// Returns arrays of const item pointers describing expected inputs and outputs.
  /// The returned arrays and items are owned by the model — do not release them.
  FL_API_STATUS(GetInputOutputInfo, _In_ const flModel* model,
                _Outptr_ const flItem* const** out_inputs, _Out_ size_t* out_num_inputs,
                _Outptr_ const flItem* const** out_outputs, _Out_ size_t* out_num_outputs);

  /* Model handle operations. Catalog owns Model instances. */
  FL_API_STATUS(IsCached, _In_ const flModel* model, _Out_ int* out_cached);
  /// Returns the UTF-8 inference directory, which may be a revision subdirectory, not the complete cache root.
  /// Returned path string is owned by the model and valid until the owning manager is destroyed or the model's cache
  /// state changes via Download or RemoveFromCache.
  FL_API_STATUS(GetPath, _In_ const flModel* model, _Out_ const char** out_path);
  FL_API_STATUS(Download, _In_ flModel* model, _In_opt_ flProgressCallback callback,
                _In_opt_ void* user_data);

  FL_API_STATUS(IsLoaded, _In_ const flModel* model, _Out_ int* out_loaded);
  FL_API_STATUS(Load, _In_ flModel* model);
  FL_API_STATUS(Unload, _In_ flModel* model);
  /// Removes completed or incomplete cached assets and download state for the selected model variant.
  /// Does not require IsCached to be true. Unload the model and stop downloads before removal.
  /// Applications sharing a cache must coordinate removal with other instances using the model: the download lock
  /// does not protect cache-hit reads or models loaded in another process. A concurrent Download can report success
  /// for a cached model while removal deletes its files, leaving that instance's cached state/path stale.
  /// Externally registered models must be unregistered instead; their files are never deleted.
  FL_API_STATUS(RemoveFromCache, _In_ flModel* model);

  /* Variant support. A model may have multiple device-optimized variants.
     A leaf variant reports itself as its only variant.
     Operations like IsCached/IsLoaded/GetInfo delegate to the selected variant. */

  /// Get the variants of this model. A leaf variant returns a list containing itself.
  /// Caller owns the returned model list and must release it via ModelList_Release.
  FL_API_STATUS(GetVariants, _In_ const flModel* model, _Outptr_ flModelList** out_variants);

  /// Select a specific variant. Error if variant is not in this model's variant list.
  /// Throws if the flModel is for a variant (came from Catalog.GetModelVariant or Model.GetVariants) as that
  /// represent a single variant and the user is likely confused.
  FL_API_STATUS(SelectVariant, _In_ flModel* model, _In_ const flModel* variant);

  // Core identity fields
  // All accessors below return pointers (strings or flKeyValuePairs) owned by the flModelInfo, which is
  // itself owned by the flModel. They remain valid for the lifetime of the model and must not be released.
  const char* FL_API_T(Info_GetId, _In_ const flModelInfo* info);
  const char* FL_API_T(Info_GetName, _In_ const flModelInfo* info);
  int FL_API_T(Info_GetVersion, _In_ const flModelInfo* info);
  const char* FL_API_T(Info_GetAlias, _In_ const flModelInfo* info);
  const char* FL_API_T(Info_GetUri, _In_ const flModelInfo* info);

  /// Get the device type the model is optimized for.
  flDeviceType FL_API_T(Info_GetDeviceType, _In_ const flModelInfo* info);
  /// Returns nullptr if not set.
  const char* FL_API_T(Info_GetExecutionProvider, _In_ const flModelInfo* info);
  /// Model task: "chat-completion", "coding", "vision-language-chat", "embeddings", or "automatic-speech-recognition".
  const char* FL_API_T(Info_GetTask, _In_ const flModelInfo* info);

  /// Get prompt templates as key/value pairs. Returns nullptr if none.
  const flKeyValuePairs* FL_API_T(Info_GetPromptTemplates, _In_ const flModelInfo* info);
  /// Get model settings as key/value pairs. Value may be null for a given key.
  const flKeyValuePairs* FL_API_T(Info_GetModelSettings, _In_ const flModelInfo* info);

  /// Get a string property by key. Returns nullptr if not set.
  /// Use FL_MODEL_PROP_* constants for well-known keys, or any arbitrary string key.
  const char* FL_API_T(Info_GetStringProperty, _In_ const flModelInfo* info, _In_ const char* key);
  /// Get an int property by key. Returns default_value if not set.
  /// Use FL_MODEL_PROP_* constants for well-known keys, or any arbitrary string key.
  int64_t FL_API_T(Info_GetIntProperty, _In_ const flModelInfo* info, _In_ const char* key, int64_t default_value);

  // End V1
  /// Create a caller-owned mutable ModelInfo. Release it with ReleaseModelInfo.
  FL_API_STATUS(CreateModelInfo, _Outptr_ flModelInfo** out_info);
  void FL_API_T(ReleaseModelInfo, _Frees_ptr_opt_ flModelInfo* info);
  FL_API_STATUS(Info_SetStringProperty, _In_ flModelInfo* info, _In_ const char* key, _In_ const char* value);
  FL_API_STATUS(Info_SetIntProperty, _In_ flModelInfo* info, _In_ const char* key, int64_t value);

  // End V2
};

#ifdef __cplusplus
} /* extern "C" */
#endif
