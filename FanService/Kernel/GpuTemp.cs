// =============================================================================================
//  GpuTemp.cs —— NVIDIA 显卡温度（NVML）。失败返回 -1。
//  只是给「取温来源 = GPU / 两者取大」这一路用；读不到就当作没有这个来源。
// =============================================================================================
using System;
using System.Runtime.InteropServices;

namespace FanService.Kernel
{
    internal static class GpuTemp
    {
        private const int NvmlTemperatureGpu = 0;

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlInit_v2();

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetCount_v2(out uint count);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);

        private static bool _ready;
        private static IntPtr _dev;
        private static DateTime _nextTry = DateTime.MinValue;
        private static int _cached = -1;
        private static DateTime _cachedAt = DateTime.MinValue;

        public static int ReadCelsius()
        {
            DateTime now = DateTime.UtcNow;
            if (_cachedAt != DateTime.MinValue && (now - _cachedAt).TotalMilliseconds < 900)
                return _cached;

            if (!_ready)
            {
                if (now < _nextTry) return -1;
                _nextTry = now.AddSeconds(10);
                try
                {
                    if (nvmlInit_v2() != 0) return -1;
                    if (nvmlDeviceGetCount_v2(out uint n) != 0 || n == 0) return -1;
                    if (nvmlDeviceGetHandleByIndex_v2(0, out IntPtr dev) != 0) return -1;
                    _dev = dev;
                    _ready = true;
                }
                catch
                {
                    return -1;
                }
            }

            try
            {
                if (nvmlDeviceGetTemperature(_dev, NvmlTemperatureGpu, out uint t) != 0) return -1;
                int v = (int)t;
                if (v <= 0 || v > 150) return -1;
                _cached = v;
                _cachedAt = now;
                return v;
            }
            catch
            {
                _ready = false;
                _nextTry = now.AddSeconds(10);
                return -1;
            }
        }
    }
}
