using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Reepax.Models;

namespace Reepax.Views;

public partial class SoundVolumeControl : UserControl
{
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(nameof(Volume), typeof(int),
        typeof(SoundVolumeControl), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public int Volume
    {
        get => (int)GetValue(VolumeProperty);
        set => SetValue(VolumeProperty, value);
    }

    public event Action? PreviewRequested;

    public SoundVolumeControl()
    {
        InitializeComponent();
        VolumeSlider.Maximum = AppSettings.MaxSoundVolume;
    }

    private void PreviewOnRelease(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) PreviewRequested?.Invoke();
    }

    private void ChangeVolume(object sender, MouseWheelEventArgs e)
    {
        if (!IsEnabled || e.Delta == 0) return;
        VolumeSlider.SetCurrentValue(RangeBase.ValueProperty, (double)Math.Clamp(Volume + Math.Sign(e.Delta) * 5, 0, AppSettings.MaxSoundVolume));
        PreviewRequested?.Invoke();
        e.Handled = true;
    }

    private void PreviewOnKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            PreviewRequested?.Invoke();
    }
}
