using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace FanUi
{
    // 自己实现入口点（替代 XAML 编译器生成的 Main）：
    // 先挂 Windows App SDK 运行时，缺运行时/界面起不来都弹中文提示，并把每一步写进 fanui-start.log。
    public static class Program
    {
        [DllImport("Microsoft.WindowsAppRuntime.Bootstrap.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MddBootstrapInitialize(uint majorMinorVersion, string versionTag, PackageVersion minVersion);

        [StructLayout(LayoutKind.Sequential)]
        private struct PackageVersion
        {
            public ushort Revision;
            public ushort Build;
            public ushort Minor;
            public ushort Major;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        private const uint MB_OK = 0x00000000u;
        private const uint MB_YESNO = 0x00000004u;
        private const uint MB_ICONERROR = 0x00000010u;
        private const uint MB_ICONQUESTION = 0x00000020u;
        private const uint MB_TOPMOST = 0x00040000u;
        private const int IDYES = 6;
        private const string Title = "REDMI G PRO 2022 FanController";
        // 直连安装包（72 MB，会直接下载 WindowsAppRuntimeInstall-x64.exe）；
        // 换用 https://aka.ms/windowsappsdk/1.8/latest 会跳到 Bing 搜索，别用。
        private const string RuntimeUrl = "https://aka.ms/windowsappsdk/1.8/1.8.250907003/windowsappruntimeinstall-x64.exe";

        internal static void Log(string s)
        {
            try
            {
                string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "log");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "app.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n");
            }
            catch { }
        }

        internal static void Error(string text)
        {
            try { MessageBoxW(IntPtr.Zero, text, Title, MB_OK | MB_ICONERROR | MB_TOPMOST); } catch { }
        }

        internal static bool AskYesNo(string text)
        {
            try { return MessageBoxW(IntPtr.Zero, text, Title, MB_YESNO | MB_ICONQUESTION | MB_TOPMOST) == IDYES; }
            catch { return false; }
        }

        internal static void OpenUrl(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex) { Log("open url failed " + ex.GetType().Name + ": " + ex.Message); }
        }

        // 界面资源（WinUI 主题）加载失败 = 这台机器的 Windows App Runtime 1.8 不完整。
        // 这种错占了外部机器启动失败的一大半，单独给一句人话 + 一键去装，别让人对着 XamlParseException 发呆。
        internal static bool CrashDialog(Exception ex, string stage)
        {
            string text = ex?.ToString() ?? "";
            bool runtime = text.Contains("themeresources")
                || text.Contains("Cannot locate resource")
                || text.Contains("ms-appx:///Microsoft.UI.Xaml");

            if (runtime)
            {
                bool open = AskYesNo("界面资源加载失败：这台电脑上的「Windows App Runtime 1.8」没装或不完整。\r\n\r\n"
                    + "本程序界面用 WinUI 3，需要先完整安装一次运行时（约 50 MB）。\r\n\r\n"
                    + "点「是」打开下载页，装完再双击本程序；点「否」退出。\r\n\r\n"
                    + "下载地址：" + RuntimeUrl);
                if (open) OpenUrl(RuntimeUrl);
                return true;
            }

            bool xaml = text.Contains("XamlParseException") || text.Contains("XAML parsing failed")
                || text.Contains("Cannot find a Resource")
                || text.Contains("找不到资源");
            if (xaml)
            {
                // XamlParseException 只是外层包装，单凭它不能断定是运行时还是 XBF 版本问题。
                // 先给用户真实错误摘要，并指向记录了完整堆栈/内部异常的日志，避免误导安装运行时。
                string detail = ex?.Message ?? "未知 XAML 错误";
                var inner = ex?.InnerException;
                if (inner != null) detail += "\r\n内部错误：" + inner.GetType().Name + ": " + inner.Message;
                if (detail.Length > 900) detail = detail.Substring(0, 900) + "…";
                bool open = AskYesNo("窗口创建失败，XAML 界面未能加载。\r\n\r\n"
                    + detail + "\r\n\r\n"
                    + "这条错误本身不能判断是运行时缺失、资源文件损坏还是界面版本不匹配。\r\n"
                    + "完整异常记录在程序目录的 log\\crash.log。请先确认解压了完整压缩包；若仍失败，把该日志发给作者。\r\n\r\n"
                    + "点「是」打开程序目录，点「否」退出。");
                if (open) OpenFolder(AppContext.BaseDirectory);
                return true;
            }

            bool openDir = AskYesNo("程序打不开（" + stage + "）。\r\n\r\n"
                + (ex?.Message ?? "未知错误") + "\r\n\r\n"
                + "具体信息已写入程序目录下的 log\\crash.log。\r\n\r\n"
                + "点「是」打开程序目录查看日志，点「否」退出。");
            if (openDir) OpenFolder(AppContext.BaseDirectory);
            return true;
        }

        internal static void OpenFolder(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) { Log("open folder failed " + ex.GetType().Name + ": " + ex.Message); }
        }

        [STAThread]
        private static void Main()
        {
            Log("main enter, exe=" + Environment.ProcessPath);

            // 自包含（WindowsAppSDKSelfContained）发布时运行时就在程序目录，不需要也不应该再挂框架包。
            bool selfContained = System.IO.File.Exists(
                System.IO.Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.dll"));
            Log("selfContained=" + selfContained);

            // 框架依赖发布时，连引导库都不在，说明程序目录不完整（只拷了 exe、被杀软拦了之类）。
            if (!selfContained && !System.IO.File.Exists(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.Bootstrap.dll")))
            {
                Error("无法启动：程序目录不完整，缺少 Microsoft.WindowsAppRuntime.Bootstrap.dll。\r\n\r\n"
                    + "请把压缩包整个解压出来再运行（不要只把 exe 拖出来），"
                    + "也不要把程序放进被杀毒软件隔离的目录。\r\n\r\n"
                    + "当前目录：" + AppContext.BaseDirectory);
                return;
            }

            // 0x00010008 = Windows App SDK 1.8。
            int hr = 0;
            try
            {
                if (!selfContained) hr = MddBootstrapInitialize(0x00010008u, null, default(PackageVersion));
            }
            catch (Exception ex)
            {
                hr = ex.HResult != 0 ? ex.HResult : -1;
                Log("bootstrap threw " + ex.GetType().Name + ": " + ex.Message);
            }
            Log("bootstrap hr=0x" + hr.ToString("X8"));

            if (hr != 0)
            {
                // 缺运行时是发出去以后最常见的启动失败，这里直接把解决办法和下载页一起给出来。
                bool open = AskYesNo("无法启动：这台电脑上没有安装 Windows App Runtime 1.8（或版本不匹配）。\r\n\r\n"
                    + "点「是」下载安装包，装完再双击本程序；点「否」退出。\r\n\r\n"
                    + "下载地址：" + RuntimeUrl + "\r\n"
                    + "（错误码 0x" + hr.ToString("X8") + "）");
                if (open)
                {
                    Log("open runtime download page");
                    OpenUrl(RuntimeUrl);
                }
                return;
            }

            try
            {
                Application.Start(p =>
                {
                    var ctx = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(ctx);
                    try
                    {
                        new App();
                    }
                    catch (Exception ex)
                    {
                        Log("app ctor failed " + ex.GetType().Name + ": " + ex.Message);
                        Error("界面初始化失败：\r\n\r\n" + ex.GetType().Name + "\r\n" + ex.Message
                            + "\r\n\r\n若反复出现，先确认已安装 Windows App Runtime 1.8（" + RuntimeUrl + "），\r\n再把程序目录下的 log\\crash.log 发给作者。");
                    }
                });
            }
            catch (Exception ex)
            {
                Log("start failed " + ex.GetType().Name + ": " + ex.Message);
                Error("界面初始化失败：\r\n\r\n" + ex.GetType().Name + "\r\n" + ex.Message
                    + "\r\n\r\n若反复出现，先确认已安装 Windows App Runtime 1.8（" + RuntimeUrl + "），\r\n再把程序目录下的 log\\crash.log 发给作者。");
            }
        }
    }
}
