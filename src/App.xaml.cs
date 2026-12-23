using System;
using System.Linq;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace JohnnyboardPdf
{
    public sealed partial class App : Application
    {
        public App()
        {
            UnhandledException += App_UnhandledException;
            InitializeComponent();
            Suspending += OnSuspending;
        }

        private static void App_UnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs args) =>
            WriteStartupError(args.Exception);

        protected override async void OnLaunched(LaunchActivatedEventArgs args)
        {
            if (!args.PrelaunchActivated)
            {
                try
                {
                    var page = EnsureMainPage();
                    Window.Current.Activate();
                    await page.PrepareStorageAsync();
                    await page.RestoreStartupAsync();
                }
                catch (Exception error)
                {
                    WriteStartupError(error);
                    throw;
                }
            }
        }

        protected override async void OnFileActivated(FileActivatedEventArgs args)
        {
            MainPage page = EnsureMainPage();
            Window.Current.Activate();
            await page.PrepareStorageAsync();
            await page.OpenFilesAsync(args.Files.OfType<StorageFile>().ToArray());
        }

        private static MainPage EnsureMainPage()
        {
            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                frame.NavigationFailed += OnNavigationFailed;
                Window.Current.Content = frame;
            }

            if (frame.Content == null)
            {
                frame.Navigate(typeof(MainPage));
                ((MainPage)frame.Content).AttachWindowChrome();
            }

            return (MainPage)frame.Content;
        }

        private async void OnSuspending(object sender, SuspendingEventArgs args)
        {
            SuspendingDeferral deferral = args.SuspendingOperation.GetDeferral();
            try
            {
                var frame = Window.Current.Content as Frame;
                if (frame?.Content is MainPage page)
                    await page.SaveWorkspaceAsync();
            }
            finally
            {
                deferral.Complete();
            }
        }

        private static void OnNavigationFailed(object sender, NavigationFailedEventArgs args)
        {
            throw new InvalidOperationException("Could not open " + args.SourcePageType.FullName, args.Exception);
        }

        private static void WriteStartupError(Exception error)
        {
            try
            {
                var root = ApplicationData.Current.LocalFolder.Path;
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, "startup-error.txt"), error.ToString());
            }
            catch (Exception)
            {
            }
        }
    }
}
