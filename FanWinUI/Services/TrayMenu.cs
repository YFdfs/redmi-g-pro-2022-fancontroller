using System;
using System.Runtime.InteropServices;

namespace FanUi.Services
{
    /// <summary>
    /// 原生托盘右键菜单：用 Win32 弹出菜单贴在鼠标处，主窗口隐藏时也能弹。
    /// 返回被点中的命令 id（0 = 取消）。
    /// </summary>
    public static class TrayMenu
    {
        private const uint MF_STRING = 0x0000;
        private const uint MF_SEPARATOR = 0x0800;
        private const uint MF_CHECKED = 0x0008;
        private const uint MF_POPUP = 0x0010;
        private const uint MF_GRAYED = 0x0001;
        private const uint MF_DISABLED = 0x0002;
        // 去掉左侧给勾选标记预留的那一列空白：菜单整体窄一截，文字左边界也对齐了
        private const int MIM_STYLE = 0x00000001;
        private const int MIM_APPLYTOSUBMENUS = unchecked((int)0x80000000);
        private const int MNS_NOCHECK = unchecked((int)0x80000000);
        private const uint TPM_RETURNCMD = 0x0100;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_NONOTIFY = 0x0080;
        private const uint WM_NULL = 0x0000;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MENUINFO
        {
            public int cbSize;
            public int fMask;
            public int dwStyle;
            public int cyMax;
            public IntPtr hbrBack;
            public int dwContextHelpID;
            public IntPtr dwMenuData;
        }

        [DllImport("user32.dll")]
        private static extern bool SetMenuInfo(IntPtr hMenu, ref MENUINFO info);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(IntPtr hMenu, uint flags, UIntPtr id, string text);

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern int TrackPopupMenu(IntPtr hMenu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr PostMessage(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName,
            uint dwStyle, int x, int y, int w, int h, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        // 专门用来「抢前台 / 当菜单 owner」的不可见窗口。不能拿主窗口去抢前台——
        // 那会把已经打开、但不在最前面的主窗口拽到最前面。
        // 只在第一次弹菜单时建（WS_POPUP、0×0、不 Show），整个进程复用。
        private static IntPtr _menuOwner;

        private static IntPtr MenuOwner()
        {
            if (_menuOwner == IntPtr.Zero)
            {
                _menuOwner = CreateWindowEx(0, "STATIC", "", 0x80000000 /* WS_POPUP */,
                                            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }
            return _menuOwner;
        }

        public static int Show(IntPtr owner, int presetMode, int perfMode, string memHint = null)
        {
            // 风扇模式：显示顺序与档位编号解耦（0 安静 1 性能 2 自定义）
            string[] fanNames = { "安静（EC）", "性能", "自定义" };
            int[] fanModes = { 0, 1, 2 };
            string fanNow = "—";
            for (int i = 0; i < fanModes.Length; i++)
                if (fanModes[i] == presetMode) fanNow = fanNames[i];
            string[] perfNames = { "静谧", "均衡", "极速", "狂派" };
            string perfNow = (perfMode >= 0 && perfMode < perfNames.Length) ? perfNames[perfMode] : "—";

            IntPtr menu = CreatePopupMenu();
            IntPtr fanMenu = CreatePopupMenu();
            IntPtr perfMenu = CreatePopupMenu();
            try
            {
                // 必须在 AppendMenu 之前设，才能在布局时生效（找不到勾选列就按窄的排）
                var mi = new MENUINFO
                {
                    cbSize = Marshal.SizeOf(typeof(MENUINFO)),
                    fMask = MIM_STYLE | MIM_APPLYTOSUBMENUS,
                    dwStyle = MNS_NOCHECK
                };
                SetMenuInfo(menu, ref mi);
                SetMenuInfo(fanMenu, ref mi);
                SetMenuInfo(perfMenu, ref mi);

                AppendMenuW(menu, MF_STRING, (UIntPtr)1, "显示主窗口");
                AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);

                // 风扇模式 / 性能模式都做成二级菜单：父项右侧显示当前值，展开后当前项打 ✓
                // （没有勾选列了，\t 后面的文字是右对齐）
                AppendMenuW(menu, MF_POPUP, (UIntPtr)perfMenu, "性能模式\t" + perfNow);
                for (int i = 0; i < perfNames.Length; i++)
                    AppendMenuW(perfMenu, MF_STRING, (UIntPtr)(20 + i), perfNames[i] + (perfMode == i ? "\t\u2713" : ""));

                AppendMenuW(menu, MF_POPUP, (UIntPtr)fanMenu, "风扇模式\t" + fanNow);
                for (int i = 0; i < fanNames.Length; i++)
                    AppendMenuW(fanMenu, MF_STRING, (UIntPtr)(10 + fanModes[i]), fanNames[i] + (presetMode == fanModes[i] ? "\t\u2713" : ""));

                AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenuW(menu, MF_STRING, (UIntPtr)2, "清理内存");
                // 「清理内存」下面挂一行灰字，直接显示还剩多少内存（不可点，文字与上面左对齐）
                if (!string.IsNullOrEmpty(memHint))
                    AppendMenuW(menu, MF_STRING | MF_GRAYED | MF_DISABLED, UIntPtr.Zero, memHint);
                AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                AppendMenuW(menu, MF_STRING, (UIntPtr)99, "退出程序");

                if (!GetCursorPos(out POINT pt)) { pt.X = 0; pt.Y = 0; }

                // 必须先抢前台，否则点菜单外面时菜单不会消失。
                // 但抢前台的必须是这个隐藏窗口，而不是主窗口（主窗口会被拽到最前面）。
                IntPtr fgOwner = MenuOwner();
                if (fgOwner == IntPtr.Zero) fgOwner = owner;   // 极少见：建窗口失败，退回旧行为
                SetForegroundWindow(fgOwner);
                int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY,
                                         pt.X, pt.Y, 0, fgOwner, IntPtr.Zero);
                PostMessage(fgOwner, WM_NULL, IntPtr.Zero, IntPtr.Zero);
                return cmd;
            }
            finally
            {
                DestroyMenu(menu);   // 子菜单是它的子对象，会一起销毁
            }
        }
    }
}
