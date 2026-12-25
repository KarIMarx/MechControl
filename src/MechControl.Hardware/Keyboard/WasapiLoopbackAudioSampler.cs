using System.Runtime.InteropServices;

namespace MechControl.Hardware.Keyboard;

/// <summary>
/// 零依赖 Windows CoreAudio WASAPI 系统音频回环采样器（严格按需启停）。
/// 仅在选中「音频律动」且开启键盘背光时运行后台采样线程，输出归一化能量 Level 与节拍冲击 BeatPunch。
/// </summary>
public sealed class WasapiLoopbackAudioSampler : IDisposable
{
    private const int CLSCTX_ALL = 23;
    private const int ERender = 0;
    private const int ERoleMultimedia = 1;
    private const int AudclntShareModeShared = 0;
    private const uint AudclntStreamFlagsLoopback = 0x00020000;
    private const uint AudclntBufferFlagsSilent = 0x2;
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        int RegisterEndpointNotificationCallback(IntPtr client);
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        int OpenPropertyStore(int access, out IntPtr props);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        int GetBufferSize(out uint numBufferFrames);
        int GetStreamLatency(out long hnsLatency);
        int GetCurrentPadding(out uint numPaddingFrames);
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr closestMatch);
        int GetMixFormat(out IntPtr ppDeviceFormat);
        int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr eventHandle);
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr ppData, out uint numFramesToRead, out uint dwFlags, out ulong devicePosition, out ulong qpcPosition);
        int ReleaseBuffer(uint numFramesRead);
        int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private volatile bool _active;

    private double _level;
    private double _beatPunch;

    public double Level => Volatile.Read(ref _level);
    public double BeatPunch => Volatile.Read(ref _beatPunch);

    public void SetActive(bool active)
    {
        lock (_stateLock)
        {
            if (_active == active) return;
            _active = active;

            if (active)
            {
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _worker = Task.Factory.StartNew(
                    () => RunLoop(token),
                    token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            else
            {
                StopUnlocked();
            }
        }
    }

    private void StopUnlocked()
    {
        try
        {
            _cts?.Cancel();
            _worker?.Wait(400);
        }
        catch { }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _worker = null;
            Volatile.Write(ref _level, 0.0);
            Volatile.Write(ref _beatPunch, 0.0);
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        double agcPeak = 0.08;
        double smoothLevel = 0.0;
        double prevEnergy = 0.0;
        double punch = 0.0;

        while (!ct.IsCancellationRequested)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            IntPtr pFormat = IntPtr.Zero;

            try
            {
                var enumType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumType == null)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }

                enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumType);
                if (enumerator == null || enumerator.GetDefaultAudioEndpoint(ERender, ERoleMultimedia, out device) != 0 || device == null)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }

                string boundDeviceId = string.Empty;
                try { device.GetId(out boundDeviceId); } catch { }

                Guid iidClient = IID_IAudioClient;
                if (device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out object clientObj) != 0)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }
                client = (IAudioClient)clientObj;

                if (client.GetMixFormat(out pFormat) != 0 || pFormat == IntPtr.Zero)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }

                var fmt = Marshal.PtrToStructure<WaveFormatEx>(pFormat);
                bool isFloat = fmt.wFormatTag == WaveFormatIeeeFloat && fmt.wBitsPerSample == 32;
                if (!isFloat && fmt.wFormatTag == WaveFormatExtensible && fmt.cbSize >= 22 && fmt.wBitsPerSample == 32)
                {
                    byte[] subBytes = new byte[16];
                    Marshal.Copy(pFormat + 24, subBytes, 0, 16);
                    isFloat = new Guid(subBytes) == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }
                bool isPcm16 = (fmt.wFormatTag == WaveFormatPcm || fmt.wFormatTag == WaveFormatExtensible) && fmt.wBitsPerSample == 16;

                // 100ms 共享模式回环缓冲
                long hnsDuration = 1_000_000;
                if (client.Initialize(AudclntShareModeShared, AudclntStreamFlagsLoopback, hnsDuration, 0, pFormat, IntPtr.Zero) != 0)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }

                Guid iidCapture = IID_IAudioCaptureClient;
                if (client.GetService(ref iidCapture, out object capObj) != 0)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }
                capture = (IAudioCaptureClient)capObj;

                if (client.Start() != 0)
                {
                    ct.WaitHandle.WaitOne(1500);
                    continue;
                }

                int channels = Math.Max(1, (int)fmt.nChannels);
                int blockAlign = Math.Max(1, (int)fmt.nBlockAlign);
                var lastDeviceCheckUtc = DateTime.UtcNow;

                while (!ct.IsCancellationRequested)
                {
                    // 每 2 秒检查默认音频输出设备是否发生变化（开机驱动就绪、插拔耳机或蓝牙连接）
                    if (DateTime.UtcNow - lastDeviceCheckUtc >= TimeSpan.FromSeconds(2))
                    {
                        lastDeviceCheckUtc = DateTime.UtcNow;
                        if (IsDefaultEndpointChanged(enumerator, boundDeviceId))
                        {
                            break;
                        }
                    }

                    int hrNext = capture.GetNextPacketSize(out uint packetFrames);
                    if (hrNext != 0) break; // 音频设备切换或拔出，跳出重连

                    if (packetFrames == 0)
                    {
                        smoothLevel *= 0.88;
                        punch *= 0.84;
                        agcPeak = Math.Max(0.05, agcPeak * 0.996);
                        Volatile.Write(ref _level, smoothLevel);
                        Volatile.Write(ref _beatPunch, punch);
                        ct.WaitHandle.WaitOne(14);
                        continue;
                    }

                    double sumSq = 0.0;
                    long totalSamples = 0;

                    while (packetFrames > 0 && !ct.IsCancellationRequested)
                    {
                        if (capture.GetBuffer(out IntPtr dataPtr, out uint framesRead, out uint flags, out _, out _) != 0)
                        {
                            packetFrames = 0;
                            break;
                        }

                        if ((flags & AudclntBufferFlagsSilent) == 0 && dataPtr != IntPtr.Zero && framesRead > 0)
                        {
                            int byteCount = (int)Math.Min(framesRead * blockAlign, 65536);
                            byte[] raw = new byte[byteCount];
                            Marshal.Copy(dataPtr, raw, 0, byteCount);

                            if (isFloat)
                            {
                                int samples = byteCount / 4;
                                for (int i = 0; i < samples; i += Math.Max(1, channels > 2 ? 2 : 1))
                                {
                                    float s = BitConverter.ToSingle(raw, i * 4);
                                    if (!float.IsNaN(s) && !float.IsInfinity(s))
                                    {
                                        sumSq += s * s;
                                        totalSamples++;
                                    }
                                }
                            }
                            else if (isPcm16)
                            {
                                int samples = byteCount / 2;
                                for (int i = 0; i < samples; i += Math.Max(1, channels > 2 ? 2 : 1))
                                {
                                    double s = BitConverter.ToInt16(raw, i * 2) / 32768.0;
                                    sumSq += s * s;
                                    totalSamples++;
                                }
                            }
                        }

                        capture.ReleaseBuffer(framesRead);
                        if (capture.GetNextPacketSize(out packetFrames) != 0)
                        {
                            break;
                        }
                    }

                    double rms = totalSamples > 0 ? Math.Sqrt(sumSq / totalSamples) : 0.0;
                    if (rms > agcPeak) agcPeak = rms;
                    else agcPeak = Math.Max(0.05, agcPeak * 0.992);

                    double norm = Math.Clamp(rms / agcPeak, 0.0, 1.0);
                    double shaped = Math.Pow(norm, 0.85);
                    smoothLevel = shaped > smoothLevel
                        ? smoothLevel * 0.35 + shaped * 0.65
                        : smoothLevel * 0.78 + shaped * 0.22;

                    double delta = shaped - prevEnergy;
                    prevEnergy = prevEnergy * 0.65 + shaped * 0.35;
                    if (delta > 0.14 && shaped > 0.22)
                    {
                        punch = Math.Clamp(Math.Max(punch, delta * 2.8 + shaped * 0.35), 0.0, 1.0);
                    }
                    else
                    {
                        punch *= 0.82;
                    }

                    Volatile.Write(ref _level, smoothLevel);
                    Volatile.Write(ref _beatPunch, punch);
                    ct.WaitHandle.WaitOne(14);
                }

                try { client.Stop(); } catch { }
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    ct.WaitHandle.WaitOne(1500);
                }
            }
            finally
            {
                if (pFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pFormat);
                if (capture != null) Marshal.FinalReleaseComObject(capture);
                if (client != null) Marshal.FinalReleaseComObject(client);
                if (device != null) Marshal.FinalReleaseComObject(device);
                if (enumerator != null) Marshal.FinalReleaseComObject(enumerator);
            }
        }
    }

    private static bool IsDefaultEndpointChanged(IMMDeviceEnumerator enumerator, string boundId)
    {
        if (string.IsNullOrEmpty(boundId)) return false;
        IMMDevice? current = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(ERender, ERoleMultimedia, out current) != 0 || current == null)
            {
                return false;
            }
            if (current.GetId(out string curId) != 0) return false;
            return !string.Equals(boundId, curId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (current != null) Marshal.FinalReleaseComObject(current);
        }
    }

    public void Dispose()
    {
        SetActive(false);
    }
}
