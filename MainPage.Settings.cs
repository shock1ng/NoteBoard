using System;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private async void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (settingsOpen)
                return;
            settingsOpen = true;
            try
            {
                var preferences = ApplicationData.Current.LocalSettings.Values;
                preferences.TryGetValue(StartupModeSetting, out object startupMode);
                var rule = (SolidColorBrush)Resources["RuleBrush"];
                var accent = (SolidColorBrush)Resources["AccentBrush"];
                var panel = new WorkspaceSettingsPanel();
                panel.Configure(continuousMode, preloadPages, WorkspaceTheme.CurrentId, InkDock.Edge,
                    startupMode as string, rule.Color, accent.Color);
                var dialog = new ContentDialog
                {
                    Title = "设置",
                    Content = panel,
                    Width = Math.Min(420, Math.Max(360, ActualWidth - 86)),
                    MaxHeight = Math.Min(580, Math.Max(280, ActualHeight - 120)),
                    // The popup host pins the dialog control to the top edge;
                    // CenterSettingsDialog adds a top margin to center it.
                    VerticalAlignment = VerticalAlignment.Top,
                    PrimaryButtonText = "应用",
                    CloseButtonText = "取消",
                    PrimaryButtonStyle = (Style)Resources["DialogPrimaryButton"],
                    CloseButtonStyle = (Style)Resources["DialogCloseButton"],
                    DefaultButton = ContentDialogButton.Primary,
                    RequestedTheme = RequestedTheme,
                    Background = (Brush)Resources["FrameBrush"],
                    BorderBrush = rule,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    XamlRoot = XamlRoot
                };
                dialog.Opened += (s, args) =>
                {
                    CenterSettingsDialog(dialog);
                    ApplyDialogButtonStyles(dialog);
                };
                dialog.SizeChanged += (s, args) => CenterSettingsDialog(dialog);
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    return;

                await RunActionAsync(async () =>
                {
                    bool modeChanged = continuousMode != panel.Continuous;
                    bool preloadChanged = preloadPages != panel.PreloadPages;
                    if (modeChanged && showingPdf && session != null)
                        await SaveAllPageInkAsync();

                    continuousMode = panel.Continuous;
                    preloadPages = panel.PreloadPages;
                    preferences[ContinuousModeSetting] = continuousMode;
                    preferences[PreloadPagesSetting] = preloadPages;
                    preferences[StartupModeSetting] = panel.StartupMode;
                    SaveTheme(panel.ThemeId);

                    if (panel.DockEdge != InkDock.Edge)
                    {
                        InkDock.Edge = panel.DockEdge;
                        InkDock_DockChanged(InkDock, new InkDockChangedEventArgs(panel.DockEdge));
                    }

                    if (showingPdf && session != null && modeChanged)
                    {
                        await ShowPageAsync(session, pageIndex, true);
                    }
                    else if (showingPdf && session != null && continuousMode && preloadChanged)
                    {
                        QueueRender();
                    }
                }, "无法应用设置");
            }
            finally
            {
                settingsOpen = false;
            }
        }

        private void Theme_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleMenuFlyoutItem item && item.Tag is string id)
            {
                SaveTheme(id);
            }
        }

        private void SaveTheme(string id)
        {
            WorkspaceTheme.Apply(this, id);
            ApplicationData.Current.LocalSettings.Values[ThemeSetting] = WorkspaceTheme.CurrentId;
            RefreshThemeSelection(WorkspaceTheme.CurrentId);
        }

        private void RefreshThemeSelection(string id)
        {
            NavyTheme.IsChecked = id == "navy";
            GraphiteTheme.IsChecked = id == "graphite";
            LightTheme.IsChecked = id == "light";
        }

        private void CenterSettingsDialog(ContentDialog dialog)
        {
            double rootHeight = XamlRoot != null ? XamlRoot.Size.Height : ActualHeight;
            double offset = Math.Max(0, (rootHeight - dialog.ActualHeight) / 2);
            dialog.Margin = new Thickness(0, offset, 0, 0);
        }

        // Some OS ContentDialog templates ignore PrimaryButtonStyle, so assign
        // the styles directly once the dialog's visual tree exists.
        private void ApplyDialogButtonStyles(ContentDialog dialog)
        {
            Button primary = null, close = null;
            var space = FindNamedElement<Grid>(dialog, "CommandSpace");
            if (space != null)
            {
                Button first = null, last = null;
                int count = VisualTreeHelper.GetChildrenCount(space);
                for (int i = 0; i < count; i++)
                {
                    if (!(VisualTreeHelper.GetChild(space, i) is Button button))
                        continue;
                    if (first == null)
                        first = button;
                    last = button;
                    if (button.Name == "PrimaryButton")
                        primary = button;
                    else if (button.Name == "CloseButton")
                        close = button;
                }
                if (primary == null)
                    primary = first;
                if (close == null)
                    close = last;
            }
            else
            {
                primary = FindNamedElement<Button>(dialog, "PrimaryButton");
                close = FindNamedElement<Button>(dialog, "CloseButton");
            }

            var template = (ControlTemplate)Resources["DialogButtonTemplate"];
            var corner = new CornerRadius(8);
            var primaryForeground = WorkspaceTheme.CurrentId == "light"
                ? (Brush)Resources["OnAccentBrush"]
                : new SolidColorBrush(Color.FromArgb(255, 11, 18, 32));
            if (primary != null)
            {
                primary.Style = (Style)Resources["DialogPrimaryButton"];
                primary.Template = template;
                primary.CornerRadius = corner;
                primary.Height = 40;
                primary.Background = (Brush)Resources["AccentBrush"];
                primary.Foreground = primaryForeground;
                primary.BorderThickness = new Thickness(0);
            }
            if (close != null && close != primary)
            {
                close.Style = (Style)Resources["DialogCloseButton"];
                close.Template = template;
                close.CornerRadius = corner;
                close.Height = 40;
                close.Background = (Brush)Resources["DialogCloseBrush"];
                close.Foreground = (Brush)Resources["MutedBrush"];
                close.BorderBrush = (Brush)Resources["RuleBrush"];
                close.BorderThickness = new Thickness(1);
            }
        }

        private static T FindNamedElement<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T element && element.Name == name)
                    return element;
                var found = FindNamedElement<T>(child, name);
                if (found != null)
                    return found;
            }
            return null;
        }
    }
}
