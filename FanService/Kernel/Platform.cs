// =============================================================================================
//  Platform.cs —— 平台判定（锐龙版 / 酷睿版）
//
//  锐龙版（Redmi G 2022 AMD）：EC 读写走 PawnIO 端口 I/O，功耗墙走 Ryzen SMU，
//    温度/转速也从 EC 里读。整台机器的风扇曲线、手动档位、功耗上限都建立在这条链路上。
//
//  酷睿版（同模具 i7-12650H）：固件只开放了 Bitland WMI（root\wmi → MICommonInterface），
//    能读风扇转速和温度（命令 9）、能切性能模式（8）、按键锁（10）、显卡模式（11），
//    但没有已知的 EC 读写入口 —— 参考实现 redmi-helper 也明确写了「固件很可能没有开放」。
//    所以酷睿版走「只监控 + 模式切换」这一套，风扇相关功能整体关掉。
//
//  自测：设环境变量 FANUI_FORCE_INTEL=1 / 0 可以在任意机器上强制走某一套。
// =============================================================================================
using System;
using Microsoft.Win32;

namespace FanService.Kernel
{
    public static class Platform
    {
        private static int _intel = -1;
        private static string _vendor = "";
        private static string _cpu = "";

        /// <summary>是不是酷睿版（Intel）平台。</summary>
        public static bool IsIntel
        {
            get
            {
                if (_intel < 0) _intel = Detect() ? 1 : 0;
                return _intel == 1;
            }
        }

        /// <summary>CPU 型号字符串，诊断用。</summary>
        public static string CpuName
        {
            get
            {
                if (_cpu.Length == 0) ReadCpu();
                return _cpu.Length == 0 ? "未知 CPU" : _cpu;
            }
        }

        /// <summary>平台名，界面上显示用。</summary>
        public static string Name => IsIntel ? "酷睿版（Intel）" : "锐龙版（AMD）";

        /// <summary>这个平台能不能控风扇（酷睿版没有可用的 EC 写入口）。</summary>
        public static bool FanControlSupported => !IsIntel;

        private static void ReadCpu()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (k == null) return;
                    _vendor = (k.GetValue("VendorIdentifier") as string) ?? "";
                    _cpu = ((k.GetValue("ProcessorNameString") as string) ?? "").Trim();
                }
            }
            catch { }
        }

        private static bool Detect()
        {
            string env = Environment.GetEnvironmentVariable("FANUI_FORCE_INTEL");
            if (env == "1") return true;
            if (env == "0") return false;

            ReadCpu();
            return _vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
