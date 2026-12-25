using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MechControl.App.Helpers;

/// <summary>
/// 控制 Windows 11 原生 DWM 深/浅色标题栏、圆角与 Mica 质感（支持运行期实时热切换）。
/// </summary>
public static class WindowChromeHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public static void ApplyDarkFluentFrame(Window window, bool requestMica = false)
    {
        ApplyWindowTheme(window, ThemeManager.IsDarkEffective, requestMica);
    }

    /// <summary>
    /// 对窗口应用深色或浅色 DWM 标题栏与圆角。若句柄尚未创建则自动挂钩 SourceInitialized。
    /// </summary>
    public static void ApplyWindowTheme(Window window, bool isDark, bool requestMica = false)
    {
        var helper = new WindowInteropHelper(window);
        if (helper.Handle == IntPtr.Zero)
        {
            window.SourceInitialized += (_, _) =>
            {
                ApplyToHandle(new WindowInteropHelper(window).Handle, ThemeManager.IsDarkEffective, requestMica, refreshFrame: false);
            };
            return;
        }

        ApplyToHandle(helper.Handle, isDark, requestMica, refreshFrame: true);
    }

    private static void ApplyToHandle(IntPtr hwnd, bool isDark, bool requestMica, bool refreshFrame)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // DWMWCP_ROUND = 2
            int round = 2;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            if (requestMica)
            {
                // DWMSBT_MAINWINDOW = 2 (Mica)
                int mica = 2;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
            }

            if (refreshFrame)
            {
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
        }
        catch
        {
            // 低版本系统静默降级
        }
    }
}
