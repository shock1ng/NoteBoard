using System;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace JohnnyboardPdf
{
    internal static class WorkspaceTheme
    {
        internal const string DefaultId = "light";
        internal static string CurrentId { get; private set; } = DefaultId;
        internal static string Normalize(string id) => id == "graphite" || id == "navy" || id == "light" ? id : DefaultId;

        internal static void Apply(MainPage page, string id)
        {
            CurrentId = Normalize(id);
            Color frame, rule, muted, accent, selected;
            if (CurrentId == "light")
            {
                frame = Color.FromArgb(255, 247, 249, 252);
                rule = Color.FromArgb(255, 214, 222, 232);
                muted = Color.FromArgb(255, 87, 102, 122);
                accent = Color.FromArgb(255, 28, 100, 208);
                selected = Color.FromArgb(255, 220, 234, 255);
            }
            else if (CurrentId == "graphite")
            {
                frame = Color.FromArgb(255, 28, 35, 43);
                rule = Color.FromArgb(255, 57, 70, 85);
                muted = Color.FromArgb(255, 172, 184, 201);
                accent = Color.FromArgb(255, 135, 164, 255);
                selected = Color.FromArgb(255, 51, 65, 90);
            }
            else
            {
                frame = Color.FromArgb(255, 19, 27, 40);
                rule = Color.FromArgb(255, 43, 58, 80);
                muted = Color.FromArgb(255, 159, 172, 193);
                accent = Color.FromArgb(255, 75, 141, 255);
                selected = Color.FromArgb(255, 32, 55, 95);
            }

            var resources = page.Resources;
            Update(resources, "FrameBrush", frame);
            Update(resources, "RuleBrush", rule);
            Update(resources, "MutedBrush", muted);
            Update(resources, "AccentBrush", accent);
            Update(resources, "CanvasBrush", CurrentId == "graphite"
                ? Color.FromArgb(255, 18, 23, 29)
                : Color.FromArgb(255, 232, 237, 244));
            Update(resources, "SubtleBrush", selected);
            Update(resources, "DialogCloseBrush", CurrentId == "light"
                ? Color.FromArgb(255, 255, 255, 255)
                : Color.FromArgb(255, 30, 40, 54));
            Update(resources, "AccentFillColorDefaultBrush", accent);
            Update(resources, "SystemControlHighlightAccentBrush", accent);
            Update(resources, "SystemControlBackgroundAccentBrush", selected);
            Update(resources, "ListViewItemBackgroundSelected", selected);
            Update(resources, "ListViewItemBackgroundSelectedPointerOver", Lighten(selected));
            Update(resources, "ListViewItemBackgroundSelectedPressed", Darken(selected));

            bool light = CurrentId == "light";
            page.RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
            Color toolText = light ? Color.FromArgb(255, 23, 54, 95) : Color.FromArgb(255, 242, 246, 252);
            Color toolSelected = light
                ? Color.FromArgb(255, 23, 54, 95)
                : CurrentId == "graphite"
                    ? Color.FromArgb(255, 48, 70, 107)
                    : Color.FromArgb(255, 40, 74, 129);

            if (page.FindName("QuickTools") is FrameworkElement radial)
            {
                Update(radial.Resources, "WheelFace", frame);
                // Rings must read clearly on the face in every theme.
                Update(radial.Resources, "WheelOutline", CurrentId == "light"
                    ? Color.FromArgb(255, 137, 150, 168)
                    : CurrentId == "graphite"
                        ? Color.FromArgb(255, 102, 120, 142)
                        : Color.FromArgb(255, 74, 94, 126));
                // The wheel face follows the theme, so its ink and separators must stay readable on it.
                Update(radial.Resources, "WheelRule", light
                    ? Color.FromArgb(255, 137, 150, 168)
                    : Color.FromArgb(255, 102, 120, 142));
                Update(radial.Resources, "WheelText", light
                    ? Color.FromArgb(255, 23, 54, 95)
                    : Color.FromArgb(255, 235, 241, 250));
                Update(radial.Resources, "WheelAccent", accent);
                Update(radial.Resources, "WheelDelete", light
                    ? Color.FromArgb(255, 170, 32, 54)
                    : Color.FromArgb(255, 255, 165, 173));
                Update(radial.Resources, "ToolFace", selected);
                Update(radial.Resources, "SelectedFace", toolSelected);
                if (radial is RadialInkMenu menu)
                    menu.RefreshThemeColors();
            }

            if (page.FindName("InkDock") is FloatingInkToolbar dock)
            {
                Update(dock.Resources, "InkDockFace", frame);
                Update(dock.Resources, "InkDockRule", rule);
                Update(dock.Resources, "InkDockText", toolText);
                Update(dock.Resources, "AccentBrush", accent);
                Update(dock.Resources, "InkDockHover", Lighten(selected));
                Update(dock.Resources, "InkDockPressed", selected);
                Update(dock.Resources, "InkDockSelected", toolSelected);
                Update(dock.Resources, "InkDockSelectedHover", Lighten(toolSelected));
                Update(dock.Resources, "InkDockSelectedPressed", Darken(toolSelected));
                dock.RefreshThemeColors();
            }

            if (page.FindName("CreativeHost") is ContentControl creativeHost &&
                creativeHost.Content is CreativeCanvas creativeCanvas)
            {
                creativeCanvas.ApplyWorkspaceTheme(CurrentId);
            }

            page.UpdateWindowChromeAppearance();
        }

        private static void Update(ResourceDictionary resources, string key, Color value)
        {
            if (resources.TryGetValue(key, out object resource) && resource is SolidColorBrush brush)
                brush.Color = value;
        }

        private static Color Lighten(Color color) => Color.FromArgb(color.A,
            (byte)Math.Min(255, color.R + 14), (byte)Math.Min(255, color.G + 14), (byte)Math.Min(255, color.B + 14));

        private static Color Darken(Color color) => Color.FromArgb(color.A,
            (byte)Math.Max(0, color.R - 12), (byte)Math.Max(0, color.G - 12), (byte)Math.Max(0, color.B - 12));
    }
}
