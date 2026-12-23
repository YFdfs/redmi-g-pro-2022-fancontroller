using System;
using System.Runtime.InteropServices;

namespace FanUi.Services
{
    /// <summary>
    /// 独立显卡温度（NVML）。EC 的温度表里只有 CPU/主板，没有独显。
    /// 这里走 NVIDIA 驱动：nvml.dll 从 System32 加载，失败就返回 -1（界面显示 --）。
    /// 失败后每 10 秒才重试一次，避免驱动没就绪时反复加载。
    /// </summary>
    public static class NvmlTemp
    {
        private const int NVML_SUCCESS = 0;
        private const int NVML_TEMPERATURE_GPU = 0;

        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
        private static extern int NvmlInit();

        [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")]
        private static extern int NvmlShutdown();

        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
        private static extern int NvmlGetHandle(uint index, out IntPtr device);

        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")]
        private static extern int NvmlGetTemp(IntPtr device, int sensor, out uint celsius);

        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")]
        private static extern int NvmlGetPowerUsage(IntPtr device, out uint milliwatts);

        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerManagementLimit")]
        private static extern int NvmlGetPowerLimit(IntPtr device, out uint milliwatts);

        private static bool _tried;
        private static IntPtr _dev = IntPtr.Zero;
        private static DateTime _nextTry = DateTime.MinValue;

        public static string LastError = "";

        private static bool TryDevice()
        {
            if (_dev != IntPtr.Zero) return true;
            if (_tried && DateTime.UtcNow < _nextTry) return false;
            _tried = true;
            _nextTry = DateTime.UtcNow.AddSeconds(10);
            if (NvmlInit() != NVML_SUCCESS) { LastError = "nvmlInit 失败"; return false; }
            if (NvmlGetHandle(0, out _dev) != NVML_SUCCESS || _dev == IntPtr.Zero)
            {
                LastError = "找不到 NVIDIA 设备";
                _dev = IntPtr.Zero;
                return false;
            }
            return true;
        }

        /// <summary>返回显卡温度；不可用返回 -1。</summary>
        public static int ReadCelsius()
        {
            try
            {
                if (!TryDevice()) return -1;

                uint c;
                if (NvmlGetTemp(_dev, NVML_TEMPERATURE_GPU, out c) != NVML_SUCCESS)
                {
                    LastError = "nvmlDeviceGetTemperature 失败";
                    return -1;
                }
                LastError = "";
                return (int)c;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + " " + ex.Message;
                return -1;
            }
        }

        /// <summary>显卡整板功耗（W，NVML 返回毫瓦）；不可用返回 -1。</summary>
        public static double ReadPowerWatt()
        {
            try
            {
                if (!TryDevice()) return -1;
                uint mw;
                if (NvmlGetPowerUsage(_dev, out mw) != NVML_SUCCESS) return -1;
                return mw / 1000.0;
            }
            catch { return -1; }
        }

        /// <summary>显卡功耗上限（W）；不可用返回 -1。</summary>
        public static double ReadLimitWatt()
        {
            try
            {
                if (!TryDevice()) return -1;
                uint mw;
                if (NvmlGetPowerLimit(_dev, out mw) != NVML_SUCCESS) return -1;
                return mw / 1000.0;
            }
            catch { return -1; }
        }

        public static void Shutdown()
        {
            try { if (_dev != IntPtr.Zero) NvmlShutdown(); } catch { }
            _dev = IntPtr.Zero;
        }
    }
}
