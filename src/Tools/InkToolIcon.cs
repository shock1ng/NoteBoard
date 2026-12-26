using System;
using System.Globalization;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Automation.Peers;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    internal sealed class InkToolIcon : Grid
    {
        private readonly SolidColorBrush ink = new SolidColorBrush();
        private readonly TextBlock badge;
        private RadialInkCommand? displayedCommand;

        internal InkToolIcon(double width = 38, double height = 38)
        {
            Width = width;
            Height = height;
            IsHitTestVisible = false;
            AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
            // The width overlays the corner; it never participates in centering the artwork.
            badge = new TextBlock
            {
                FontWeight = FontWeights.SemiBold,
                IsTextScaleFactorEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top
            };
            Children.Add(badge);
        }

        private static readonly ResourceDictionary Templates = new ResourceDictionary
        {
            Source = new Uri("ms-appx:///src/Tools/InkToolTemplates.xaml")
        };

        internal static DataTemplate TemplateFor(RadialInkCommand command) =>
            (DataTemplate)Templates["Rail" + command];

        internal static PathIcon MenuIcon(RadialInkCommand command, Brush foreground = null)
        {
            var template = (DataTemplate)Templates["InkMenu" + command];
            var icon = (PathIcon)template.LoadContent();
            if (foreground != null) icon.Foreground = foreground;
            return icon;
        }

        internal void Set(RadialInkCommand command, Color color, string width, Brush badgeBrush)
        {
            if (displayedCommand != command)
            {
                var artwork = (FrameworkElement)TemplateFor(command).LoadContent();
                artwork.HorizontalAlignment = HorizontalAlignment.Center;
                artwork.VerticalAlignment = VerticalAlignment.Center;
                artwork.DataContext = ink;
                if (displayedCommand.HasValue) Children.RemoveAt(0);
                Children.Insert(0, artwork);
                displayedCommand = command;
            }
            ink.Color = color;
            badge.Text = width;
            bool compact = Height < 36;
            badge.FontSize = width.Length > 2 ? 8 : compact && width.Length == 2 ? 8.5 : 9;
            badge.Margin = compact ? new Thickness(0, -2, width.Length > 1 ? 1 : 2, 0) : new Thickness(0, 0, 2, 0);
            badge.Foreground = badgeBrush;
        }

        internal void Set(RadialInkCommand command, InkToolPreset preset, Brush foreground, bool darkBackground)
        {
            Color color = Tint(command, preset, darkBackground);
            Set(command, color, preset == null ? "" : FormatWidth(preset.Width), foreground);
        }

        internal static string Label(InkToolPreset preset) => $"{preset.DisplayName}（粗细 {FormatWidth(preset.Width)}）";

        private static string FormatWidth(double width) => width.ToString("0.##", CultureInfo.CurrentCulture);

        internal static Color Tint(RadialInkCommand command, InkToolPreset preset, bool darkBackground)
        {
            var color = command == RadialInkCommand.Eraser ? Color.FromArgb(255, 224, 83, 137) :
                preset?.Color ?? InkToolPreset.DefaultColor(command);
            double brightness = color.R * .2126 + color.G * .7152 + color.B * .0722;
            int shift = darkBackground ? Math.Max(0, 180 - (int)brightness) :
                brightness > 170 ? 133 - (int)brightness : 0;
            byte Adjust(byte value) => (byte)Math.Max(0, Math.Min(255, value + shift));
            return Color.FromArgb(255, Adjust(color.R), Adjust(color.G), Adjust(color.B));
        }
    }
}
