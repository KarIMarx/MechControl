using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using MechControl.App.Helpers;
using MechControl.App.ViewModels;
using MechControl.App.Views;
using MechControl.Core.Logging;
using MechControl.Core.Models;

namespace MechControl.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\MechControl_SingleInstance_Mutex";
    private const int HudHotKeyId = 0x4D48;
    private const uint ModAlt = 0x0001;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkF12 = 0x7B;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private Mutex? _singleInstanceMutex;
    private MainViewModel? _vm;
    private SimpleFlyoutWindow? _simpleWindow;
    private DetailedDashboardWindow? _detailedWindow;
    private HudOverlayWindow? _hudWindow;
    private OsdToastWindow? _osdWindow;
    private HwndSource? _hotkeySource;
    private bool _hudHotkeyRegistered;
    private NotifyIcon? _trayIcon;
    private Icon? _generatedIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, ex) =>
        {
            RingLogger.Default.Error("Crash", $"UI 未捕获异常：{ex.Exception}");
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            RingLogger.Default.Error("Crash", $"域未捕获异常：{ex.ExceptionObject}");
        };

        bool smokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        if (smokeTest)
        {
            RunSmokeTestAndExit();
            return;
        }

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("MechControl 已在系统托盘运行中。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        _vm = new MainViewModel(isSmokeTest: false);
        ThemeManager.HookSystemThemeListener();
        ThemeManager.ApplyTheme(_vm.Config.Theme);
        _simpleWindow = new SimpleFlyoutWindow(_vm);
        _detailedWindow = new DetailedDashboardWindow(_vm);
        _hudWindow = new HudOverlayWindow(_vm);
        _osdWindow = new OsdToastWindow();

        _simpleWindow.IsVisibleChanged += (_, _) => UpdateVmVisibility();
        _detailedWindow.IsVisibleChanged += (_, _) => UpdateVmVisibility();
        _hudWindow.IsVisibleChanged += (_, _) => UpdateVmVisibility();
        _vm.HudConfig.PropertyChanged += OnHudConfigChanged;
        RegisterHudGlobalHotKey();

        _vm.OsdRequested += (title, sub) => Dispatcher.BeginInvoke(() => _osdWindow?.ShowToast(title, sub));
        _vm.RequestShowDetailed += ShowDetailed;
        _vm.RequestShowSimple += ShowSimple;
        _vm.RequestNavigateGpuPage += () =>
        {
            ShowDetailed();
            _detailedWindow.NavigateToGpuPage();
        };
        _vm.TelemetryUpdated += UpdateTrayTooltip;

        // 先显示托盘与主窗口，再异步启动后台硬件服务，确保界面 1 秒内瞬开
        InitTrayIcon();
        SyncHudVisibility();

        bool minimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        bool detailed = e.Args.Any(a => string.Equals(a, "--detailed", StringComparison.OrdinalIgnoreCase));

        if (!minimized)
        {
            if (detailed || !_vm.Config.StartInSimpleMode) ShowDetailed();
            else ShowSimple();
        }

        _vm.StartBackgroundServices(startMinimized: minimized);
        RingLogger.Default.Info("App", "MechControl 已就绪，托盘图标与窗口已显示。");

        try
        {
            _trayIcon?.ShowBalloonTip(
                2500,
                "MechControl 已在托盘运行",
                "左键单击切换简单模式，双击或右键打开详尽面板。",
                ToolTipIcon.Info);
        }
        catch { }
    }

    private void RunSmokeTestAndExit()
    {
        try
        {
            using var vm = new MainViewModel(isSmokeTest: true);
            ThemeManager.ApplyTheme(vm.Config.Theme);
            var simple = new SimpleFlyoutWindow(vm);
            simple.Measure(new System.Windows.Size(430, 800));
            simple.Arrange(new Rect(0, 0, 430, 800));

            var detailed = new DetailedDashboardWindow(vm) { AllowTrueClose = true };
            detailed.Measure(new System.Windows.Size(1220, 780));
            detailed.Arrange(new Rect(0, 0, 1220, 780));

            foreach (var page in detailed.AllPagesForSmokeTest())
            {
                page.Measure(new System.Windows.Size(1000, 720));
                page.Arrange(new Rect(0, 0, 1000, 720));
            }

            var hud = new HudOverlayWindow(vm);
            hud.Measure(new System.Windows.Size(420, 220));
            hud.Arrange(new Rect(0, 0, 420, 220));

            var osd = new OsdToastWindow();
            osd.Measure(new System.Windows.Size(300, 90));
            osd.Arrange(new Rect(0, 0, 300, 90));

            simple.Close();
            detailed.Close();
            hud.Close();
            osd.Close();
            Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("SMOKE_TEST_FAIL: " + ex);
            Shutdown(1);
        }
    }

    private void InitTrayIcon()
    {
        _generatedIcon = LoadAppIcon() ?? CreateTrayBadgeIcon();
        _trayIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "MechControl — 初始化中",
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开简单模式", null, (_, _) => ShowSimple());
        menu.Items.Add("打开详尽模式", null, (_, _) => ShowDetailed());
        menu.Items.Add("显示/隐藏 性能 HUD (Alt+F12)", null, (_, _) => _vm?.ToggleHud());
        menu.Items.Add("解锁/锁定 HUD 拖拽", null, (_, _) => _vm?.ToggleHudClickThrough());
        menu.Items.Add(new ToolStripSeparator());

        ThemeManager.UnhookSystemThemeListener();
        if (_vm != null)
        {
            foreach (var p in _vm.Profiles)
            {
                string id = p.Id;
                menu.Items.Add($"切换：{p.Name}", null, (_, _) => _vm.ApplyProfile(id));
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("强冷 Boost", null, (_, _) => _vm.QuickSetFanMode(FanControlMode.Boost));
            if (!_vm.IsAdmin)
            {
                menu.Items.Add("以管理员身份重启", null, (_, _) => _vm.RestartAsAdmin());
            }
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 MechControl", null, (_, _) => ExitApp());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
            {
                ToggleSimple();
            }
        };
        _trayIcon.MouseDoubleClick += (_, args) =>
        {
            if (args.Button == MouseButtons.Left)
            {
                ShowDetailed();
            }
        };
    }

    private void UpdateTrayTooltip(TelemetrySnapshot snap)
    {
        if (_trayIcon == null || _vm == null) return;
        string name = _vm.ActiveProfile?.Name ?? "默认";
        string cpu = snap.CpuTempC.HasValue ? $"{snap.CpuTempC:F0}°C" : "--";
        string gpu = snap.GpuTempC.HasValue ? $"{snap.GpuTempC:F0}°C" : "--";
        string text = $"MechControl · {name}\nCPU {cpu} | GPU {gpu}";
        _trayIcon.Text = text.Length <= 63 ? text : text[..63];
    }

    private void ToggleSimple()
    {
        if (_simpleWindow == null) return;
        if (_simpleWindow.IsVisible) _simpleWindow.Hide();
        else ShowSimple();
    }

    private void ShowSimple()
    {
        if (_simpleWindow == null) return;
        _simpleWindow.Show();
        _simpleWindow.PositionBottomRight();
        _simpleWindow.Activate();
        _vm?.EnsureTelemetryRunning();
    }

    private void ShowDetailed()
    {
        if (_detailedWindow == null) return;
        _detailedWindow.Show();
        if (_detailedWindow.WindowState == WindowState.Minimized)
        {
            _detailedWindow.WindowState = WindowState.Normal;
        }
        _detailedWindow.Activate();
        _vm?.EnsureTelemetryRunning();
    }

    private void OnHudConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HudOverlayConfig.Enabled))
        {
            SyncHudVisibility();
        }
    }

    private void SyncHudVisibility()
    {
        if (_hudWindow == null || _vm == null) return;
        if (_vm.HudConfig.Enabled)
        {
            if (!_hudWindow.IsVisible) _hudWindow.Show();
        }
        else
        {
            if (_hudWindow.IsVisible) _hudWindow.Hide();
        }
        UpdateVmVisibility();
    }

    private void RegisterHudGlobalHotKey()
    {
        try
        {
            var parms = new HwndSourceParameters("MechControlHotKeySink")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0x800000 // WS_POPUP 无边框隐藏消息窗
            };
            _hotkeySource = new HwndSource(parms);
            _hotkeySource.AddHook(HotKeyWndProc);
            _hudHotkeyRegistered = RegisterHotKey(_hotkeySource.Handle, HudHotKeyId, ModAlt | ModNoRepeat, VkF12);
            if (_hudHotkeyRegistered)
            {
                RingLogger.Default.Info("Hotkey", "已注册全局 HUD 热键：Alt + F12");
            }
        }
        catch
        {
            // 若热键被其他软件占用则静默跳过
        }
    }

    private IntPtr HotKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HudHotKeyId)
        {
            _vm?.ToggleHud();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void UpdateVmVisibility()
    {
        _vm?.SetWindowVisibility(
            _simpleWindow?.IsVisible == true,
            _detailedWindow?.IsVisible == true,
            _hudWindow?.IsVisible == true);
    }

    private void ExitApp()
    {
        if (_hudHotkeyRegistered && _hotkeySource != null)
        {
            UnregisterHotKey(_hotkeySource.Handle, HudHotKeyId);
            _hudHotkeyRegistered = false;
        }
        _hotkeySource?.Dispose();
        _hotkeySource = null;

        ThemeManager.UnhookSystemThemeListener();
        if (_vm != null)
        {
            _vm.HudConfig.PropertyChanged -= OnHudConfigChanged;
        }
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _generatedIcon?.Dispose();
        if (_detailedWindow != null) _detailedWindow.AllowTrueClose = true;
        _simpleWindow?.Close();
        _detailedWindow?.Close();
        _hudWindow?.Close();
        _osdWindow?.Close();
        _vm?.Dispose();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }

    private static Icon? LoadAppIcon()
    {
        try
        {
            var sri = GetResourceStream(new Uri("pack://application:,,,/Assets/mechcontrol.ico"));
            if (sri?.Stream == null) return null;
            using var stream = sri.Stream;
            using var ico = new Icon(stream, new System.Drawing.Size(32, 32));
            return (Icon)ico.Clone();
        }
        catch (Exception ex)
        {
            RingLogger.Default.Warn("App", $"加载内嵌图标失败，回退至绘制图标：{ex.Message}");
            return null;
        }
    }

    private static Icon CreateTrayBadgeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(0x14, 0x1C, 0x26));
            using var border = new Pen(Color.FromArgb(0x38, 0xBD, 0xF8), 2.5f);
            g.FillEllipse(bg, 2, 2, 28, 28);
            g.DrawEllipse(border, 2, 2, 28, 28);
            using var font = new Font("Segoe UI", 13, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.FromArgb(0x38, 0xBD, 0xF8));
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("M", font, textBrush, new RectangleF(0, 0, 32, 32), sf);
        }
        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }
}
