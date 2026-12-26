using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;

namespace JohnnyboardPdf
{
    // Images are immutable and shared between projects, undo history and conflict
    // copies. Only a validated digest is ever used to construct a filesystem path.
    internal static class WorkspaceImages
    {
        internal const string FolderName = "WorkspaceImages";
        internal const int MaxBytes = 12 * 1024 * 1024;
        private const string Prefix = "nbasset:";
        private static readonly SemaphoreSlim WriteGate = new SemaphoreSlim(1);

        internal static bool IsReference(string value)
        {
            if (value == null || value.Length != Prefix.Length + 68 ||
                !value.StartsWith(Prefix, StringComparison.Ordinal) ||
                !(value.EndsWith(".png", StringComparison.Ordinal) || value.EndsWith(".jpg", StringComparison.Ordinal)))
                return false;
            for (int i = Prefix.Length; i < Prefix.Length + 64; i++)
                if (!(value[i] >= '0' && value[i] <= '9') && !(value[i] >= 'a' && value[i] <= 'f'))
                    return false;
            return true;
        }

        internal static string FileName(string reference)
        {
            if (!IsReference(reference)) throw new InvalidDataException("图片引用无效。");
            return reference.Substring(Prefix.Length);
        }

        private static string Reference(byte[] bytes, bool jpeg)
        {
            var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).HashData(bytes.AsBuffer());
            return Prefix + CryptographicBuffer.EncodeToHexString(hash).ToLowerInvariant() + (jpeg ? ".jpg" : ".png");
        }

        private static bool SizeAllowed(uint width, uint height) =>
            width > 0 && height > 0 && Math.Max(width, height) <= 16384 && (ulong)width * height <= 4096UL * 4096;

        private static uint UInt32(byte[] data, int i) =>
            ((uint)data[i] << 24) | ((uint)data[i + 1] << 16) | ((uint)data[i + 2] << 8) | data[i + 3];

        // Synchronous preflight for old project records and clipboard data. JPEG
        // metadata segments have variable lengths, so walk them up to the frame.
        private static bool ValidHeader(byte[] data, bool jpeg)
        {
            if (data == null || data.Length < 24 || data.Length > MaxBytes) return false;
            if (!jpeg)
                return UInt32(data, 0) == 0x89504E47 && UInt32(data, 4) == 0x0D0A1A0A &&
                    UInt32(data, 8) == 13 && UInt32(data, 12) == 0x49484452 &&
                    SizeAllowed(UInt32(data, 16), UInt32(data, 20));
            if (data[0] != 0xff || data[1] != 0xd8) return false;
            for (int i = 2; i < data.Length;)
            {
                if (data[i] != 0xff) break;
                while (i < data.Length && data[i] == 0xff) i++;
                if (i + 3 > data.Length) break;
                int marker = data[i++];
                if (marker == 0xda || marker == 0xd9) break;
                int length = (data[i] << 8) | data[i + 1];
                if (length < 2 || i + length > data.Length) break;
                if (marker >= 0xc0 && marker <= 0xcf && marker != 0xc4 && marker != 0xc8 && marker != 0xcc)
                    return length >= 8 && SizeAllowed((uint)((data[i + 5] << 8) | data[i + 6]),
                        (uint)((data[i + 3] << 8) | data[i + 4]));
                i += length;
            }
            return false;
        }

        internal static bool IsInlineImage(string data)
        {
            if (string.IsNullOrEmpty(data) || data.Length > MaxBytes / 3 * 4) return false;
            try { return ValidHeader(Convert.FromBase64String(data), data.StartsWith("/9j/", StringComparison.Ordinal)); }
            catch (FormatException) { return false; }
        }

        private static async Task ValidateAsync(byte[] bytes, bool jpeg)
        {
            if (!ValidHeader(bytes, jpeg)) throw new InvalidDataException("图片格式或尺寸无效。");
            using (var stream = new MemoryStream(bytes, false).AsRandomAccessStream())
            {
                var decoder = await BitmapDecoder.CreateAsync(jpeg ? BitmapDecoder.JpegDecoderId : BitmapDecoder.PngDecoderId, stream);
                if (decoder.FrameCount != 1 || !SizeAllowed(decoder.PixelWidth, decoder.PixelHeight))
                    throw new InvalidDataException("图片尺寸无效。");
            }
        }

        internal static async Task<byte[]> ReadAsync(string reference)
        {
            string name = FileName(reference);
            var folder = await WorkspaceStorage.Root.GetFolderAsync(FolderName);
            return await ReadCheckedAsync(await folder.GetFileAsync(name), reference);
        }

        internal static async Task<byte[]> ReadCheckedAsync(StorageFile file, string reference)
        {
            bool jpeg = FileName(reference).EndsWith(".jpg", StringComparison.Ordinal);
            using (var input = (await file.OpenReadAsync()).AsStreamForRead())
            {
                long size = input.Length;
                if (size <= 0 || size > MaxBytes) throw new InvalidDataException("图片文件大小无效。");
                var bytes = new byte[(int)size];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = await input.ReadAsync(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                if (Reference(bytes, jpeg) != reference || !ValidHeader(bytes, jpeg))
                    throw new InvalidDataException("图片文件已损坏或未同步完整。");
                return bytes;
            }
        }

        internal static Task<string> StoreAsync(byte[] bytes, bool jpeg) =>
            StoreAsync(WorkspaceStorage.Root, bytes, jpeg);

        internal static async Task<string> StoreAsync(StorageFolder root, byte[] bytes, bool jpeg)
        {
            await ValidateAsync(bytes, jpeg);
            string reference = Reference(bytes, jpeg);
            string name = FileName(reference);
            await WriteGate.WaitAsync();
            try
            {
                var folder = await root.CreateFolderAsync(FolderName, CreationCollisionOption.OpenIfExists);
                if (await folder.TryGetItemAsync(name) is StorageFile existing)
                {
                    await ReadCheckedAsync(existing, reference);
                    return reference;
                }
                var staging = await folder.CreateFileAsync(Guid.NewGuid().ToString("N") + ".tmp",
                    CreationCollisionOption.FailIfExists);
                try
                {
                    await FileIO.WriteBytesAsync(staging, bytes);
                    await staging.RenameAsync(name, NameCollisionOption.FailIfExists);
                }
                catch
                {
                    await WorkspaceStorage.CleanStagingAsync(staging);
                    throw;
                }
                return reference;
            }
            finally { WriteGate.Release(); }
        }

        // Only real image slots count. A reference quoted in prose, a code block
        // or a title must never pull unrelated files into a shared backup.
        private static IEnumerable<(JsonObject Owner, string Key)> Fields(JsonObject document)
        {
            foreach (var value in document.GetNamedArray("objects"))
            {
                var item = value.GetObject();
                if (item.GetNamedString("type", "") == "Image") yield return (item, "content");
            }
            if (!document.ContainsKey("bodyStyle")) yield break;
            var settings = document.GetNamedObject("bodyStyle");
            if (!settings.ContainsKey("tableImages")) yield break;
            var images = settings.GetNamedObject("tableImages");
            foreach (string key in images.Keys.ToArray())
                yield return (images, key);
        }

        internal static IEnumerable<string> References(string canvas)
        {
            if (string.IsNullOrEmpty(canvas)) yield break;
            foreach (var field in Fields(JsonObject.Parse(canvas)))
            {
                string value = field.Owner.GetNamedString(field.Key);
                if (IsReference(value)) yield return value;
                else if (!IsInlineImage(value)) throw new InvalidDataException("图片数据无效。");
            }
        }

        // New insertions already carry references. Migrate legacy pixels before
        // the atomic project replacement, keeping the old record intact on error.
        internal static async Task<string> ExternalizeAsync(string canvas)
        {
            if (string.IsNullOrEmpty(canvas) ||
                (!canvas.Contains("iVBORw0KGgo") && !canvas.Contains("/9j/"))) return canvas;
            var root = WorkspaceStorage.Root;
            var document = JsonObject.Parse(canvas);
            bool changed = false;
            foreach (var field in Fields(document))
            {
                string data = field.Owner.GetNamedString(field.Key);
                if (IsReference(data)) continue;
                if (data.Length > MaxBytes / 3 * 4) throw new InvalidDataException("图片文件过大。");
                string reference = await StoreAsync(root, Convert.FromBase64String(data),
                    data.StartsWith("/9j/", StringComparison.Ordinal));
                field.Owner[field.Key] = JsonValue.CreateStringValue(reference);
                changed = true;
            }
            return changed ? document.Stringify() : canvas;
        }
    }
}
