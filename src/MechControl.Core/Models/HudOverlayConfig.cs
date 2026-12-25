using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MechControl.Core.Models;

/// <summary>
/// 悬浮性能 HUD 排布模式。
/// </summary>
public enum HudLayoutMode
{
    VerticalClassic,
    HorizontalBar
}

/// <summary>
/// 仿微星小飞机全透明性能 HUD 配置（支持实时绑定与持久化）。
/// </summary>
public sealed class HudOverlayConfig : INotifyPropertyChanged
{
    private bool _enabled;
    private bool _clickThrough = true;
    private HudLayoutMode _layoutMode = HudLayoutMode.VerticalClassic;
    private int _fontSize = 13;
    private int _backgroundOpacityPercent; // 默认 0% 全透明
    private int _textOpacityPercent = 100;
    private double _left = 18;
    private double _top = 18;
    private bool _showGpu = true;
    private bool _showGpuVram = true;
    private bool _showCpu = true;
    private bool _showRam = true;
    private bool _showFans = true;
    private bool _showNetwork = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; OnPropertyChanged(); }
    }

    public bool ClickThrough
    {
        get => _clickThrough;
        set { if (_clickThrough == value) return; _clickThrough = value; OnPropertyChanged(); }
    }

    public HudLayoutMode LayoutMode
    {
        get => _layoutMode;
        set { if (_layoutMode == value) return; _layoutMode = value; OnPropertyChanged(); }
    }

    public int FontSize
    {
        get => _fontSize;
        set
        {
            int clamped = Math.Clamp(value, 10, 20);
            if (_fontSize == clamped) return;
            _fontSize = clamped;
            OnPropertyChanged();
        }
    }

    public int BackgroundOpacityPercent
    {
        get => _backgroundOpacityPercent;
        set
        {
            int clamped = Math.Clamp(value, 0, 80);
            if (_backgroundOpacityPercent == clamped) return;
            _backgroundOpacityPercent = clamped;
            OnPropertyChanged();
        }
    }

    public int TextOpacityPercent
    {
        get => _textOpacityPercent;
        set
        {
            int clamped = Math.Clamp(value, 40, 100);
            if (_textOpacityPercent == clamped) return;
            _textOpacityPercent = clamped;
            OnPropertyChanged();
        }
    }

    public double Left
    {
        get => _left;
        set { if (Math.Abs(_left - value) < 0.1) return; _left = value; OnPropertyChanged(); }
    }

    public double Top
    {
        get => _top;
        set { if (Math.Abs(_top - value) < 0.1) return; _top = value; OnPropertyChanged(); }
    }

    public bool ShowGpu
    {
        get => _showGpu;
        set { if (_showGpu == value) return; _showGpu = value; OnPropertyChanged(); }
    }

    public bool ShowGpuVram
    {
        get => _showGpuVram;
        set { if (_showGpuVram == value) return; _showGpuVram = value; OnPropertyChanged(); }
    }

    public bool ShowCpu
    {
        get => _showCpu;
        set { if (_showCpu == value) return; _showCpu = value; OnPropertyChanged(); }
    }

    public bool ShowRam
    {
        get => _showRam;
        set { if (_showRam == value) return; _showRam = value; OnPropertyChanged(); }
    }

    public bool ShowFans
    {
        get => _showFans;
        set { if (_showFans == value) return; _showFans = value; OnPropertyChanged(); }
    }

    public bool ShowNetwork
    {
        get => _showNetwork;
        set { if (_showNetwork == value) return; _showNetwork = value; OnPropertyChanged(); }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
