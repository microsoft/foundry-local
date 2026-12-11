# Copyright (c) Microsoft. All rights reserved.

include("${CMAKE_CURRENT_SOURCE_DIR}/telemetry-shutdown-tests.cmake")
include("${CMAKE_CURRENT_SOURCE_DIR}/nanoarrow-consumer-tests.cmake")

if(NOT CMAKE_CROSSCOMPILING AND NOT ANDROID AND NOT IOS)
    add_executable(sdk-dependency-probe ../tools/sdk-dependency-probe.cc)
    target_include_directories(sdk-dependency-probe PRIVATE ../include)
    target_compile_options(sdk-dependency-probe PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_link_libraries(sdk-dependency-probe PRIVATE ${CMAKE_DL_LIBS})
    if(WIN32)
        add_test(NAME sdk-dependency-probe-unicode-home
            COMMAND sdk-dependency-probe "$<TARGET_FILE:foundry_local>" "${CMAKE_CURRENT_BINARY_DIR}/probe-é")
    endif()

    add_executable(cpp-api-v2-compatibility cpp-api-v2-compatibility.cc)
    target_include_directories(cpp-api-v2-compatibility PRIVATE ../include)
    target_compile_definitions(cpp-api-v2-compatibility PRIVATE FL_STATIC_LIBRARY)
    target_compile_options(cpp-api-v2-compatibility PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    set_target_properties(cpp-api-v2-compatibility PROPERTIES CXX_STANDARD 17)
    add_test(NAME cpp-api-v2-compatibility COMMAND cpp-api-v2-compatibility)
    add_test(NAME cpp-api-v3-compatibility COMMAND cpp-api-v2-compatibility 3)
    add_test(NAME cpp-api-v4-compatibility COMMAND cpp-api-v2-compatibility 4)
    add_test(NAME cpp-api-unsupported-compatibility COMMAND cpp-api-v2-compatibility 0)
endif()

if(APPLE OR CMAKE_SYSTEM_NAME STREQUAL "Linux" OR
   (NOT CMAKE_CROSSCOMPILING AND NOT ANDROID AND NOT IOS))
    find_package(Python3 REQUIRED COMPONENTS Interpreter)
endif()

if(NOT CMAKE_CROSSCOMPILING AND NOT ANDROID AND NOT IOS)
    add_test(NAME TelemetryPortPolicy
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/../tools/test_telemetry_port.py)
endif()

if(APPLE)
    add_test(NAME native-exports
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py
            exports $<TARGET_FILE:foundry_local> ${CMAKE_NM} apple)
endif()

if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    find_package(CURL REQUIRED)
    find_package(Threads REQUIRED)
    add_executable(elf-loader-probe elf-loader-probe.cc)
    target_include_directories(elf-loader-probe PRIVATE ../include ${CURL_INCLUDE_DIRS})
    target_compile_options(elf-loader-probe PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    # Do not link Foundry or curl: each test must control the first/last dlopen handle.
    target_link_libraries(elf-loader-probe PRIVATE ${CMAKE_DL_LIBS} Threads::Threads)
    add_dependencies(elf-loader-probe foundry_local)

    add_test(NAME elf-artifact-contract
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py
            artifact $<TARGET_FILE:foundry_local> ${CMAKE_NM} ${CMAKE_READELF})
    add_test(NAME elf-tls-probe-contract
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py probe)
    foreach(order IN ITEMS curl-first foundry-first)
        add_test(NAME elf-loader-${order}
            COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py
                runtime $<TARGET_FILE:foundry_local> $<TARGET_FILE:elf-loader-probe>
                ${CMAKE_CURRENT_BINARY_DIR}/elf-loader-${order} ${order})
        set_tests_properties(elf-loader-${order} PROPERTIES TIMEOUT 120)
    endforeach()

    add_library(export-isolation-dependency STATIC export-isolation/dependency.cc)
    set_target_properties(export-isolation-dependency PROPERTIES POSITION_INDEPENDENT_CODE ON)
    add_library(export-isolation-fixture SHARED export-isolation/fixture.cc)
    target_include_directories(export-isolation-fixture PRIVATE ../include)
    target_link_libraries(export-isolation-fixture PRIVATE export-isolation-dependency)
    foundry_local_configure_shared_library_exports(export-isolation-fixture)
    add_test(NAME elf-archive-exports
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py
            exports $<TARGET_FILE:export-isolation-fixture> ${CMAKE_NM})
    add_executable(export-isolation-runtime export-isolation/runtime.cc)
    target_include_directories(export-isolation-runtime PRIVATE ../include)
    target_link_libraries(export-isolation-runtime PRIVATE export-isolation-fixture)
    add_test(NAME elf-archive-runtime COMMAND export-isolation-runtime)
endif()

find_package(httplib CONFIG REQUIRED)

# cpp-httplib's non-blocking resolver uses getaddrinfo_a, which lives in libanl on glibc < 2.34.
set(FOUNDRY_LOCAL_HTTPLIB_LIBS httplib::httplib)
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    find_library(ANL_LIBRARY anl REQUIRED)
    list(APPEND FOUNDRY_LOCAL_HTTPLIB_LIBS ${ANL_LIBRARY})
endif()

# ==========================================================================
# Internal tests — test the implementation directly
# Links against the static library with access to internal src/ headers.
# ==========================================================================
add_executable(foundry_local_tests
    test_main.cc
    internal_api/api_backend_test.cc
    internal_api/request_admission_test.cc
    internal_api/audio/audio_session_test.cc
    internal_api/audio/audio_transcription_contract_test.cc
    internal_api/audio/pcm_utils_test.cc
    internal_api/base_model_catalog_test.cc
    internal_api/blob_download_state_test.cc
    internal_api/c_api_test.cc
    internal_api/callback_handler_test.cc
    internal_api/catalog_cache_test.cc
    internal_api/capacity_compatibility_test.cc
    internal_api/azure_registry_catalog_test.cc
    internal_api/chat/chat_generator_test.cc
    internal_api/chat/harmony_decoder_test.cc
    internal_api/chat/reasoning_stream_splitter_test.cc
    internal_api/chat/chat_session_test.cc
    internal_api/chat/chat_template_test.cc
    internal_api/chat/chat_transcript_test.cc
    internal_api/chat/media_input_test.cc
    internal_api/chat/onnx_chat_generator_vision_test.cc
    internal_api/chat/stop_strings_test.cc
    internal_api/chat_completions_test.cc
    internal_api/chat_completions_converter_test.cc
    internal_api/configuration_test.cc
    internal_api/cross_process_file_lock_test.cc
    internal_api/download_test.cc
    internal_api/embeddings/contracts_embeddings_test.cc
    internal_api/embeddings/fp16_test.cc
    internal_api/ep_detector_test.cc
    internal_api/exception_test.cc
    internal_api/execution_provider_test.cc
    internal_api/file_lock_test.cc
    internal_api/file_uri_test.cc
    internal_api/file_writer_test.cc
    internal_api/genai_config_test.cc
    internal_api/genai_model_instance_test.cc
    internal_api/handler_error_mapping_test.cc
    internal_api/http_ca_bundle_test.cc
    internal_api/http_download_test.cc
    internal_api/http_retry_test.cc
    internal_api/host_lifetime_test.cc
    internal_api/host_profile_test.cc
    internal_api/item_test.cc
    internal_api/item_codec_test.cc
    internal_api/sdk_values_test.cc
    internal_api/local_model_catalog_test.cc
    internal_api/local_model_scanner_test.cc
    internal_api/model_info_test.cc
    internal_api/model_info_accessors_test.cc
    internal_api/model_construction_test.cc
    internal_api/model_io_info_test.cc
    internal_api/model_load_manager_test.cc
    internal_api/model_sorting_test.cc
    internal_api/non_generative_contract_test.cc
    internal_api/platform_path_test.cc
    internal_api/replay_equivalence_test.cc
    internal_api/response_converter_test.cc
    internal_api/response_lifecycle_test.cc
    internal_api/response_store_test.cc
    internal_api/responses_json_test.cc
    internal_api/scope_guard_test.cc
    internal_api/session_manager_test.cc
    internal_api/sha256_test.cc
    internal_api/region_fallback_test.cc
    internal_api/sse_stream_body_test.cc
    internal_api/azure_catalog_test.cc
    internal_api/azure_model_catalog_test.cc
    internal_api/telemetry_test.cc
    internal_api/tensor_test.cc
    internal_api/time_utils_test.cc
    internal_api/chat/search_options_test.cc
    internal_api/toolcalling/tool_call_stream_accumulator_test.cc
    internal_api/toolcalling/raw_envelope_detector_test.cc
    internal_api/toolcalling/tool_call_utils_test.cc
    internal_api/toolcalling/tool_call_plan_test.cc
    internal_api/toolcalling/json_tool_call_payload_parser_test.cc
    internal_api/toolcalling/tool_call_recovery_checkpoint_test.cc
    internal_api/toolcalling/custom_tools_chat_test.cc
    internal_api/toolcalling/custom_tools_responses_test.cc
    internal_api/toolcalling/tool_definition_abi_test.cc
    internal_api/toolcalling/tool_definitions_test.cc
    internal_api/toolcalling/tool_registry_test.cc
    internal_api/toolcalling/grammar_test.cc
    internal_api/utils_test.cc
    internal_api/web_service_test.cc
    internal_api/winml_provider_allowlist_test.cc
    internal_api/zip_extract_test.cc
)

if(FOUNDRY_LOCAL_BUILD_SERVICE)
    target_sources(foundry_local_tests PRIVATE
        internal_api/non_generative_runtime_test.cc
    )
endif()

if(CMAKE_SYSTEM_NAME STREQUAL "Windows")
    target_sources(foundry_local_tests PRIVATE internal_api/telemetry_test.rc)
    target_compile_definitions(foundry_local_tests PRIVATE FOUNDRY_LOCAL_TEST_HOST_VERSION_RESOURCE=1)
endif()

if(FOUNDRY_LOCAL_HAS_EP_BOOTSTRAPPERS)
    target_sources(foundry_local_tests PRIVATE
        internal_api/cuda_ep_bootstrapper_test.cc
        internal_api/ep_bundle_installer_test.cc
        internal_api/nvml_gpu_detector_test.cc
        internal_api/webgpu_ep_bootstrapper_test.cc
    )
endif()

if(FOUNDRY_LOCAL_HAS_SHARED_HOST)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        # The IPC regression unlinks the endpoint immediately after a successful connect.
        target_link_options(foundry_local_tests PRIVATE "LINKER:--wrap=connect")
    endif()

    target_sources(foundry_local_tests PRIVATE
        internal_api/host_server_test.cc
        internal_api/host_state_test.cc
        internal_api/child_host_role_test.cc
        internal_api/bootstrap_descriptor_test.cc
        internal_api/ipc_channel_test.cc
        internal_api/process_watch_test.cc
        internal_api/sdk_connection_test.cc
        internal_api/sdk_session_test.cc
    )
    add_executable(hosting_process_fixture
        hosting_process_fixture.cc
        "${PROJECT_SOURCE_DIR}/${FOUNDRY_LOCAL_PROCESS_WATCH_SOURCE}"
    )
    target_include_directories(hosting_process_fixture PRIVATE ../src)
    target_compile_options(hosting_process_fixture PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_compile_definitions(foundry_local_tests PRIVATE
        FOUNDRY_PROCESS_FIXTURE_PATH="$<TARGET_FILE:hosting_process_fixture>"
    )
    set_source_files_properties(internal_api/bootstrap_descriptor_test.cc PROPERTIES COMPILE_DEFINITIONS
        "FOUNDRY_HOST_EXECUTABLE=\"$<TARGET_FILE:foundry-local-host>\";FOUNDRY_NATIVE_RUNTIME_DIR=\"$<TARGET_FILE_DIR:foundry_local>\"")
    add_dependencies(foundry_local_tests hosting_process_fixture foundry-local-runtime-manifest)
endif()

target_sources(foundry_local_tests PRIVATE
    internal_api/chat/dynamic_engine_chat_test.cc
)

target_compile_options(foundry_local_tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
target_compile_definitions(foundry_local_tests PRIVATE
    FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN=${FOUNDRY_LOCAL_OGA_HAS_TERMINAL_TOKEN_VALUE}
    FOUNDRY_LOCAL_TEST_SCRATCH_DIR="${PROJECT_SOURCE_DIR}/build/TestResults"
)
if(MSVC)
    target_compile_options(foundry_local_tests PRIVATE /bigobj)
endif()

target_link_libraries(foundry_local_tests
    PRIVATE
        foundry_local_static
        GTest::gtest
        ${FOUNDRY_LOCAL_HTTPLIB_LIBS}
        ZLIB::ZLIB
)

# On Linux, GenAI does dlopen("libonnxruntime.so") internally. Modern GCC emits
# RUNPATH by default, which doesn't propagate to transitive dlopen calls.
# --disable-new-dtags forces the older RPATH tag, which does propagate.
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    # Archive-owned weak telemetry thread vtables must not interpose with GenAI's private curl implementation.
    target_link_options(foundry_local_tests PRIVATE
        "LINKER:--disable-new-dtags"
        "LINKER:--exclude-libs,ALL")
    add_test(NAME elf-test-private-transports
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/native-library-test.py
            private-transports $<TARGET_FILE:foundry_local_tests> ${CMAKE_NM})
endif()

# Ensure ORT/GenAI DLLs are copied to the bin directory before test discovery.
# The shared library target has POST_BUILD commands that copy the runtime DLLs.
add_dependencies(foundry_local_tests foundry_local)

# Internal headers (src/) needed by configuration_test.cc
target_include_directories(foundry_local_tests
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/../src
        ${CMAKE_CURRENT_SOURCE_DIR}
)

if(NOT CMAKE_CROSSCOMPILING)
    add_executable(benchmark-download ../tools/benchmark-download.cc)
    target_include_directories(benchmark-download PRIVATE ../src)
    target_compile_options(benchmark-download PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_link_libraries(benchmark-download PRIVATE foundry_local_static)
    add_dependencies(benchmark-download foundry_local)
endif()

add_custom_command(TARGET foundry_local_tests POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_directory
            ${CMAKE_CURRENT_SOURCE_DIR}/testdata
            $<TARGET_FILE_DIR:foundry_local_tests>/testdata
    # Copy shared cross-SDK test data (audio, images, etc.).
    COMMAND ${CMAKE_COMMAND} -E copy_directory
            ${CMAKE_CURRENT_SOURCE_DIR}/../../testdata
            $<TARGET_FILE_DIR:foundry_local_tests>/testdata
)

# Make the build output testdata path available to test code at compile time.
# On Android the binary runs from the directory containing testdata/, so a relative path works.
if(ANDROID)
    target_compile_definitions(foundry_local_tests PRIVATE FOUNDRY_LOCAL_TEST_DATA_DIR="testdata")
else()
    target_compile_definitions(foundry_local_tests PRIVATE
        FOUNDRY_LOCAL_TEST_DATA_DIR="$<TARGET_FILE_DIR:foundry_local_tests>/testdata"
    )
endif()

include(GoogleTest)

if(NOT ANDROID AND NOT IOS)
    # Isolate allocation-failure injection from the general unit-test executable.
    add_executable(device-resource-release-tests test_main.cc internal_api/device_resource_release_test.cc)
    target_include_directories(device-resource-release-tests PRIVATE ../src .)
    target_compile_options(device-resource-release-tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_link_libraries(device-resource-release-tests PRIVATE foundry_local_static GTest::gtest)
    add_dependencies(device-resource-release-tests foundry_local)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        target_link_options(device-resource-release-tests PRIVATE
            "LINKER:--disable-new-dtags" "LINKER:--exclude-libs,ALL")
    endif()
    target_compile_definitions(device-resource-release-tests PRIVATE
        FOUNDRY_LOCAL_TEST_DATA_DIR="$<TARGET_FILE_DIR:device-resource-release-tests>/testdata")
    add_custom_command(TARGET device-resource-release-tests POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_directory
            "${CMAKE_CURRENT_SOURCE_DIR}/testdata/tiny-paged-attention"
            "$<TARGET_FILE_DIR:device-resource-release-tests>/testdata/tiny-paged-attention")
    gtest_discover_tests(device-resource-release-tests DISCOVERY_MODE PRE_TEST DISCOVERY_TIMEOUT 60 PROPERTIES RUN_SERIAL TRUE)
endif()

if(WIN32)
    # Real DLL imports exercise Windows' dependency search and handle lifetime without CUDA or a GPU.
    add_library(loader-test-dependency SHARED windows_loader/dependency.cc)
    set_target_properties(loader-test-dependency PROPERTIES
        OUTPUT_NAME foundry_loader_test_dependency
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/loader-fixtures/dependency")
    add_library(loader-test-library SHARED windows_loader/library.cc)
    target_link_libraries(loader-test-library PRIVATE loader-test-dependency)
    set_target_properties(loader-test-library PROPERTIES
        OUTPUT_NAME foundry_loader_test_library
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/loader-fixtures/library")

    add_executable(windows-dynlib-loader-tests
        internal_api/windows_dynlib_loader_test.cc
        ../src/platform/windows/dynlib_loader.cc)
    target_include_directories(windows-dynlib-loader-tests PRIVATE ../src .)
    target_compile_options(windows-dynlib-loader-tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
    target_link_libraries(windows-dynlib-loader-tests PRIVATE GTest::gtest_main fmt::fmt)
    target_compile_definitions(windows-dynlib-loader-tests PRIVATE
        FOUNDRY_TEST_LOADER_LIBRARY="$<TARGET_FILE:loader-test-library>"
        FOUNDRY_TEST_LOADER_DEPENDENCY="$<TARGET_FILE:loader-test-dependency>")
    add_dependencies(windows-dynlib-loader-tests loader-test-library)
    gtest_discover_tests(windows-dynlib-loader-tests
        DISCOVERY_MODE PRE_TEST
        PROPERTIES RUN_SERIAL TRUE)
endif()

# Only these in-memory suites may overlap. Model, host, filesystem, and newly
# added suites remain serial even when CI sets CTEST_PARALLEL_LEVEL.
set(foundry_parallel_suites
    RawEnvelopeDetectorTest
    QwenXmlToolCallAccumulatorTest
    ToolCallStreamAccumulatorTest
    ReasoningStreamSplitterTest
    PromptOpensReasoningTest
    ResolveMarkerTokenIdsTest
)
list(TRANSFORM foundry_parallel_suites APPEND ".*")
list(JOIN foundry_parallel_suites ":" foundry_parallel_filter)

# DISCOVERY_TIMEOUT defaults to 5s, which is not enough for the Windows build:
# foundry_local.dll links against Microsoft.Windows.AI.MachineLearning.dll
# (delay-loaded) plus standalone ORT, and process startup + gtest enumeration
# can exceed 5s on cold caches or slow CI agents. Bump to 60s for headroom.
if(CMAKE_VERSION VERSION_LESS 3.22)
    # TEST_FILTER was added in 3.22. Keep one unfiltered, serial discovery on older CMake.
    set(foundry_parallel_filter "")
    gtest_discover_tests(foundry_local_tests
        WORKING_DIRECTORY $<TARGET_FILE_DIR:foundry_local_tests>
        DISCOVERY_MODE PRE_TEST
        DISCOVERY_TIMEOUT 60
        PROPERTIES RUN_SERIAL TRUE
    )
else()
    gtest_discover_tests(foundry_local_tests
        WORKING_DIRECTORY $<TARGET_FILE_DIR:foundry_local_tests>
        DISCOVERY_MODE PRE_TEST
        DISCOVERY_TIMEOUT 60
        TEST_FILTER "${foundry_parallel_filter}"
        TEST_LIST foundry_parallel_tests
    )
    gtest_discover_tests(foundry_local_tests
        WORKING_DIRECTORY $<TARGET_FILE_DIR:foundry_local_tests>
        DISCOVERY_MODE PRE_TEST
        DISCOVERY_TIMEOUT 60
        TEST_FILTER "-${foundry_parallel_filter}"
        TEST_LIST foundry_serial_tests
        PROPERTIES RUN_SERIAL TRUE
    )
endif()

add_test(
    NAME FoundryLocalVersionConfigureTwice
    COMMAND ${CMAKE_COMMAND}
        -DSOURCE_DIR=${CMAKE_CURRENT_SOURCE_DIR}/cmake/version_configure_twice
        -DBINARY_DIR=${CMAKE_CURRENT_BINARY_DIR}/version_configure_twice
        -P ${CMAKE_CURRENT_SOURCE_DIR}/cmake/version_configure_twice.cmake
)

add_test(
    NAME NativeBuildIdentityIncremental
    COMMAND ${CMAKE_COMMAND}
        -DSOURCE_DIR=${CMAKE_CURRENT_SOURCE_DIR}/cmake/native_build_identity
        -DBINARY_DIR=${CMAKE_CURRENT_BINARY_DIR}/native_build_identity
        "-DGENERATOR=${CMAKE_GENERATOR}"
        -P ${CMAKE_CURRENT_SOURCE_DIR}/cmake/native_build_identity.cmake
)

# ==========================================================================
# SDK API tests — test the public C++ API surface only
# Links the shared library via foundry_local_cpp (the INTERFACE library for
# external consumers). No access to internal headers.
# ==========================================================================

add_executable(sdk_integration_tests
    test_main.cc
    sdk_api/audio_transcriptions_test.cc
    sdk_api/cpp_api_test.cc
    sdk_api/catalog_test.cc
    sdk_api/download_test.cc
    sdk_api/embeddings_test.cc
    sdk_api/ep_detection_test.cc
    sdk_api/chat_session_test.cc
    sdk_api/model_test.cc
    sdk_api/model_endpoints_test.cc
    sdk_api/chat_completions_test.cc
    sdk_api/chat_completions_from_json.cc
    sdk_api/responses_test.cc
    sdk_api/responses_vision_test.cc
    sdk_api/vision_session_test.cc
    sdk_api/streaming_audio_test.cc
    sdk_api/reasoning_model_test.cc
)

# Public API header targets C++17 — build this test as C++17 to verify compatibility.
set_target_properties(sdk_integration_tests PROPERTIES CXX_STANDARD 17)
target_compile_options(sdk_integration_tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})

# sdk_api/ contains model_fixture.h and other shared headers.
# src/contracts/ provides the struct-only contract headers (chat_completions.h, etc.).
# src/util/ provides json_helpers.h (header-only) for the test-side from_json implementations.
target_include_directories(sdk_integration_tests
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/sdk_api
        ${CMAKE_CURRENT_SOURCE_DIR}/../src/contracts
        ${CMAKE_CURRENT_SOURCE_DIR}/../src/util
        ${CMAKE_CURRENT_SOURCE_DIR}
)

target_link_libraries(sdk_integration_tests
    PRIVATE
        foundry_local_cpp
        GTest::gtest
        nlohmann_json::nlohmann_json
        ${FOUNDRY_LOCAL_HTTPLIB_LIBS}
)

add_executable(non_generative_sdk_tests
    test_main.cc
    sdk_api/non_generative_test.cc
)
set_target_properties(non_generative_sdk_tests PROPERTIES CXX_STANDARD 17)
target_compile_options(non_generative_sdk_tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})
target_include_directories(non_generative_sdk_tests PRIVATE ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(non_generative_sdk_tests
    PRIVATE
        foundry_local_cpp
        GTest::gtest
        nlohmann_json::nlohmann_json
)

if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    target_link_options(sdk_integration_tests PRIVATE -Wl,--disable-new-dtags)
    target_link_options(non_generative_sdk_tests PRIVATE -Wl,--disable-new-dtags)
endif()

# On Android the ORT/GenAI prebuilts statically link libc++ but export its symbols WEAK.
# Without this, the executable's own static libc++ symbols (e.g. std::locale::use_facet) are
# exported GLOBAL and interpose the prebuilts' weak copies.
if(ANDROID)
    target_link_options(sdk_integration_tests PRIVATE -Wl,--exclude-libs,ALL)
    target_link_options(non_generative_sdk_tests PRIVATE -Wl,--exclude-libs,ALL)
endif()

add_custom_command(TARGET sdk_integration_tests POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_directory
            ${CMAKE_CURRENT_SOURCE_DIR}/testdata
            $<TARGET_FILE_DIR:sdk_integration_tests>/testdata
    # Copy shared cross-SDK test data (audio, images, etc.).
    COMMAND ${CMAKE_COMMAND} -E copy_directory
            ${CMAKE_CURRENT_SOURCE_DIR}/../../testdata
            $<TARGET_FILE_DIR:sdk_integration_tests>/testdata
)

if(ANDROID)
    target_compile_definitions(sdk_integration_tests PRIVATE FOUNDRY_LOCAL_TEST_DATA_DIR="testdata")
else()
    target_compile_definitions(sdk_integration_tests PRIVATE
        FOUNDRY_LOCAL_TEST_DATA_DIR="$<TARGET_FILE_DIR:sdk_integration_tests>/testdata"
    )
endif()

# Register as a single CTest entry — NOT per-test discovery.
# SharedTestEnv performs expensive one-time setup (CUDA EP registration,
# catalog fetch, model download+load) that must happen once per process.
# gtest_discover_tests would launch a separate process per test, repeating
# that setup dozens of times and causing port conflicts between concurrent
# web service instances.
add_test(
    NAME sdk_integration_tests
    COMMAND sdk_integration_tests
    WORKING_DIRECTORY $<TARGET_FILE_DIR:sdk_integration_tests>
)
# The integration suite loads models in SharedTestEnv (slow on CPU) and runs
# dozens of inference tests. The default CTest --timeout (600s) is not enough.
set_tests_properties(sdk_integration_tests PROPERTIES TIMEOUT 1200)

add_test(
    NAME non_generative_sdk_tests
    COMMAND non_generative_sdk_tests
            --gtest_filter=-NonGenerativeSdkTest.Required*
    WORKING_DIRECTORY $<TARGET_FILE_DIR:non_generative_sdk_tests>
)
set_tests_properties(non_generative_sdk_tests PROPERTIES TIMEOUT 600)

# ==========================================================================
# Cache-only mode tests — tests external_service_url / cache-only catalog
# Separate binary because Manager is a singleton and these tests create
# their own Manager instances with different configurations.
# ==========================================================================
add_executable(cache_only_tests
    test_main.cc
    sdk_api/bring_your_own_model_e2e_test.cc
    sdk_api/cache_only_test.cc
    sdk_api/catalog_live_test.cc
    sdk_api/manager_web_service_test.cc
)

set_target_properties(cache_only_tests PROPERTIES CXX_STANDARD 17)
target_compile_options(cache_only_tests PRIVATE ${FOUNDRY_LOCAL_COMPILE_OPTIONS})

# Pick up the shared fl::test::SafeGetEnv helper.
target_include_directories(cache_only_tests
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}
)

target_link_libraries(cache_only_tests
    PRIVATE
        foundry_local_cpp
        GTest::gtest
        nlohmann_json::nlohmann_json
)

add_dependencies(cache_only_tests foundry_local)

if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    target_link_options(cache_only_tests PRIVATE -Wl,--disable-new-dtags)
endif()

# On macOS, libonnxruntime-genai.dylib has no RPATH of its own and no explicit
# libonnxruntime dependency. It resolves OrtGetApiBase via flat-namespace lookup,
# which picks up the first libonnxruntime in the process. Without these RPATH entries
# a system-installed ORT (different version) can be loaded first, causing
# Ort::InitApi() to throw an API version mismatch at dyld initialization time.
if(APPLE)
    set_target_properties(cache_only_tests PROPERTIES
        BUILD_RPATH "${ORT_GENAI_LIB_DIR};${ORT_LIB_DIR}"
    )
endif()

gtest_discover_tests(cache_only_tests
    WORKING_DIRECTORY $<TARGET_FILE_DIR:cache_only_tests>
    DISCOVERY_MODE PRE_TEST
    DISCOVERY_TIMEOUT 60
    PROPERTIES RUN_SERIAL TRUE
)

if(NOT CMAKE_CROSSCOMPILING AND NOT ANDROID AND NOT IOS)
    add_test(NAME CTestSchedulingPolicy
        COMMAND ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/ctest-scheduling-test.py
            --ctest ${CMAKE_CTEST_COMMAND}
            --build-dir ${PROJECT_BINARY_DIR}
            --config $<CONFIG>
            --unit-binary $<TARGET_FILE:foundry_local_tests>
            "--parallel-filter=${foundry_parallel_filter}")
endif()

# Discovered Google Tests are registered at test time; the tests available
# here are explicit add_test entries, including the single integration process.
get_property(foundry_explicit_tests DIRECTORY PROPERTY TESTS)
set_tests_properties(${foundry_explicit_tests} PROPERTIES RUN_SERIAL TRUE)
