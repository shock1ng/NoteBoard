using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.Data.Json;

namespace JohnnyboardPdf
{
    internal sealed class PdfTextNote
    {
        internal const int MaxNotes = 200;
        internal const int MaxLength = 4000;
        internal double X { get; }
        internal double Y { get; }
        internal string Text { get; }

        internal PdfTextNote(double x, double y, string text)
        {
            if (!(x >= 0 && x < 1000 && y >= 0 && y <= 10000000) ||
                string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
                throw new InvalidDataException();
            X = x;
            Y = y;
            Text = text;
        }

        internal static string Serialize(IEnumerable<PdfTextNote> notes)
        {
            var entries = new JsonArray();
            foreach (var note in notes)
                entries.Add(new JsonObject
                {
                    ["x"] = JsonValue.CreateNumberValue(note.X),
                    ["y"] = JsonValue.CreateNumberValue(note.Y),
                    ["text"] = JsonValue.CreateStringValue(note.Text)
                });
            return new JsonObject { ["version"] = JsonValue.CreateNumberValue(1), ["notes"] = entries }.Stringify();
        }

        internal static PdfTextNote[] Parse(string json)
        {
            var record = JsonObject.Parse(json);
            var entries = record.GetNamedArray("notes");
            if (record.GetNamedNumber("version") != 1 || entries.Count > MaxNotes)
                throw new InvalidDataException();
            return entries.Select(value => value.GetObject()).Select(item =>
                new PdfTextNote(item.GetNamedNumber("x"), item.GetNamedNumber("y"), item.GetNamedString("text"))).ToArray();
        }
    }
}
