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
/// Windows <see cref="IMicrophoneCapture"/> built directly on the system
/// <c>winmm.dll</c> Wave-Audio API. Uses the <c>CALLBACK_FUNCTION</c> model with
/// an <see cref="UnmanagedCallersOnlyAttribute"/> static dispatch so the entire
/// path is Native-AOT safe and avoids any third-party native dependencies
/// (winmm.dll is shipped with Windows).
/// </summary>
/// <remarks>
/// <para>
/// Layout of one capture session:
/// <list type="number">
///   <item><c>waveInOpen</c> with our static callback and a small ring of <c>WAVEHDR</c>
///     buffers (each sized to <paramref name="chunkMilliseconds"/> of PCM, default 4 buffers).</item>
///   <item>Each pinned buffer is prepared via <c>waveInPrepareHeader</c> and queued with
///     <c>waveInAddBuffer</c>; <c>waveInStart</c> begins recording.</item>
///   <item>The static callback fires per filled buffer, copies the PCM into a fresh
///     <c>byte[]</c>, writes it to a bounded <see cref="Channel{T}"/> (drop-oldest on
///     overflow), and re-queues the buffer until stop is signalled.</item>
///   <item>Cancellation triggers <c>waveInStop</c>, which flushes pending buffers (the
///     callback drains them), then <c>waveInReset</c>+<c>waveInClose</c>; pinned memory
///     and dispatcher entries are released in the finally block.</item>
/// </list>
/// </para>
/// </remarks>
public sealed partial class WinMMMicrophoneCapture : IMicrophoneCapture
{
    // Dispatcher map: every native callback receives the HWAVEIN handle, which we
    // use to look up the owning instance. ConcurrentDictionary because callbacks
    // run on a worker thread independent of the start/stop calls.
    private static readonly ConcurrentDictionary<IntPtr, WinMMMicrophoneCapture> Dispatcher = new();

    // Default ring depth — four ~100ms buffers gives the SDK ~400ms of headroom
    // before we'd start dropping audio if the consumer (the IPC append loop) stalls.
    private const int DefaultBufferCount = 4;

    // Channel capacity in chunks. Sized to ~3.2 seconds of audio at 100ms chunks
    // before drop-oldest kicks in; large enough to absorb a slow IPC turn but
    // small enough to bound memory.
    private const int ChannelCapacityChunks = 32;

    private const uint MMSYSERR_NOERROR = 0;
    private const uint WAVE_MAPPER = 0xFFFFFFFF;
    private const uint CALLBACK_FUNCTION = 0x00030000;
    private const uint WIM_DATA = 0x3C0;
    private const uint WHDR_DONE = 0x00000001;
    private const ushort WAVE_FORMAT_PCM = 1;

    public bool IsSupported => OperatingSystem.IsWindows();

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

    /// <summary>
    /// Returns the number of waveform-audio input devices on the host. Used by
    /// integration tests to skip when no microphone is present and by
    /// <see cref="StartAsync"/> to surface a clear "no microphone" error.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static int GetDeviceCount() => (int)waveInGetNumDevs();

    // ---- Internal seams for unit tests -----------------------------------------------------------
    internal static bool TryRegisterHandleForTest(IntPtr handle, WinMMMicrophoneCapture instance)
        => Dispatcher.TryAdd(handle, instance);

    internal static bool TryUnregisterHandleForTest(IntPtr handle)
        => Dispatcher.TryRemove(handle, out _);

    internal static bool TryGetByHandleForTest(IntPtr handle, out WinMMMicrophoneCapture? instance)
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

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "WinMMMicrophoneCapture requires Windows. Use MicrophoneCaptureFactory.Create() " +
                "to obtain the platform-appropriate IMicrophoneCapture implementation.");
        }

        await foreach (var chunk in StartCoreAsync(format, chunkMilliseconds, cancellationToken)
                           .ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    [SupportedOSPlatform("windows")]
    private async IAsyncEnumerable<ReadOnlyMemory<byte>> StartCoreAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (waveInGetNumDevs() == 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "No microphone detected on this system.",
                hint: "Connect a microphone (or enable the default capture device in Sound settings) and retry.");
        }

        var session = new CaptureSession(this, format, chunkMilliseconds);
        try
        {
            session.Open();

            // Use a single CTS so the channel-reader loop stops promptly on either
            // external cancellation or session-internal failure.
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
    // AOT runtime can emit a real function pointer with the stdcall convention
    // winmm expects.
    // -------------------------------------------------------------------------
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static unsafe void WaveInProc(
        IntPtr hwi,
        uint uMsg,
        IntPtr dwInstance,
        IntPtr dwParam1,
        IntPtr dwParam2)
    {
        if (uMsg != WIM_DATA)
        {
            return;
        }

        if (!Dispatcher.TryGetValue(hwi, out var instance))
        {
            return;
        }

        var hdr = (WAVEHDR*)dwParam1;
        if (hdr is null)
        {
            return;
        }

        // The callback only fires for HWAVEIN handles we registered through the
        // winmm capture path, which is unconditionally Windows-only.
#pragma warning disable CA1416
        instance.OnBufferFilled(hdr);
#pragma warning restore CA1416
    }

    [SupportedOSPlatform("windows")]
    private unsafe void OnBufferFilled(WAVEHDR* hdr)
    {
        // Defensive: if the session has been torn down between the kernel queuing
        // this callback and us reaching this point, the per-instance state may be
        // gone. The CaptureSession owns the buffers, so dispatch through it.
        var session = _activeSession;
        if (session is null)
        {
            return;
        }

        session.HandleFilledBuffer(hdr);
    }

    private CaptureSession? _activeSession;

    // -------------------------------------------------------------------------
    // CaptureSession owns one waveIn handle, its pinned buffers, and the channel.
    // It is created per StartAsync call and torn down before the enumerator
    // completes.
    // -------------------------------------------------------------------------
    [SupportedOSPlatform("windows")]
    private sealed class CaptureSession : IAsyncDisposable
    {
        private readonly MicrophoneCaptureFormat _format;
        private readonly int _chunkBytes;
        private readonly Channel<byte[]> _channel;
        private readonly BufferEntry[] _buffers;

        private IntPtr _handle = IntPtr.Zero;
        private bool _registered;
        private int _stopRequested; // 0 / 1 via Interlocked
        private bool _started;
        private bool _disposed;

        public CaptureSession(WinMMMicrophoneCapture owner, MicrophoneCaptureFormat format, int chunkMilliseconds)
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
            _buffers = new BufferEntry[DefaultBufferCount];
        }

        public ChannelReader<byte[]> Reader => _channel.Reader;

        public unsafe void Open()
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = (ushort)_format.Channels,
                nSamplesPerSec = (uint)_format.SampleRate,
                wBitsPerSample = (ushort)_format.BitsPerSample,
                nBlockAlign = (ushort)(_format.Channels * (_format.BitsPerSample / 8)),
                nAvgBytesPerSec = (uint)(_format.SampleRate * _format.Channels * (_format.BitsPerSample / 8)),
                cbSize = 0,
            };

            // Acquire a real function pointer for the [UnmanagedCallersOnly] callback.
            // This is AOT-safe because the JIT/ILC emits a static thunk for it; no
            // delegate marshalling is involved.
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, void> cb = &WaveInProc;

            var rc = waveInOpen(
                out _handle,
                WAVE_MAPPER,
                in fmt,
                (IntPtr)cb,
                IntPtr.Zero,
                CALLBACK_FUNCTION);

            if (rc != MMSYSERR_NOERROR || _handle == IntPtr.Zero)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"Failed to open the default microphone (waveInOpen returned 0x{rc:X8}).",
                    hint: "Check that a microphone is connected and that the app has microphone permission.");
            }

            // Bind the owner instance so the static callback can dispatch back to us.
            // We carry only the session pointer (via the owner field set below), not
            // a pinned GCHandle, because our key IS the wave handle.
            if (!Dispatcher.TryAdd(_handle, _owner!))
            {
                // Extremely unlikely (kernel handle collision) — fail loud rather than
                // silently route audio to another instance.
                _ = waveInClose(_handle);
                _handle = IntPtr.Zero;
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Internal error: duplicate winmm capture handle.",
                    hint: "Restart the foundry CLI; if this persists please file an issue.");
            }
            _registered = true;
            _owner!._activeSession = this;

            // Allocate, pin, and queue the buffer ring.
            for (var i = 0; i < _buffers.Length; i++)
            {
                var data = new byte[_chunkBytes];
                var dataHandle = GCHandle.Alloc(data, GCHandleType.Pinned);
                var hdr = new WAVEHDR
                {
                    lpData = dataHandle.AddrOfPinnedObject(),
                    dwBufferLength = (uint)_chunkBytes,
                };

                // The WAVEHDR itself must also be pinned for waveIn* — it owns
                // pointers the kernel reads/writes asynchronously.
                var hdrBytes = GCHandle.Alloc(hdr, GCHandleType.Pinned);
                var hdrPtr = hdrBytes.AddrOfPinnedObject();

                var prepRc = waveInPrepareHeader(_handle, hdrPtr, (uint)sizeof(WAVEHDR));
                if (prepRc != MMSYSERR_NOERROR)
                {
                    dataHandle.Free();
                    hdrBytes.Free();
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"waveInPrepareHeader failed (0x{prepRc:X8}).",
                        hint: "Restart the foundry CLI and retry.");
                }

                _buffers[i] = new BufferEntry(data, dataHandle, hdrBytes, hdrPtr);

                var addRc = waveInAddBuffer(_handle, hdrPtr, (uint)sizeof(WAVEHDR));
                if (addRc != MMSYSERR_NOERROR)
                {
                    throw new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"waveInAddBuffer failed (0x{addRc:X8}).",
                        hint: "Restart the foundry CLI and retry.");
                }
            }

            var startRc = waveInStart(_handle);
            if (startRc != MMSYSERR_NOERROR)
            {
                throw new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"waveInStart failed (0x{startRc:X8}).",
                    hint: "Check that the default microphone is not in use by another exclusive-mode app.");
            }
            _started = true;
        }

        // Owner backreference, set in the constructor so the static callback can
        // route filled buffers back to the right instance via the Dispatcher map.
        private WinMMMicrophoneCapture? _owner;

        public unsafe void HandleFilledBuffer(WAVEHDR* hdr)
        {
            var bytesRecorded = (int)hdr->dwBytesRecorded;
            if (bytesRecorded > 0)
            {
                // Copy out into a fresh array so the caller owns its chunk and we
                // can re-queue the WAVEHDR immediately.
                var copy = new byte[bytesRecorded];
                Marshal.Copy(hdr->lpData, copy, 0, bytesRecorded);
                // Bounded + DropOldest, so TryWrite always succeeds for non-faulted writers.
                _channel.Writer.TryWrite(copy);
            }

            // Re-queue the buffer unless we're stopping; stop drains the ring and
            // completes the channel from the stop path.
            if (Volatile.Read(ref _stopRequested) == 0 && _handle != IntPtr.Zero)
            {
                // dwFlags must have WHDR_DONE cleared before re-add; the kernel
                // reset it for us when WIM_DATA fired but be defensive.
                hdr->dwFlags &= ~WHDR_DONE;
                hdr->dwBytesRecorded = 0;
                _ = waveInAddBuffer(_handle, (IntPtr)hdr, (uint)sizeof(WAVEHDR));
            }
        }

        public void BeginStop()
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
            {
                return;
            }

            if (_handle != IntPtr.Zero && _started)
            {
                // waveInStop marks any partially-filled buffer as done and triggers
                // its WIM_DATA callback. waveInReset cancels any still-queued empty
                // buffers (their callbacks fire with dwBytesRecorded == 0).
                _ = waveInStop(_handle);
                _ = waveInReset(_handle);
            }

            // No more chunks will be enqueued after the kernel drains the ring;
            // complete the channel so the consumer's ReadAllAsync exits.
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

            // Yield once to let any in-flight callback observe _stopRequested and
            // finish writing into the (now-completed) channel; TryWrite on a
            // completed writer is harmless, so this is purely a politeness wait.
            await Task.Yield();

            UnprepareAndClose();

            for (var i = 0; i < _buffers.Length; i++)
            {
                var entry = _buffers[i];
                if (entry.DataHandle.IsAllocated) entry.DataHandle.Free();
                if (entry.HeaderHandle.IsAllocated) entry.HeaderHandle.Free();
                _buffers[i] = default;
            }

            if (_owner is not null)
            {
                if (ReferenceEquals(_owner._activeSession, this))
                {
                    _owner._activeSession = null;
                }
                _owner = null;
            }
        }

        private unsafe void UnprepareAndClose()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            foreach (var entry in _buffers)
            {
                if (entry.HeaderPtr != IntPtr.Zero)
                {
                    _ = waveInUnprepareHeader(_handle, entry.HeaderPtr, (uint)sizeof(WAVEHDR));
                }
            }

            _ = waveInClose(_handle);

            if (_registered)
            {
                Dispatcher.TryRemove(_handle, out _);
                _registered = false;
            }

            _handle = IntPtr.Zero;
        }

        private readonly struct BufferEntry
        {
            public BufferEntry(byte[] data, GCHandle dataHandle, GCHandle headerHandle, IntPtr headerPtr)
            {
                Data = data;
                DataHandle = dataHandle;
                HeaderHandle = headerHandle;
                HeaderPtr = headerPtr;
            }

            public byte[] Data { get; }
            public GCHandle DataHandle { get; }
            public GCHandle HeaderHandle { get; }
            public IntPtr HeaderPtr { get; }
        }
    }

    // -------------------------------------------------------------------------
    // Native structures and P/Invoke. All [LibraryImport] for AOT-safe,
    // source-generated marshalling. winmm.dll and the WAVEHDR/WAVEFORMATEX
    // structs are part of the OS — no third-party native dependencies.
    // -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [LibraryImport("winmm.dll")]
    private static partial uint waveInGetNumDevs();

    [LibraryImport("winmm.dll")]
    private static partial uint waveInOpen(
        out IntPtr phwi,
        uint uDeviceID,
        in WAVEFORMATEX pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInClose(IntPtr hwi);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInStart(IntPtr hwi);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInStop(IntPtr hwi);

    [LibraryImport("winmm.dll")]
    private static partial uint waveInReset(IntPtr hwi);
}
