using System;
using System.Management;
using System.Threading;

namespace FanUi.Services
{
    /// <summary>
    /// 代工厂 Bitland 的 BIOS/EC WMI 接口：root\wmi → MICommonInterface.MiInterface。
    /// 输入输出都是 32 字节：byte[1] = 0xFA 读 / 0xFB 写，byte[3] = 命令号，
    /// byte[4] = 参数/返回值，byte[6] = 部分命令的值；返回 byte[1] == 128 表示成功。
    /// 本机实测命令 8 = 性能模式（静谧 2 / 均衡 1 / 极速 3 / 狂派 4）。
    /// 需要管理员权限，否则枚举实例会报 Access denied。
    /// </summary>
    internal static class MiWmi
    {
        public const byte CmdPerf = 8;
        public const byte CmdKeys = 10;
        public const byte CmdGpu = 11;
        public const byte CmdFanTemp = 9;      // 只读：风扇转速 + 温度（Tailcoil/redmi-g-wmi 的 FN_FAN_TEMP）

        public const byte KeyTouchpad = 0;
        public const byte KeyWinKey = 2;

        public static readonly string[] ModeNames = { "静谧", "均衡", "极速", "狂派" };
        // 命令 8 的取值顺序和界面顺序不同：静谧=2、均衡=1、极速=3、狂派=4
        private static readonly byte[] ModeValues = { 2, 1, 3, 4 };

        private static readonly object Gate = new object();
        private static ManagementObject _inst;
        private static bool _dead;

        private static ManagementObject Ensure()
        {
            if (_inst != null) return _inst;
            if (_dead) return null;
            try
            {
                using (var mc = new ManagementClass(@"root\wmi", "MICommonInterface", null))
                {
                    foreach (ManagementObject o in mc.GetInstances())
                    {
                        _inst = o;
                        break;
                    }
                }
            }
            catch
            {
                _dead = true;
            }
            if (_inst == null) _dead = true;
            return _inst;
        }

        /// <summary>接口是否可用（管理员 + 本机是 Bitland 方案）。</summary>
        public static bool Available
        {
            get { lock (Gate) { return Ensure() != null; } }
        }

        private static byte[] Call(byte op, byte fn, byte b4, byte b6)
        {
            lock (Gate)
            {
                var inst = Ensure();
                if (inst == null) return null;
                try
                {
                    var b = new byte[32];
                    b[1] = op;
                    b[3] = fn;
                    b[4] = b4;
                    b[6] = b6;
                    using (ManagementBaseObject ip = inst.GetMethodParameters("MiInterface"))
                    {
                        ip["InData"] = b;
                        using (ManagementBaseObject outp = inst.InvokeMethod("MiInterface", ip, null))
                        {
                            if (outp == null) return null;
                            return outp["OutData"] as byte[];
                        }
                    }
                }
                catch
                {
                    return null;
                }
            }
        }

        /// <summary>读当前性能模式序号（0 静谧 / 1 均衡 / 2 极速 / 3 狂派）；读不到返回 -1。</summary>
        public static int GetMode()
        {
            byte[] r = Call(0xFA, CmdPerf, 0, 0);
            if (r == null || r.Length < 16 || r[1] != 128) return -1;
            return Array.IndexOf(ModeValues, r[4]);
        }

        /// <summary>写性能模式，写完回读确认；返回是否真的生效。</summary>
        public static bool SetMode(int idx)
        {
            if (idx < 0 || idx >= ModeValues.Length) return false;
            Call(0xFB, CmdPerf, ModeValues[idx], 0);
            Thread.Sleep(280);
            return GetMode() == idx;
        }

        // ---------------- 功能 9：风扇转速 + 温度（只读、无参数；来自 redmi-g-wmi 驱动的 FN_FAN_TEMP） ----------------
        // 返回的 32 字节：data0 = u16 风扇2 RPM，data1 = u32 风扇1 RPM，data2 = u32 CPU°C，data3 = u32 GPU°C。
        public static bool GetFanTemp(out int fan1, out int fan2, out int cpuTemp, out int gpuTemp)
        {
            fan1 = fan2 = cpuTemp = gpuTemp = -1;
            byte[] r = Call(0xFA, CmdFanTemp, 0, 0);
            if (r == null || r.Length < 18 || r[1] != 128) return false;
            fan2 = r[4] | (r[5] << 8);
            fan1 = r[6] | (r[7] << 8) | (r[8] << 16) | (r[9] << 24);
            cpuTemp = r[10] | (r[11] << 8) | (r[12] << 16) | (r[13] << 24);
            gpuTemp = r[14] | (r[15] << 8) | (r[16] << 16) | (r[17] << 24);
            return cpuTemp > 0 && cpuTemp < 130;
        }

        // ---------------- 显卡模式：0 混合 / 1 独显直连（写完要重启才生效） ----------------

        /// <summary>读当前**实际生效**的显卡模式（0 混合 / 1 直连），失败 -1。</summary>
        public static int GetGpuMode()
        {
            byte[] r = Call(0xFA, CmdGpu, 0, 0);
            if (r == null || r.Length < 16 || r[1] != 128 || r[4] > 1) return -1;
            return r[4];
        }

        /// <summary>写显卡模式；返回命令是否被接受（是否真的生效要重启后回读）。</summary>
        public static bool SetGpuMode(int mode)
        {
            if (mode < 0 || mode > 1) return false;
            byte[] r = Call(0xFB, CmdGpu, (byte)mode, 0);
            return r != null && r.Length >= 2 && r[1] == 128;
        }

        // ---------------- 按键锁：子号 0 触控板 / 2 Win 键，值在 byte[6] ----------------

        /// <summary>读某个锁；1 = 已锁定，0 = 未锁，-1 = 读不到。</summary>
        public static int GetKey(byte sub)
        {
            byte[] r = Call(0xFA, CmdKeys, sub, 0);
            if (r == null || r.Length < 16 || r[1] != 128) return -1;
            return r[6] == 1 ? 1 : 0;
        }

        public static bool SetKey(byte sub, bool locked)
        {
            byte[] r = Call(0xFB, CmdKeys, sub, (byte)(locked ? 1 : 0));
            return r != null && r.Length >= 2 && r[1] == 128;
        }
    }
}
