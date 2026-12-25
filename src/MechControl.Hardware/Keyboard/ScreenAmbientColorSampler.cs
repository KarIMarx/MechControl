using System.Runtime.InteropServices;
using MechControl.Core.Services;

namespace MechControl.Hardware.Keyboard;

/// <summary>
/// 零依赖 Win32 GDI 屏幕环境光（Ambilight）主色调采样器（严格按需启停）。
/// 仅在选中「屏幕环境光」且开启键盘背光时以 ~15 FPS 采样 32×18 缩略图，按饱和度加权提取画面主色调。
/// </summary>
public sealed class ScreenAmbientColorSampler : IDisposable
{
    private const int SampleW = 32;
    private const int SampleH = 18;
    private const int StretchHalftone = 4;
    private const uint Srccopy = 0x00CC0020;
    private const uint DibRgbColors = 0;
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private volatile bool _active;
    private RgbLinear? _currentColor;

    public RgbLinear? CurrentColor
    {
        get { lock (_stateLock) return _currentColor; }
    }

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
            _currentColor = null;
        }
    }

    private void RunLoop(CancellationToken ct)
    {
        byte[] pixels = new byte[SampleW * SampleH * 4];
        RgbLinear? smoothed = null;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr dib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;
        IntPtr bitsPtr = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return;

            var bmi = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = SampleW,
                    biHeight = -SampleH,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            dib = CreateDIBSection(memDc, ref bmi, DibRgbColors, out bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero) return;

            oldObj = SelectObject(memDc, dib);
            SetStretchBltMode(memDc, StretchHalftone);

            while (!ct.IsCancellationRequested)
            {
                int srcW = GetSystemMetrics(SmCxScreen);
                int srcH = GetSystemMetrics(SmCyScreen);
                if (srcW > 0 && srcH > 0 &&
                    StretchBlt(memDc, 0, 0, SampleW, SampleH, screenDc, 0, 0, srcW, srcH, Srccopy))
                {
                    Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);
                    var dominant = ExtractDominantColor(pixels);
                    if (smoothed.HasValue)
                    {
                        smoothed = KeyboardEffectMath.LerpLinear(smoothed.Value, dominant, 0.28);
                    }
                    else
                    {
                        smoothed = dominant;
                    }
                    lock (_stateLock)
                    {
                        _currentColor = smoothed;
                    }
                }

                ct.WaitHandle.WaitOne(66); // ~15 FPS
            }
        }
        catch { }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static RgbLinear ExtractDominantColor(byte[] bgra)
    {
        double sumR = 0, sumG = 0, sumB = 0, sumW = 0;
        double avgR = 0, avgG = 0, avgB = 0;
        int count = bgra.Length / 4;

        for (int i = 0; i < bgra.Length; i += 4)
        {
            double b = bgra[i] / 255.0;
            double g = bgra[i + 1] / 255.0;
            double r = bgra[i + 2] / 255.0;
            avgR += r;
            avgG += g;
            avgB += b;

            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            if (max < 0.08) continue; // 忽略黑边与深黑阴影

            double sat = max > 0 ? (max - min) / max : 0.0;
            double weight = 0.08 + sat * sat * 2.6 * max;
            sumR += r * weight;
            sumG += g * weight;
            sumB += b * weight;
            sumW += weight;
        }

        double outR, outG, outB;
        if (sumW > 0.05)
        {
            outR = sumR / sumW;
            outG = sumG / sumW;
            outB = sumB / sumW;
        }
        else
        {
            outR = count > 0 ? avgR / count : 0.22;
            outG = count > 0 ? avgG / count : 0.74;
            outB = count > 0 ? avgB / count : 0.97;
        }

        // 适度归一化提亮，避免背光显得灰暗
        double peak = Math.Max(outR, Math.Max(outG, outB));
        if (peak > 0.05 && peak < 0.85)
        {
            double gain = Math.Min(1.9, 0.92 / peak);
            outR = Math.Clamp(outR * gain, 0.0, 1.0);
            outG = Math.Clamp(outG * gain, 0.0, 1.0);
            outB = Math.Clamp(outB * gain, 0.0, 1.0);
        }

        return new RgbLinear(outR, outG, outB);
    }

    public void Dispose()
    {
        SetActive(false);
    }
}
