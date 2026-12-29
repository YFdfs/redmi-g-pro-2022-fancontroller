using System;
using System.Threading;
using Microsoft.UI.Xaml;

namespace FanUi
{
    public partial class App : Application
    {
        public static MainWindow Window;

        private static void Crash(string tag, object ex)
        {
            try
            {
                string text = ex?.ToString() ?? "";
                for (var ie = (ex as Exception)?.InnerException; ie != null; ie = ie.InnerException)
                    text += "\r\n  [inner] " + ie.GetType().FullName + ": " + ie.Message;
                System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "fanui-crash.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + tag + " " + text + "\r\n");
            }
            catch { }
        }

        public App()
        {
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Crash("domain", e.ExceptionObject);
            this.UnhandledException += (s, e) =>
            {
                Crash("xaml", e.Exception?.ToString() + " | " + e.Message);
                e.Handled = true;
                // 界面资源类错误说明窗口建不起来，留在内存里只是个没窗口的空壳；其它异常继续跑。
                if (Program.CrashDialog(e.Exception, "界面")) System.Environment.Exit(1);
            };
            // 工作目录锁在程序目录（配置和数据文件都按当前目录找）
            try { System.IO.Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { }
            try
            {
                this.InitializeComponent();
                this.RequestedTheme = ApplicationTheme.Dark;
            }
            catch (Exception ex) { Crash("ctor", ex); Program.CrashDialog(ex, "界面初始化"); System.Environment.Exit(1); }
        }

        private static Mutex _mutex;
        private static EventWaitHandle _showEvt;

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            // 冒烟测试：只验证 WinUI 运行时能否起窗口，不加载本程序的 XAML（FANUI_SMOKE=1）
            if (System.Environment.GetEnvironmentVariable("FANUI_SMOKE") == "1")
            {
                var plain = new Window();
                plain.Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = "smoke ok", FontSize = 24, Margin = new Thickness(24) };
                plain.Activate();
                try { System.IO.File.AppendAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "fanui-start.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " smoke window shown\r\n"); } catch { }
                return;
            }

            bool createdNew;
            try
            {
                _mutex = new Mutex(true, @"Global\RedmiGPro2022FanController", out createdNew);
                _showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\RedmiGPro2022FanController.Show");
            }
            catch { createdNew = true; }

            if (!createdNew)
            {
                // 已有实例：把它叫到前台，自己退出（否则两个实例会互相覆盖功耗设置）
                try { _showEvt.Set(); } catch { }
                Exit();
                return;
            }

            try
            {
                var main = new MainWindow();
                Window = main;
                // --tray 启动时不要 Activate：激活会让窗口先以未布局的黑框出现一帧，
                // 再被 Hide 掉，看起来就是开机时闪一下黑窗。不激活就完全不显示。
                if (!main.StartHidden) Window.Activate();
                var th = new Thread(() =>
                {
                    while (true)
                    {
                        try
                        {
                            if (_showEvt == null || !_showEvt.WaitOne()) continue;
                            var w = Window;
                            if (w == null) continue;
                            w.DispatcherQueue.TryEnqueue(() =>
                            {
                                try { w.BringToFront(); } catch { }
                            });
                        }
                        catch { }
                    }
                });
                th.IsBackground = true;
                th.Start();
            }
            catch (Exception ex)
            {
                Crash("launch", ex);
                Program.Error("窗口创建失败：\r\n\r\n" + ex.GetType().Name + "\r\n" + ex.Message
                    + "\r\n\r\n详情见程序目录下的 fanui-crash.log。");
                throw;
            }
        }
    }
}
