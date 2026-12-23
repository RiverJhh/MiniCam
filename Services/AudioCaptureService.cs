using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using MiniCam.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MiniCam.Services;

public sealed class AudioCaptureService : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;

    private AudioPipeChannel? _systemChannel;
    private AudioPipeChannel? _micChannel;

    // Preview-only channels when Audio popover is open while Idle
    private readonly object _previewLock = new();
    private WasapiLoopbackCapture? _previewSystemCapture;
    private WasapiCapture? _previewMicCapture;
    private volatile bool _isPreviewing;

    private static List<AudioDeviceOption>? _cachedPlaybackDevices;
    private static List<AudioDeviceOption>? _cachedMicDevices;

    public static List<AudioDeviceOption> CachedPlaybackDevices =>
        _cachedPlaybackDevices ?? [new AudioDeviceOption { DeviceId = null, DisplayName = Loc.T("系统默认播放设备", "System Default Playback") }];

    public static List<AudioDeviceOption> CachedMicrophoneDevices =>
        _cachedMicDevices ?? [new AudioDeviceOption { DeviceId = null, DisplayName = Loc.T("系统默认麦克风", "System Default Microphone") }];

    private volatile float _systemVolume = 1.0f;
    private volatile float _micVolume = 1.0f;
    private volatile bool _systemMuted;
    private volatile bool _micMuted;

    private volatile float _systemPeak;
    private volatile float _micPeak;

    public float SystemPeakLevel => _systemPeak;
    public float MicrophonePeakLevel => _micPeak;

    public static List<AudioDeviceOption> GetPlaybackDevices()
    {
        var list = new List<AudioDeviceOption>
        {
            new() { DeviceId = null, DisplayName = Loc.T("系统默认播放设备", "System Default Playback") }
        };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (dev)
                {
                    list.Add(new AudioDeviceOption
                    {
                        DeviceId = dev.ID,
                        DisplayName = dev.FriendlyName
                    });
                }
            }
        }
        catch
        {
            // Ignore audio enumeration failure if no audio service exists
        }
        _cachedPlaybackDevices = list;
        return list;
    }

    public static List<AudioDeviceOption> GetMicrophoneDevices()
    {
        var list = new List<AudioDeviceOption>
        {
            new() { DeviceId = null, DisplayName = Loc.T("系统默认麦克风", "System Default Microphone") }
        };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                {
                    list.Add(new AudioDeviceOption
                    {
                        DeviceId = dev.ID,
                        DisplayName = dev.FriendlyName
                    });
                }
            }
        }
        catch
        {
            // Ignore audio enumeration failure
        }
        _cachedMicDevices = list;
        return list;
    }

    public void UpdateRuntimeAudioState(bool systemEnabled, float systemVolume, bool micEnabled, float micVolume)
    {
        _systemMuted = !systemEnabled;
        _systemVolume = Math.Clamp(systemVolume, 0f, 2f);
        _micMuted = !micEnabled;
        _micVolume = Math.Clamp(micVolume, 0f, 2f);

        if (_systemChannel != null)
        {
            _systemChannel.Muted = _systemMuted;
            _systemChannel.Volume = _systemVolume;
        }
        if (_micChannel != null)
        {
            _micChannel.Muted = _micMuted;
            _micChannel.Volume = _micVolume;
        }
    }

    public (string? systemPipeName, string? micPipeName) PrepareRecordingChannels(
        bool includeSystem, string? systemDeviceId, float systemVolume,
        bool includeMic, string? micDeviceId, float micVolume,
        uint? targetProcessId = null)
    {
        StopPreviewMeters();
        StopRecordingChannels();

        _systemVolume = Math.Clamp(systemVolume, 0f, 2f);
        _micVolume = Math.Clamp(micVolume, 0f, 2f);
        _systemMuted = !includeSystem;
        _micMuted = !includeMic;

        string? sysPipe = null;
        string? micPipe = null;

        if (includeSystem)
        {
            IWaveIn? sysCapture = null;
            MMDevice? sysDev = null;

            // Per-window audio isolation via native Windows Process Loopback when requested
            if (targetProcessId.HasValue && targetProcessId.Value != 0)
            {
                try
                {
                    sysCapture = new ProcessLoopbackCapture(targetProcessId.Value);
                }
                catch (Exception ex)
                {
                    LogService.WriteCrash("ProcessLoopbackFallback", ex);
                    sysCapture = null;
                }
            }

            // Fall back to standard full-system WASAPI loopback
            if (sysCapture == null)
            {
                sysDev = ResolveDevice(DataFlow.Render, systemDeviceId);
                if (sysDev != null)
                {
                    sysCapture = new WasapiLoopbackCapture(sysDev);
                }
            }

            if (sysCapture != null)
            {
                sysPipe = $"minicam_sys_{Guid.NewGuid():N}";
                _systemChannel = new AudioPipeChannel(
                    sysPipe,
                    sysCapture,
                    sysDev,
                    level => _systemPeak = level)
                {
                    Volume = _systemVolume,
                    Muted = false
                };
            }
        }

        if (includeMic)
        {
            var dev = ResolveDevice(DataFlow.Capture, micDeviceId);
            if (dev != null)
            {
                micPipe = $"minicam_mic_{Guid.NewGuid():N}";
                _micChannel = new AudioPipeChannel(
                    micPipe,
                    new WasapiCapture(dev),
                    dev,
                    level => _micPeak = level)
                {
                    Volume = _micVolume,
                    Muted = false
                };
            }
        }

        return (sysPipe, micPipe);
    }

    public void StartStreamingPipes(CancellationToken ct)
    {
        var sharedStartGate = new ManualResetEventSlim(false);
        var channels = new List<AudioPipeChannel>();
        if (_systemChannel != null) channels.Add(_systemChannel);
        if (_micChannel != null) channels.Add(_micChannel);

        if (channels.Count == 0)
            return;

        // Wait for FFmpeg to connect to all created pipes, then release the shared pacing clock together
        var connectTasks = channels.Select(c => c.StartAndWaitConnectionAsync(sharedStartGate, ct)).ToArray();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(connectTasks).ConfigureAwait(false);
            }
            catch
            {
                // Cancellation or early FFmpeg exit
            }
            finally
            {
                sharedStartGate.Set();
            }
        }, CancellationToken.None);
    }

    public void StopRecordingChannels()
    {
        _systemChannel?.Dispose();
        _systemChannel = null;
        _micChannel?.Dispose();
        _micChannel = null;
        _systemPeak = 0f;
        _micPeak = 0f;
    }

    public void StartPreviewMeters(bool includeSystem, string? systemDeviceId, bool includeMic, string? micDeviceId)
    {
        lock (_previewLock)
        {
            if (_systemChannel != null || _micChannel != null)
                return; // Recording channels already drive peak levels

            StopPreviewMetersUnsafe();
            if (!includeSystem && !includeMic)
                return;

            _isPreviewing = true;

            if (includeSystem)
            {
                try
                {
                    var sysDev = ResolveDevice(DataFlow.Render, systemDeviceId);
                    if (sysDev != null)
                    {
                        _previewSystemCapture = new WasapiLoopbackCapture(sysDev);
                        _previewSystemCapture.DataAvailable += (_, e) =>
                        {
                            if (!_isPreviewing) return;
                            float peak = ComputeBufferPeak(e.Buffer, e.BytesRecorded, _previewSystemCapture.WaveFormat);
                            _systemPeak = _systemMuted ? 0f : Math.Min(1f, peak * _systemVolume);
                        };
                        _previewSystemCapture.StartRecording();
                    }
                }
                catch
                {
                    _previewSystemCapture?.Dispose();
                    _previewSystemCapture = null;
                }
            }

            if (includeMic)
            {
                try
                {
                    var micDev = ResolveDevice(DataFlow.Capture, micDeviceId);
                    if (micDev != null)
                    {
                        _previewMicCapture = new WasapiCapture(micDev);
                        _previewMicCapture.DataAvailable += (_, e) =>
                        {
                            if (!_isPreviewing) return;
                            float peak = ComputeBufferPeak(e.Buffer, e.BytesRecorded, _previewMicCapture.WaveFormat);
                            _micPeak = _micMuted ? 0f : Math.Min(1f, peak * _micVolume);
                        };
                        _previewMicCapture.StartRecording();
                    }
                }
                catch
                {
                    _previewMicCapture?.Dispose();
                    _previewMicCapture = null;
                }
            }
        }
    }

    public void StopPreviewMeters()
    {
        lock (_previewLock)
        {
            StopPreviewMetersUnsafe();
        }
    }

    private void StopPreviewMetersUnsafe()
    {
        _isPreviewing = false;

        try { _previewSystemCapture?.StopRecording(); } catch { }
        _previewSystemCapture?.Dispose();
        _previewSystemCapture = null;

        try { _previewMicCapture?.StopRecording(); } catch { }
        _previewMicCapture?.Dispose();
        _previewMicCapture = null;

        if (_systemChannel == null) _systemPeak = 0f;
        if (_micChannel == null) _micPeak = 0f;
    }

    private static MMDevice? ResolveDevice(DataFlow flow, string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrEmpty(deviceId))
            {
                try
                {
                    var specific = enumerator.GetDevice(deviceId);
                    if (specific.State == DeviceState.Active)
                        return specific;
                    specific.Dispose();
                }
                catch
                {
                    // Fall back to default device
                }
            }

            if (enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
                return enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        }
        catch
        {
            // No active endpoint
        }
        return null;
    }

    private static float ComputeBufferPeak(byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        if (bytesRecorded <= 0) return 0f;
        float max = 0f;

        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            for (int i = 0; i + 4 <= bytesRecorded; i += 4)
            {
                float s = Math.Abs(BitConverter.ToSingle(buffer, i));
                if (s > max) max = s;
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            for (int i = 0; i + 2 <= bytesRecorded; i += 2)
            {
                float s = Math.Abs(BitConverter.ToInt16(buffer, i) / 32768f);
                if (s > max) max = s;
            }
        }
        return Math.Min(1f, max);
    }

    public void Dispose()
    {
        StopPreviewMeters();
        StopRecordingChannels();
    }

    private sealed class AudioPipeChannel : IDisposable
    {
        private readonly string _pipeName;
        private readonly IWaveIn _capture;
        private readonly MMDevice? _device;
        private readonly Action<float> _onPeak;
        private readonly NamedPipeServerStream _pipe;
        private readonly BufferedWaveProvider _buffer;
        private readonly ISampleProvider _samplePipeline;
        private readonly CancellationTokenSource _cts = new();
        private Task? _writerTask;
        private bool _disposed;

        public volatile float Volume = 1.0f;
        public volatile bool Muted;

        public AudioPipeChannel(string pipeName, IWaveIn capture, MMDevice? device, Action<float> onPeak)
        {
            _pipeName = pipeName;
            _capture = capture;
            _device = device;
            _onPeak = onPeak;

            _pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                65536);

            _buffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(400),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            _capture.DataAvailable += OnDataAvailable;
            _samplePipeline = BuildResampledStereoPipeline(_buffer);
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0 || _disposed) return;

            // Keep drift/latency bounded under ~150ms if producer runs slightly faster than wall clock
            int maxBuffered = _capture.WaveFormat.AverageBytesPerSecond / 6;
            if (_buffer.BufferedBytes > maxBuffered)
            {
                _buffer.ClearBuffer();
            }

            _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }

        private static ISampleProvider BuildResampledStereoPipeline(IWaveProvider source)
        {
            ISampleProvider provider = source.ToSampleProvider();

            if (provider.WaveFormat.Channels == 1)
            {
                provider = new MonoToStereoSampleProvider(provider);
            }
            else if (provider.WaveFormat.Channels > 2)
            {
                var mux = new MultiplexingSampleProvider([provider], 2);
                mux.ConnectInputToOutput(0, 0);
                mux.ConnectInputToOutput(1, 1);
                provider = mux;
            }

            if (provider.WaveFormat.SampleRate != TargetSampleRate)
            {
                provider = new WdlResamplingSampleProvider(provider, TargetSampleRate);
            }

            return provider;
        }

        public async Task StartAndWaitConnectionAsync(ManualResetEventSlim startGate, CancellationToken externalCt)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalCt);
            await _pipe.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);

            _writerTask = Task.Run(() => RunPacedWriter(startGate), CancellationToken.None);
        }

        private void RunPacedWriter(ManualResetEventSlim startGate)
        {
            const int chunkMs = 20;
            const int framesPerChunk = TargetSampleRate * chunkMs / 1000; // 960 frames
            const int samplesPerChunk = framesPerChunk * TargetChannels;  // 1920 floats
            const int bytesPerChunk = samplesPerChunk * sizeof(short);    // 3840 bytes

            var floatBuf = new float[samplesPerChunk];
            var pcmBuf = new byte[bytesPerChunk];

            try
            {
                startGate.Wait(_cts.Token);
                _buffer.ClearBuffer();
                _capture.StartRecording();

                var sw = Stopwatch.StartNew();
                long totalFramesWritten = 0;

                while (!_cts.IsCancellationRequested && _pipe.IsConnected)
                {
                    long targetFrames = (long)(sw.Elapsed.TotalSeconds * TargetSampleRate);
                    long behind = targetFrames - totalFramesWritten;

                    if (behind < framesPerChunk)
                    {
                        int waitMs = Math.Clamp((int)((framesPerChunk - behind) * 1000 / TargetSampleRate), 1, 10);
                        Thread.Sleep(waitMs);
                        continue;
                    }

                    // Prevent huge catch-up burst if OS stalled
                    int chunksToWrite = (int)Math.Min(4, behind / framesPerChunk);
                    for (int c = 0; c < chunksToWrite && !_cts.IsCancellationRequested; c++)
                    {
                        int read = _samplePipeline.Read(floatBuf, 0, samplesPerChunk);
                        if (read < samplesPerChunk)
                        {
                            Array.Clear(floatBuf, read, samplesPerChunk - read);
                        }

                        float gain = Muted ? 0f : Volume;
                        float peak = 0f;

                        for (int i = 0; i < samplesPerChunk; i++)
                        {
                            float sample = floatBuf[i] * gain;
                            if (sample > 1f) sample = 1f;
                            else if (sample < -1f) sample = -1f;

                            float abs = Math.Abs(sample);
                            if (abs > peak) peak = abs;

                            short s16 = (short)(sample * 32767f);
                            pcmBuf[i * 2] = (byte)(s16 & 0xFF);
                            pcmBuf[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
                        }

                        _onPeak(peak);
                        _pipe.Write(pcmBuf, 0, bytesPerChunk);
                        totalFramesWritten += framesPerChunk;
                    }
                }
            }
            catch (IOException)
            {
                // FFmpeg closed pipe on graceful exit
            }
            catch (OperationCanceledException)
            {
                // Normal stop
            }
            catch
            {
                // Ignore shutdown errors
            }
            finally
            {
                try { _capture.StopRecording(); } catch { }
                _onPeak(0f);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();

            try { _pipe.Dispose(); } catch { }
            try { _writerTask?.Wait(1500); } catch { }
            try { _capture.StopRecording(); } catch { }
            _capture.DataAvailable -= OnDataAvailable;
            _capture.Dispose();
            _device?.Dispose();
            _cts.Dispose();
        }
    }
}
