using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MechControl.App.Helpers;
using MechControl.Core.Models;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Brushes = System.Windows.Media.Brushes;
using Pen = System.Windows.Media.Pen;
using FlowDirection = System.Windows.FlowDirection;
using Cursors = System.Windows.Input.Cursors;
using WpfApp = System.Windows.Application;

namespace MechControl.App.Controls;

/// <summary>
/// 高性能自绘 16 点风扇曲线拖拽编辑器（支持鼠标拖拽、单调性维护、90°C 安全警戒区与深/浅色主题实时适配）。
/// </summary>
public sealed class FanCurveCanvas : FrameworkElement
{
    private const double MinTemp = 30.0;
    private const double MaxTemp = 100.0;
    private const double PadLeft = 46.0;
    private const double PadRight = 18.0;
    private const double PadTop = 26.0;
    private const double PadBottom = 30.0;

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IList<FanCurvePoint>), typeof(FanCurveCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentTempProperty = DependencyProperty.Register(
        nameof(CurrentTemp), typeof(double), typeof(FanCurveCanvas),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentColorProperty = DependencyProperty.Register(
        nameof(AccentColor), typeof(Color), typeof(FanCurveCanvas),
        new FrameworkPropertyMetadata(Color.FromRgb(0x16, 0x77, 0xFF), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowSafetyZoneProperty = DependencyProperty.Register(
        nameof(ShowSafetyZone), typeof(bool), typeof(FanCurveCanvas),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public IList<FanCurvePoint>? Points
    {
        get => (IList<FanCurvePoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public double CurrentTemp
    {
        get => (double)GetValue(CurrentTempProperty);
        set => SetValue(CurrentTempProperty, value);
    }

    public Color AccentColor
    {
        get => (Color)GetValue(AccentColorProperty);
        set => SetValue(AccentColorProperty, value);
    }

    public bool ShowSafetyZone
    {
        get => (bool)GetValue(ShowSafetyZoneProperty);
        set => SetValue(ShowSafetyZoneProperty, value);
    }

    public event Action? CurveChanged;

    private int _dragIndex = -1;
    private int _hoverIndex = -1;

    public FanCurveCanvas()
    {
        MinHeight = 250;
        Cursor = Cursors.Arrow;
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

    private Rect PlotRect => new(
        PadLeft,
        PadTop,
        Math.Max(60, ActualWidth - PadLeft - PadRight),
        Math.Max(60, ActualHeight - PadTop - PadBottom));

    private Point ToScreen(double temp, double duty)
    {
        var r = PlotRect;
        double tx = Math.Clamp((temp - MinTemp) / (MaxTemp - MinTemp), 0, 1);
        double ty = Math.Clamp(duty / 100.0, 0, 1);
        return new Point(r.Left + tx * r.Width, r.Bottom - ty * r.Height);
    }

    private (int Temp, int Duty) FromScreen(Point p)
    {
        var r = PlotRect;
        double tx = Math.Clamp((p.X - r.Left) / r.Width, 0, 1);
        double ty = Math.Clamp((r.Bottom - p.Y) / r.Height, 0, 1);
        return ((int)Math.Round(MinTemp + tx * (MaxTemp - MinTemp)), (int)Math.Round(ty * 100));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var r = PlotRect;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        bool isDark = ThemeManager.IsDarkEffective;

        var bgBrush = GetThemeBrush("BgSubtleBrush", isDark ? Color.FromRgb(0x1F, 0x1F, 0x1F) : Color.FromRgb(0xFA, 0xFA, 0xFA));
        var borderBrush = GetThemeBrush("BorderSubtleBrush", isDark ? Color.FromRgb(0x2B, 0x2B, 0x2B) : Color.FromRgb(0xE8, 0xE8, 0xE8));
        var gridBrush = GetThemeBrush("BorderGridLineBrush", isDark ? Color.FromRgb(0x26, 0x26, 0x26) : Color.FromRgb(0xF0, 0xF0, 0xF0));
        var labelBrush = GetThemeBrush("TextMutedBrush", isDark ? Color.FromRgb(0x73, 0x73, 0x73) : Color.FromRgb(0x8C, 0x8C, 0x8C));
        var nodeFill = GetThemeBrush("BgCardBrush", isDark ? Color.FromRgb(0x1A, 0x1A, 0x1A) : Color.FromRgb(0xFF, 0xFF, 0xFF));
        var tooltipBg = GetThemeBrush("TooltipBgBrush", Color.FromRgb(0x1F, 0x1F, 0x1F));
        var tooltipFg = GetThemeBrush("TooltipFgBrush", Color.FromRgb(0xFF, 0xFF, 0xFF));
        var accent = ThemeManager.AdaptChartSeriesColor(AccentColor);

        // 背景与外框（Ant 6px 圆角容器）
        dc.DrawRoundedRectangle(bgBrush, new Pen(borderBrush, 1), new Rect(0, 0, ActualWidth, ActualHeight), 6, 6);

        var typeface = new Typeface("Cascadia Mono, Consolas");
        var uiType = new Typeface("Microsoft YaHei UI");

        // 安全警戒区（90°C 以上高温兜底保护区）
        if (ShowSafetyZone)
        {
            var s0 = ToScreen(90, 100);
            var s1 = ToScreen(100, 0);
            var warnBase = isDark ? Color.FromRgb(0xFF, 0x78, 0x75) : Color.FromRgb(0xCF, 0x13, 0x22);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(isDark ? (byte)28 : (byte)20, warnBase.R, warnBase.G, warnBase.B)), null,
                new Rect(new Point(s0.X, s0.Y), new Point(s1.X, s1.Y)));
            var sLine = ToScreen(90, 80);
            var sLineEnd = ToScreen(100, 80);
            var warnPen = new Pen(new SolidColorBrush(Color.FromArgb(145, warnBase.R, warnBase.G, warnBase.B)), 1.0)
            {
                DashStyle = DashStyles.Dot
            };
            dc.DrawLine(warnPen, sLine, sLineEnd);
            var warnFt = new FormattedText("≥90°C 安全兜底", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                uiType, 9.5, new SolidColorBrush(warnBase), dpi);
            dc.DrawText(warnFt, new Point(s0.X + 4, r.Bottom - warnFt.Height - 5));
        }

        var gridPen = new Pen(gridBrush, 1.0);

        // 横网格（Duty 0..100）
        for (int duty = 0; duty <= 100; duty += 20)
        {
            double y = ToScreen(MinTemp, duty).Y;
            dc.DrawLine(gridPen, new Point(r.Left, y), new Point(r.Right, y));
            var ft = new FormattedText($"{duty}%", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, 10, labelBrush, dpi);
            dc.DrawText(ft, new Point(r.Left - ft.Width - 10, y - ft.Height / 2));
        }

        // 纵网格（Temp 30..100）
        for (int t = 30; t <= 100; t += 10)
        {
            double x = ToScreen(t, 0).X;
            dc.DrawLine(gridPen, new Point(x, r.Top), new Point(x, r.Bottom));
            var ft = new FormattedText($"{t}°", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, 10, labelBrush, dpi);
            dc.DrawText(ft, new Point(x - ft.Width / 2, r.Bottom + 7));
        }

        var pts = Points;
        if (pts == null || pts.Count == 0) return;

        var active = new List<(int Index, FanCurvePoint Pt)>();
        for (int i = 0; i < pts.Count; i++)
        {
            if (pts[i].UpTemp < 255) active.Add((i, pts[i]));
        }
        if (active.Count == 0) return;

        // 绘制折线与半透明填充
        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();
        using (var lc = lineGeo.Open())
        using (var fc = fillGeo.Open())
        {
            var firstPt = ToScreen(Math.Max(MinTemp, active[0].Pt.UpTemp), active[0].Pt.Duty);
            lc.BeginFigure(firstPt, false, false);
            fc.BeginFigure(new Point(firstPt.X, r.Bottom), true, true);
            fc.LineTo(firstPt, true, false);

            for (int i = 1; i < active.Count; i++)
            {
                var sp = ToScreen(Math.Max(MinTemp, active[i].Pt.UpTemp), active[i].Pt.Duty);
                lc.LineTo(sp, true, false);
                fc.LineTo(sp, true, false);
            }

            var lastPt = active[^1].Pt;
            var endSp = ToScreen(MaxTemp, lastPt.Duty);
            lc.LineTo(endSp, true, false);
            fc.LineTo(endSp, true, false);
            fc.LineTo(new Point(endSp.X, r.Bottom), true, false);
        }

        var grad = new LinearGradientBrush(
            Color.FromArgb(isDark ? (byte)75 : (byte)48, accent.R, accent.G, accent.B),
            Color.FromArgb(6, accent.R, accent.G, accent.B),
            90);
        dc.DrawGeometry(grad, null, fillGeo);
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(accent), 2.3), lineGeo);

        // 实时温度指示线 + 顶部温度胶囊
        if (CurrentTemp >= MinTemp && CurrentTemp <= MaxTemp)
        {
            double cx = ToScreen(CurrentTemp, 0).X;
            var curColor = isDark ? Color.FromRgb(0xFA, 0x8C, 0x16) : Color.FromRgb(0xD4, 0x6B, 0x08);
            var curPen = new Pen(new SolidColorBrush(curColor), 1.4)
            {
                DashStyle = DashStyles.Dash
            };
            dc.DrawLine(curPen, new Point(cx, r.Top), new Point(cx, r.Bottom));

            var curFt = new FormattedText($"{CurrentTemp:F0}°C", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                typeface, 9.5, Brushes.White, dpi);
            double pillW = curFt.Width + 10;
            double pillH = curFt.Height + 3;
            double px = Math.Clamp(cx - pillW / 2, r.Left, r.Right - pillW);
            dc.DrawRoundedRectangle(new SolidColorBrush(curColor), null,
                new Rect(px, r.Top - pillH - 3, pillW, pillH), 4, 4);
            dc.DrawText(curFt, new Point(px + 5, r.Top - pillH - 1.5));
        }

        // 节点控制点
        var nodeStroke = new Pen(new SolidColorBrush(accent), 2.2);
        var activeStroke = new Pen(Brushes.White, 2.4);

        foreach (var (idx, pt) in active)
        {
            double drawTemp = Math.Max(MinTemp, pt.UpTemp);
            var sp = ToScreen(drawTemp, pt.Duty);
            bool highlighted = idx == _dragIndex || idx == _hoverIndex;
            double radius = highlighted ? 7.5 : 5.5;
            dc.DrawEllipse(highlighted ? new SolidColorBrush(accent) : nodeFill,
                highlighted ? activeStroke : nodeStroke, sp, radius, radius);

            if (highlighted)
            {
                string tip = $"#{idx} · {pt.UpTemp}°C → {pt.Duty}%";
                var ft = new FormattedText(tip, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    typeface, 11, tooltipFg, dpi);
                double tx = Math.Clamp(sp.X - ft.Width / 2, r.Left, r.Right - ft.Width);
                double ty = sp.Y > r.Top + 30 ? sp.Y - 26 : sp.Y + 12;
                dc.DrawRoundedRectangle(tooltipBg, new Pen(new SolidColorBrush(accent), 1),
                    new Rect(tx - 6, ty - 3, ft.Width + 12, ft.Height + 6), 4, 4);
                dc.DrawText(ft, new Point(tx, ty));
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        int idx = HitTestNode(e.GetPosition(this));
        if (idx >= 0)
        {
            _dragIndex = idx;
            CaptureMouse();
            InvalidateVisual();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);

        if (_dragIndex >= 0 && Points != null && _dragIndex < Points.Count)
        {
            var (temp, duty) = FromScreen(pos);
            var target = Points[_dragIndex];

            if (_dragIndex > 0)
            {
                int prevT = Points[_dragIndex - 1].UpTemp;
                temp = Math.Max(temp, Math.Max(prevT + 1, 30));
            }
            if (_dragIndex + 1 < Points.Count && Points[_dragIndex + 1].UpTemp < 255)
            {
                temp = Math.Min(temp, Points[_dragIndex + 1].UpTemp - 1);
            }

            if (_dragIndex > 0)
            {
                duty = Math.Max(duty, Points[_dragIndex - 1].Duty);
            }
            if (_dragIndex + 1 < Points.Count && Points[_dragIndex + 1].UpTemp < 255)
            {
                duty = Math.Min(duty, Points[_dragIndex + 1].Duty);
            }

            target.UpTemp = _dragIndex == 0 ? 0 : Math.Clamp(temp, 30, 99);
            target.Duty = Math.Clamp(duty, 0, 100);
            if (target.DownTemp < 255)
            {
                target.DownTemp = Math.Clamp(target.UpTemp + 2, target.UpTemp, 105);
            }

            CurveChanged?.Invoke();
            InvalidateVisual();
            return;
        }

        int hit = HitTestNode(pos);
        if (hit != _hoverIndex)
        {
            _hoverIndex = hit;
            Cursor = hit >= 0 ? Cursors.SizeAll : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragIndex >= 0)
        {
            _dragIndex = -1;
            ReleaseMouseCapture();
            InvalidateVisual();
        }
    }

    private int HitTestNode(Point pos)
    {
        if (Points == null) return -1;
        int best = -1;
        double bestDist = 14.0;
        for (int i = 0; i < Points.Count; i++)
        {
            if (Points[i].UpTemp >= 255) continue;
            var sp = ToScreen(Math.Max(MinTemp, Points[i].UpTemp), Points[i].Duty);
            double d = (sp - pos).Length;
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    private static System.Windows.Media.Brush GetThemeBrush(string key, Color fallback)
    {
        if (WpfApp.Current?.TryFindResource(key) is System.Windows.Media.Brush b) return b;
        var sb = new SolidColorBrush(fallback);
        sb.Freeze();
        return sb;
    }
}
