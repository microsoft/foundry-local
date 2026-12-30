# Copyright (c) Microsoft. All rights reserved.
cmake_minimum_required(VERSION 3.20)

# Android: web service not applicable on device.
# Detect Android early via the vcpkg triplet name because the ANDROID variable
# isn't defined until the NDK toolchain runs during project().
if(VCPKG_TARGET_TRIPLET MATCHES "android")
    set(FOUNDRY_LOCAL_BUILD_SERVICE OFF CACHE BOOL "" FORCE)
endif()

# Activate vcpkg "service" feature (installs oatpp) unless service is disabled.
# Must run before project() because that's when vcpkg resolves packages.
if(NOT DEFINED FOUNDRY_LOCAL_BUILD_SERVICE OR FOUNDRY_LOCAL_BUILD_SERVICE)
    list(APPEND VCPKG_MANIFEST_FEATURES "service")
endif()
# Telemetry must be selected before project() so vcpkg resolves the feature. Foundry Local Core always builds with
# telemetry; platforms that cannot link the 1DS transport are unsupported for this target.
if(CMAKE_SYSTEM_NAME STREQUAL "WindowsStore" OR VCPKG_TARGET_TRIPLET MATCHES "uwp")
    message(FATAL_ERROR "Foundry Local Core always builds with telemetry; UWP/WindowsStore is not supported.")
endif()
list(APPEND VCPKG_MANIFEST_FEATURES "telemetry")

project(foundry_local VERSION 2.5.0 LANGUAGES CXX C)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# Export compile_commands.json for tooling
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

# Organize projects into solution folders in Visual Studio
set_property(GLOBAL PROPERTY USE_FOLDERS ON)

# Place DLLs and EXEs in a common bin directory so they find each other at runtime
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")

# On macOS, ensure all binaries look in the bin directory first when resolving
# @rpath dylibs.  The versioned ORT symlink (libonnxruntime.<ver>.dylib) lives
# here, and we want it found before any system-installed copy.
if(APPLE)
    list(APPEND CMAKE_BUILD_RPATH "${CMAKE_BINARY_DIR}/bin")
endif()

# --------------------------------------------------------------------------
# Options
# --------------------------------------------------------------------------
option(FOUNDRY_LOCAL_BUILD_TESTS "Build unit tests" ON)
option(FOUNDRY_LOCAL_BUILD_EXAMPLES "Build example programs" ON)
option(FOUNDRY_LOCAL_BUILD_SERVICE "Build web service support (requires oat++)" ON)
option(FOUNDRY_LOCAL_ENABLE_ASAN "Enable AddressSanitizer + UndefinedBehaviorSanitizer (Linux only)" OFF)

# Optional 1DS ingestion token override. Override only via environment so it does
# not appear in CMake cache files.
if(DEFINED CACHE{FOUNDRY_LOCAL_TELEMETRY_TOKEN}
   AND NOT "$CACHE{FOUNDRY_LOCAL_TELEMETRY_TOKEN}" STREQUAL "")
    message(FATAL_ERROR
        "Do not pass FOUNDRY_LOCAL_TELEMETRY_TOKEN via -D or CMake cache. "
        "Use the FOUNDRY_LOCAL_TELEMETRY_TOKEN environment variable for temporary test-tenant overrides.")
endif()
unset(FOUNDRY_LOCAL_TELEMETRY_TOKEN CACHE)

set(FOUNDRY_LOCAL_TELEMETRY_TOKEN "")
if(DEFINED ENV{FOUNDRY_LOCAL_TELEMETRY_TOKEN})
    set(FOUNDRY_LOCAL_TELEMETRY_TOKEN "$ENV{FOUNDRY_LOCAL_TELEMETRY_TOKEN}")
endif()
if(FOUNDRY_LOCAL_TELEMETRY_TOKEN MATCHES "^\\$\\(")
    set(FOUNDRY_LOCAL_TELEMETRY_TOKEN "")
endif()
if(FOUNDRY_LOCAL_TELEMETRY_TOKEN)
    set(FOUNDRY_LOCAL_TELEMETRY_TOKEN_DEFINE
        "#define FOUNDRY_LOCAL_TELEMETRY_TOKEN \"${FOUNDRY_LOCAL_TELEMETRY_TOKEN}\"")
else()
    set(FOUNDRY_LOCAL_TELEMETRY_TOKEN_DEFINE "")
endif()

# Android: interactive examples and host tools don't run on device
if(ANDROID)
    set(FOUNDRY_LOCAL_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
endif()

# --------------------------------------------------------------------------
# Compiler options
# --------------------------------------------------------------------------
include(cmake/CompilerOptions.cmake)

# Opt-in AddressSanitizer / UBSan instrumentation (Linux only).
include(cmake/Sanitizers.cmake)

# --------------------------------------------------------------------------
# Dependencies via vcpkg (manifest mode)
# --------------------------------------------------------------------------
find_package(nlohmann_json CONFIG REQUIRED)
find_package(jsoncons CONFIG REQUIRED)
find_package(azure-storage-blobs-cpp CONFIG REQUIRED)
find_package(azure-identity-cpp CONFIG REQUIRED)
find_package(semver CONFIG REQUIRED)
find_package(spdlog CONFIG REQUIRED)
find_package(LibArchive REQUIRED)

if(FOUNDRY_LOCAL_BUILD_SERVICE)
    find_package(oatpp CONFIG REQUIRED)
endif()

if(FOUNDRY_LOCAL_BUILD_TESTS)
    find_package(GTest CONFIG REQUIRED)
    find_package(ZLIB REQUIRED)
    enable_testing()
endif()

# ORT and ORT GenAI — acquired via FetchContent from nuget.org.
list(APPEND CMAKE_MODULE_PATH "${CMAKE_CURRENT_SOURCE_DIR}/cmake")
find_package(OnnxRuntimeGenAI REQUIRED)

find_package(OnnxRuntime REQUIRED)

include(CheckCXXSourceCompiles)
set(CMAKE_REQUIRED_INCLUDES "${ORT_GENAI_HEADER_DIR}")
set(CMAKE_REQUIRED_LIBRARIES OnnxRuntimeGenAI::OnnxRuntimeGenAI)
unset(FOUNDRY_LOCAL_HAS_REQUIRED_NON_GENERATIVE_ORT_GENAI CACHE)
check_cxx_source_compiles(
    "#include <ort_genai_c.h>
     int main() {
       OgaNonGenerativeSession* session = nullptr;
       return OgaCreateNonGenerativeSession(nullptr, &session) != nullptr;
     }"
    FOUNDRY_LOCAL_HAS_REQUIRED_NON_GENERATIVE_ORT_GENAI
)

if(DEFINED CMAKE_TRY_COMPILE_TARGET_TYPE)
    set(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE "${CMAKE_TRY_COMPILE_TARGET_TYPE}")
    set(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE_DEFINED ON)
else()
    set(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE_DEFINED OFF)
endif()
set(CMAKE_TRY_COMPILE_TARGET_TYPE EXECUTABLE)
unset(FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN CACHE)
check_cxx_source_compiles(
    "#include <ort_genai_c.h>
     int main() {
       OgaEngineEvent* event = nullptr;
       int32_t terminal_token_id = 0;
       return OgaEngineEventGetTerminalTokenId(event, &terminal_token_id) != nullptr;
     }"
    FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN
)
if(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE_DEFINED)
    set(CMAKE_TRY_COMPILE_TARGET_TYPE "${_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE}")
else()
    unset(CMAKE_TRY_COMPILE_TARGET_TYPE)
endif()
unset(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE)
unset(_FOUNDRY_LOCAL_TRY_COMPILE_TARGET_TYPE_DEFINED)

unset(CMAKE_REQUIRED_INCLUDES)
unset(CMAKE_REQUIRED_LIBRARIES)
if(NOT FOUNDRY_LOCAL_HAS_REQUIRED_NON_GENERATIVE_ORT_GENAI)
    message(FATAL_ERROR
        "The configured ONNX Runtime GenAI headers/library do not provide the required NonGenerativeSession ABI")
endif()
if(FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN)
    set(FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN_VALUE 1)
    message(STATUS "GenAI terminal-token API: available")
else()
    set(FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN_VALUE 0)
    message(STATUS "GenAI terminal-token API: unavailable; native Harmony model loading is disabled")
endif()

# WinML EP Catalog — Windows-only, for hardware EP discovery and download. The
# WinML 2.x runtime is reg-free, delay-loaded, and degrades gracefully when the
# DLL is absent, so it is always included on Windows; other platforms skip it.
if(WIN32)
    find_package(WinMLEpCatalog)
endif()

# 1DS C++ client telemetry — provided by the cpp-client-telemetry vcpkg port.
find_package(MSTelemetry CONFIG REQUIRED)
if(NOT WIN32)
    find_package(OpenSSL REQUIRED)
endif()
message(STATUS "1DS telemetry: enabled (cpp-client-telemetry found)")

# --------------------------------------------------------------------------
# Library target
# --------------------------------------------------------------------------

# Collect header files so they appear in Visual Studio Solution Explorer.
# These are NOT used for build dependency tracking — CMake handles that
# via include paths. They are listed as sources purely for IDE visibility.
file(GLOB_RECURSE FOUNDRY_LOCAL_PUBLIC_HEADERS "include/*.h")
file(GLOB_RECURSE FOUNDRY_LOCAL_INTERNAL_HEADERS "src/*.h")

set(FOUNDRY_LOCAL_PLATFORM_SOURCES)
if(WIN32)
    list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
        src/util/stacktrace_windows.cc
        src/platform/windows/path.cc
        src/platform/windows/file_io.cc
        src/platform/windows/cross_process_file_lock.cc
        src/platform/windows/dynlib_loader.cc
    )
    if(CMAKE_SYSTEM_NAME STREQUAL "WindowsStore")
        list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
            src/platform/windows_store/telemetry_device_id.cc
        )
    else()
        list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
            src/platform/windows/telemetry_device_id.cc
        )
    endif()
else()
    list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
        src/util/stacktrace_posix.cc
        src/platform/posix/path.cc
        src/platform/posix/file_io.cc
        src/platform/posix/cross_process_file_lock.cc
        src/platform/posix/telemetry_device_id.cc
    )
    # Android does not support the dlopen-based loader; dynlib_loader.cc is
    # only compiled for Linux and macOS.
    if(NOT ANDROID)
        list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
            src/platform/posix/dynlib_loader.cc
        )
    endif()
endif()

# WinML EP bootstrapper is only built when the WinML EP catalog package is
# available — the source unconditionally references its headers/types, which
# exist only on Windows. manager.cc gates the call site on
# FOUNDRY_LOCAL_HAS_EP_CATALOG so DiscoverProviders is only invoked when this
# translation unit is linked in.
if(WinMLEpCatalog_FOUND)
    list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
        src/ep_detection/winml_ep_bootstrapper.cc
    )
endif()

# CUDA/WebGPU EP bootstrappers are compiled on every non-Android platform.
# Per-platform IsSupportedPlatform() gates runtime instantiation, so on
# platforms without a published bundle (e.g. exotic Linux archs) the code is
# present but inert.
set(FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS ON)
if(ANDROID)
    set(FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS OFF)
endif()

if(FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS)
    list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES
        src/ep_detection/cuda_ep_bootstrapper.cc
        src/ep_detection/cuda_ep_manifest.cc
        src/ep_detection/ep_bundle_installer.cc
        src/ep_detection/nvml_gpu_detector.cc
        src/ep_detection/webgpu_ep_bootstrapper.cc
    )
endif()

if(ANDROID)
    list(APPEND FOUNDRY_LOCAL_PLATFORM_SOURCES src/platform/android/ssl_cert_checker.cc)
endif()

set(FOUNDRY_LOCAL_SOURCES
    src/c_api.cc
    src/api/embedded_backend.cc
    src/api/manager_root.cc
    src/api/request_admission.cc
    src/hosting/host_lifetime.cc
    src/hosting/host_objects.cc
    src/hosting/host_profile.cc
    src/hosting/child_host_role.cc
    src/hosting/bootstrap_descriptor.cc
    src/hosting/item_codec.cc
    src/hosting/sdk_values.cc
    src/items/item.cc
    src/items/image_item.cc
    src/items/message_item.cc
    src/items/speech_segment_item.cc
    src/catalog/base_model_catalog.cc
    src/catalog/remote_model_catalog.cc
    src/catalog/azure_model_catalog.cc
    src/catalog/azure_registry_catalog.cc
    src/catalog/azure_ml_registry_client.cc
    src/catalog/azure_catalog_client.cc
    src/catalog/azure_catalog_models.cc
    src/catalog/catalog_cache.cc
    src/catalog/catalog_client.cc
    src/catalog/local_model_catalog.cc
    src/catalog/local_model_scanner.cc
    src/catalog/non_generative_package.cc
    src/inferencing/generative/audio/audio_generator.cc
    src/inferencing/generative/audio/audio_session.cc
    src/inferencing/generative/audio/onnx_audio_generator.cc
    src/inferencing/generative/audio/pcm_utils.cc
    src/inferencing/generative/embeddings/embeddings_session.cc
    src/inferencing/generative/chat/chat_generator.cc
    src/inferencing/session/session.cc
    src/inferencing/session/request.cc
    src/inferencing/session/session_manager.cc
    src/inferencing/session/tool_registry.cc
    src/inferencing/generative/chat/chat_session.cc
    src/inferencing/generative/chat/harmony_decoder.cc
    src/inferencing/generative/chat/chat_template.cc
    src/inferencing/generative/chat/chat_transcript.cc
    src/inferencing/generative/chat/media_input.cc
    src/inferencing/generative/chat/prepared_chat_prompt.cc
    src/configuration.cc
    src/download/blob_download_state.cc
    src/download/blob_downloader.cc
    src/platform/cross_process_file_lock.cc
    src/download/download_manager.cc
    src/download/file_writer.cc
    src/download/inference_model_writer.cc
    src/download/model_registry_client.cc
    src/ep_detection/ep_detector.cc
    src/ep_detection/runtime_version_info.cc
    src/exception.cc
    src/inferencing/generative/genai_config.cc
    src/http/http_client.cc
    src/http/model_http_transport.cc
    src/http/curl_transport.cc
    src/inferencing/generative/genai_model_instance.cc
    src/inferencing/generative/preprocessor.cc
    src/logger.cc
    src/spdlog_logger.cc
    src/model_info.cc
    src/inferencing/model_load_manager.cc
    src/inferencing/generative/chat/onnx_chat_generator.cc
    src/model.cc
    src/inferencing/generative/openresponses/response_converter.cc
    src/inferencing/generative/openresponses/response_store.cc
    src/contracts/responses_json.cc
    src/contracts/reasoning_options.cc
    src/inferencing/generative/toolcalling/qwen_xml_tool_call_decoder.cc
    src/inferencing/generative/toolcalling/tool_call_utils.cc
    src/inferencing/generative/toolcalling/tool_call_plan.cc
    src/inferencing/generative/toolcalling/grammar.cc
    src/inferencing/generative/chat/search_options.cc
    src/inferencing/generative/chat/stop_strings.cc
    src/inferencing/predictive/inference_session.cc
    src/inferencing/predictive/tensor.cc
    src/manager.cc
    src/contracts/chat_completions.cc
    src/contracts/chat_completions_converter.cc
    src/contracts/tool_definitions.cc
    src/contracts/audio_transcriptions.cc
    src/contracts/embeddings.cc
    src/contracts/non_generative.cc
    src/service/audio_transcriptions_handler.cc
    src/service/embeddings_handler.cc
    src/service/chat_completions_handler.cc
    src/service/models_handlers.cc
    src/service/request_lifetime.cc
    src/service/responses_handler.cc
    src/service/web_service.cc
    src/telemetry/telemetry.cc
    src/telemetry/telemetry_action_tracker.cc
    src/telemetry/device_id.cc
    src/telemetry/download_tracker.cc
    src/telemetry/ep_download_tracker.cc
    src/telemetry/invocation_context.cc
    src/telemetry/telemetry_environment.cc
    src/telemetry/telemetry_logger.cc
    src/telemetry/telemetry_metadata.cc
    src/utils.cc
    src/util/file_lock.cc
    src/http/http_download.cc
    src/util/path_safety.cc
    src/util/region_fallback.cc
    src/util/sha256.cc
    src/util/time_utils.cc
    src/util/zip_extract.cc
    ${FOUNDRY_LOCAL_PLATFORM_SOURCES}
    ${FOUNDRY_LOCAL_INTERNAL_HEADERS}
)

list(APPEND FOUNDRY_LOCAL_SOURCES
    src/inferencing/predictive/non_generative_admission.cc
    src/inferencing/predictive/non_generative_session.cc
    src/inferencing/predictive/non_generative_runtime.cc
    src/service/non_generative_handlers.cc
)

list(APPEND FOUNDRY_LOCAL_SOURCES
    src/inferencing/generative/chat/onnx_chat_engine.cc
    src/inferencing/generative/chat/onnx_engine_chat_stream.cc
)

set(FOUNDRY_LOCAL_HAS_SHARED_HOST OFF)
set(FOUNDRY_LOCAL_HOST_RIDS win-x64 win-arm64 linux-x64 linux-arm64 osx-arm64)
if(NOT ANDROID AND NOT IOS AND _ORT_PLATFORM IN_LIST FOUNDRY_LOCAL_HOST_RIDS)
    set(FOUNDRY_LOCAL_HAS_SHARED_HOST ON)
    list(APPEND FOUNDRY_LOCAL_SOURCES
        src/api/hosted_backend.cc
        src/api/hosted_manager.cc
        src/hosting/ipc_channel.cc
        src/hosting/sdk_connection.cc
        src/hosting/host_server.cc
        src/hosting/resident_module.cc
        src/hosting/runtime_assets.cc
        src/hosting/host_state.cc
        src/hosting/host_process.cc
        src/hosting/host_coordinator.cc
        src/hosting/manager_dispatcher.cc
        src/hosting/model_dispatcher.cc
        src/hosting/session_dispatcher.cc
    )
    if(WIN32)
        set(FOUNDRY_LOCAL_PROCESS_WATCH_SOURCE src/hosting/process_watch_windows.cc)
        list(APPEND FOUNDRY_LOCAL_SOURCES src/hosting/ipc_channel_windows.cc)
    else()
        set(FOUNDRY_LOCAL_PROCESS_WATCH_SOURCE src/hosting/process_watch_posix.cc)
        list(APPEND FOUNDRY_LOCAL_SOURCES src/hosting/ipc_channel_posix.cc)
    endif()
    list(APPEND FOUNDRY_LOCAL_SOURCES ${FOUNDRY_LOCAL_PROCESS_WATCH_SOURCE})
endif()

# 1DS bridge — always compiled for Foundry Local Core.
list(APPEND FOUNDRY_LOCAL_SOURCES src/telemetry/one_ds_telemetry.cc)

# Organize headers into filters matching the directory structure in Visual Studio
source_group(TREE "${CMAKE_CURRENT_SOURCE_DIR}" PREFIX "Source" FILES ${FOUNDRY_LOCAL_SOURCES})
source_group(TREE "${CMAKE_CURRENT_SOURCE_DIR}/include" PREFIX "Public Headers" FILES ${FOUNDRY_LOCAL_PUBLIC_HEADERS})

list(APPEND FOUNDRY_LOCAL_SOURCES ${FOUNDRY_LOCAL_PUBLIC_HEADERS})

# --------------------------------------------------------------------------
# Common configuration applied to both shared and static library targets.
# LINK_SCOPE controls dependency propagation:
#   PRIVATE for the shared lib (deps are encapsulated behind the DLL boundary)
#   PUBLIC  for the static lib (consumers must link the transitive deps)
# --------------------------------------------------------------------------
function(foundry_local_configure_target TARGET LINK_SCOPE)
    target_compile_options(${TARGET} PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_compile_definitions(${TARGET} ${LINK_SCOPE}
        FOUNDRY_LOCAL_HAS_SHARED_HOST=$<BOOL:${FOUNDRY_LOCAL_HAS_SHARED_HOST}>)

    target_include_directories(${TARGET}
        PUBLIC
            $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
            $<INSTALL_INTERFACE:include>
        PRIVATE
            ${CMAKE_CURRENT_SOURCE_DIR}/src
            ${CMAKE_CURRENT_BINARY_DIR}/generated
    )

    target_link_libraries(${TARGET}
        ${LINK_SCOPE}
            nlohmann_json::nlohmann_json
            jsoncons::jsoncons
            Azure::azure-core
            Azure::azure-identity
            Azure::azure-storage-blobs
            semver::semver
            spdlog::spdlog
            LibArchive::LibArchive
            ${CMAKE_DL_LIBS}
    )

    if(WIN32)
        target_link_libraries(${TARGET} ${LINK_SCOPE} shell32 ole32)
    endif()

    if(TARGET OnnxRuntimeGenAI::OnnxRuntimeGenAI)
        target_link_libraries(${TARGET} ${LINK_SCOPE}
            OnnxRuntimeGenAI::OnnxRuntimeGenAI
            OnnxRuntime::OnnxRuntime
        )
    else()
        target_compile_definitions(${TARGET} ${LINK_SCOPE} FOUNDRY_LOCAL_NO_ORT=1)
    endif()

    if(WIN32)
        target_link_libraries(${TARGET} ${LINK_SCOPE} dbghelp bcrypt)
        # UWP builds have CMAKE_SYSTEM_NAME = "WindowsStore"; desktop = "Windows".
        if(NOT CMAKE_SYSTEM_NAME STREQUAL "WindowsStore")
            target_link_libraries(${TARGET} ${LINK_SCOPE} version advapi32)
            target_compile_definitions(${TARGET} PRIVATE
                FOUNDRY_LOCAL_DESKTOP_WINDOWS=1
                FOUNDRY_LOCAL_USE_WINHTTP_TRANSPORT=1
            )
        endif()
    else()
        target_link_libraries(${TARGET} ${LINK_SCOPE} OpenSSL::Crypto)
    endif()

    if(APPLE)
        target_link_libraries(${TARGET} ${LINK_SCOPE} "-framework CoreFoundation")
    endif()

    if(ANDROID)
        target_link_libraries(${TARGET} ${LINK_SCOPE} log)
    endif()
    target_compile_definitions(
        ${TARGET}
        PRIVATE
            FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS=$<BOOL:${FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS}>
    )

    if(FOUNDRY_LOCAL_BUILD_SERVICE)
        target_link_libraries(${TARGET} ${LINK_SCOPE} oatpp::oatpp)
        target_compile_definitions(${TARGET} ${LINK_SCOPE} FOUNDRY_LOCAL_HAS_WEB_SERVICE=1)
    endif()

    if(WinMLEpCatalog_FOUND)
        target_link_libraries(${TARGET} ${LINK_SCOPE} WinMLEpCatalog::WinMLEpCatalog)
        target_compile_definitions(${TARGET} ${LINK_SCOPE} FOUNDRY_LOCAL_HAS_EP_CATALOG=1)
    else()
        target_compile_definitions(${TARGET} ${LINK_SCOPE} FOUNDRY_LOCAL_HAS_EP_CATALOG=0)
    endif()

    target_link_libraries(${TARGET} ${LINK_SCOPE} MSTelemetry::mat)

endfunction()

# --------------------------------------------------------------------------
# Generate version header from CMake project version (single source of truth)
# --------------------------------------------------------------------------
include(cmake/FoundryLocalVersion.cmake)

include(cmake/NativeBuildIdentity.cmake)
foundry_local_refresh_native_build_id("${CMAKE_CURRENT_SOURCE_DIR}")

set(FOUNDRY_LOCAL_ORT_GENAI_VERSION "${ORT_GENAI_VERSION}")
if(NOT FOUNDRY_LOCAL_ORT_GENAI_VERSION)
    set(FOUNDRY_LOCAL_ORT_GENAI_VERSION "unknown")
endif()

configure_file(
    "${CMAKE_CURRENT_SOURCE_DIR}/src/version.h.in"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/version.h"
    @ONLY
)

# Generate the 1DS tenant-token header.
configure_file(
    "${CMAKE_CURRENT_SOURCE_DIR}/src/telemetry/one_ds_tenant_token.h.in"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/one_ds_tenant_token.h"
    @ONLY
)

# --------------------------------------------------------------------------
# Object library — compiles all sources once. Both the shared (DLL) and
# static library targets re-use these object files, avoiding a double build.
# --------------------------------------------------------------------------
add_library(foundry_local_objects OBJECT ${FOUNDRY_LOCAL_SOURCES})
set_target_properties(foundry_local_objects PROPERTIES POSITION_INDEPENDENT_CODE ON)
foundry_local_configure_target(foundry_local_objects PUBLIC)
# FL_STATIC_LIBRARY makes FL_EXPORT empty on Windows so the two exported entry
# points compile without __declspec(dllimport/dllexport). The DLL gets its
# exports from the .def file instead.
target_compile_definitions(foundry_local_objects PRIVATE FL_STATIC_LIBRARY=1)
target_compile_definitions(foundry_local_objects PRIVATE
    FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN=${FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN_VALUE}
)

# --------------------------------------------------------------------------
# Shared library — for releases and public API consumers.
# On Windows a .def file exports the two public entry points, replacing
# __declspec(dllexport) so the objects can be compiled once.
# --------------------------------------------------------------------------
add_library(foundry_local SHARED)
target_link_libraries(foundry_local PRIVATE foundry_local_objects)

# Keep bundled libcurl (used by 1DS and Azure) and other static dependencies out of
# the process-wide symbol namespace. Otherwise a host's libcurl can interpose
# our curl_easy_init/curl_easy_perform calls with an incompatible CURL handle layout.
include(cmake/shared-library-exports.cmake)
foundry_local_configure_shared_library_exports(foundry_local)
if(CMAKE_SYSTEM_NAME STREQUAL "Linux" OR ANDROID)
    # Bundled OpenSSL registers pthread-local destructors on caller-owned threads.
    # Keep their code mapped after dlclose until those threads have exited.
    target_link_options(foundry_local PRIVATE "LINKER:-z,nodelete")
endif()

# --------------------------------------------------------------------------
# RPATH — bake "look beside me" into the shared library so it works in every
# deployment shape without per-consumer patching.
#
# Every layout we ship — C++ build tree, Python wheel _native/<rid>/, future
# Rust/Go bindings — drops libfoundry_local's runtime dependencies (ORT,
# GenAI, vcpkg shared deps) directly next to the library. So $ORIGIN (Linux)
# / @loader_path (macOS) is the universally correct answer, and baking it
# here means no downstream package needs to run patchelf or install_name_tool.
#
# This MIRRORS the FLC NativeAOT pattern: their .NET-published .so/.dylib
# also has $ORIGIN/@loader_path baked in by their toolchain, and the same
# binary works for both their build tree and their NuGet+wheel layouts.
#
# Important: BUILD_RPATH is APPENDED to the rpath entries CMake auto-derives
# from link-library directories, NOT replacing them. So dependents linking
# against build-tree foundry_local still resolve their transitive NEEDED
# (libonnxruntime.so.1 etc.) via the FetchContent _deps paths.
#
# We do NOT set BUILD_WITH_INSTALL_RPATH — leave it FALSE. Setting it TRUE
# strips the auto-derived link-dir rpath from the build-tree binary and
# breaks link-time resolution for dependents (cache_only_tests etc.).
if(APPLE)
    set_target_properties(foundry_local PROPERTIES
        BUILD_RPATH   "@loader_path"
        INSTALL_RPATH "@loader_path"
    )
elseif(UNIX)
    set_target_properties(foundry_local PROPERTIES
        BUILD_RPATH   "$ORIGIN"
        INSTALL_RPATH "$ORIGIN"
    )
endif()

if(WIN32)
    target_sources(foundry_local PRIVATE src/exports.def)
    if(MSVC)
        target_link_options(foundry_local PRIVATE /guard:cf /DYNAMICBASE)
    endif()

    # Delay-load the WinML EP Catalog DLL — it may not be present on older Windows.
    # The bootstrapper handles the delay-load failure gracefully at runtime.
    if(WinMLEpCatalog_FOUND)
        # /DELAYLOAD emits calls to __delayLoadHelper2, which MSVC provides in delayimp.lib.
        target_link_libraries(foundry_local PRIVATE delayimp)
        target_link_options(foundry_local PRIVATE
            /DELAYLOAD:Microsoft.Windows.AI.MachineLearning.dll
        )
    endif()
endif()

# --------------------------------------------------------------------------
# Static library — for internal/low-level tests that access private symbols.
# --------------------------------------------------------------------------
add_library(foundry_local_static STATIC)
target_link_libraries(foundry_local_static PUBLIC foundry_local_objects)
target_compile_definitions(foundry_local_static PUBLIC FL_STATIC_LIBRARY=1)

if(FOUNDRY_LOCAL_HAS_SHARED_HOST)
    find_package(Threads REQUIRED)
    add_executable(foundry-local-host
        tools/foundry-local-host.cc
        src/hosting/bootstrap_descriptor.cc
        src/hosting/child_host_role.cc
        src/hosting/host_state.cc
        ${FOUNDRY_LOCAL_PROCESS_WATCH_SOURCE}
        src/util/sha256.cc
        src/exception.cc
    )
    target_include_directories(foundry-local-host PRIVATE include src "${CMAKE_CURRENT_BINARY_DIR}/generated")
    target_compile_options(foundry-local-host PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_link_libraries(foundry-local-host PRIVATE nlohmann_json::nlohmann_json Threads::Threads ${CMAKE_DL_LIBS})
    if(WIN32)
        target_sources(foundry-local-host PRIVATE src/util/stacktrace_windows.cc)
        target_link_libraries(foundry-local-host PRIVATE bcrypt dbghelp advapi32 shell32 ole32)
        if(MSVC)
            target_link_options(foundry-local-host PRIVATE /guard:cf /DYNAMICBASE)
        endif()
    else()
        target_sources(foundry-local-host PRIVATE src/util/stacktrace_posix.cc)
        target_link_libraries(foundry-local-host PRIVATE OpenSSL::Crypto)
    endif()
    add_custom_target(foundry-local-runtime-manifest ALL
        COMMAND ${CMAKE_COMMAND}
            "-DNATIVE_FILE=$<TARGET_FILE:foundry_local>"
            "-DHOST_FILE=$<TARGET_FILE:foundry-local-host>"
            "-DNATIVE_BUILD=${FOUNDRY_LOCAL_NATIVE_BUILD_ID}"
            "-DRID=${_ORT_PLATFORM}"
            "-DOUTPUT_FILE=$<TARGET_FILE_DIR:foundry_local>/foundry-local-runtime.json"
            -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/WriteHostManifest.cmake"
        DEPENDS foundry_local foundry-local-host
        VERBATIM
    )
endif()

# --------------------------------------------------------------------------
# Copy ORT and ORT GenAI runtime libraries to the output directory.
# Without this, the system onnxruntime (if any) gets loaded instead,
# causing API version mismatches at runtime.
#
# Co-location is the zero-configuration default: language bindings are
# responsible for preloading ORT/GenAI from a non-default location when needed
# (see C# DllLoader.PreloadOrtIfPresent and Python prepare_native_dependencies).
#
# On Linux, GenAI does dlopen("libonnxruntime.so") internally. RUNPATH
# (the modern default) doesn't propagate to transitive dlopen, so the
# .so files must be co-located with the consuming binaries.
# --------------------------------------------------------------------------
if(TARGET OnnxRuntime::OnnxRuntime)
    if(WIN32)
        add_custom_command(TARGET foundry_local POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_GENAI_LIB_DIR}/onnxruntime-genai.dll"
                $<TARGET_FILE_DIR:foundry_local>
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_DLL_DIR}/onnxruntime.dll"
                $<TARGET_FILE_DIR:foundry_local>
        )

        if(EXISTS "${ORT_GENAI_LIB_DIR}/onnxruntime-genai-cuda.dll")
            add_custom_command(TARGET foundry_local POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "${ORT_GENAI_LIB_DIR}/onnxruntime-genai-cuda.dll"
                    $<TARGET_FILE_DIR:foundry_local>
            )
        endif()

        foreach(_ORT_PROVIDER shared cuda tensorrt)
            if(EXISTS "${ORT_DLL_DIR}/onnxruntime_providers_${_ORT_PROVIDER}.dll")
                add_custom_command(TARGET foundry_local POST_BUILD
                    COMMAND ${CMAKE_COMMAND} -E copy_if_different
                        "${ORT_DLL_DIR}/onnxruntime_providers_${_ORT_PROVIDER}.dll"
                        $<TARGET_FILE_DIR:foundry_local>
                )
            endif()
        endforeach()

        # Copy WinML EP Catalog DLL for runtime EP discovery
        if(WinMLEpCatalog_FOUND AND EXISTS "${WINML_EP_CATALOG_DLL_DIR}/Microsoft.Windows.AI.MachineLearning.dll")
            add_custom_command(TARGET foundry_local POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "${WINML_EP_CATALOG_DLL_DIR}/Microsoft.Windows.AI.MachineLearning.dll"
                    $<TARGET_FILE_DIR:foundry_local>
            )
        endif()
    elseif(APPLE)
        # macOS: copy dylibs so consumers that only link libfoundry_local.dylib (e.g. cache_only_tests) find the correct
        # ORT version instead of any system-installed ORT, which would cause an Ort::InitApi() version mismatch.
        #
        # The ORT nupkg ships the library as libonnxruntime.dylib with install_name @rpath/libonnxruntime.<major>.dylib
        # (the major version is the soname; e.g. libonnxruntime.1.dylib). foundry_local records that soname as its ORT
        # dependency, while GenAI dlopen()s the unversioned libonnxruntime.dylib at runtime — so we keep the shipped file
        # under its own name and add a soname symlink beside it. Mirrors the Linux libonnxruntime.so / .so.1 layout below.
        string(REGEX MATCH "^[0-9]+" ORT_VERSION_MAJOR "${ORT_VERSION}")
        add_custom_command(TARGET foundry_local POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_GENAI_LIB_DIR}/libonnxruntime-genai.dylib"
                $<TARGET_FILE_DIR:foundry_local>
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_LIB_DIR}/libonnxruntime.dylib"
                $<TARGET_FILE_DIR:foundry_local>
            COMMAND ${CMAKE_COMMAND} -E create_symlink
                libonnxruntime.dylib
                $<TARGET_FILE_DIR:foundry_local>/libonnxruntime.${ORT_VERSION_MAJOR}.dylib
        )
    elseif(CMAKE_SYSTEM_NAME STREQUAL "Linux" OR ANDROID)
        # Linux and Android both use .so files
        add_custom_command(TARGET foundry_local POST_BUILD
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_GENAI_LIB_DIR}/libonnxruntime-genai.so"
                $<TARGET_FILE_DIR:foundry_local>
            COMMAND ${CMAKE_COMMAND} -E copy_if_different
                "${ORT_LIB_DIR}/libonnxruntime.so"
                $<TARGET_FILE_DIR:foundry_local>
        )

        if(EXISTS "${ORT_LIB_DIR}/libonnxruntime_providers_shared.so")
            add_custom_command(TARGET foundry_local POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "${ORT_LIB_DIR}/libonnxruntime_providers_shared.so"
                    $<TARGET_FILE_DIR:foundry_local>
            )
        endif()
        if(EXISTS "${ORT_GENAI_LIB_DIR}/libonnxruntime-genai-cuda.so")
            add_custom_command(TARGET foundry_local POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "${ORT_GENAI_LIB_DIR}/libonnxruntime-genai-cuda.so"
                    $<TARGET_FILE_DIR:foundry_local>
            )
        endif()
        if(EXISTS "${ORT_LIB_DIR}/libonnxruntime_providers_cuda.so")
            add_custom_command(TARGET foundry_local POST_BUILD
                COMMAND ${CMAKE_COMMAND} -E copy_if_different
                    "${ORT_LIB_DIR}/libonnxruntime_providers_cuda.so"
                    $<TARGET_FILE_DIR:foundry_local>
            )
        endif()
    endif()
endif()

# --------------------------------------------------------------------------
# Header-only C++ wrapper for external consumers
# --------------------------------------------------------------------------
add_library(foundry_local_cpp INTERFACE)
target_include_directories(foundry_local_cpp
    INTERFACE
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:include>
)
target_link_libraries(foundry_local_cpp INTERFACE foundry_local)

# --------------------------------------------------------------------------
# Split debug symbols (Linux / macOS, RelWithDebInfo only)
# --------------------------------------------------------------------------
include(cmake/SplitDebugSymbols.cmake)

# --------------------------------------------------------------------------
# Tests
# --------------------------------------------------------------------------
if(FOUNDRY_LOCAL_BUILD_TESTS)
    add_subdirectory(test)
    set_target_properties(foundry_local_tests PROPERTIES FOLDER "Tests")
    set_target_properties(sdk_integration_tests PROPERTIES FOLDER "Tests")
endif()

# --------------------------------------------------------------------------
# Examples
# --------------------------------------------------------------------------
if(FOUNDRY_LOCAL_BUILD_EXAMPLES)
    add_subdirectory(examples/basic_chat)
    add_subdirectory(examples/azure_registry_catalog)
    set_target_properties(azure_registry_catalog_example PROPERTIES FOLDER "Examples")
    add_subdirectory(examples/tool_calling)
    add_subdirectory(examples/realtime_audio)
    add_subdirectory(examples/embeddings)
    add_subdirectory(examples/custom_transport)
    set_target_properties(custom_transport_example PROPERTIES FOLDER "Examples")
    set_target_properties(basic_chat_example PROPERTIES FOLDER "Examples")
    set_target_properties(tool_calling_example PROPERTIES FOLDER "Examples")
    set_target_properties(realtime_audio_example PROPERTIES FOLDER "Examples")
    set_target_properties(embeddings_example PROPERTIES FOLDER "Examples")
    add_subdirectory(examples/kev_decision)
    set_target_properties(kev_decision_example PROPERTIES FOLDER "Examples")

    # On Linux, GenAI does dlopen("libonnxruntime.so") internally. Modern GCC
    # emits RUNPATH which doesn't propagate to transitive dlopen calls.
    # --disable-new-dtags forces the older RPATH tag, which does propagate.
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        target_link_options(basic_chat_example PRIVATE -Wl,--disable-new-dtags)
        target_link_options(tool_calling_example PRIVATE -Wl,--disable-new-dtags)
        target_link_options(realtime_audio_example PRIVATE -Wl,--disable-new-dtags)
        target_link_options(embeddings_example PRIVATE -Wl,--disable-new-dtags)
        target_link_options(custom_transport_example PRIVATE -Wl,--disable-new-dtags)
        target_link_options(kev_decision_example PRIVATE -Wl,--disable-new-dtags)
    endif()
endif()
