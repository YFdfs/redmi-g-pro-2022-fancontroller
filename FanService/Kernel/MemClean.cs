// =============================================================================================
//  MemClean.cs —— 内存清理
//
//  四项（对应 GUI 里的四个勾）：
//    1) 清空工作集        NtSetSystemInformation(SystemMemoryListInformation, MemoryEmptyWorkingSets)
//    2) 清空系统文件缓存  SetSystemFileCacheSize(-1,-1,0)
//    3) 清空备用内存列表  MemoryPurgeStandbyList（先清低优先级那段）
//    4) 清空已修改页列表  MemoryFlushModifiedList
//  需要管理员（服务进程是 LocalSystem，SeProfileSingleProcessPrivilege / SeIncreaseQuotaPrivilege）。
//  与 EC / 风扇完全无关，不碰任何端口。
// =============================================================================================
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FanService.Kernel
{
    internal static class MemClean
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool LookupPrivilegeValueW(string system, string name, out LUID luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
            ref TOKEN_PRIVILEGES newState, uint bufLen, IntPtr prevState, IntPtr retLen);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetSystemFileCacheSize(UIntPtr minimum, UIntPtr maximum, uint flags);

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int NtSetSystemInformationFn(int infoClass, ref int info, uint length);

        private const int SystemMemoryListInformation = 0x50;
        private const int MemoryEmptyWorkingSets = 2;
        private const int MemoryFlushModifiedList = 3;
        private const int MemoryPurgeStandbyList = 4;
        private const int MemoryPurgeLowPriorityStandbyList = 5;

        private static NtSetSystemInformationFn _ntSet;
        private static bool _privTried, _privOk;

        private static bool EnablePrivilege(string name)
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x0020 /*TOKEN_ADJUST_PRIVILEGES*/ | 0x0008 /*TOKEN_QUERY*/, out IntPtr hToken))
                return false;
            bool ok = false;
            if (LookupPrivilegeValueW(null, name, out LUID luid))
            {
                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = 0x00000002 // SE_PRIVILEGE_ENABLED
                };
                if (AdjustTokenPrivileges(hToken, false, ref tp, (uint)Marshal.SizeOf<TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero))
                    ok = Marshal.GetLastWin32Error() == 0;
            }
            CloseHandle(hToken);
            return ok;
        }

        private static bool EnsurePrivileges()
        {
            if (_privTried) return _privOk;
            _privTried = true;
            bool a = EnablePrivilege("SeProfileSingleProcessPrivilege");
            bool b = EnablePrivilege("SeIncreaseQuotaPrivilege");
            _privOk = a || b;
            return _privOk;
        }

        private static bool MemoryListCommand(int command)
        {
            if (_ntSet == null)
            {
                IntPtr nt = GetModuleHandleW("ntdll.dll");
                if (nt == IntPtr.Zero) return false;
                IntPtr p = GetProcAddress(nt, "NtSetSystemInformation");
                if (p == IntPtr.Zero) return false;
                _ntSet = (NtSetSystemInformationFn)Marshal.GetDelegateForFunctionPointer(p, typeof(NtSetSystemInformationFn));
            }
            int cmd = command;
            return _ntSet(SystemMemoryListInformation, ref cmd, 4) >= 0;
        }

        private static string FormatBytes(ulong bytes)
        {
            double b = bytes;
            if (b >= 1024.0 * 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:N2} GB", b / (1024.0 * 1024 * 1024));
            if (b >= 1024.0 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:N0} MB", b / (1024.0 * 1024));
            if (b >= 1024.0) return string.Format(CultureInfo.InvariantCulture, "{0:N0} KB", b / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:N0} B", b);
        }

        private static void StepResult(StringBuilder sb, string name, bool ok, ref MEMORYSTATUSEX prev, ref ulong sum)
        {
            Thread.Sleep(90);

            var cur = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            long delta = 0;
            if (GlobalMemoryStatusEx(ref cur))
            {
                delta = (long)cur.ullAvailPhys - (long)prev.ullAvailPhys;
                prev = cur;
            }

            sb.Append(name).Append(ok ? "：已清理" : "：失败");
            if (delta > 0)
            {
                sum += (ulong)delta;
                sb.Append(" +").Append(FormatBytes((ulong)delta));
            }
            sb.Append('　');
        }

        /// <summary>执行清理。返回释放的字节数（-1 = 读不到内存状态），detail = 逐项结果。</summary>
        public static long Run(bool workingSets, bool fileCache, bool standbyList, bool modifiedList, out string detail)
        {
            var sb = new StringBuilder();
            var before = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref before))
            {
                detail = "无法读取内存状态。";
                return -1;
            }

            bool priv = EnsurePrivileges();
            sb.Append(priv ? "权限：正常。" : "权限：不足，清备用列表/文件缓存会被系统拒绝。");
            sb.Append("  ");

            MEMORYSTATUSEX cur = before;
            ulong stepSum = 0;
            int done = 0;

            if (workingSets)
            {
                bool ok = MemoryListCommand(MemoryEmptyWorkingSets);
                if (ok) done++;
                StepResult(sb, "工作集", ok, ref cur, ref stepSum);
            }
            if (fileCache)
            {
                bool ok = SetSystemFileCacheSize(new UIntPtr(ulong.MaxValue), new UIntPtr(ulong.MaxValue), 0);
                if (ok) done++;
                StepResult(sb, "文件缓存", ok, ref cur, ref stepSum);
            }
            if (standbyList)
            {
                MemoryListCommand(MemoryPurgeLowPriorityStandbyList);
                bool ok = MemoryListCommand(MemoryPurgeStandbyList);
                if (ok) done++;
                StepResult(sb, "备用列表", ok, ref cur, ref stepSum);
            }
            if (modifiedList)
            {
                bool ok = MemoryListCommand(MemoryFlushModifiedList);
                if (ok) done++;
                StepResult(sb, "已修改页", ok, ref cur, ref stepSum);
            }

            EmptyWorkingSet(GetCurrentProcess());
            Thread.Sleep(120);

            long freed = 0;
            var after = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref after))
            {
                freed = (long)after.ullAvailPhys - (long)before.ullAvailPhys;
                sb.Append(string.Format(CultureInfo.InvariantCulture,
                    "占用 {0}% → {1}%，可用 {2} → {3}",
                    (int)before.dwMemoryLoad, (int)after.dwMemoryLoad,
                    FormatBytes(before.ullAvailPhys), FormatBytes(after.ullAvailPhys)));
            }

            if (done == 0) sb.Append("　（所有项目都被系统拒绝，请以管理员身份运行）");

            detail = sb.ToString();
            return freed > 0 ? freed : 0;
        }
    }
}
