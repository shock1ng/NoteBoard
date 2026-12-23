using System;
using System.Collections.Generic;
using System.Globalization;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI;

namespace JohnnyboardPdf
{
    public sealed class InkToolPreset
    {
        internal const int Limit = 24;
        private const string SettingKey = "InkToolPresets";

        public string Id { get; }
        public RadialInkCommand Command { get; }
        public string Name { get; }
        public string DisplayName { get; }
        public Color Color { get; internal set; }
        public double Width { get; internal set; }
        internal double Opacity { get; set; }

        internal InkToolPreset(string id, RadialInkCommand command, string name, Color color, double width,
            double? opacity = null)
        {
            Id = id;
            Command = command;
            Name = name;
            DisplayName = LocalizeName(id, command, name);
            Color = color;
            Width = width;
            Opacity = opacity ?? DefaultOpacity(command);
        }

        internal static IReadOnlyList<RadialInkCommand> Freeform { get; } =
            new[] { RadialInkCommand.Pen, RadialInkCommand.Highlighter, RadialInkCommand.Laser };
        internal static IReadOnlyList<RadialInkCommand> Shapes { get; } =
            new[] { RadialInkCommand.Line, RadialInkCommand.Polyline, RadialInkCommand.Arrow,
                RadialInkCommand.Rectangle, RadialInkCommand.Ellipse, RadialInkCommand.Cloud, RadialInkCommand.Polygon };

        internal static string LabelFor(RadialInkCommand command)
        {
            switch (command)
            {
                case RadialInkCommand.Pen: return "画笔";
                case RadialInkCommand.Highlighter: return "荧光笔";
                case RadialInkCommand.Laser: return "激光笔";
                case RadialInkCommand.Line: return "直线";
                case RadialInkCommand.Polyline: return "折线";
                case RadialInkCommand.Arrow: return "箭头";
                case RadialInkCommand.Rectangle: return "矩形";
                case RadialInkCommand.Ellipse: return "圆形／椭圆";
                case RadialInkCommand.Cloud: return "云线";
                case RadialInkCommand.Polygon: return "多边形";
                default: return "工具";
            }
        }

        internal static string StoredLabelFor(RadialInkCommand command)
        {
            switch (command)
            {
                case RadialInkCommand.Laser: return "Laser pointer";
                case RadialInkCommand.Ellipse: return "Circle / ellipse";
                default: return command.ToString();
            }
        }

        private static string LocalizeName(string id, RadialInkCommand command, string name)
        {
            // Translate only the names generated alongside built-in IDs or catalog GUIDs.
            bool catalogPreset = Guid.TryParseExact(id, "N", out _) ||
                id == nameof(RadialInkCommand.Pen) || id == nameof(RadialInkCommand.Highlighter);
            if (!catalogPreset && id != command.ToString())
            {
                return name;
            }

            string storedLabel = StoredLabelFor(command);
            if (name == storedLabel)
            {
                return LabelFor(command);
            }

            string prefix = storedLabel + " ";
            if (catalogPreset && name.StartsWith(prefix, StringComparison.Ordinal))
            {
                string suffix = name.Substring(prefix.Length);
                if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal) &&
                    ordinal >= 2 && suffix == ordinal.ToString(CultureInfo.InvariantCulture))
                {
                    return LabelFor(command) + " " + suffix;
                }
            }
            return name;
        }

        public static string GlyphFor(RadialInkCommand command)
        {
            switch (command)
            {
                case RadialInkCommand.Pen: return "\uED63";
                case RadialInkCommand.Highlighter: return "\uE7E6";
                case RadialInkCommand.Laser: return "\uE9CE";
                case RadialInkCommand.Line: return "\uE62C";
                case RadialInkCommand.Polyline: return "\uE9D9";
                case RadialInkCommand.Arrow: return "\uE743";
                case RadialInkCommand.Rectangle: return "\uE91B";
                case RadialInkCommand.Ellipse: return "\uEA3A";
                case RadialInkCommand.Cloud: return "\uE753";
                case RadialInkCommand.Polygon: return "\uF158";
                default: return "\uE76D";
            }
        }

        internal static Color DefaultColor(RadialInkCommand command)
        {
            switch (command)
            {
                case RadialInkCommand.Pen: return Color.FromArgb(255, 32, 38, 45);
                case RadialInkCommand.Highlighter: return Color.FromArgb(255, 255, 201, 40);
                case RadialInkCommand.Laser: return Color.FromArgb(255, 235, 67, 88);
                default: return Color.FromArgb(255, 35, 108, 218);
            }
        }

        internal static double DefaultWidth(RadialInkCommand command) =>
            command == RadialInkCommand.Highlighter ? 16 : command == RadialInkCommand.Laser ? 6 : 3;

        internal static double DefaultOpacity(RadialInkCommand command) =>
            command == RadialInkCommand.Highlighter ? 0.5 : 1.0;

        internal Color StrokeColor => Color.FromArgb((byte)Math.Round(Opacity * 255), Color.R, Color.G, Color.B);

        internal double TipWidth => Command == RadialInkCommand.Pen ? 0.25 * Math.Pow(Width, 1.4) : Width;

        internal static List<InkToolPreset> Load(string settingKey = SettingKey, double maxWidth = 28)
        {
            var saved = ApplicationData.Current.LocalSettings.Values;
            var tools = new List<InkToolPreset>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (saved.TryGetValue(settingKey, out object value) && value is string text && JsonArray.TryParse(text, out JsonArray array))
            {
                foreach (var entry in array)
                {
                    if (entry.ValueType != JsonValueType.Object || tools.Count >= Limit)
                    {
                        continue;
                    }

                    var obj = entry.GetObject();
                    string id = obj.GetNamedString("id", "");
                    string name = obj.GetNamedString("name", "");
                    var width = obj.GetNamedNumber("width", 3);
                    var argb = obj.GetNamedNumber("color", 0);
                    if (id.Length == 0 || name.Length == 0 || !(width >= 1 && width <= maxWidth) || argb < 0 || argb > uint.MaxValue ||
                        !Enum.TryParse(obj.GetNamedString("command", ""), out RadialInkCommand command) ||
                        (!IsFreeform(command) && !IsShape(command)) || !ids.Add(id))
                    {
                        continue;
                    }

                    var bits = (uint)argb;
                    double opacity = obj.GetNamedNumber("opacity", DefaultOpacity(command));
                    if (!(opacity >= 0.05 && opacity <= 1.0))
                        opacity = DefaultOpacity(command);
                    tools.Add(new InkToolPreset(id, command, name,
                        Color.FromArgb(255, (byte)(bits >> 16), (byte)(bits >> 8), (byte)bits), width, opacity));
                }
            }
            if (tools.Count == 0)
            {
                foreach (var command in new[] { RadialInkCommand.Pen, RadialInkCommand.Highlighter })
                {
                    tools.Add(new InkToolPreset(command.ToString(), command, StoredLabelFor(command), DefaultColor(command), DefaultWidth(command)));
                }
            }
            return tools;
        }

        internal static void Save(IEnumerable<InkToolPreset> presets, string settingKey = SettingKey)
        {
            var array = new JsonArray();
            foreach (var preset in presets)
            {
                var obj = new JsonObject();
                obj.SetNamedValue("id", JsonValue.CreateStringValue(preset.Id));
                obj.SetNamedValue("name", JsonValue.CreateStringValue(preset.Name));
                obj.SetNamedValue("command", JsonValue.CreateStringValue(preset.Command.ToString()));
                obj.SetNamedValue("color", JsonValue.CreateNumberValue((preset.Color.R << 16) | (preset.Color.G << 8) | preset.Color.B));
                obj.SetNamedValue("width", JsonValue.CreateNumberValue(preset.Width));
                obj.SetNamedValue("opacity", JsonValue.CreateNumberValue(preset.Opacity));
                array.Add(obj);
            }
            ApplicationData.Current.LocalSettings.Values[settingKey] = array.Stringify();
        }

        internal static bool IsFreeform(RadialInkCommand c) =>
            c == RadialInkCommand.Pen || c == RadialInkCommand.Highlighter || c == RadialInkCommand.Laser;

        internal static bool IsShape(RadialInkCommand c) =>
            c == RadialInkCommand.Line || c == RadialInkCommand.Polyline || c == RadialInkCommand.Arrow ||
            c == RadialInkCommand.Rectangle || c == RadialInkCommand.Ellipse ||
            c == RadialInkCommand.Cloud || c == RadialInkCommand.Polygon;
    }
}
