using System;
using Windows.ApplicationModel.Core;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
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
