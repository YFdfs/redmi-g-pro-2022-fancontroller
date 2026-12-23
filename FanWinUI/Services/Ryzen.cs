// Ryzen SMU 的 GUI 侧遥控端。真正的 PawnIO/SMU 读写在 FanService.exe（LocalSystem）里。
using System.Text.Json.Nodes;

namespace FanUi.Services
{
    public static class Ryzen
    {
        public static bool LastUpdateOk = true;
        public static bool Stale = false;
        public static int FailStreak = 0;
        public static int UpdFailStreak = 0;
        public static int LastHr;
        public static int LastN;

        private static bool _available;
        private static string _error = "";

        public static bool Available => _available;
        public static string LastError => _error;
        public static int CodeName => -1;

        public sealed class Info
        {
            public float StapmLimit, StapmValue;
            public float FastLimit, FastValue;
            public float SlowLimit, SlowValue;
            public float TctlLimit, TctlValue;
            public float SkinValue;
            public float PackageW => StapmValue;
            public int CpuTemp => (int)System.Math.Round(TctlValue);
        }

        private static void Sync()
        {
            try
            {
                var s = FanPipe.Call("ryzen.state");
                _available = (bool)s["available"];
                Stale = (bool)s["stale"];
                _error = (string)s["lastError"] ?? "";
            }
            catch { }
        }

        public static Info Read(bool refresh = true)
        {
            var r = FanPipe.Call("ryzen.read", new JsonObject { ["refresh"] = refresh });
            Sync();
            if (r == null) return null;
            return new Info
            {
                StapmLimit = (float)r["stapmLimit"],
                StapmValue = (float)r["stapmValue"],
                FastLimit = (float)r["fastLimit"],
                FastValue = (float)r["fastValue"],
                SlowLimit = (float)r["slowLimit"],
                SlowValue = (float)r["slowValue"],
                TctlLimit = (float)r["tctlLimit"],
                TctlValue = (float)r["tctlValue"],
                SkinValue = (float)r["skinValue"],
            };
        }

        public static string SetPreset(int preset)
        {
            var s = (string)FanPipe.Call("ryzen.setPreset", new JsonObject { ["preset"] = preset });
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static string SetLimits(float slowW, float fastW, float tctlC = 0f)
        {
            var s = (string)FanPipe.Call("ryzen.setLimits", new JsonObject { ["slow"] = slowW, ["fast"] = fastW, ["tctl"] = tctlC });
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static string SetTctl(float c)
        {
            var s = (string)FanPipe.Call("ryzen.setTctl", new JsonObject { ["tctl"] = c });
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static void Shutdown() => FanPipe.Call("ryzen.shutdown");
    }
}
