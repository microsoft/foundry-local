// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Foundry.Core.Errors;

namespace Foundry.Core.Platform.Audio;

/// <summary>
/// macOS <see cref="IMicrophoneCapture"/> built directly on Apple's AudioToolbox
/// Audio Queue Services. Uses a static <see cref="UnmanagedCallersOnlyAttribute"/>
/// callback so the entire path is Native-AOT safe and avoids any third-party
/// native dependencies (AudioToolbox.framework ships with macOS).
/// </summary>
/// <remarks>
/// <para>
/// Layout of one capture session, mirroring <see cref="WinMMMicrophoneCapture"/>:
/// <list type="number">
///   <item><c>AudioQueueNewInput</c> with our static callback and a small ring of
///     <c>AudioQueueBuffer</c>s (each sized to <paramref name="chunkMilliseconds"/>
///     of PCM, default 4 buffers).</item>
///   <item>Each buffer is allocated via <c>AudioQueueAllocateBuffer</c> and queued
///     with <c>AudioQueueEnqueueBuffer</c>; <c>AudioQueueStart</c> begins recording.</item>
///   <item>The static callback fires per filled buffer, copies the PCM into a fresh
///     <c>byte[]</c>, writes it to a bounded <see cref="Channel{T}"/> (drop-oldest on
///     overflow), and re-queues the buffer until stop is signalled.</item>
///   <item>Cancellation triggers <c>AudioQueueStop(immediate: true)</c> followed by
///     <c>AudioQueueDispose(immediate: true)</c>; AudioQueue manages its own buffer
///     memory so no pinning/unpinning is required.</item>
/// </list>
/// </para>
/// <para>
/// macOS TCC requires <c>NSMicrophoneUsageDescription</c> in the binary's embedded
/// <c>Info.plist</c>. The first <c>AudioQueueNewInput</c> call triggers the system
/// permission prompt; subsequent denials surface as <c>kAudioQueueErr_PermissionsError</c>
/// (<c>-66676</c>) which is mapped to a typed <see cref="FoundryException"/>.
/// </para>
/// </remarks>
public sealed partial class CoreAudioMacMicrophoneCapture : IMicrophoneCapture
{
    // AudioToolbox.framework is a macOS system framework; load by full path so
    // the framework resolver finds it deterministically under Native AOT.
    private const string AudioToolbox =
        "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";

    // Dispatcher map: every native callback receives the AudioQueueRef handle,
    // which we use to look up the owning instance. ConcurrentDictionary because
    // callbacks run on the AudioQueue's internal thread, independent of the
    // start/stop calls.
    private static readonly ConcurrentDictionary<IntPtr, CoreAudioMacMicrophoneCapture> Dispatcher = new();

    // Default ring depth — four ~100 ms buffers gives the SDK ~400 ms of headroom
    // before audio would be dropped if the consumer (the IPC append loop) stalls.
    private const int DefaultBufferCount = 4;

    // Channel capacity in chunks. Sized to ~3.2 seconds of audio at 100 ms chunks
    // before drop-oldest kicks in; large enough to absorb a slow IPC turn but
    // small enough to bound memory.
    private const int ChannelCapacityChunks = 32;

    // CoreAudio format constants.
    private const uint kAudioFormatLinearPCM = 0x6C70636D; // 'lpcm'
    private const uint kLinearPCMFormatFlagIsSignedInteger = 1u << 2;
    private const uint kLinearPCMFormatFlagIsPacked = 1u << 3;

    // AudioQueue OSStatus values. Source: dotnet/macios AudioQueue.cs and
    // <AudioToolbox/AudioQueue.h>.
    private const int kAudioQueueErr_PermissionsError = -66676;
    private const int kAudioQueueErr_InvalidDevice = -66680;
    private const int kAudioQueueErr_CannotStart = -66681;

    public bool IsSupported => OperatingSystem.IsMacOS();

    /// <summary>
    /// Pure helper for chunk sizing. Given a PCM <paramref name="format"/> and a
    /// chunk duration in milliseconds, returns the byte count of one chunk.
    /// Exposed for unit testing and for callers that need to size scratch buffers.
    /// </summary>
    public static int CalculateChunkBytes(MicrophoneCaptureFormat format, int chunkMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkMilliseconds);
        var bytesPerSecond = format.SampleRate * (format.BitsPerSample / 8) * format.Channels;
        return bytesPerSecond * chunkMilliseconds / 1000;
    }

    // ---- Internal seams for unit tests -----------------------------------------------------------
    internal static bool TryRegisterHandleForTest(IntPtr handle, CoreAudioMacMicrophoneCapture instance)
        => Dispatcher.TryAdd(handle, instance);

    internal static bool TryUnregisterHandleForTest(IntPtr handle)
        => Dispatcher.TryRemove(handle, out _);

    internal static bool TryGetByHandleForTest(IntPtr handle, out CoreAudioMacMicrophoneCapture? instance)
    {
        var ok = Dispatcher.TryGetValue(handle, out var resolved);
        instance = resolved;
        return ok;
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkMilliseconds);

        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException(
                "CoreAudioMacMicrophoneCapture requires macOS. Use MicrophoneCaptureFactory.Create() " +
                "to obtain the platform-appropriate IMicrophoneCapture implementation.");
        }

        await foreach (var chunk in StartCoreAsync(format, chunkMilliseconds, cancellationToken)
                           .ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    [SupportedOSPlatform("macos")]
    private async IAsyncEnumerable<ReadOnlyMemory<byte>> StartCoreAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var session = new CaptureSession(this, format, chunkMilliseconds);
        try
        {
            session.Open();

            using var stopReg = cancellationToken.Register(static s => ((CaptureSession)s!).BeginStop(), session);

            await foreach (var chunk in session.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // -------------------------------------------------------------------------
    // Native callback. Must be a static, parameterless-capture method so the
    // AOT runtime can emit a real function pointer with the cdecl convention
    // AudioToolbox expects.
    // -------------------------------------------------------------------------
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static unsafe void AudioQueueInputCallback(
        IntPtr userData,
        IntPtr audioQueue,
        IntPtr buffer,
        IntPtr startTime,
        uint numberPacketDescriptions,
        IntPtr packetDescriptions)
    {
        if (!Dispatcher.TryGetValue(audioQueue, out var instance))
        {
            // Late callback after teardown — skip both copy and re-enqueue so we
            // don't touch a queue/buffer that may have been disposed.
            return;
        }

        var hdr = (AudioQueueBuffer*)buffer;
        if (hdr is null)
        {
            return;
        }

#pragma warning disable CA1416
        instance.OnBufferFilled(audioQueue, buffer, hdr);
#pragma warning restore CA1416
    }

    [SupportedOSPlatform("macos")]
    private unsafe void OnBufferFilled(IntPtr audioQueue, IntPtr bufferPtr, AudioQueueBuffer* hdr)
    {
        var session = _activeSession;
        if (session is null)
        {
            return;
        }

        session.HandleFilledBuffer(audioQueue, bufferPtr, hdr);
    }

    private CaptureSession? _activeSession;

    // -------------------------------------------------------------------------
    // CaptureSession owns one AudioQueueRef and its allocated buffers. It is
    // created per StartAsync call and torn down before the enumerator completes.
    // -------------------------------------------------------------------------
    [SupportedOSPlatform("macos")]
    private sealed class CaptureSession : IAsyncDisposable
    {
        private readonly CoreAudioMacMicrophoneCapture _owner;
        private readonly MicrophoneCaptureFormat _format;
        private readonly int _chunkBytes;
        private readonly Channel<byte[]> _channel;

        private IntPtr _queue = IntPtr.Zero;
        private bool _registered;
        private int _stopRequested; // 0 / 1 via Interlocked
        private bool _started;
        private bool _disposed;

        public CaptureSession(CoreAudioMacMicrophoneCapture owner, MicrophoneCaptureFormat format, int chunkMilliseconds)
        {
            _owner = owner;
            _format = format;
            _chunkBytes = CalculateChunkBytes(format, chunkMilliseconds);
            _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ChannelCapacityChunks)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });
        }

        public ChannelReader<byte[]> Reader => _channel.Reader;

        public unsafe void Open()
        {
            var asbd = new AudioStreamBasicDescription
            {
                SampleRate = _format.SampleRate,
                FormatID = kAudioFormatLinearPCM,
                FormatFlags = kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
                BytesPerPacket = (uint)(_format.Channels * (_format.BitsPerSample / 8)),
                FramesPerPacket = 1,
                BytesPerFrame = (uint)(_format.Channels * (_format.BitsPerSample / 8)),
                ChannelsPerFrame = (uint)_format.Channels,
                BitsPerChannel = (uint)_format.BitsPerSample,
                Reserved = 0,
            };

            // Acquire a real function pointer for the [UnmanagedCallersOnly]
            // callback. AOT-safe: the ILC emits a static thunk for it.
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, void> cb = &AudioQueueInputCallback;

            IntPtr queue;
            var rc = AudioQueueNewInput(
                &asbd,
                cb,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                0,
                &queue);

            if (rc != 0 || queue == IntPtr.Zero)
            {
                throw MapOpenError(rc);
            }

            _queue = queue;

            if (!Dispatcher.TryAdd(_queue, _owner))
            {
                // Extremely unlikely (queue pointer collision) — fail loud rather
                // than silently route audio to another instance.
                _ = AudioQueueDispose(_queue, immediate: true);
                _queue = IntPtr.Zero;
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Internal error: duplicate AudioQueue handle.",
                    hint: "Restart the foundry CLI; if this persists please file an issue.");
            }
            _registered = true;
            _owner._activeSession = this;

            // Allocate and enqueue the buffer ring. AudioQueue owns the buffer
            // memory; we don't pin anything.
            for (var i = 0; i < DefaultBufferCount; i++)
            {
                var allocRc = AudioQueueAllocateBuffer(_queue, (uint)_chunkBytes, out var bufferPtr);
                if (allocRc != 0 || bufferPtr == IntPtr.Zero)
                {
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"AudioQueueAllocateBuffer failed (OSStatus {allocRc}).",
                        hint: "Restart the foundry CLI and retry.");
                }

                var enqRc = AudioQueueEnqueueBuffer(_queue, bufferPtr, 0, IntPtr.Zero);
                if (enqRc != 0)
                {
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"AudioQueueEnqueueBuffer failed (OSStatus {enqRc}).",
                        hint: "Restart the foundry CLI and retry.");
                }
            }

            var startRc = AudioQueueStart(_queue, IntPtr.Zero);
            if (startRc != 0)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"AudioQueueStart failed (OSStatus {startRc}).",
                    hint: "Check that the default microphone is not in use by another exclusive-mode app.");
            }
            _started = true;
        }

        public unsafe void HandleFilledBuffer(IntPtr audioQueue, IntPtr bufferPtr, AudioQueueBuffer* hdr)
        {
            var bytesRecorded = (int)hdr->AudioDataByteSize;
            if (bytesRecorded > 0)
            {
                // Copy out into a fresh array so the caller owns its chunk and we
                // can re-queue the buffer immediately.
                var copy = new byte[bytesRecorded];
                Marshal.Copy(hdr->AudioData, copy, 0, bytesRecorded);
                _channel.Writer.TryWrite(copy);
            }

            // Re-queue the buffer unless we're stopping; stop completes the
            // channel from the stop path.
            if (Volatile.Read(ref _stopRequested) == 0 && _queue != IntPtr.Zero)
            {
                _ = AudioQueueEnqueueBuffer(audioQueue, bufferPtr, 0, IntPtr.Zero);
            }
        }

        public void BeginStop()
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
            {
                return;
            }

            if (_queue != IntPtr.Zero && _started)
            {
                // Drain queued buffers so we can deliver any already-captured tail audio
                // before completing the channel.
                _ = AudioQueueStop(_queue, immediate: false);
            }

            _channel.Writer.TryComplete();
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            BeginStop();

            // Yield once so any in-flight callback observes _stopRequested
            // before we tear down the queue.
            await Task.Yield();

            if (_queue != IntPtr.Zero)
            {
                // Prevent any late callbacks from dispatching into managed code while we tear down.
                if (_registered)
                {
                    Dispatcher.TryRemove(_queue, out _);
                    _registered = false;
                }

                if (ReferenceEquals(_owner._activeSession, this))
                {
                    _owner._activeSession = null;
                }

                var queue = _queue;
                _queue = IntPtr.Zero;
                _ = AudioQueueDispose(queue, immediate: true);
            }
            else if (ReferenceEquals(_owner._activeSession, this))
            {
                _owner._activeSession = null;
            }
        }

        private static FoundryException MapOpenError(int osStatus) => osStatus switch
        {
            kAudioQueueErr_PermissionsError => new FoundryException(
                ErrorCode.PermissionError,
                "Microphone access was denied.",
                hint: "Grant microphone access in System Settings → Privacy & Security → Microphone and retry."),
            kAudioQueueErr_InvalidDevice => new FoundryException(
                ErrorCode.InvalidArgument,
                "No microphone detected on this system.",
                hint: "Connect a microphone (or select a default input in System Settings → Sound) and retry."),
            kAudioQueueErr_CannotStart => new FoundryException(
                ErrorCode.InvalidArgument,
                "The microphone could not be started.",
                hint: "Check that the default microphone is not in use by another exclusive-mode app."),
            _ => new FoundryException(
                ErrorCode.InvalidArgument,
                $"Failed to open the default microphone (AudioQueueNewInput returned OSStatus {osStatus}).",
                hint: "Check that a microphone is connected and that the app has microphone permission."),
        };
    }

    // -------------------------------------------------------------------------
    // Native structures and P/Invoke. All [LibraryImport] for AOT-safe,
    // source-generated marshalling. AudioToolbox.framework is part of macOS
    // — no third-party native dependencies.
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatID;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public IntPtr AudioData;
        public uint AudioDataByteSize;
        public IntPtr UserData;
        public uint PacketDescriptionCapacity;
        public IntPtr PacketDescriptions;
        public uint PacketDescriptionCount;
    }

    [LibraryImport(AudioToolbox)]
    private static unsafe partial int AudioQueueNewInput(
        AudioStreamBasicDescription* inFormat,
        delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, uint, IntPtr, void> inCallbackProc,
        IntPtr inUserData,
        IntPtr inCallbackRunLoop,
        IntPtr inCallbackRunLoopMode,
        uint inFlags,
        IntPtr* outAQ);

    [LibraryImport(AudioToolbox)]
    private static partial int AudioQueueAllocateBuffer(
        IntPtr inAQ,
        uint inBufferByteSize,
        out IntPtr outBuffer);

    [LibraryImport(AudioToolbox)]
    private static partial int AudioQueueEnqueueBuffer(
        IntPtr inAQ,
        IntPtr inBuffer,
        uint inNumPacketDescs,
        IntPtr inPacketDescs);

    [LibraryImport(AudioToolbox)]
    private static partial int AudioQueueStart(IntPtr inAQ, IntPtr inStartTime);

    [LibraryImport(AudioToolbox)]
    [return: MarshalAs(UnmanagedType.I4)]
    private static partial int AudioQueueStop(IntPtr inAQ, [MarshalAs(UnmanagedType.U1)] bool immediate);

    [LibraryImport(AudioToolbox)]
    [return: MarshalAs(UnmanagedType.I4)]
    private static partial int AudioQueueDispose(IntPtr inAQ, [MarshalAs(UnmanagedType.U1)] bool immediate);
}
