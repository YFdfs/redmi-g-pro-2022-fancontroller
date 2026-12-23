using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FanUi.Services
{
    /// <summary>
    /// 逐个进程清工作集。
    ///
    /// 为什么不用 NtSetSystemInformation(MemoryEmptyWorkingSets)：那是一条**全局**命令，
    /// 内存管理器会把系统里所有进程（包括本程序自己）的工作集一次性清掉。调用期间整机
    /// 都在等内存管理器，本程序更是要把自己刚被清掉的页面全部从磁盘读回来 ——
    /// 表现就是「点一下清理，窗口直接未响应好几秒」。
    ///
    /// 这里改成自己枚举进程、一个一个调用 EmptyWorkingSet，跳过系统关键进程和自己，
    /// 每清几个让出一下 CPU，既不会冻住界面，也不会把磁盘瞬间打满。
    /// </summary>
    public static class MemTrim
    {
        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        // 这些进程的工作集不能动：要么是内核/会话关键进程，要么清掉会让桌面明显闪一下
        private static readonly string[] Skip =
        {
            "Idle", "System", "Registry", "Memory Compression", "Secure System",
            "csrss", "wininit", "winlogon", "services", "lsass", "smss",
            "fontdrvhost", "dwm", "sihost", "ctfmon", "explorer",
            "REDMI G PRO 2022 FanController"
        };

        /// <summary>把自己的工作集也压回去（程序收进托盘 / 启动稳定后调用，页会被挤到页面文件里，
        /// 下次需要时再从磁盘读回来，所以只在不怎么交互的时候做）。</summary>
        public static void TrimSelf()
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, false);
                GC.WaitForPendingFinalizers();
                using (var me = Process.GetCurrentProcess())
                {
                    EmptyWorkingSet(me.Handle);
                }
            }
            catch { }
        }

        /// <summary>清理工作集。返回实际清掉的进程数。</summary>
        public static int TrimAll(int minMb = 40)
        {
            int done = 0;
            int self = -1;
            try { self = Process.GetCurrentProcess().Id; } catch { }

            Process[] all;
            try { all = Process.GetProcesses(); } catch { return 0; }

            foreach (var p in all)
            {
                try
                {
                    if (p.Id == self) continue;
                    string name = p.ProcessName;
                    if (Array.IndexOf(Skip, name) >= 0) continue;
                    if (p.WorkingSet64 < (long) minMb * 1024 * 1024) continue;

                    IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        if (EmptyWorkingSet(h)) done++;
                    }
                    finally { CloseHandle(h); }

                    // 每 8 个让一下，别让磁盘队列瞬间打满（否则别的程序会一起变卡）
                    if ((done & 7) == 0) Thread.Sleep(8);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            return done;
        }
    }
}
