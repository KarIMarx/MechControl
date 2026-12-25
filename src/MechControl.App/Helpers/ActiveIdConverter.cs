using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace MechControl.App.Helpers;

/// <summary>
/// 对比两个值（支持 string / int / enum）是否相等，返回随主题实时更新的 Ant Design 动态画刷。
/// </summary>
public sealed class ActiveIdToBrushConverter : IMultiValueConverter
{
    public string Target { get; set; } = "Background";

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        bool isMatch = false;
        if (values.Length >= 2 && values[0] != null && values[1] != null)
        {
            if (values[0] is string sa && values[1] is string sb)
            {
                isMatch = string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                isMatch = Equals(values[0], values[1]) ||
                          string.Equals(values[0].ToString(), values[1].ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }

        if (string.Equals(Target, "Border", StringComparison.OrdinalIgnoreCase))
            return isMatch ? ThemeManager.DynamicBrushes.ActiveBorder : ThemeManager.DynamicBrushes.InactiveBorder;
        if (string.Equals(Target, "Foreground", StringComparison.OrdinalIgnoreCase))
            return isMatch ? ThemeManager.DynamicBrushes.ActiveFg : ThemeManager.DynamicBrushes.InactiveFg;
        return isMatch ? ThemeManager.DynamicBrushes.ActiveBg : ThemeManager.DynamicBrushes.InactiveBg;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 布尔值转语义颜色画刷（支持 ThemeManager 动态语义 Key 如 "TagSuccessBg|TagWarningBg"，也兼容 "#RRGGBB|#RRGGBB"）。
/// </summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        string spec = parameter as string ?? "AccentGreen|AccentOrange";
        var parts = spec.Split('|');
        string token = flag ? parts[0].Trim() : (parts.Length > 1 ? parts[1].Trim() : "TextSecondary");

        var dynamicBrush = ThemeManager.TryGetDynamicBrush(token);
        if (dynamicBrush != null) return dynamicBrush;

        try
        {
            var color = (Color)System.Windows.Media.ColorConverter.ConvertFromString(token);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            return ThemeManager.DynamicBrushes.TextSecondary;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 对比两个值是否相等，返回 Visibility.Visible 或 Collapsed（用于「当前生效」迷你徽标）。
/// </summary>
public sealed class EqualToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        bool match = values.Length >= 2 &&
                     values[0] != null &&
                     values[1] != null &&
                     string.Equals(values[0].ToString(), values[1].ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
