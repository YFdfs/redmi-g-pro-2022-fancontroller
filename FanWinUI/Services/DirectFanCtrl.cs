#if DIRECT
// DirectFanCtrl.cs —— 「Direct（管理员）」的 FanCtrl 门面。
// 没有 FanService 进程：EC 读写、Ryzen SMU、WMI、内存清理都在本进程（需要管理员）里直接做。
using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace FanCtrl
{
    public enum CoreStatus { NotInitialised = 0, WinIoFailed = 1, ConfigMissing = 2, Ready = 3 }

    public struct Telemetry
    {
        public int CpuTemp, GpuTemp;
        public int Fan1Rpm, Fan2Rpm;
        public int Fan1GoalRpm, Fan2GoalRpm;
        public int Fan1PwmPercent, Fan2PwmPercent;
        public bool Sensor1Ok, Sensor2Ok, AutoRunning;
        public bool PlatformUnsupported;
        public string PlatformNote;
    }

    public static class Core
    {
        private static readonly object Gate = new object();

        public static CoreStatus Initialize() { lock (Gate) return (CoreStatus)(int)FanService.Kernel.FanCore.Initialize(); }

        public static CoreStatus Status { get { lock (Gate) return (CoreStatus)(int)FanService.Kernel.FanCore.Status; } }

        public static string StatusText { get { lock (Gate) return FanService.Kernel.FanCore.StatusText ?? ""; } }

        public static void SetTempSource(int mode) { lock (Gate) FanService.Kernel.FanCore.SetTempSource(mode); }
        public static void SetUnified(bool on) { lock (Gate) FanService.Kernel.FanCore.SetUnified(on); }
        public static void ForceRefreshSpeeds() { lock (Gate) FanService.Kernel.FanCore.ForceRefreshSpeeds(); }

        public static void PumpControl() { lock (Gate) FanService.Kernel.FanCore.PumpControl(); }

        public static void PollTemperatureOnly() { lock (Gate) FanService.Kernel.FanCore.PollTemperatureOnly(); }

        public static void PollDisplayOnly() { lock (Gate) FanService.Kernel.FanCore.PollDisplayOnly(); }

        public static void PollOnly() { lock (Gate) FanService.Kernel.FanCore.PollOnly(); }

        public static void Shutdown() { lock (Gate) FanService.Kernel.FanCore.Shutdown(); }

        public static void StopAndReleaseFans() { lock (Gate) FanService.Kernel.FanCore.StopAndReleaseFans(); }

        public static Telemetry GetTelemetry()
        {
            lock (Gate)
            {
                var t = FanService.Kernel.FanCore.GetTelemetry();
                return new Telemetry
                {
                    CpuTemp = t.CpuTemp,
                    GpuTemp = t.GpuTemp,
                    Fan1Rpm = t.Fan1Rpm,
                    Fan2Rpm = t.Fan2Rpm,
                    Fan1GoalRpm = t.Fan1GoalRpm,
                    Fan2GoalRpm = t.Fan2GoalRpm,
                    Fan1PwmPercent = t.Fan1PwmPercent,
                    Fan2PwmPercent = t.Fan2PwmPercent,
                    Sensor1Ok = t.Sensor1Ok,
                    Sensor2Ok = t.Sensor2Ok,
                    AutoRunning = t.AutoRunning,
                    PlatformUnsupported = t.PlatformUnsupported,
                    PlatformNote = t.PlatformNote,
                };
            }
        }

        public static FanService.Kernel.FanCurveConfig ReadConfig() { lock (Gate) return FanService.Kernel.FanCore.ReadConfig(); }

        public static int ReloadSettingCfgFromDisk() { lock (Gate) return FanService.Kernel.FanCore.ReloadSettingCfgFromDisk(); }

        public static bool WriteCurveToSettingCfg(ref string err)
        {
            try
            {
                lock (Gate)
                {
                    bool ok = FanService.Kernel.FanCore.WriteCurveToSettingCfg(out string e);
                    err = e ?? "";
                    return ok;
                }
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        public static string AutoCalibrateEc() { lock (Gate) return FanService.Kernel.FanCore.AutoCalibrateEc(); }

        public static string EcMapSummary { get { lock (Gate) return FanService.Kernel.FanCore.EcMapSummary; } }
    }

    public static class MemClean
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static bool Stat(out MEMORYSTATUSEX ms)
        {
            ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            return GlobalMemoryStatusEx(ref ms);
        }

        public static int GetUsagePercent() => Stat(out var ms) ? (int)ms.dwMemoryLoad : -1;

        public static ulong GetTotalBytes() => Stat(out var ms) ? ms.ullTotalPhys : 0;

        public static ulong GetUsedBytes() => Stat(out var ms) ? ms.ullTotalPhys - ms.ullAvailPhys : 0;

        public static ulong GetAvailBytes() => Stat(out var ms) ? ms.ullAvailPhys : 0;

        public static string FormatBytes(ulong bytes)
        {
            double b = bytes;
            if (b >= 1024.0 * 1024 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:N2} GB", b / (1024.0 * 1024 * 1024));
            if (b >= 1024.0 * 1024) return string.Format(CultureInfo.InvariantCulture, "{0:N0} MB", b / (1024.0 * 1024));
            if (b >= 1024.0) return string.Format(CultureInfo.InvariantCulture, "{0:N0} KB", b / 1024.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:N0} B", b);
        }

        public static long Run(bool workingSets, bool fileCache, bool standbyList, bool modifiedList, ref string detail)
        {
            lock (Gate) return FanService.Kernel.MemClean.Run(workingSets, fileCache, standbyList, modifiedList, out detail);
        }

        private static readonly object Gate = new object();
    }
}
#endif
