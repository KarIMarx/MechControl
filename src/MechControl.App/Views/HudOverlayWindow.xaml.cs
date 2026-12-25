using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MechControl.App.ViewModels;
using MechControl.Core.Models;
using MediaColor = System.Windows.Media.Color;

namespace MechControl.App.Views;

public partial class HudOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _topmostTimer;
    private IntPtr _hwnd = IntPtr.Zero;

    public HudOverlayWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        Left = vm.HudConfig.Left;
        Top = vm.HudConfig.Top;

        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _topmostTimer.Tick += (_, _) => ReinforceTopmost();

        SourceInitialized += OnSourceInitialized;
        IsVisibleChanged += OnIsVisibleChanged;
        _vm.HudConfig.PropertyChanged += OnHudConfigChanged;
        _vm.RequestSnapHudCorner += SnapToCorner;

        ApplyVisualSettings();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowStyles();
        ClampIntoVirtualScreen();
        ReinforceTopmost();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            ApplyWindowStyles();
            ApplyVisualSettings();
            ClampIntoVirtualScreen();
            ReinforceTopmost();
            _topmostTimer.Start();
        }
        else
        {
            _topmostTimer.Stop();
        }
    }

    private void OnHudConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HudOverlayConfig.ClickThrough))
        {
            ApplyWindowStyles();
            ApplyVisualSettings();
        }
        else if (e.PropertyName is nameof(HudOverlayConfig.LayoutMode)
            or nameof(HudOverlayConfig.BackgroundOpacityPercent)
            or nameof(HudOverlayConfig.TextOpacityPercent))
        {
            ApplyVisualSettings();
        }
    }

    private void ApplyWindowStyles()
    {
        if (_hwnd == IntPtr.Zero) return;

        long exStyle = GetWindowLongPtr64(_hwnd, GwlExStyle).ToInt64();
        exStyle |= WsExToolWindow | WsExNoActivate | WsExLayered;
        if (_vm.HudConfig.ClickThrough)
        {
            exStyle |= WsExTransparent;
        }
        else
        {
            exStyle &= ~WsExTransparent;
        }

        SetWindowLongPtr64(_hwnd, GwlExStyle, new IntPtr(exStyle));
        SetWindowPos(_hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
    }

    private void ApplyVisualSettings()
    {
        var cfg = _vm.HudConfig;

        bool isHoriz = cfg.LayoutMode == HudLayoutMode.HorizontalBar;
        VerticalPanel.Visibility = isHoriz ? Visibility.Collapsed : Visibility.Visible;
        HorizontalText.Visibility = isHoriz ? Visibility.Visible : Visibility.Collapsed;

        // 0% = 完全透明（类微星小飞机原生无框风格）
        byte bgAlpha = (byte)Math.Clamp((int)Math.Round(cfg.BackgroundOpacityPercent * 2.55), 0, 220);
        RootBorder.Background = bgAlpha == 0
            ? System.Windows.Media.Brushes.Transparent
            : new SolidColorBrush(MediaColor.FromArgb(bgAlpha, 0x0B, 0x10, 0x1A));

        if (!cfg.ClickThrough)
        {
            RootBorder.BorderBrush = new SolidColorBrush(MediaColor.FromArgb(200, 0x38, 0xBD, 0xF8));
            RootBorder.BorderThickness = new Thickness(1.2);
            DragHintBar.Visibility = Visibility.Visible;
            Cursor = System.Windows.Input.Cursors.SizeAll;
        }
        else
        {
            RootBorder.BorderBrush = bgAlpha > 0
                ? new SolidColorBrush(MediaColor.FromArgb(Math.Min((byte)120, bgAlpha), 0x33, 0x41, 0x55))
                : System.Windows.Media.Brushes.Transparent;
            RootBorder.BorderThickness = new Thickness(bgAlpha > 0 ? 1 : 0);
            DragHintBar.Visibility = Visibility.Collapsed;
            Cursor = System.Windows.Input.Cursors.Arrow;
        }

        ContentHost.Opacity = Math.Clamp(cfg.TextOpacityPercent / 100.0, 0.4, 1.0);
    }

    private void ReinforceTopmost()
    {
        if (_hwnd == IntPtr.Zero || !IsVisible) return;
        SetWindowPos(_hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    public void SnapToCorner(string corner)
    {
        var work = SystemParameters.WorkArea;
        UpdateLayout();
        double w = ActualWidth > 20 ? ActualWidth : 280;
        double h = ActualHeight > 20 ? ActualHeight : 140;
        const double margin = 16;

        double targetLeft = work.Left + margin;
        double targetTop = work.Top + margin;

        switch (corner)
        {
            case "TopRight":
                targetLeft = work.Right - w - margin;
                targetTop = work.Top + margin;
                break;
            case "BottomLeft":
                targetLeft = work.Left + margin;
                targetTop = work.Bottom - h - margin;
                break;
            case "BottomRight":
                targetLeft = work.Right - w - margin;
                targetTop = work.Bottom - h - margin;
                break;
        }

        Left = targetLeft;
        Top = targetTop;
        _vm.HudConfig.Left = Math.Round(Left, 1);
        _vm.HudConfig.Top = Math.Round(Top, 1);
        _vm.SaveConfig();
    }

    private void ClampIntoVirtualScreen()
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        if (Left < vLeft - 20) Left = vLeft + 16;
        if (Top < vTop - 20) Top = vTop + 16;
        if (Left > vRight - 80) Left = vRight - 220;
        if (Top > vBottom - 40) Top = vBottom - 120;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.HudConfig.ClickThrough) return;
        try
        {
            DragMove();
            ClampIntoVirtualScreen();
            _vm.HudConfig.Left = Math.Round(Left, 1);
            _vm.HudConfig.Top = Math.Round(Top, 1);
            _vm.SaveConfig();
        }
        catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        _topmostTimer.Stop();
        _vm.HudConfig.PropertyChanged -= OnHudConfigChanged;
        _vm.RequestSnapHudCorner -= SnapToCorner;
        base.OnClosed(e);
    }
}
