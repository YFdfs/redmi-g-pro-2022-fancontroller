// FanHotkey.exe —— 硬件开关快捷键的提权监听器。
//
// GUI 是普通权限，它自己的低级键盘钩子（WH_KEYBOARD_LL）收不到「前台窗口是管理员权限」
// 时的按键（UIPI）。这个程序由计划任务以最高权限、用户登录时启动（不会弹 UAC），
// 装两个和 GUI 同款（复用 TpHotkey.cs）的低级键盘钩子 —— 提权进程的钩子能看到所有窗口的按键。
// 两个槽位：0 触控板锁（ui-settings.ini 的 tpHotkey/tpHotkeyMod）、
//           1 Win 键锁（winHotkey/winHotkeyMod）。
// 命中后通过命名管道请 FanService 翻转对应开关；GUI 进「硬件开关」页时会回读新状态
// （GUI 自己的钩子在 FanHotkey 在跑时不再触发，避免翻两次）。
//
// 设置变了（GUI 里重新录入快捷键）不用重启：每 0.8 秒看一眼 ui-settings.ini 的修改时间。
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FanUi.Services;

namespace FanHotkey
{
    internal static class Program
    {
        private const string PipeName = "RedmiGFanService";

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int x;
            public int y;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        private static readonly string[] Names = { "触控板锁", "Win 键锁" };

        private static string _iniPath;
        private static string _logPath;
        private static DateTime _stamp = DateTime.MinValue;
        private static bool _hasStamp;
        private static readonly int[] _vk = new int[2];
        private static readonly int[] _mods = new int[2];      // 配置里生效的组合
        private static TpHotkey[] _hooks;
        private static readonly AutoResetEvent[] _fire = { new AutoResetEvent(false), new AutoResetEvent(false) };
        private static readonly int[] _fireMods = new int[2];  // 触发那一刻的修饰键状态（诊断）

        private static void Main()
        {
            _iniPath = Path.Combine(AppContext.BaseDirectory, "ui-settings.ini");
            _logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                                    "RedmiFanService", "hotkey.log");
            Log("start user=" + Environment.UserName + " exe=" + Environment.ProcessPath);

            _hooks = new TpHotkey[2];
            for (int i = 0; i < 2; i++)
            {
                int slot = i;
                var h = new TpHotkey();
                if (!h.Install())
                {
                    Log("hook install FAILED slot=" + slot + " err=" + Marshal.GetLastWin32Error());
                    return;
                }
                // 钩子回调里只置信号，管道 IO 放到循环里做（回调里不能阻塞，否则整机键盘都跟着卡）
                h.Triggered += () => { _fireMods[slot] = TpHotkey.CurrentMods(); _fire[slot].Set(); };
                _hooks[slot] = h;
            }

            long lastCheck = 0;
            while (true)
            {
                if (Environment.TickCount64 - lastCheck >= 800)
                {
                    lastCheck = Environment.TickCount64;
                    try { LoadSettings(); } catch (Exception ex) { Log("LoadSettings: " + ex.Message); }
                }

                // 低级钩子的回调要靠这个线程抽消息时才会被调到
                while (PeekMessageW(out MSG m, IntPtr.Zero, 0, 0, 1)) { }   // PM_REMOVE

                for (int i = 0; i < 2; i++)
                    if (_fire[i].WaitOne(0)) DoToggle(i);

                Thread.Sleep(8);
            }
        }

        private static void LoadSettings()
        {
            if (!File.Exists(_iniPath)) return;
            var stamp = File.GetLastWriteTimeUtc(_iniPath);
            if (_hasStamp && stamp == _stamp) return;
            _hasStamp = true;
            _stamp = stamp;

            var vk = new int[2];
            var mods = new int[2];
            foreach (var raw in File.ReadAllLines(_iniPath))
            {
                var line = raw.Trim().TrimStart('\uFEFF');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line.Substring(0, eq).Trim();
                var val = line.Substring(eq + 1).Trim();
                if (key == "tpHotkey") int.TryParse(val, out vk[0]);
                else if (key == "tpHotkeyMod") int.TryParse(val, out mods[0]);
                else if (key == "winHotkey") int.TryParse(val, out vk[1]);
                else if (key == "winHotkeyMod") int.TryParse(val, out mods[1]);
            }

            for (int i = 0; i < 2; i++)
            {
                int v = vk[i], m = mods[i];
                if (v < 0 || v > 0xFF) v = 0;
                if (m < 0 || m > 15) m = 0;
                if (v == _vk[i] && m == _mods[i]) continue;

                _vk[i] = v;
                _mods[i] = m;
                _hooks[i].SetKey(_vk[i], _mods[i]);
                Log("hotkey[" + i + " " + Names[i] + "] set vk=0x" + _vk[i].ToString("X2") + " mods=" + _mods[i]
                    + (v == 0 || m == 0 ? " (cleared)" : " " + TpHotkey.Name(_vk[i], _mods[i])));
            }
        }

        private static void DoToggle(int slot)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                pipe.Connect(1500);
                var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var reader = new StreamReader(pipe, new UTF8Encoding(false));
                if (slot == 0)
                    writer.WriteLine("{\"op\":\"tp.toggle\",\"args\":{}}");
                else
                    writer.WriteLine("{\"op\":\"key.toggle\",\"args\":{\"sub\":2}}");
                string line = reader.ReadLine();
                Log("hotkey[" + slot + " " + Names[slot] + "] (mods=" + _fireMods[slot] + ") -> " + (line ?? "(no reply)"));
                try { reader.Dispose(); } catch { }
                try { writer.Dispose(); } catch { }
            }
            catch (Exception ex)
            {
                Log("hotkey[" + slot + "] call failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void Log(string msg)
        {
            try
            {
                var fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 262144) fi.Delete();
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath));
                File.AppendAllText(_logPath, DateTime.Now.ToString("MM-dd HH:mm:ss.fff") + " " + msg + "\r\n");
            }
            catch { }
        }
    }
}
