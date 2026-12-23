// CPU 睿频（电源方案的 PERFBOOSTMODE）的 GUI 侧遥控端。真正读写在 FanService 里。
using System.Text.Json.Nodes;

namespace FanUi.Services
{
    public static class TurboSwitch
    {
        public static int OnValue { get; private set; } = 2;

        public static int Get()
        {
            try { return (int)FanPipe.Call("turbo.get"); } catch { return -1; }
        }

        public static bool Set(bool on)
        {
            try { return (bool)FanPipe.Call("turbo.set", new JsonObject { ["on"] = on }); } catch { return false; }
        }
    }
}
