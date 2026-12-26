using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NoteBoard.Setup
{
    // Only the original, published archive is accepted. Never read a loose package or certificate.
    internal sealed class Payload : IDisposable
    {
        internal const string ArchiveHash = "4DC5A5A318748B3F63ACAD4685479F08F9ABE437CE102574ADDF2ACFCCF6C0E7";
        internal const string CertificateHash = "873DC7142415B1541685638FFD999A6A511A94898AF717B3925BDFB2C26432F8";
        internal const string MainPackage = "NoteBoard-0.3.6-x64.msix";
        private readonly ZipArchive archive;
        private readonly List<string> files = new List<string>();
        private string directory;
        private bool retained;

        internal static Stream Resource(string name)
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                ?? throw new InvalidDataException("安装文件不完整，请从发布页重新下载。");
        }

        internal static void CheckHash(Stream stream, string expected)
        {
            stream.Position = 0;
            using (var sha = SHA256.Create())
            {
                if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != expected)
                    throw new InvalidDataException("安装文件校验失败，请从发布页重新下载。");
            }
            stream.Position = 0;
        }

        internal Payload()
        {
            var stream = Resource("NoteBoard.zip");
            try
            {
                CheckHash(stream, ArchiveHash);
                archive = new ZipArchive(stream, ZipArchiveMode.Read);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal X509Certificate2 Certificate()
        {
            using (var data = new MemoryStream())
            using (var entry = archive.GetEntry("NoteBoard.cer").Open())
            {
                entry.CopyTo(data);
                CheckHash(data, CertificateHash);
                return new X509Certificate2(data.ToArray());
            }
        }

        internal string License()
        {
            using (var reader = new StreamReader(archive.GetEntry("ThirdPartyNotices.txt").Open()))
                return reader.ReadToEnd();
        }

        internal Uri Extract(string entryName)
        {
            if (directory == null)
            {
                directory = Path.Combine(Path.GetTempPath(), "NoteBoard-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
            }

            string path = Path.Combine(directory, Path.GetFileName(entryName));
            using (var source = archive.GetEntry(entryName).Open())
            using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                files.Add(path);
                source.CopyTo(target);
            }
            return new Uri(path);
        }

        // Closing the window while Windows is still reading the package must not delete it.
        internal void Retain()
        {
            retained = true;
        }

        public void Dispose()
        {
            archive.Dispose();
            if (directory == null || retained) return;
            // Never recurse into the temporary directory or remove unrelated files.
            try
            {
                foreach (string path in files) File.Delete(path);
                Directory.Delete(directory, false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
