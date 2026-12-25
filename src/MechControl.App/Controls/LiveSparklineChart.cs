using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MechControl.App.Helpers;
using MechControl.Core.Models;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using FlowDirection = System.Windows.FlowDirection;
using WpfApp = System.Windows.Application;

namespace MechControl.App.Controls;

/// <summary>
/// 轻量级 60 秒双通道实时监控折线图（Ant Design 风格，实时响应深/浅色主题与玻璃卡片透明度）。
/// </summary>
public sealed class LiveSparklineChart : FrameworkElement
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxValueProperty = DependencyProperty.Register(
        nameof(MaxValue), typeof(double), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeriesALabelProperty = DependencyProperty.Register(
        nameof(SeriesALabel), typeof(string), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata("A", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeriesBLabelProperty = DependencyProperty.Register(
        nameof(SeriesBLabel), typeof(string), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata("B", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeriesAColorProperty = DependencyProperty.Register(
        nameof(SeriesAColor), typeof(Color), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(Color.FromRgb(0x16, 0x77, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeriesBColorProperty = DependencyProperty.Register(
        nameof(SeriesBColor), typeof(Color), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(Color.FromRgb(0xFA, 0x54, 0x1C), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AutoScaleProperty = DependencyProperty.Register(
        nameof(AutoScale), typeof(bool), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FormatAsNetworkSpeedProperty = DependencyProperty.Register(
        nameof(FormatAsNetworkSpeed), typeof(bool), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UseDynamicRangeProperty = DependencyProperty.Register(
        nameof(UseDynamicRange), typeof(bool), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinRangeSpanProperty = DependencyProperty.Register(
        nameof(MinRangeSpan), typeof(double), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DecimalPlacesProperty = DependencyProperty.Register(
        nameof(DecimalPlaces), typeof(int), typeof(LiveSparklineChart),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly double[] NetworkScaleTiers =
    {
        64 * 1024, 128 * 1024, 256 * 1024, 512 * 1024,
        1 * 1024 * 1024, 2 * 1024 * 1024, 5 * 1024 * 1024, 10 * 1024 * 1024,
        20 * 1024 * 1024, 50 * 1024 * 1024, 100 * 1024 * 1024, 200 * 1024 * 1024,
        500 * 1024 * 1024, 1024.0 * 1024 * 1024
    };

    private readonly List<double> _valuesA = new(60);
    private readonly List<double> _valuesB = new(60);
    private const int Capacity = 60;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public double MaxValue { get => (double)GetValue(MaxValueProperty); set => SetValue(MaxValueProperty, value); }
    public string SeriesALabel { get => (string)GetValue(SeriesALabelProperty); set => SetValue(SeriesALabelProperty, value); }
    public string SeriesBLabel { get => (string)GetValue(SeriesBLabelProperty); set => SetValue(SeriesBLabelProperty, value); }
    public Color SeriesAColor { get => (Color)GetValue(SeriesAColorProperty); set => SetValue(SeriesAColorProperty, value); }
    public Color SeriesBColor { get => (Color)GetValue(SeriesBColorProperty); set => SetValue(SeriesBColorProperty, value); }
    public bool AutoScale { get => (bool)GetValue(AutoScaleProperty); set => SetValue(AutoScaleProperty, value); }
    public bool FormatAsNetworkSpeed { get => (bool)GetValue(FormatAsNetworkSpeedProperty); set => SetValue(FormatAsNetworkSpeedProperty, value); }
    public bool UseDynamicRange { get => (bool)GetValue(UseDynamicRangeProperty); set => SetValue(UseDynamicRangeProperty, value); }
    public double MinRangeSpan { get => (double)GetValue(MinRangeSpanProperty); set => SetValue(MinRangeSpanProperty, value); }
    public int DecimalPlaces { get => (int)GetValue(DecimalPlacesProperty); set => SetValue(DecimalPlacesProperty, value); }

    public LiveSparklineChart()
    {
        MinHeight = 155;
        Loaded += (_, _) =>
        {
            ThemeManager.ThemeChanged += OnThemeChanged;
            InvalidateVisual();
        };
        Unloaded += (_, _) =>
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
    }

    private void OnThemeChanged() => InvalidateVisual();

    public void Clear()
    {
        _valuesA.Clear();
        _valuesB.Clear();
        InvalidateVisual();
    }

    public void PushSample(double valA, double valB)
    {
        if (_valuesA.Count >= Capacity) _valuesA.RemoveAt(0);
        if (_valuesB.Count >= Capacity) _valuesB.RemoveAt(0);
        _valuesA.Add(valA);
        _valuesB.Add(valB);
        InvalidateVisual();
    }

    /// <summary>
    /// 使用集中保存的历史缓冲一次性同步折线图（切回仪表盘页时避免曲线空白或断层）。
    /// </summary>
    public void SetSeriesData(IReadOnlyList<double> seriesA, IReadOnlyList<double> seriesB)
    {
        _valuesA.Clear();
        _valuesB.Clear();

        int startA = Math.Max(0, seriesA.Count - Capacity);
        for (int i = startA; i < seriesA.Count; i++) _valuesA.Add(seriesA[i]);

        int startB = Math.Max(0, seriesB.Count - Capacity);
        for (int i = startB; i < seriesB.Count; i++) _valuesB.Add(seriesB[i]);

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 100 || h < 70) return;

        var surfaceBrush = GetThemeBrush("BgSurfaceBrush", Color.FromRgb(0x14, 0x14, 0x14));
        var borderBrush = GetThemeBrush("BorderSubtleBrush", Color.FromRgb(0x2B, 0x2B, 0x2B));
        var titleBrush = GetThemeBrush("TextPrimaryBrush", Color.FromRgb(0xF0, 0xF0, 0xF0));
        var gridBrush = GetThemeBrush("BorderGridLineBrush", Color.FromRgb(0x26, 0x26, 0x26));
        var tickBrush = GetThemeBrush("TextMutedBrush", Color.FromRgb(0x73, 0x73, 0x73));

        dc.DrawRoundedRectangle(surfaceBrush, new Pen(borderBrush, 1), new Rect(0, 0, w, h), 8, 8);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var uiType = new Typeface("Microsoft YaHei UI");
        var monoType = new Typeface("Cascadia Mono, Consolas");

        var titleText = new FormattedText(Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            uiType, 12.5, titleBrush, dpi);
        dc.DrawText(titleText, new Point(14, 11));

        var colorA = ThemeManager.AdaptChartSeriesColor(SeriesAColor);
        var colorB = ThemeManager.AdaptChartSeriesColor(SeriesBColor);

        // 右上角双色圆点图例
        double lastA = _valuesA.Count > 0 ? _valuesA[^1] : 0;
        double lastB = _valuesB.Count > 0 ? _valuesB[^1] : 0;
        string numFmt = $"F{Math.Clamp(DecimalPlaces, 0, 2)}";
        string textA = FormatAsNetworkSpeed
            ? $"{SeriesALabel} {NetworkFormatHelper.FormatSpeed(lastA)}"
            : $"{SeriesALabel} {lastA.ToString(numFmt)}{Unit}";
        string textB = FormatAsNetworkSpeed
            ? $"{SeriesBLabel} {NetworkFormatHelper.FormatSpeed(lastB)}"
            : $"{SeriesBLabel} {lastB.ToString(numFmt)}{Unit}";
        var ftB = new FormattedText(textB, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            monoType, 11, new SolidColorBrush(colorB), dpi);
        var ftA = new FormattedText(textA, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            monoType, 11, new SolidColorBrush(colorA), dpi);

        double rightEdge = w - 14;
        double bTextX = rightEdge - ftB.Width;
        dc.DrawText(ftB, new Point(bTextX, 12));
        dc.DrawEllipse(new SolidColorBrush(colorB), null, new Point(bTextX - 7, 12 + ftB.Height / 2), 3.2, 3.2);

        double aTextX = bTextX - 24 - ftA.Width;
        dc.DrawText(ftA, new Point(aTextX, 12));
        dc.DrawEllipse(new SolidColorBrush(colorA), null, new Point(aTextX - 7, 12 + ftA.Height / 2), 3.2, 3.2);

        // 绘图区域与左侧极简 Y 轴刻度（minY / 中值 / maxY）
        double plotLeft = FormatAsNetworkSpeed ? 66 : 40;
        var plot = new Rect(plotLeft, 38, Math.Max(40, w - plotLeft - 14), Math.Max(40, h - 52));
        var gridPen = new Pen(gridBrush, 1.0);
        var (minY, maxY) = ResolveEffectiveRange();

        for (int i = 0; i <= 2; i++)
        {
            double frac = i / 2.0;
            double gy = plot.Top + plot.Height * frac;
            dc.DrawLine(gridPen, new Point(plot.Left, gy), new Point(plot.Right, gy));

            double tickVal = maxY - (maxY - minY) * frac;
            string tickLabel = FormatAsNetworkSpeed
                ? (i == 2 ? "0" : NetworkFormatHelper.FormatSpeedCompact(tickVal))
                : $"{tickVal:F0}";
            var tickFt = new FormattedText(tickLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                monoType, 9.5, tickBrush, dpi);
            dc.DrawText(tickFt, new Point(plot.Left - tickFt.Width - 7, gy - tickFt.Height / 2));
        }

        DrawSeries(dc, plot, _valuesA, minY, maxY, colorA);
        DrawSeries(dc, plot, _valuesB, minY, maxY, colorB);
    }

    private (double MinY, double MaxY) ResolveEffectiveRange()
    {
        if (UseDynamicRange)
        {
            double minVal = double.MaxValue;
            double maxVal = double.MinValue;
            for (int i = 0; i < _valuesA.Count; i++)
            {
                double v = _valuesA[i];
                if (v > 0)
                {
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }
            for (int i = 0; i < _valuesB.Count; i++)
            {
                double v = _valuesB[i];
                if (v > 0)
                {
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
            }

            if (minVal <= maxVal)
            {
                double ceilingMax = Math.Max(40, MaxValue);
                double floorMin = 20.0;
                double minY = Math.Max(floorMin, Math.Floor((minVal - 4.0) / 5.0) * 5.0);
                double maxY = Math.Min(ceilingMax, Math.Ceiling((maxVal + 4.0) / 5.0) * 5.0);
                double minSpan = Math.Max(5.0, MinRangeSpan);

                if (maxY - minY < minSpan)
                {
                    double mid = (minY + maxY) * 0.5;
                    minY = mid - minSpan * 0.5;
                    maxY = mid + minSpan * 0.5;
                    if (minY < floorMin)
                    {
                        minY = floorMin;
                        maxY = Math.Min(ceilingMax, minY + minSpan);
                    }
                    else if (maxY > ceilingMax)
                    {
                        maxY = ceilingMax;
                        minY = Math.Max(floorMin, maxY - minSpan);
                    }
                }
                return (minY, Math.Max(minY + 1, maxY));
            }
            return (0, Math.Max(1, MaxValue));
        }

        if (!AutoScale)
        {
            return (0, Math.Max(1, MaxValue));
        }

        double peak = 0;
        for (int i = 0; i < _valuesA.Count; i++)
            if (_valuesA[i] > peak) peak = _valuesA[i];
        for (int i = 0; i < _valuesB.Count; i++)
            if (_valuesB[i] > peak) peak = _valuesB[i];

        if (FormatAsNetworkSpeed)
        {
            double target = peak * 1.15;
            foreach (var tier in NetworkScaleTiers)
            {
                if (tier >= target) return (0, tier);
            }
            return (0, Math.Max(target, NetworkScaleTiers[^1]));
        }

        return (0, Math.Max(10, peak * 1.2));
    }

    private static void DrawSeries(DrawingContext dc, Rect plot, List<double> values, double minY, double maxY, Color color)
    {
        if (values.Count < 2) return;

        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();
        double step = plot.Width / (Capacity - 1);
        int startIdx = Capacity - values.Count;
        double span = Math.Max(1e-6, maxY - minY);

        using (var lc = lineGeo.Open())
        using (var fc = fillGeo.Open())
        {
            for (int i = 0; i < values.Count; i++)
            {
                double x = plot.Left + (startIdx + i) * step;
                double norm = Math.Clamp((values[i] - minY) / span, 0, 1);
                double y = plot.Bottom - norm * plot.Height;
                var pt = new Point(x, y);
                if (i == 0)
                {
                    lc.BeginFigure(pt, false, false);
                    fc.BeginFigure(new Point(x, plot.Bottom), true, true);
                    fc.LineTo(pt, true, false);
                }
                else
                {
                    lc.LineTo(pt, true, false);
                    fc.LineTo(pt, true, false);
                }
            }
            double lastX = plot.Left + (startIdx + values.Count - 1) * step;
            fc.LineTo(new Point(lastX, plot.Bottom), true, false);
        }

        byte topAlpha = ThemeManager.IsDarkEffective ? (byte)58 : (byte)42;
        var fill = new LinearGradientBrush(
            Color.FromArgb(topAlpha, color.R, color.G, color.B),
            Color.FromArgb(4, color.R, color.G, color.B), 90);
        dc.DrawGeometry(fill, null, fillGeo);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), 1.9), lineGeo);
    }

    private static System.Windows.Media.Brush GetThemeBrush(string key, Color fallback)
    {
        if (WpfApp.Current?.TryFindResource(key) is System.Windows.Media.Brush b) return b;
        var sb = new SolidColorBrush(fallback);
        sb.Freeze();
        return sb;
    }
}
