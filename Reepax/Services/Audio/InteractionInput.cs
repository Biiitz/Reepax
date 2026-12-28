using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Reepax.Models;

namespace Reepax.Services.Audio;

internal static class InteractionInput
{
    internal static void Register()
    {
        // Observe input once before controls handle it, including popups and nested dialogs.
        InputManager.Current.PreProcessInput += (_, e) => OnInput(e.StagingItem.Input);
        EventManager.RegisterClassHandler(typeof(ToggleButton), ButtonBase.ClickEvent, new RoutedEventHandler(OnToggle), true);
        EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler(OnToggle), true);
    }

    internal static void OnInput(InputEventArgs input)
    {
        if (input is MouseButtonEventArgs { ChangedButton: MouseButton.Left } && input.RoutedEvent == Mouse.PreviewMouseDownEvent)
            AudioNotificationService.Instance.PlayInteraction(InteractionSound.Click);
    }

    internal static void OnToggle(object sender, RoutedEventArgs e)
    {
        // Click runs after OnToggle, including keyboard activation. Binding updates stay silent.
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        bool? enabled = sender switch
        {
            CheckBox check => check.IsChecked,
            ToggleButton { DataContext: DownloadItem } item => item.IsChecked,
            MenuItem { IsCheckable: true, StaysOpenOnClick: true } column => column.IsChecked,
            _ => null
        };
        if (enabled.HasValue) AudioNotificationService.Instance.PlaySwitch(enabled.Value);
    }
}
