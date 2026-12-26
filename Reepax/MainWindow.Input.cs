using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Reepax.Helpers;
using Reepax.Models;
using Reepax.ViewModels;

namespace Reepax;

public partial class MainWindow
{
    private void PackageRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && (FindVisualParent<ButtonBase>(dep) != null || FindVisualParent<TextBox>(dep) != null))
        {
            return;
        }

        if (_pressedPackage is { } pkg)
        {
            ViewModel.SelectPackageFromPointer(pkg, _packageMouseDownWasCtrl, _packageMouseDownWasSelected);

            (sender as UIElement)?.Focus();
            TryHandlePackageDoubleClick(pkg, e);
        }
    }

    private void PackageRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadPackage pkg)
        {
            if (!pkg.IsSelected)
            {
                foreach (var p in ViewModel.Packages)
                {
                    p.IsSelected = false;
                    foreach (var item in p.Items)
                    {
                        item.IsSelected = false;
                    }
                }

                pkg.IsSelected = true;
                ViewModel.SelectedPackage = pkg;
                ViewModel.SelectedItem = null;
                ViewModel.DeleteSelectedCommand.NotifyCanExecuteChanged();
            }

            (sender as UIElement)?.Focus();
        }
    }

    private void ItemRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadItem item)
        {
            if (!item.IsSelected)
            {
                foreach (var p in ViewModel.Packages)
                {
                    p.IsSelected = false;
                    foreach (var i in p.Items)
                    {
                        i.IsSelected = false;
                    }
                }

                item.IsSelected = true;
                ViewModel.SelectedItem = item;
                ViewModel.SelectedPackage = null;
                ViewModel.DeleteSelectedCommand.NotifyCanExecuteChanged();
            }

            (sender as UIElement)?.Focus();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // A stale recording must not consume the next key.
        if (ViewModel.GetActiveRecordingShortcut() != null)
        {
            var rawKey = e.Key == Key.System ? e.SystemKey : e.Key;
            var mods = Keyboard.Modifiers;

            // Ignore standalone modifiers
            if (rawKey is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            {
                e.Handled = true;
                return;
            }

            if (rawKey == Key.Escape && mods == ModifierKeys.None)
            {
                ViewModel.CancelRecordingShortcut();
                e.Handled = true;
                return;
            }

            ViewModel.FinishRecordingShortcut(rawKey, mods);
            e.Handled = true;
            return;
        }

        // 2. Cancel column header drag if in progress
        if (e.Key == Key.Escape && _isDraggingColumnHeader)
        {
            CancelHeaderDragState();
            e.Handled = true;
            return;
        }

        // 3. Do not intercept if actively typing inside an inline editing TextBox or any input control that is currently visible
        if (e.OriginalSource is TextBox tbOrig && tbOrig.IsVisible)
            return;
        if (Keyboard.FocusedElement is TextBox tbFoc && tbFoc.IsVisible)
            return;
        if (Keyboard.FocusedElement is PasswordBox pbFoc && pbFoc.IsVisible)
            return;
        if (Keyboard.FocusedElement is RichTextBox rtbFoc && rtbFoc.IsVisible)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;

        // Browser-style back/forward navigation shortcuts
        if ((key == Key.Back && modifiers == ModifierKeys.None) ||
            (key == Key.Left && modifiers == ModifierKeys.Alt) ||
            key == Key.BrowserBack)
        {
            if (ViewModel.CanGoBack)
            {
                ViewModel.GoBackCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }
        else if ((key == Key.Right && modifiers == ModifierKeys.Alt) ||
                 key == Key.BrowserForward)
        {
            if (ViewModel.CanGoForward)
            {
                ViewModel.GoForwardCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        bool isDownloadsTab = ViewModel.SelectedMainTab == AppMainTab.Downloads;

        // Match against dynamic keyboard shortcuts
        var matched = ViewModel.ShortcutManager.FindMatch(key, modifiers);
        if (matched != null)
        {
            // If in Settings tab, ignore all download-tab-specific shortcuts
            if (!isDownloadsTab)
            {
                switch (matched.Id)
                {
                    case "TogglePauseResume":
                    case "AddLinks":
                    case "ToggleExpandCollapse":
                    case "DeleteSelected":
                    case "RenameSelected":
                    case "SelectAll":
                    case "DeselectAll":
                    case "StartAll":
                    case "PauseAll":
                    case "ClearCompleted":
                    case "ImportPackage":
                        return;
                }
            }

            switch (matched.Id)
            {
                case "TogglePauseResume":
                    if (ViewModel.TogglePauseResumeCommand.CanExecute(null))
                    {
                        ViewModel.TogglePauseResumeCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;

                case "AddLinks":
                    ShowAddLinksDialog();
                    e.Handled = true;
                    return;

                case "ToggleExpandCollapse":
                    if (ViewModel.ToggleExpandCollapseAllCommand.CanExecute(null))
                    {
                        ViewModel.ToggleExpandCollapseAllCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;

                case "DeleteSelected":
                    HandleDeleteSelected();
                    e.Handled = true;
                    return;

                case "RenameSelected":
                    HandleRenameSelected();
                    e.Handled = true;
                    return;

                case "SelectAll":
                    ViewModel.SelectAll();
                    e.Handled = true;
                    return;

                case "DeselectAll":
                    ViewModel.DeselectAll();
                    e.Handled = true;
                    return;

                case "StartAll":
                    if (ViewModel.StartAllCommand.CanExecute(null))
                    {
                        ViewModel.StartAllCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;

                case "PauseAll":
                    if (ViewModel.PauseAllCommand.CanExecute(null))
                    {
                        ViewModel.PauseAllCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;

                case "ClearCompleted":
                    if (ViewModel.ClearCompletedCommand.CanExecute(null))
                    {
                        ViewModel.ClearCompletedCommand.Execute(null);
                        e.Handled = true;
                    }
                    return;

                case "OpenDownloadFolder":
                    ViewModel.OpenDownloadDirectoryInExplorer();
                    e.Handled = true;
                    return;

                case "OpenExtensionsFolder":
                    ViewModel.OpenExtensionsFolder();
                    e.Handled = true;
                    return;

                case "OpenSettings":
                case "ShowSettings":
                    ViewModel.SelectedMainTab = AppMainTab.Settings;
                    ViewModel.SelectedSettingsCategory = SettingsCategory.Shortcuts;
                    e.Handled = true;
                    return;

                case "ShowDownloads":
                    ViewModel.SelectedMainTab = AppMainTab.Downloads;
                    e.Handled = true;
                    return;

                case "ImportPackage":
                    _ = ViewModel.ImportPackage();
                    e.Handled = true;
                    return;

                case "RestartApp":
                    ViewModel.RestartApplicationCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }
    }

    private void HandleRenameSelected()
    {
        if (ViewModel.SelectedMainTab != AppMainTab.Downloads || ViewModel.IsRemovalInProgress)
            return;

        var packages = DownloadListProjection.EnumeratePackages(ViewModel.RootPackages).ToArray();
        var items = packages.Where(package => package.IsExpanded).SelectMany(package => package.Items);

        if (ViewModel.SelectedItem is { IsSelected: true } selectedItem && items.Contains(selectedItem))
        {
            ViewModel.StartRenameItem(selectedItem);
            return;
        }

        if (ViewModel.SelectedPackage is { IsSelected: true } selectedPackage && packages.Contains(selectedPackage))
        {
            ViewModel.StartRenamePackage(selectedPackage);
            return;
        }

        if (items.FirstOrDefault(item => item.IsSelected) is { } item)
        {
            ViewModel.SelectedItem = item;
            ViewModel.StartRenameItem(item);
        }
        else if (packages.FirstOrDefault(package => package.IsSelected) is { } package)
        {
            ViewModel.SelectedPackage = package;
            ViewModel.StartRenamePackage(package);
        }
    }

    private void RenameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                tb.Focus();
                tb.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void HandleDeleteSelected()
    {
        if (ViewModel.SelectedMainTab != AppMainTab.Downloads)
            return;

        if (ViewModel.DeleteSelectedCommand.CanExecute(null))
        {
            ViewModel.DeleteSelectedCommand.Execute(null);
        }
    }

    private void ItemRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && (FindVisualParent<ButtonBase>(dep) != null || FindVisualParent<TextBox>(dep) != null))
        {
            return;
        }

        if (_pressedItem is { } item)
        {
            ViewModel.SelectItemFromPointer(item, _itemMouseDownWasCtrl, _itemMouseDownWasSelected);

            (sender as UIElement)?.Focus();
        }
    }

    private void PackageName_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is DownloadPackage pkg)
        {
            pkg.IsEditing = true;
            e.Handled = true;
        }
    }

    private void ItemName_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is DownloadItem item)
        {
            item.IsEditing = true;
            e.Handled = true;
        }
    }

    private void PackageRenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as TextBox)?.DataContext is DownloadPackage pkg)
        {
            if (e.Key == Key.Enter)
            {
                var tb = sender as TextBox;
                if (tb != null && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    ViewModel.RenamePackageWhenAvailable(pkg, tb.Text);
                }
                pkg.IsEditing = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                var tb = sender as TextBox;
                if (tb != null)
                {
                    tb.Text = pkg.Name;
                }
                pkg.IsEditing = false;
                e.Handled = true;
            }
        }
    }

    private void PackageRenameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as TextBox)?.DataContext is DownloadPackage pkg)
        {
            var tb = sender as TextBox;
            if (tb != null && !string.IsNullOrWhiteSpace(tb.Text) && tb.Text.Trim() != pkg.Name)
            {
                ViewModel.RenamePackageWhenAvailable(pkg, tb.Text);
            }
            pkg.IsEditing = false;
        }
    }

    private void ItemRenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as TextBox)?.DataContext is DownloadItem item)
        {
            if (e.Key == Key.Enter)
            {
                var tb = sender as TextBox;
                if (tb != null && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    ViewModel.RenameItemWhenAvailable(item, tb.Text);
                }
                item.IsEditing = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                var tb = sender as TextBox;
                if (tb != null)
                {
                    tb.Text = item.FileName;
                }
                item.IsEditing = false;
                e.Handled = true;
            }
        }
    }

    private void ItemRenameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as TextBox)?.DataContext is DownloadItem item)
        {
            var tb = sender as TextBox;
            if (tb != null && !string.IsNullOrWhiteSpace(tb.Text) && tb.Text.Trim() != item.FileName)
            {
                ViewModel.RenameItemWhenAvailable(item, tb.Text);
            }
            item.IsEditing = false;
        }
    }


    private void RenamePackage_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is DownloadPackage pkg)
        {
            pkg.IsEditing = true;
        }
    }

    private void RenameItem_MenuItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is DownloadItem item)
        {
            item.IsEditing = true;
        }
    }

    private void TreeListScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
    }

    private void TreeList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scv = sender as ScrollViewer ?? TreeListScrollViewer;
        if (scv != null)
        {
            scv.ScrollToVerticalOffset(scv.VerticalOffset - e.Delta);
            e.Handled = true;
        }
    }
}
