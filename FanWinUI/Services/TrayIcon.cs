using System;
using System.Runtime.InteropServices;

namespace FanUi.Services
{
    /// <summary>
    /// 最小托盘图标：直接调 Shell_NotifyIcon + SetWindowSubclass，不依赖 WinForms
    /// （WinUI 项目里引用 WinForms 会触发 WPF 的 markup 编译器，MC6000）。
    /// </summary>
    public sealed class TrayIcon : IDisposable
    {
        private const int WM_TRAY = 0x0400 + 1024;
        private const int WM_TRAY_READD = WM_TRAY + 1;   // 内部：延迟重试重新注册
        private const int NIM_ADD = 0;
        private const int NIM_MODIFY = 1;
        private const int NIM_DELETE = 2;
        private const int NIF_MESSAGE = 1;
        private const int NIF_ICON = 2;
        private const int NIF_TIP = 4;
        private const int NIF_INFO = 0x10;
        private const int NIIF_INFO = 0x1;
        private const int NIIF_WARNING = 0x2;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
        }

        // 气泡通知用的完整版结构：前面字段与上面的精简版完全一致，只是补齐到
        // NOTIFYICONDATAW 的真实大小。ADD/MODIFY 仍走精简版（cbSize 保持原值，
        // 不影响现有图标注册），只有弹气泡这一次用完整版。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATA_FULL
        {
            public int cbSize;
            public IntPtr hWnd;
            public int uID;
            public int uFlags;
            public int uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public int dwState;
            public int dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public int uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public int dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA_FULL data);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessageW(string name);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
        [DllImport("user32.dll")] private static extern IntPtr LoadIcon(IntPtr hinst, IntPtr name);

        private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id, IntPtr data);

        [DllImport("comctl32.dll")]
        private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private NOTIFYICONDATA _data;
        private IntPtr _icon;
        private IntPtr _hwnd;
        private bool _added;
        private SubclassProc _proc;     // 必须保留引用，否则 GC 回收后回调野指针

        // explorer 重启会广播 TaskbarCreated，托盘区被重建、所有 NIM_ADD 全部失效。
        // 必须收到这条消息后重新 NIM_ADD，否则图标永久消失（只有进程重启才回来）。
        private uint _taskbarCreated;

        public event Action DoubleClick;
        public event Action RightClick;

        public bool Create(IntPtr hwnd, string tip, string iconPath)
        {
            _hwnd = hwnd;

            _icon = LoadImage(IntPtr.Zero, iconPath, 1 /*IMAGE_ICON*/, 16, 16, 0x10 /*LR_LOADFROMFILE*/);
            if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, new IntPtr(32512));   // IDI_APPLICATION

            _data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA)),
                hWnd = hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAY,
                hIcon = _icon,
                szTip = tip
            };

            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");

            _added = Shell_NotifyIcon(NIM_ADD, ref _data);

            _proc = OnSubclass;
            SetWindowSubclass(hwnd, _proc, new IntPtr(1), IntPtr.Zero);
            return _added;
        }

        private IntPtr OnSubclass(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data)
        {
            if (_taskbarCreated != 0 && msg == _taskbarCreated)
            {
                // explorer 重启：托盘区被重建，之前的图标全部作废，必须重新 NIM_ADD。
                ReAdd();

                // 新 explorer 刚起来时托盘可能还没准备好，NIM_ADD 会失败。稍后补两次。
                RetryReAdd(hWnd, 1200);
                RetryReAdd(hWnd, 4000);
                return IntPtr.Zero;
            }

            if (msg == WM_TRAY_READD)
            {
                ReAdd();
                return IntPtr.Zero;
            }

            if (msg == WM_TRAY)
            {
                int evt = (int)(long)lParam & 0xFFFF;
                if (evt == WM_LBUTTONDBLCLK) DoubleClick?.Invoke();
                else if (evt == WM_RBUTTONUP) RightClick?.Invoke();
                return IntPtr.Zero;
            }
            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        private static void RetryReAdd(IntPtr hWnd, int delayMs)
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(delayMs);
                    PostMessage(hWnd, WM_TRAY_READD, IntPtr.Zero, IntPtr.Zero);
                }
                catch { }
            });
        }

        /// <summary>重新向任务栏注册图标（explorer 重启后用）。</summary>
        public bool ReAdd()
        {
            if (_hwnd == IntPtr.Zero) return false;
            _data.hWnd = _hwnd;
            _data.hIcon = _icon;
            _added = Shell_NotifyIcon(NIM_ADD, ref _data);
            if (_added) Shell_NotifyIcon(NIM_MODIFY, ref _data);
            return _added;
        }

        /// <summary>
        /// 托盘气泡通知。参数换成 Windows 10 以后是套通知中心的 toast，
        /// 点一下会消失，不必做重试。
        /// </summary>
        public void Notify(string title, string text)
        {
            if (!_added || _hwnd == IntPtr.Zero) return;
            try
            {
                var d = new NOTIFYICONDATA_FULL
                {
                    cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA_FULL)),
                    hWnd = _hwnd,
                    uID = 1,
                    uFlags = NIF_INFO,
                    uCallbackMessage = WM_TRAY,
                    hIcon = _icon,
                    szTip = "",
                    szInfo = text ?? "",
                    szInfoTitle = title ?? "",
                    uTimeoutOrVersion = 10000,
                    dwInfoFlags = NIIF_INFO
                };
                Shell_NotifyIcon(NIM_MODIFY, ref d);
            }
            catch { }
        }

        public void UpdateTip(string tip)
        {
            if (!_added) return;
            _data.szTip = tip;
            Shell_NotifyIcon(NIM_MODIFY, ref _data);
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero && _proc != null)
            {
                RemoveWindowSubclass(_hwnd, _proc, new IntPtr(1));
                _hwnd = IntPtr.Zero;
            }

            if (_added)
            {
                Shell_NotifyIcon(NIM_DELETE, ref _data);
                _added = false;
            }

            if (_icon != IntPtr.Zero)
            {
                DestroyIcon(_icon);
                _icon = IntPtr.Zero;
            }
        }
    }
}
