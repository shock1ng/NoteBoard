using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Management.Deployment;

[assembly: AssemblyTitle("NoteBoard 安装程序")]
[assembly: AssemblyProduct("NoteBoard")]
[assembly: AssemblyVersion("0.3.7.0")]
[assembly: AssemblyInformationalVersion("0.3.7")]

namespace NoteBoard.Setup
{
    internal sealed class SetupWindow
    {
        internal readonly Window Window;
        private readonly Button action;
        private readonly Button cancel;
        private readonly ProgressBar progress;
        private readonly DispatcherTimer watchdog;
        private Payload payload;
        // A field, not a local: this object outlives the wait, so the operation and its native COM
        // references stay reachable and PackageManager still delivers the completion callback.
        private IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> install;
        private bool busy;
        private bool launch;
        private bool settled;

        internal SetupWindow()
        {
            using (var xaml = Payload.Resource("Setup.xaml"))
                Window = (Window)XamlReader.Load(xaml);
            using (var logo = Payload.Resource("Logo.png"))
            {
                var image = BitmapFrame.Create(logo, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                ((Image)Window.FindName("Logo")).Source = Window.Icon = image;
            }
            action = (Button)Window.FindName("Action");
            cancel = (Button)Window.FindName("Cancel");
            progress = (ProgressBar)Window.FindName("Progress");
            watchdog = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            watchdog.Tick += Watch;
            Window.Closing += (_, __) =>
            {
                watchdog.Stop();
                // Windows keeps deploying after the window goes away, so leave the package it is reading.
                if (install != null && install.Status == AsyncStatus.Started) payload?.Retain();
                busy = false;
            };
        }

        private void Display(string title, string detail, string button = null, bool working = false)
        {
            ((TextBlock)Window.FindName("Heading")).Text = title;
            ((TextBlock)Window.FindName("Detail")).Text = detail;
            busy = working;
            ((Button)Window.FindName("License")).IsEnabled = !working;
            progress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
            progress.IsIndeterminate = working;
            cancel.IsEnabled = true;
            cancel.Content = button == null && !working ? "关闭" : "取消";
            action.Content = button;
            action.Visibility = button == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // Independent of the await: the registered package is what actually decides success.
        private void Watch(object sender, EventArgs e)
        {
            if (settled) { watchdog.Stop(); return; }
            try
            {
                if (Deployment.Inspect() == Plan.Current) Succeed();
                else if (install != null && install.Status == AsyncStatus.Error)
                    Fail(install.ErrorCode ?? new InvalidDataException("Windows 未能完成部署。"));
            }
            catch (Exception ex) { Fail(ex); }
        }

        private void Succeed()
        {
            if (settled) return;
            settled = true;
            watchdog.Stop();
            launch = true;
            Display("安装完成", "也可在开始菜单搜索 NoteBoard。", "打开 NoteBoard");
            cancel.Content = "完成";
        }

        private void Fail(Exception ex)
        {
            if (settled) return;
            settled = true;
            watchdog.Stop();
            Display(launch ? "未能打开应用" : "安装未完成", Explain(ex), "重试");
        }

        internal void ShowPlan(Plan plan, bool trusted)
        {
            switch (plan)
            {
                case Plan.Development:
                    Display("已检测到开发版", "为保护现有项目，安装程序不会覆盖开发版。请通过原来的开发环境更新。");
                    break;
                case Plan.Newer:
                    Display("已有更新版本", "无需降级。请从开始菜单打开 NoteBoard。");
                    break;
                case Plan.Current:
                    Display("已安装 NoteBoard 0.3.7", "当前账户已安装此版本，无需重复安装。", "打开 NoteBoard");
                    cancel.Content = "关闭";
                    break;
                default:
                    bool update = plan == Plan.Update;
                    string info = update ? "请先保存并关闭 NoteBoard，备份重要笔记。无需卸载旧版。"
                                         : "将为当前 Windows 账户安装应用和所需的运行库。";
                    if (!trusted)
                        info += "\n首次使用需管理员授权，随后请核对并确认是否信任 Johnnyboard PDF 的自签名证书。";
                    Display(update ? "准备更新" : "准备安装", info, update ? "更新" : "安装");
                    break;
            }
        }

        internal void ShowCertificate()
        {
            Window.Title = "NoteBoard 发布证书";
            Display("是否信任 Johnnyboard PDF？",
                "这是 NoteBoard 使用的自签名证书。确认后将其添加到“本地计算机 → 受信任人”，对所有账户生效。"
                + "\n这也会信任该证书签名的其他软件。请先与 GitHub 发布页核对指纹，不确定时请取消。", "信任证书");
            ((StackPanel)Window.FindName("Certificate")).Visibility = Visibility.Visible;
            ((Button)Window.FindName("License")).Visibility = Visibility.Collapsed;
            ((TextBox)Window.FindName("Fingerprint")).Text = Payload.CertificateHash.Insert(32, Environment.NewLine);
            cancel.IsDefault = true;
        }

        internal static bool ConfirmTrust()
        {
            var view = new SetupWindow();
            view.ShowCertificate();
            view.action.Click += (_, __) => view.Window.DialogResult = true;
            return view.Window.ShowDialog() == true;
        }

        private static string Explain(Exception ex)
        {
            string message;
            switch (unchecked((uint)ex.HResult))
            {
                case 0x80073D02: message = "请保存并关闭 NoteBoard 及占用文件的应用，然后重试。"; break;
                case 0x80073D06: message = "已有更新版本，无需降级。"; break;
                case 0x80073CF3: message = "请检查运行库、系统架构和已安装版本是否兼容。"; break;
                case 0x800B0109: message = "请核对“本地计算机 → 受信任人”中的发布证书。"; break;
                case 0x80073CFF:
                case 0x80073D01: message = "安装受系统策略限制，请联系设备管理员。"; break;
                default: message = ex.Message; break;
            }
            if (message.Length > 220) message = message.Substring(0, 220) + "…";
            return message + "\n错误代码：0x" + ex.HResult.ToString("X8");
        }

        internal void Run(Payload payload)
        {
            this.payload = payload;
            var plan = Deployment.Inspect();
            using (var cert = payload.Certificate()) ShowPlan(plan, Deployment.Trusted(cert));
            string license = payload.License();
            ((Button)Window.FindName("License")).Click += (_, __) =>
            {
                new Window
                {
                    Owner = Window, Title = "第三方许可", Width = 540, Height = 420,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new TextBox
                    {
                        Text = license, IsReadOnly = true, Padding = new Thickness(16),
                        TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    }
                }.ShowDialog();
            };
            launch = plan == Plan.Current;
            action.Click += async (_, __) =>
            {
                if (busy) return;
                try
                {
                    if (launch)
                    {
                        Display("正在打开 NoteBoard", "请稍候。", working: true);
                        await Deployment.LaunchAsync();
                        busy = false;
                        Window.Close();
                        return;
                    }
                    settled = false;
                    using (var cert = payload.Certificate())
                    {
                        if (!Deployment.Trusted(cert))
                        {
                            Display("等待确认", "请在系统提示中确认授权，然后核对发布证书。", working: true);
                            // The elevation prompt owns the foreground; keep this window pumping messages.
                            var trust = Task.Run(Deployment.RequestTrust);
                            GC.KeepAlive(trust);
                            await trust;
                        }
                    }
                    Display("正在安装 NoteBoard", "Windows 正在为当前账户部署应用，请稍候。", working: true);
                    install = Deployment.BeginInstall(payload);
                    watchdog.Start();
                    var pending = install.AsTask();
                    DeploymentResult result;
                    try { result = await pending; }
                    finally { GC.KeepAlive(install); GC.KeepAlive(pending); }
                    Deployment.VerifyInstall(result);
                    Succeed();
                }
                catch (OperationCanceledException)
                {
                    settled = true;
                    watchdog.Stop();
                    Display("已取消", "本次操作已停止。请在准备好后重试。", "重试");
                }
                catch (Exception ex) { Fail(ex); }
            };
            Window.ShowDialog();
        }

        [STAThread]
        private static int Main(string[] args)
        {
            bool verify = args.Length == 1 && args[0] == "--verify";
            try
            {
                if (args.Length == 1 && args[0] == "--trust-publisher")
                    return Deployment.TrustPublisher();
                if (args.Length != 0 && !verify) return 2;
                using (var payload = new Payload())
                {
                    var window = new SetupWindow();
                    if (verify)
                    {
                        using (var cert = payload.Certificate())
                            window.ShowPlan(Deployment.Inspect(), Deployment.Trusted(cert));
                        return 0;
                    }
                    window.Run(payload);
                    return 0;
                }
            }
            catch (Exception ex)
            {
                if (!verify) MessageBox.Show(Explain(ex), "NoteBoard 安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }
}
