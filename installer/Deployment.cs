using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Management.Deployment;
using ProcessorArchitecture = Windows.System.ProcessorArchitecture;

namespace NoteBoard.Setup
{
    internal enum Plan { Install, Update, Current, Newer, Development }

    internal static class Deployment
    {
        private const string Family = "JohnnyboardPDF_48fceq8rgjs94";
        private static readonly Version Target = new Version(1, 4, 61, 0);

        internal static readonly (string File, string Name, Version Minimum)[] Dependencies =
        {
            ("Dependencies/Microsoft.UI.Xaml.2.8.appx", "Microsoft.UI.Xaml.2.8", new Version(8, 2501, 31001, 0)),
            ("Dependencies/Microsoft.NET.Native.Framework.2.2.appx", "Microsoft.NET.Native.Framework.2.2", new Version(2, 2, 29512, 0)),
            ("Dependencies/Microsoft.NET.Native.Runtime.2.2.appx", "Microsoft.NET.Native.Runtime.2.2", new Version(2, 2, 28604, 0)),
            ("Dependencies/Microsoft.VCLibs.x64.14.00.appx", "Microsoft.VCLibs.140.00", new Version(14, 0, 33519, 0)),
            ("Dependencies/Microsoft.VCLibs.x64.14.00.Desktop.appx", "Microsoft.VCLibs.140.00.UWPDesktop", new Version(14, 0, 33728, 0))
        };

        private static Version VersionOf(Package package)
        {
            var v = package.Id.Version;
            return new Version(v.Major, v.Minor, v.Build, v.Revision);
        }

        private static Package Installed()
        {
            return new PackageManager().FindPackagesForUser("", Family)
                .Where(p => !p.IsResourcePackage && !p.IsBundle && !p.IsFramework)
                .OrderByDescending(p => p.IsDevelopmentMode)
                .ThenByDescending(VersionOf).FirstOrDefault();
        }

        internal static Plan Decide(Version installed, bool development)
        {
            if (development) return Plan.Development;
            if (installed == null) return Plan.Install;
            if (installed == Target) return Plan.Current;
            return installed < Target ? Plan.Update : Plan.Newer;
        }

        internal static Plan Inspect()
        {
            if (Environment.OSVersion.Version < new Version(10, 0, 19041))
                throw new NotSupportedException("需要 Windows 10 版本 2004 或更高版本，或 Windows 11。");
            var package = Installed();
            return Decide(package == null ? null : VersionOf(package), package?.IsDevelopmentMode == true);
        }

        internal static bool Trusted(X509Certificate2 certificate)
        {
            using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine))
            {
                try
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                }
                catch (CryptographicException e) when (e.HResult == unchecked((int)0x80070002) ||
                                                        e.HResult == unchecked((int)0x80092004))
                {
                    // A clean machine may not yet have a TrustedPeople store.
                    return false;
                }
                return store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, false)
                    .Cast<X509Certificate2>().Any(c => c.RawData.SequenceEqual(certificate.RawData));
            }
        }

        // Only this branch runs elevated. It accepts no paths and never deploys to the admin account.
        internal static int TrustPublisher()
        {
            using (var user = WindowsIdentity.GetCurrent())
            {
                if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            }
            using (var payload = new Payload())
            using (var cert = payload.Certificate())
            {
                if (Trusted(cert)) return 0;
                if (!SetupWindow.ConfirmTrust()) return 2;
                using (var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine))
                {
                    store.Open(OpenFlags.ReadWrite);
                    store.Add(cert);
                }
                return Trusted(cert) ? 0 : 1;
            }
        }

        internal static void RequestTrust()
        {
            var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--trust-publisher")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory
            };
            try
            {
                using (var helper = Process.Start(info))
                {
                    helper.WaitForExit();
                    if (helper.ExitCode == 2) throw new OperationCanceledException();
                    if (helper.ExitCode != 0)
                        throw new InvalidOperationException("未能信任证书，请联系电脑管理员。");
                }
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException();
            }
        }

        internal static string[] MissingFrameworks(PackageManager manager)
        {
            // Satisfy manifest minimums without replacing newer shared runtimes.
            return Dependencies.Where(dep => !manager.FindPackagesForUser("", dep.Name + "_8wekyb3d8bbwe")
                .Any(p => p.IsFramework && p.Id.Architecture == ProcessorArchitecture.X64 &&
                    VersionOf(p) >= dep.Minimum && p.Status.VerifyIsOK()))
                .Select(dep => dep.File).ToArray();
        }

        // Returns the running operation instead of awaiting it here. PackageManager can drop the
        // completion callback once the operation's RCW is collected, which leaves the await pending
        // forever while Windows finishes the deployment anyway. CsWinRT retains the RCW through the
        // returned task (microsoft/CsWinRT#1720, #2607), but that fix does not cover the .NET Framework
        // projection used here, so the caller has to hold the operation itself.
        internal static IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> BeginInstall(Payload payload)
        {
            var plan = Inspect();
            if (plan != Plan.Install && plan != Plan.Update)
                throw new InvalidOperationException("已安装的版本已变化，请重新打开安装程序。");
            using (var cert = payload.Certificate())
            {
                if (!Trusted(cert)) throw new InvalidOperationException("未信任发布证书，已停止安装。");
            }

            var manager = new PackageManager();
            var dependencies = MissingFrameworks(manager).Select(payload.Extract).ToArray();
            return manager.AddPackageAsync(payload.Extract(Payload.MainPackage), dependencies,
                DeploymentOptions.None);
        }

        // The registered package is the authority, so a lost completion callback is still recoverable.
        internal static void VerifyInstall(DeploymentResult result)
        {
            if (Inspect() == Plan.Current) return;
            throw result?.ExtendedErrorCode ?? new InvalidDataException("Windows 未完成应用注册，请重新检查安装状态。");
        }

        internal static async Task LaunchAsync()
        {
            var package = Installed() ?? throw new InvalidOperationException("找不到应用，请从开始菜单打开 NoteBoard。");
            var entry = (await package.GetAppListEntriesAsync()).FirstOrDefault(a => a.AppUserModelId == Family + "!App");
            if (entry == null || !await entry.LaunchAsync())
                throw new InvalidOperationException("请从开始菜单搜索并打开 NoteBoard。");
        }
    }
}
