using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MechControl.App.Helpers;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using FlowDirection = System.Windows.FlowDirection;

namespace MechControl.App.Controls;

/// <summary>
/// 极简深色笔记本键盘实时 RGB 光效预览控件（含主键盘 + 方向键 + 数字小键盘轮廓与柔和环境光晕）。
/// </summary>
public sealed class KeyboardPreviewControl : FrameworkElement
{
    public static readonly DependencyProperty PreviewColorProperty = DependencyProperty.Register(
        nameof(PreviewColor), typeof(Color), typeof(KeyboardPreviewControl),
        new FrameworkPropertyMetadata(Color.FromRgb(0x38, 0xBD, 0xF8), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsBacklightOnProperty = DependencyProperty.Register(
        nameof(IsBacklightOn), typeof(bool), typeof(KeyboardPreviewControl),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EffectLabelProperty = DependencyProperty.Register(
        nameof(EffectLabel), typeof(string), typeof(KeyboardPreviewControl),
        new FrameworkPropertyMetadata("静态纯色", FrameworkPropertyMetadataOptions.AffectsRender));

    public Color PreviewColor { get => (Color)GetValue(PreviewColorProperty); set => SetValue(PreviewColorProperty, value); }
    public bool IsBacklightOn { get => (bool)GetValue(IsBacklightOnProperty); set => SetValue(IsBacklightOnProperty, value); }
    public string EffectLabel { get => (string)GetValue(EffectLabelProperty); set => SetValue(EffectLabelProperty, value); }

    public KeyboardPreviewControl()
    {
        MinHeight = 140;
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

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 220 || h < 90) return;

        var c = IsBacklightOn ? PreviewColor : Color.FromRgb(0, 0, 0);
        bool lit = IsBacklightOn && (c.R > 2 || c.G > 2 || c.B > 2);

        // 暗色硬件展示底板（保持 RGB 发光准确还原），外框随主题切换
        var borderBrush = System.Windows.Application.Current?.TryFindResource("BorderSubtleBrush") as System.Windows.Media.Brush
            ?? new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B));
        var bgRect = new Rect(0, 0, w, h);
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromRgb(0x0F, 0x12, 0x18)),
            new Pen(borderBrush, 1),
            bgRect, 8, 8);

        // 柔和径向背光光晕
        if (lit)
        {
            var ambientBrush = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.5, 0.5),
                Center = new Point(0.5, 0.5),
                RadiusX = 0.52,
                RadiusY = 0.72
            };
            ambientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(95, c.R, c.G, c.B), 0.0));
            ambientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(32, c.R, c.G, c.B), 0.55));
            ambientBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
            dc.DrawRoundedRectangle(ambientBrush, null, bgRect, 8, 8);
        }

        // 计算居中的笔记本键盘托盘矩形
        double kbMaxW = Math.Min(w - 48, 690);
        double kbH = Math.Min(h - 30, 128);
        double kbW = Math.Min(kbMaxW, kbH * 4.55);
        double kbX = (w - kbW) / 2.0;
        double kbY = (h - kbH) / 2.0 - 2;
        var chassisRect = new Rect(kbX, kbY, kbW, kbH);

        // 键盘凹槽边框
        var trayBorderColor = lit
            ? Color.FromArgb(145, c.R, c.G, c.B)
            : Color.FromRgb(0x29, 0x35, 0x48);
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromRgb(0x0B, 0x0F, 0x17)),
            new Pen(new SolidColorBrush(trayBorderColor), lit ? 1.2 : 1.0),
            chassisRect, 8, 8);

        // 内部键位排布（19 列单元：14.5 列主区 + 0.5 间隙 + 4 列数字小键盘）
        double padX = Math.Max(8, kbW * 0.02);
        double padY = Math.Max(7, kbH * 0.08);
        double innerW = kbW - padX * 2;
        double innerH = kbH - padY * 2;

        double gap = Math.Max(2.2, Math.Min(4.0, innerW * 0.0055));
        double totalCols = 19.0;
        double unitW = (innerW - gap * 18) / totalCols;

        double[] rowWeights = { 0.72, 1.0, 1.0, 1.0, 1.0, 1.04 };
        double weightSum = rowWeights.Sum();
        double availH = innerH - gap * (rowWeights.Length - 1);

        var keyCapBrush = new SolidColorBrush(Color.FromRgb(0x16, 0x1C, 0x26));
        var keyStrokeBrush = new SolidColorBrush(lit
            ? Color.FromArgb(190, c.R, c.G, c.B)
            : Color.FromRgb(0x25, 0x2F, 0x40));
        var keyPen = new Pen(keyStrokeBrush, lit ? 0.95 : 0.75);
        var keyGlowFill = lit
            ? new SolidColorBrush(Color.FromArgb(26, c.R, c.G, c.B))
            : null;
        var legendBarBrush = lit
            ? new SolidColorBrush(Color.FromArgb(185, c.R, c.G, c.B))
            : new SolidColorBrush(Color.FromRgb(0x3B, 0x46, 0x58));

        double[] mainRow0 = { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.5 };
        double[] mainRow1 = { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.5 };
        double[] mainRow2 = { 1.4, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.1 };
        double[] mainRow3 = { 1.65, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1.85 };
        double[] mainRow4 = { 2.0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2.5 };
        double[] mainRow5 = { 1.2, 1.1, 1.2, 5.2, 1.1, 1.1, 1.2, 1.2, 1.2 };
        double[][] mainRows = { mainRow0, mainRow1, mainRow2, mainRow3, mainRow4, mainRow5 };

        double numpadX = kbX + padX + 14.5 * unitW + 14.5 * gap + unitW * 0.5;
        double y = kbY + padY;

        for (int r = 0; r < mainRows.Length; r++)
        {
            double rowH = availH * (rowWeights[r] / weightSum);
            double x = kbX + padX;
            double[] widths = mainRows[r];
            double totalRowUnits = widths.Sum();
            double mainAreaW = 14.5 * unitW + 13.5 * gap;
            double scaleW = (mainAreaW - gap * (widths.Length - 1)) / totalRowUnits;

            for (int k = 0; k < widths.Length; k++)
            {
                double kw = widths[k] * scaleW;
                DrawKey(dc, new Rect(x, y, kw, rowH), keyCapBrush, keyGlowFill, keyPen, legendBarBrush, r == 5 && k == 3);
                x += kw + gap;
            }

            // 右侧简化 4 列数字小键盘
            double nx = numpadX;
            double npUnit = (kbX + kbW - padX - numpadX - gap * 3) / 4.0;
            for (int nk = 0; nk < 4; nk++)
            {
                if (r == 5 && nk == 0)
                {
                    DrawKey(dc, new Rect(nx, y, npUnit * 2 + gap, rowH), keyCapBrush, keyGlowFill, keyPen, legendBarBrush, false);
                    nx += (npUnit + gap) * 2;
                    nk++;
                    continue;
                }
                DrawKey(dc, new Rect(nx, y, npUnit, rowH), keyCapBrush, keyGlowFill, keyPen, legendBarBrush, false);
                nx += npUnit + gap;
            }

            y += rowH + gap;
        }

        // 左上角低调模式标签（底板始终为暗色，使用浅灰文字确保对比度）
        if (!string.IsNullOrWhiteSpace(EffectLabel))
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ft = new FormattedText(EffectLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"), 10.5,
                new SolidColorBrush(Color.FromRgb(0xA6, 0xA6, 0xA6)), dpi);
            dc.DrawText(ft, new Point(12, 8));
        }
    }

    private static void DrawKey(
        DrawingContext dc,
        Rect rect,
        System.Windows.Media.Brush capBrush,
        System.Windows.Media.Brush? glowFill,
        Pen pen,
        System.Windows.Media.Brush legendBrush,
        bool isSpacebar)
    {
        if (rect.Width < 3 || rect.Height < 3) return;
        dc.DrawRoundedRectangle(capBrush, pen, rect, 3, 3);
        if (glowFill != null)
        {
            dc.DrawRoundedRectangle(glowFill, null, rect, 3, 3);
        }

        // 键帽中央微光字符条（空格键为横向光条）
        double barW = isSpacebar ? rect.Width * 0.48 : Math.Max(3.5, Math.Min(9, rect.Width * 0.34));
        double barH = isSpacebar ? 2.0 : 2.2;
        double bx = rect.X + (rect.Width - barW) / 2.0;
        double by = rect.Y + (rect.Height - barH) / 2.0;
        dc.DrawRoundedRectangle(legendBrush, null, new Rect(bx, by, barW, barH), 1, 1);
    }
}
