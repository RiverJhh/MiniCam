using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MiniCam.Services;

/// <summary>
/// Captures audio exclusively from a specific target window's process tree using the native
/// Windows 10 (20348+) / Windows 11 WASAPI Process Loopback API (zero virtual audio drivers).
/// Outputs 48000 Hz, 16-bit PCM, Stereo directly.
/// </summary>
public sealed class ProcessLoopbackCapture : IWaveIn
{
    private const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    private const ushort VT_BLOB = 65;
    private const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    private const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;

    private const uint AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

    private readonly uint _targetProcessId;
    private readonly WaveFormat _waveFormat = new(48000, 16, 2);

    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private CancellationTokenSource? _cts;
    private Thread? _captureThread;
    private volatile bool _isRecording;
    private bool _disposed;

    public WaveFormat WaveFormat
    {
        get => _waveFormat;
        set => throw new NotSupportedException("ProcessLoopbackCapture uses fixed 48kHz 16-bit Stereo PCM.");
    }

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public ProcessLoopbackCapture(uint targetProcessId)
    {
        if (targetProcessId == 0)
            throw new ArgumentOutOfRangeException(nameof(targetProcessId));
        _targetProcessId = targetProcessId;
        InitializeClient();
    }

    private void InitializeClient()
    {
        // Activate on an MTA thread to avoid STA marshaling deadlocks
        Exception? initError = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;

        var done = new ManualResetEventSlim(false);
        var mtaThread = new Thread(() =>
        {
            try
            {
                client = ActivateProcessLoopbackClient(_targetProcessId);

                var wfx = new WAVEFORMATEX
                {
                    wFormatTag = 1, // WAVE_FORMAT_PCM
                    nChannels = 2,
                    nSamplesPerSec = 48000,
                    wBitsPerSample = 16,
                    nBlockAlign = 4,
                    nAvgBytesPerSec = 48000 * 4,
                    cbSize = 0
                };

                nint wfxPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEX>());
                try
                {
                    Marshal.StructureToPtr(wfx, wfxPtr, false);
                    uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK |
                                 AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                                 AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                    long bufferDuration100Ns = 2_000_000; // 200ms
                    int hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, bufferDuration100Ns, 0, wfxPtr, nint.Zero);
                    if (hr != 0)
                        Marshal.ThrowExceptionForHR(hr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(wfxPtr);
                }

                Guid capIid = IidIAudioCaptureClient;
                int svcHr = client.GetService(ref capIid, out object capObj);
                if (svcHr != 0)
                    Marshal.ThrowExceptionForHR(svcHr);
                capture = (IAudioCaptureClient)capObj;
            }
            catch (Exception ex)
            {
                initError = ex;
                if (capture != null) { try { Marshal.FinalReleaseComObject(capture); } catch { } capture = null; }
                if (client != null) { try { Marshal.FinalReleaseComObject(client); } catch { } client = null; }
            }
            finally
            {
                done.Set();
            }
        });
        mtaThread.SetApartmentState(ApartmentState.MTA);
        mtaThread.IsBackground = true;
        mtaThread.Start();

        if (!done.Wait(5000))
            throw new TimeoutException("初始化窗口独立音频环回超时。");

        if (initError != null)
            throw initError;

        _audioClient = client ?? throw new InvalidOperationException("无法获取进程音频环回客户端。");
        _captureClient = capture ?? throw new InvalidOperationException("无法获取进程音频捕获接口。");
    }

    public void StartRecording()
    {
        if (_isRecording || _disposed || _audioClient == null || _captureClient == null)
            return;

        int hr = _audioClient.Start();
        if (hr != 0)
            Marshal.ThrowExceptionForHR(hr);

        _isRecording = true;
        _cts = new CancellationTokenSource();
        _captureThread = new Thread(() => CaptureLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "MiniCam.ProcessLoopback"
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    public void StopRecording()
    {
        if (!_isRecording) return;
        _isRecording = false;
        _cts?.Cancel();
        try { _captureThread?.Join(1500); } catch { }
        try { _audioClient?.Stop(); } catch { }
    }

    private void CaptureLoop(CancellationToken ct)
    {
        Exception? stopEx = null;
        byte[] buffer = new byte[48000 * 4 / 10]; // 100ms initial buffer
        const int bytesPerFrame = 4; // 16-bit stereo

        try
        {
            while (!ct.IsCancellationRequested && _captureClient != null)
            {
                int hr = _captureClient.GetNextPacketSize(out uint packetFrames);
                if (hr != 0) break;

                if (packetFrames == 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                while (packetFrames > 0 && !ct.IsCancellationRequested)
                {
                    hr = _captureClient.GetBuffer(out nint dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hr != 0) break;

                    try
                    {
                        int byteCount = (int)(numFrames * bytesPerFrame);
                        if (byteCount > 0)
                        {
                            if (buffer.Length < byteCount)
                                buffer = new byte[byteCount];

                            if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == nint.Zero)
                                Array.Clear(buffer, 0, byteCount);
                            else
                                Marshal.Copy(dataPtr, buffer, 0, byteCount);

                            DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, byteCount));
                        }
                    }
                    finally
                    {
                        _captureClient.ReleaseBuffer(numFrames);
                    }

                    hr = _captureClient.GetNextPacketSize(out packetFrames);
                    if (hr != 0) break;
                }
            }
        }
        catch (Exception ex)
        {
            stopEx = ex;
        }
        finally
        {
            try { _audioClient?.Stop(); } catch { }
            _isRecording = false;
            RecordingStopped?.Invoke(this, new StoppedEventArgs(stopEx));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopRecording();

        if (_captureClient != null)
        {
            try { Marshal.FinalReleaseComObject(_captureClient); } catch { }
            _captureClient = null;
        }
        if (_audioClient != null)
        {
            try { Marshal.FinalReleaseComObject(_audioClient); } catch { }
            _audioClient = null;
        }
        _cts?.Dispose();
        _cts = null;
    }

    private static IAudioClient ActivateProcessLoopbackClient(uint targetPid)
    {
        var actParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            TargetProcessId = targetPid,
            ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };

        int blobSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        nint blobPtr = Marshal.AllocCoTaskMem(blobSize);
        try
        {
            Marshal.StructureToPtr(actParams, blobPtr, false);

            var propVariant = new PROPVARIANT_BLOB
            {
                vt = VT_BLOB,
                cbSize = (uint)blobSize,
                pBlobData = blobPtr
            };

            var handler = new ActivationCompletionHandler();
            Guid iid = IidIAudioClient;
            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                ref iid,
                ref propVariant,
                handler,
                out var op);

            if (hr != 0)
                Marshal.ThrowExceptionForHR(hr);

            try
            {
                if (!handler.Wait(4000))
                    throw new TimeoutException("等待进程音频接口激活超时。");

                if (handler.ActivateHr != 0)
                    Marshal.ThrowExceptionForHR(handler.ActivateHr);

                if (handler.ActivatedInterface is not IAudioClient audioClient)
                    throw new InvalidOperationException("系统未返回有效的 IAudioClient（可能低于 Windows 10 20348）。");

                return audioClient;
            }
            finally
            {
                if (op != null)
                {
                    try { Marshal.ReleaseComObject(op); } catch { }
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(blobPtr);
        }
    }

    // ==================== Win32 / COM Interop ====================

    [DllImport("mmdevapi.dll", ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        ref PROPVARIANT_BLOB activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT_BLOB
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(2)] public ushort wReserved1;
        [FieldOffset(4)] public ushort wReserved2;
        [FieldOffset(6)] public ushort wReserved3;
        [FieldOffset(8)] public uint cbSize;
        [FieldOffset(16)] public nint pBlobData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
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

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(uint shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, nint pFormat, nint audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(uint shareMode, nint pFormat, out nint closestMatch);
        [PreserveSig] int GetMixFormat(out nint deviceFormatPointer);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint eventHandle);
        [PreserveSig] int GetService(ref Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint dataBuffer, out uint numFramesToRead, out uint dwFlags, out ulong pu64DevicePosition, out ulong pu64QpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly ManualResetEventSlim _completed = new(false);

        public int ActivateHr { get; private set; }
        public object? ActivatedInterface { get; private set; }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                int hr = activateOperation.GetActivateResult(out int activateResult, out object? iface);
                ActivateHr = hr != 0 ? hr : activateResult;
                ActivatedInterface = iface;
            }
            catch (Exception ex)
            {
                ActivateHr = ex.HResult;
            }
            finally
            {
                _completed.Set();
            }
            return 0;
        }

        public bool Wait(int timeoutMs) => _completed.Wait(timeoutMs);
    }
}
