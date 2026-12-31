// FanCtrl 命名空间的门面（GUI 侧）。
// 真正的 EC 读写 / 风扇控制内核在 FanService.exe（LocalSystem）里；
// 这里的 Core / MemClean 通过命名管道把请求发给它。
using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using FanUi.Services;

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

    public sealed class FanCurveConfig
    {
        private readonly int[] _fan1 = new int[14];
        private readonly int[] _fan2 = new int[14];

        internal void LoadFrom(JsonNode r)
        {
            for (int i = 0; i < 14; i++)
            {
                _fan1[i] = (int)r["fan1"][i];
                _fan2[i] = (int)r["fan2"][i];
            }
        }

        public int GetFanRpm(int fanIndex, int nodeIndex) => (fanIndex == 0 ? _fan1 : _fan2)[nodeIndex];

        public void SetFanRpm(int fanIndex, int nodeIndex, int rpm) => (fanIndex == 0 ? _fan1 : _fan2)[nodeIndex] = rpm;

        public void WriteToCoreGlobals()
        {
            var a = new JsonArray();
            var b = new JsonArray();
            for (int i = 0; i < 14; i++) { a.Add(_fan1[i]); b.Add(_fan2[i]); }
            FanPipe.Call("core.applyCurve", new JsonObject { ["fan1"] = a, ["fan2"] = b });
        }
    }

    public static class Core
    {
        public static CoreStatus Initialize() => (CoreStatus)(int)FanPipe.Call("core.init");

        public static CoreStatus Status => (CoreStatus)(int)FanPipe.Call("core.status");

        public static string StatusText => (string)FanPipe.Call("core.statusText") ?? "";

        public static void SetTempSource(int mode) => FanPipe.Call("core.setTempSource", new JsonObject { ["mode"] = mode });
        public static void SetUnified(bool on) => FanPipe.Call("core.setUnified", new JsonObject { ["on"] = on });

        public static void PumpControl() => FanPipe.Call("core.pumpControl");

        public static void OverrideHotBand() => FanPipe.Call("core.overrideHotBand");

        public static void PollTemperatureOnly() => FanPipe.Call("core.pollTemp");

        public static void PollDisplayOnly() => FanPipe.Call("core.pollDisplay");

        public static void PollOnly() => FanPipe.Call("core.pollOnly");

        public static void Shutdown() => FanPipe.Call("core.shutdown");

        public static void StopAndReleaseFans() => FanPipe.Call("core.stopAndRelease");

        public static Telemetry GetTelemetry()
        {
            var r = FanPipe.Call("core.telemetry");
            return new Telemetry
            {
                CpuTemp = (int)r["cpuTemp"],
                GpuTemp = (int)r["gpuTemp"],
                Fan1Rpm = (int)r["fan1Rpm"],
                Fan2Rpm = (int)r["fan2Rpm"],
                Fan1GoalRpm = (int)r["fan1GoalRpm"],
                Fan2GoalRpm = (int)r["fan2GoalRpm"],
                Fan1PwmPercent = (int)r["fan1PwmPercent"],
                Fan2PwmPercent = (int)r["fan2PwmPercent"],
                Sensor1Ok = (bool)r["sensor1Ok"],
                Sensor2Ok = (bool)r["sensor2Ok"],
                AutoRunning = (bool)r["autoRunning"],
                PlatformNote = (string)r["platformNote"] ?? "",
            };
        }

        public static FanCurveConfig ReadConfig()
        {
            var cfg = new FanCurveConfig();
            cfg.LoadFrom(FanPipe.Call("core.readConfig"));
            return cfg;
        }

        public static int ReloadSettingCfgFromDisk() => (int)FanPipe.Call("core.reloadCfg");

        public static bool WriteCurveToSettingCfg(ref string err)
        {
            try
            {
                var r = FanPipe.Call("core.writeCurveCfg");
                err = (string)r["err"] ?? "";
                return (bool)r["ok"];
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        public static string AutoCalibrateEc() => (string)FanPipe.Call("core.calibrateEc") ?? "";

        public static string EcMapSummary => (string)FanPipe.Call("core.ecMap") ?? "";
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
            var r = FanPipe.Call("mem.clean", new JsonObject
            {
                ["ws"] = workingSets, ["fc"] = fileCache, ["sb"] = standbyList, ["ml"] = modifiedList
            });
            detail = (string)r["detail"] ?? "";
            return (long)r["freed"];
        }
    }
}
