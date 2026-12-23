using System;
using System.Runtime.InteropServices;

namespace FanUi.Services
{
    /// <summary>
    /// 全局键盘钩子（WH_KEYBOARD_LL）：只做两件事 ——
    /// ① 录制：用户点「录入快捷键」后，抓下一次「修饰键 + 主键」的组合；
    /// ② 命中：同样的组合再次按下时回调。
    ///
    /// 关于 Fn：这台机器的 Fn 在 EC/BIOS 层就被吃掉了，Windows 完全收不到
    /// （实测按 Fn+L 只有一条 vk=0x4C 的记录，没有 Fn 的 keydown）。
    /// 所以没法要求「必须按 Fn」——只能要求 Ctrl / Alt / Shift / Win 之一，
    /// 否则录下来的裸字母键平时打字就会误触发。
    /// </summary>
    public sealed class TpHotkey : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        public const int ModCtrl = 1;
        public const int ModAlt = 2;
        public const int ModShift = 4;
        public const int ModWin = 8;

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private IntPtr _hook = IntPtr.Zero;
        private HookProc _proc;          // 必须留引用，否则 GC 之后回调直接崩

        /// <summary>录下来的主键虚拟键码；0 = 未设置。</summary>
        public int KeyCode { get; private set; }

        /// <summary>录下来的修饰键组合（ModCtrl|ModAlt|ModShift|ModWin）；0 = 未设置。</summary>
        public int ModMask { get; private set; }

        /// <summary>true 时下一次按键被「吃掉」当作录制结果，不再向下传递。</summary>
        public bool Capturing { get; private set; }

        /// <summary>录制完成（参数为虚拟键码；修饰键在 ModMask 里）。</summary>
        public event Action<int> Captured;

        /// <summary>录到了一个没有任何修饰键的裸键，不算数（参数为虚拟键码）。</summary>
        public event Action<int> BareKey;

        /// <summary>设好的组合被按下。</summary>
        public event Action Triggered;

        public bool Installed => _hook != IntPtr.Zero;

        public bool Install()
        {
            if (_hook != IntPtr.Zero) return true;
            try
            {
                _proc = OnHook;
                _hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, GetModuleHandleW(null), 0);
                return _hook != IntPtr.Zero;
            }
            catch { return false; }
        }

        public void SetKey(int vk, int mods)
        {
            KeyCode = vk < 0 ? 0 : vk;
            ModMask = mods < 0 ? 0 : mods;
        }

        // 三个热键各用一个 TpHotkey 实例（同一线程各挂一个低级钩子）。
        // 录制某个实例时，其它实例不许把这次按键当成自己的热键触发。
        private static TpHotkey s_capturing;

        public void BeginCapture() { Capturing = true; s_capturing = this; }
        public void CancelCapture() { Capturing = false; if (ReferenceEquals(s_capturing, this)) s_capturing = null; }

        private static bool IsModifier(uint vk)
        {
            switch (vk)
            {
                case 0x10: // Shift
                case 0x11: // Ctrl
                case 0x12: // Alt
                case 0x5B: // Win
                case 0x5C: // Win
                case 0xA0: case 0xA1: // L/R Shift
                case 0xA2: case 0xA3: // L/R Ctrl
                case 0xA4: case 0xA5: // L/R Alt
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>此刻按住的修饰键组合。</summary>
        public static int CurrentMods()
        {
            int m = 0;
            if ((GetAsyncKeyState(0x11) & 0x8000) != 0) m |= ModCtrl;
            if ((GetAsyncKeyState(0x12) & 0x8000) != 0) m |= ModAlt;
            if ((GetAsyncKeyState(0x10) & 0x8000) != 0) m |= ModShift;
            if (((GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) != 0) m |= ModWin;
            return m;
        }

        private IntPtr OnHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0)
                {
                    int msg = (int)wParam;
                    if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                    {
                        var d = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                        uint vk = d.vkCode;

                        if (Capturing && !IsModifier(vk))
                        {
                            int mods = CurrentMods();
                            if (mods == 0)
                            {
                                // 裸键：录它没意义（打字就会误触发），继续等
                                BareKey?.Invoke((int)vk);
                                return (IntPtr)1;
                            }

                            Capturing = false;
                            if (ReferenceEquals(s_capturing, this)) s_capturing = null;
                            KeyCode = (int)vk;
                            ModMask = mods;
                            Captured?.Invoke((int)vk);
                            return (IntPtr)1;   // 吃掉这次按键，别让它落到别的窗口里
                        }

                        // 别的实例正在录制：这一下不算任何人的热键
                        if (!Capturing && s_capturing != null && !ReferenceEquals(s_capturing, this))
                            return CallNextHookEx(_hook, nCode, wParam, lParam);

                        if (!Capturing && KeyCode != 0 && vk == (uint)KeyCode)
                        {
                            if ((CurrentMods() & ModMask) == ModMask)
                                Triggered?.Invoke();
                        }
                    }
                }
            }
            catch { }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        /// <summary>组合 → 显示用的名字。</summary>
        public static string Name(int vk, int mods)
        {
            if (vk <= 0 || mods == 0) return "未设置";
            var sb = new System.Text.StringBuilder();
            if ((mods & ModCtrl) != 0) sb.Append("Ctrl + ");
            if ((mods & ModAlt) != 0) sb.Append("Alt + ");
            if ((mods & ModShift) != 0) sb.Append("Shift + ");
            if ((mods & ModWin) != 0) sb.Append("Win + ");
            sb.Append(KeyName(vk));
            return sb.ToString();
        }

        /// <summary>单个主键的名字（不带修饰键前缀）。</summary>
        public static string KeyNameOf(int vk) => KeyName(vk);

        private static string KeyName(int vk)
        {
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);        // F1..F24
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();     // 0..9
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();     // A..Z
            switch (vk)
            {
                case 0x20: return "空格";
                case 0x0D: return "回车";
                case 0x1B: return "Esc";
                case 0x09: return "Tab";
                case 0x25: return "←";
                case 0x26: return "↑";
                case 0x27: return "→";
                case 0x28: return "↓";
                case 0x2C: return "PrintScreen";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0xAD: return "静音";
                case 0xAE: return "音量-";
                case 0xAF: return "音量+";
                case 0xB0: return "下一曲";
                case 0xB1: return "上一曲";
                case 0xB3: return "播放/暂停";
                case 0xA6: return "浏览器后退";
                case 0xA7: return "浏览器前进";
                case 0x5D: return "菜单键";
                case 0xBA: return ";";
                case 0xBB: return "=";
                case 0xBC: return ",";
                case 0xBD: return "-";
                case 0xBE: return ".";
                case 0xBF: return "/";
                case 0xC0: return "`";
                case 0xDB: return "[";
                case 0xDC: return "\\";
                case 0xDD: return "]";
                case 0xDE: return "'";
                default: return "键码 0x" + vk.ToString("X2");
            }
        }

        public void Dispose()
        {
            try
            {
                if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            }
            catch { }
            _hook = IntPtr.Zero;
            _proc = null;
        }
    }
}
