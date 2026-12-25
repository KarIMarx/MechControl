using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using MechControl.App.Helpers;
using MechControl.App.ViewModels;
using MechControl.Core.Models;
using WpfButton = System.Windows.Controls.Button;
using MediaColor = System.Windows.Media.Color;

namespace MechControl.App.Views.Pages;

public partial class KeyboardLightingPage : System.Windows.Controls.UserControl
{
    private readonly MainViewModel _vm;
    private bool _updatingSliders;
    private readonly Dictionary<KeyboardEffectMode, WpfButton> _effectButtons = new();

    public KeyboardLightingPage(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        _effectButtons[KeyboardEffectMode.Static] = BtnStatic;
        _effectButtons[KeyboardEffectMode.Breathing] = BtnBreathing;
        _effectButtons[KeyboardEffectMode.SpectrumCycle] = BtnSpectrum;
        _effectButtons[KeyboardEffectMode.DualColorAurora] = BtnAurora;
        _effectButtons[KeyboardEffectMode.ThermalSync] = BtnThermal;
        _effectButtons[KeyboardEffectMode.ProfileSync] = BtnProfile;
        _effectButtons[KeyboardEffectMode.HeartbeatPulse] = BtnHeartbeat;
        _effectButtons[KeyboardEffectMode.CyberShimmer] = BtnCyber;
        _effectButtons[KeyboardEffectMode.NetworkPulse] = BtnNetwork;
        _effectButtons[KeyboardEffectMode.WledFire] = BtnFire;
        _effectButtons[KeyboardEffectMode.FastLedPacifica] = BtnPacifica;
        _effectButtons[KeyboardEffectMode.WledLava] = BtnLava;
        _effectButtons[KeyboardEffectMode.StormLightning] = BtnStorm;
        _effectButtons[KeyboardEffectMode.SynthwaveSunset] = BtnSynthwave;
        _effectButtons[KeyboardEffectMode.OpenRgbPlasma] = BtnPlasma;
        _effectButtons[KeyboardEffectMode.AudioReactive] = BtnAudio;
        _effectButtons[KeyboardEffectMode.ScreenAmbient] = BtnAmbient;
        _effectButtons[KeyboardEffectMode.Off] = BtnOff;

        Loaded += (_, _) =>
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.KeyboardConfig.PropertyChanged += OnKeyboardConfigChanged;
            ThemeManager.ThemeChanged += SyncEffectHighlights;
            SyncEffectHighlights();
            SyncColorEditorFromConfig();
            SyncLiveColorDot();
        };
        Unloaded += (_, _) =>
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.KeyboardConfig.PropertyChanged -= OnKeyboardConfigChanged;
            ThemeManager.ThemeChanged -= SyncEffectHighlights;
        };

        SyncEffectHighlights();
        SyncColorEditorFromConfig();
        SyncLiveColorDot();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.PreviewColor))
        {
            SyncLiveColorDot();
        }
    }

    private void OnKeyboardConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(KeyboardLightingConfig.Effect) or nameof(KeyboardLightingConfig.Enabled))
        {
            SyncEffectHighlights();
        }
        else if (e.PropertyName is nameof(KeyboardLightingConfig.PrimaryHex) or nameof(KeyboardLightingConfig.SecondaryHex))
        {
            SyncColorEditorFromConfig();
        }
    }

    private void SyncLiveColorDot()
    {
        LiveColorDot.Background = new SolidColorBrush(_vm.PreviewColor);
    }

    private void SyncEffectHighlights()
    {
        var activeMode = _vm.IsKeyboardBacklightOn ? _vm.KeyboardConfig.Effect : KeyboardEffectMode.Off;

        foreach (var (mode, btn) in _effectButtons)
        {
            bool active = mode == activeMode;
            btn.Background = active ? ThemeManager.DynamicBrushes.ActiveBg : ThemeManager.DynamicBrushes.InactiveBg;
            btn.BorderBrush = active ? ThemeManager.DynamicBrushes.ActiveBorder : ThemeManager.DynamicBrushes.InactiveBorder;
        }
    }

    private bool EditingSecondary => EditSecondaryRadio?.IsChecked == true;

    private void SyncColorEditorFromConfig()
    {
        if (SliderR == null || SliderG == null || SliderB == null || HexInputBox == null) return;
        string hex = EditingSecondary ? _vm.KeyboardConfig.SecondaryHex : _vm.KeyboardConfig.PrimaryHex;
        var c = RgbColor.FromHex(hex, RgbColor.DefaultCyan);

        _updatingSliders = true;
        try
        {
            SliderR.Value = c.R;
            SliderG.Value = c.G;
            SliderB.Value = c.B;
            TextR.Text = c.R.ToString();
            TextG.Text = c.G.ToString();
            TextB.Text = c.B.ToString();
            HexInputBox.Text = c.ToHex();
            EditSwatchPreview.Background = new SolidColorBrush(MediaColor.FromRgb(c.R, c.G, c.B));
        }
        finally
        {
            _updatingSliders = false;
        }
    }

    private void ApplyColorToActiveSlot(RgbColor c)
    {
        if (EditingSecondary) _vm.SetKeyboardSecondaryHex(c.ToHex());
        else _vm.SetKeyboardPrimaryHex(c.ToHex());
    }

    private void PowerToggle_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleKeyboardPower();
    }

    private void EffectCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string tag && Enum.TryParse<KeyboardEffectMode>(tag, out var mode))
        {
            _vm.SelectKeyboardEffect(mode);
            SyncEffectHighlights();
        }
    }

    private void ColorSlot_Checked(object sender, RoutedEventArgs e)
    {
        SyncColorEditorFromConfig();
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string hex && RgbColor.TryParseHex(hex, out var color))
        {
            ApplyColorToActiveSlot(color);
            SyncColorEditorFromConfig();
        }
    }

    private void Palette_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string pair)
        {
            string[] parts = pair.Split('|');
            if (parts.Length == 2)
            {
                string label = btn.Content?.ToString() ?? "自定义主题";
                _vm.ApplyKeyboardPalette(parts[0], parts[1], label);
                SyncColorEditorFromConfig();
                SyncEffectHighlights();
            }
        }
    }

    private void RgbSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSliders || SliderR == null || SliderG == null || SliderB == null) return;
        byte r = (byte)Math.Clamp((int)Math.Round(SliderR.Value), 0, 255);
        byte g = (byte)Math.Clamp((int)Math.Round(SliderG.Value), 0, 255);
        byte b = (byte)Math.Clamp((int)Math.Round(SliderB.Value), 0, 255);
        var color = new RgbColor(r, g, b);

        TextR.Text = r.ToString();
        TextG.Text = g.ToString();
        TextB.Text = b.ToString();
        HexInputBox.Text = color.ToHex();
        EditSwatchPreview.Background = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        ApplyColorToActiveSlot(color);
    }

    private void ApplyHex_Click(object sender, RoutedEventArgs e)
    {
        if (RgbColor.TryParseHex(HexInputBox.Text, out var color))
        {
            ApplyColorToActiveSlot(color);
            SyncColorEditorFromConfig();
        }
        else
        {
            _vm.StatusMessage = "Hex 颜色格式无效，请输入如 #38BDF8 或 #00FF88。";
        }
    }

    private void SaveBootDefault_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveKeyboardBootDefault();
    }
}
