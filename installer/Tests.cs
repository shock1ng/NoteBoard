using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NoteBoard.Setup
{
    internal static class Tests
    {
        private static void Check(bool value, string reason)
        {
            if (!value) throw new InvalidOperationException(reason);
        }

        // A deployment that outlives its await must still leave the user a way out, and must still
        // report success once Windows has registered the package. Neither was covered before.
        private static void CheckWorkingWindow()
        {
            var view = new SetupWindow();
            var type = typeof(SetupWindow);
            const BindingFlags own = BindingFlags.Instance | BindingFlags.NonPublic;
            var display = type.GetMethod("Display", own);
            var watch = type.GetMethod("Watch", own);
            var busy = type.GetField("busy", own);
            var cancel = (Button)view.Window.FindName("Cancel");
            var heading = (TextBlock)view.Window.FindName("Heading");
            var action = (Button)view.Window.FindName("Action");

            display.Invoke(view, new object[] { "正在安装 NoteBoard", "请稍候。", null, true });
            Check((bool)busy.GetValue(view), "Working state not entered");
            Check(cancel.IsEnabled, "Cancel locked out while installing");
            var closing = new CancelEventArgs();
            typeof(Window).GetMethod("OnClosing", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(view.Window, new object[] { closing });
            Check(!closing.Cancel, "Window cannot be closed while installing");

            if (Deployment.Inspect() != Plan.Current) return;
            watch.Invoke(view, new object[] { null, EventArgs.Empty });
            Check(heading.Text == "安装完成", "Watchdog did not report the registered package");
            Check((string)action.Content == "打开 NoteBoard", "No way to open the app after recovery");
            Check(!(bool)busy.GetValue(view), "Still busy after recovery");
            Check(cancel.IsEnabled, "Cancel still locked out after recovery");
        }

        private static void Render(SetupWindow view, string folder, string state)
        {
            var layout = (StackPanel)view.Window.FindName("Layout");
            layout.Width = 400;
            layout.Margin = new Thickness(0);
            layout.Background = Brushes.White;
            layout.Measure(new Size(400, double.PositiveInfinity));
            layout.Arrange(new Rect(layout.DesiredSize));
            layout.UpdateLayout();
            Check(layout.ActualHeight > 150 && layout.ActualHeight < 490, "Unexpected height: " + state);
            var pixels = new RenderTargetBitmap(400, (int)Math.Ceiling(layout.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            pixels.Render(layout);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(pixels));
            using (var file = File.Create(Path.Combine(folder, state + ".png"))) encoder.Save(file);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Check(Environment.Is64BitProcess, "Not x64");
                Check(Deployment.Decide(null, false) == Plan.Install, "New installation");
                Check(Deployment.Decide(new Version(1, 4, 57, 0), false) == Plan.Update, "Upgrade");
                Check(Deployment.Decide(new Version(1, 4, 58, 0), false) == Plan.Current, "Same version");
                Check(Deployment.Decide(new Version(1, 4, 59, 0), false) == Plan.Newer, "Downgrade");
                Check(Deployment.Decide(new Version(1, 4, 52, 0), true) == Plan.Development, "Development");
                try
                {
                    using (var invalid = new MemoryStream(new byte[1])) Payload.CheckHash(invalid, Payload.ArchiveHash);
                    throw new InvalidOperationException("Accepted invalid content");
                }
                catch (InvalidDataException) { }
                string temp;
                using (var payload = new Payload())
                using (var cert = payload.Certificate())
                {
                    Check(!cert.HasPrivateKey && cert.Subject == "CN=Johnnyboard PDF", "Certificate");
                    Check(payload.License().Contains("markdown-it") && payload.License().Contains("katex") &&
                        payload.License().Contains("@codemirror/view"), "Third-party notices");
                    Console.WriteLine("Read-only check: {0}, certificate trusted: {1}", Deployment.Inspect(), Deployment.Trusted(cert));
                    var app = payload.Extract(Payload.MainPackage);
                    temp = Path.GetDirectoryName(app.LocalPath);
                    Check(File.Exists(app.LocalPath), "MSIX");
                    foreach (var dep in Deployment.Dependencies) Check(File.Exists(payload.Extract(dep.File).LocalPath), dep.File);
                    var missing = Deployment.MissingFrameworks(new Windows.Management.Deployment.PackageManager());
                    Console.WriteLine("Missing frameworks: {0}", missing.Length);
                }
                Check(!Directory.Exists(temp), "Temporary directory left behind");
                CheckWorkingWindow();
                foreach (Plan plan in Enum.GetValues(typeof(Plan)))
                {
                    var view = new SetupWindow();
                    view.ShowPlan(plan, false);
                    Render(view, args[0], plan.ToString());
                }
                var trust = new SetupWindow();
                trust.ShowCertificate();
                Render(trust, args[0], "Trust");
                Console.WriteLine("Verified package, certificate, five plans, six layouts and the working window.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }
    }
}
