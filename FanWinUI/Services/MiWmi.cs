// Bitland WMI（BIOS 性能模式 / GPU 模式 / 触控板锁、Win 键锁等）的 GUI 侧遥控端。真正调用在 FanService 里。
using System.Text.Json.Nodes;

namespace FanUi.Services
{
    public static class MiWmi
    {
        public const byte CmdPerf = 8;
        public const byte CmdKeys = 10;
        public const byte CmdGpu = 11;

        public const byte KeyTouchpad = 0;
        public const byte KeyWinKey = 2;

        public static readonly string[] ModeNames = { "静谧", "均衡", "极速", "狂派" };

        public static bool Available => true;

        public static int GetMode()
        {
            try { return (int)FanPipe.Call("mi.getMode"); } catch { return -1; }
        }

        public static bool SetMode(int idx)
        {
            try { return (bool)FanPipe.Call("mi.setMode", new JsonObject { ["idx"] = idx }); } catch { return false; }
        }

        public static int GetGpuMode()
        {
            try { return (int)FanPipe.Call("mi.getGpuMode"); } catch { return -1; }
        }

        public static bool SetGpuMode(int mode)
        {
            try { return (bool)FanPipe.Call("mi.setGpuMode", new JsonObject { ["mode"] = mode }); } catch { return false; }
        }

        public static int GetKey(byte sub)
        {
            try { return (int)FanPipe.Call("mi.getKey", new JsonObject { ["sub"] = (int)sub }); } catch { return -1; }
        }

        public static bool SetKey(byte sub, bool locked)
        {
            try { return (bool)FanPipe.Call("mi.setKey", new JsonObject { ["sub"] = (int)sub, ["locked"] = locked }); } catch { return false; }
        }
    }
}
