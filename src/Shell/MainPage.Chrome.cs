using System;
using Windows.ApplicationModel.Core;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private CoreApplicationViewTitleBar coreTitleBar;
        private ApplicationViewTitleBar captionButtons;

        internal void AttachWindowChrome()
        {
            coreTitleBar = CoreApplication.GetCurrentView().TitleBar;
            captionButtons = ApplicationView.GetForCurrentView().TitleBar;
            Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().Title = "NoteBoard";
            coreTitleBar.ExtendViewIntoTitleBar = true;
            coreTitleBar.LayoutMetricsChanged += TitleBarMetricsChanged;
            coreTitleBar.IsVisibleChanged += TitleBarMetricsChanged;
            Window.Current.SetTitleBar(TitleBarDragRegion);
            TitleBarMetricsChanged(coreTitleBar, null);
            UpdateWindowChromeAppearance();
        }

        private void TitleBarMetricsChanged(CoreApplicationViewTitleBar sender, object args)
        {
            TitleBarChrome.Visibility = editorFullScreen
                ? Visibility.Collapsed
                : sender.IsVisible ? Visibility.Visible : Visibility.Collapsed;
            TitleBarChrome.Height = Math.Max(32, sender.Height);
            TitleBarLeftInset.Width = new GridLength(sender.SystemOverlayLeftInset);
            TitleBarRightInset.Width = new GridLength(sender.SystemOverlayRightInset);
            LayoutChrome();
        }

        private void LayoutChrome()
        {
            double width = Workspace.ActualWidth;
            if (width <= 0)
                return;
            double titleWidth = Math.Max(0, width - TitleBarLeftInset.Width.Value - TitleBarRightInset.Width.Value - 160);
            TitleSlot.MaxWidth = Math.Min(560, titleWidth);
            DocumentTitleEditor.Width = Math.Min(240, titleWidth);
            bool compact = width < 680;
            CompactMenu.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            ThemeButton.Visibility = SettingsButton.Visibility = FullScreenButton.Visibility =
                ExportButton.Visibility = InkBackupButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            UndoDivider.Visibility = TopUndo.Visibility = TopRedo.Visibility =
                width < 450 ? Visibility.Collapsed : Visibility.Visible;
            LayoutCreativeTools();
        }

        private void LayoutCreativeTools()
        {
            if (creativeCanvas == null)
                return;
            double sidebar = ProjectsColumn.Width.Value + DividerColumn.Width.Value;
            double left = ChromeLeft.ActualWidth + 22;
            double right = ChromeRight.ActualWidth + 24;
            double width = Workspace.ActualWidth;
            if (width >= 1280)
                left = Math.Max(left, Math.Min(sidebar + 10, width - right - 915));
            creativeCanvas.SetToolDockStrip(!editorFullScreen, sidebar, left, right, width);
        }

        private void CompactMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = new MenuFlyout { XamlRoot = XamlRoot };
            void Item(string title, RoutedEventHandler click, bool enabled = true)
            {
                var item = new MenuFlyoutItem { Text = title, IsEnabled = enabled };
                item.Click += click;
                menu.Items.Add(item);
            }
            if (TopUndo.Visibility == Visibility.Collapsed)
            {
                Item("撤销", TopUndo_Click, TopUndo.IsEnabled);
                Item("重做", TopRedo_Click, TopRedo.IsEnabled);
            }
            Item("设置", SettingsButton_Click);
            Item("进入全屏", FullScreen_Click, FullScreenButton.IsEnabled);
            if (showingPdf)
                Item("导出带批注的副本", Export_Click, ExportButton.IsEnabled);
            menu.Items.Add(new MenuFlyoutSeparator());
            AddBackupCommands(menu);
            menu.ShowAt(CompactMenu);
        }

        internal void UpdateWindowChromeAppearance()
        {
            if (captionButtons == null)
                return;

            var frame = ((SolidColorBrush)Resources["FrameBrush"]).Color;
            var muted = ((SolidColorBrush)Resources["MutedBrush"]).Color;
            var hover = ((SolidColorBrush)Resources["SubtleBrush"]).Color;
            bool light = RequestedTheme == ElementTheme.Light;
            var text = light ? Color.FromArgb(255, 23, 43, 65) : Color.FromArgb(255, 242, 246, 252);
            var pressed = light ? Color.FromArgb(255, 196, 215, 244) : Color.FromArgb(255, 42, 64, 102);

            captionButtons.BackgroundColor = frame;
            captionButtons.ForegroundColor = text;
            captionButtons.InactiveBackgroundColor = frame;
            captionButtons.InactiveForegroundColor = muted;
            captionButtons.ButtonBackgroundColor = Colors.Transparent;
            captionButtons.ButtonInactiveBackgroundColor = Colors.Transparent;
            captionButtons.ButtonForegroundColor = text;
            captionButtons.ButtonInactiveForegroundColor = muted;
            captionButtons.ButtonHoverBackgroundColor = hover;
            captionButtons.ButtonHoverForegroundColor = text;
            captionButtons.ButtonPressedBackgroundColor = pressed;
            captionButtons.ButtonPressedForegroundColor = text;
        }
    }
}
