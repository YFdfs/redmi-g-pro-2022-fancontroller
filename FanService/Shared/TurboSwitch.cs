using System;
using System.Runtime.InteropServices;

namespace FanUi.Services
{
    /// <summary>
    /// CPU 睿频开关：改的是 Windows 电源选项里隐藏的「处理器性能提升模式」
    /// （SUB_PROCESSOR / PERFBOOSTMODE），插电和电池两套值一起改，立刻生效，不需要驱动。
    /// 0 = 已禁用，1 = 已启用（2 = 积极、3 = 高效…都算启用）。
    /// </summary>
    internal static class TurboSwitch
    {
        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        // 不能是 readonly：PowerRead/Write*ValueIndex 要按 ref 传
        private static Guid SubProcessor = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        private static Guid PerfBoostMode = new Guid("be337238-0d82-4146-a960-4f3749d470c7");

        /// <summary>记住"开着"时原本用的值（一般是 2 = 积极），关掉再开能还原成一样的。</summary>
        public static int OnValue { get; private set; } = 2;

        private static bool ActiveScheme(out Guid g)
        {
            g = Guid.Empty;
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr p) != 0) return false;
            g = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
            LocalFree(p);
            return true;
        }

        /// <summary>1 = 睿频开着，0 = 已关，-1 = 读不到（按当前是插电还是电池分开读）。</summary>
        public static int Get()
        {
            try
            {
                if (!ActiveScheme(out Guid g)) return -1;
                bool battery = GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;
                uint r = battery
                    ? PowerReadDCValueIndex(IntPtr.Zero, ref g, ref SubProcessor, ref PerfBoostMode, out uint v)
                    : PowerReadACValueIndex(IntPtr.Zero, ref g, ref SubProcessor, ref PerfBoostMode, out v);
                if (r != 0) return -1;
                if (v != 0) OnValue = (int)v;
                return v == 0 ? 0 : 1;
            }
            catch { return -1; }
        }

        public static bool Set(bool on)
        {
            try
            {
                if (!ActiveScheme(out Guid g)) return false;
                uint v = on ? (uint)Math.Max(1, OnValue) : 0u;
                bool ok = PowerWriteACValueIndex(IntPtr.Zero, ref g, ref SubProcessor, ref PerfBoostMode, v) == 0
                        & PowerWriteDCValueIndex(IntPtr.Zero, ref g, ref SubProcessor, ref PerfBoostMode, v) == 0;
                PowerSetActiveScheme(IntPtr.Zero, ref g);
                return ok;
            }
            catch { return false; }
        }
    }
}
