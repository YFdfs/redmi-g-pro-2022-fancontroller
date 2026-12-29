// =============================================================================================
//  PlatformInfo.cs —— 界面侧的平台判定
//
//  服务端有一份 FanService.Kernel.Platform（只在 Direct 构建里编进界面进程），但 Service
//  构建的界面只有一个管道代理，拿不到那个类型。界面只需要知道「是不是酷睿版」来决定显不
//  显示功耗上限 / 风扇模式两张卡，所以这里用同样的判定逻辑单独读一次注册表。
// =============================================================================================
using System;
using Microsoft.Win32;

namespace FanUi.Services
{
    public static class PlatformInfo
    {
        private static int _intel = -1;

        public static bool IsIntel
        {
            get
            {
                if (_intel < 0) _intel = Detect() ? 1 : 0;
                return _intel == 1;
            }
        }

        private static bool Detect()
        {
            string env = Environment.GetEnvironmentVariable("FANUI_FORCE_INTEL");
            if (env == "1") return true;
            if (env == "0") return false;

            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (k == null) return false;
                    string vendor = (k.GetValue("VendorIdentifier") as string) ?? "";
                    return vendor.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }
    }
}
