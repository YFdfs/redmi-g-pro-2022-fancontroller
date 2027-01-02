// 把 GUI 的 JSON 请求派发给自写的 FanService.Kernel.FanCore / Ryzen / MiWmi / TurboSwitch / MemClean。
// 这些操作都发生在服务进程（LocalSystem）里。
using System;
using System.Text.Json.Nodes;

namespace FanService
{
    internal static class Dispatcher
    {
        public static JsonNode Execute(string op, JsonNode a)
        {
            switch (op)
            {
                case "ping":
                    return JsonValue.Create("pong");

                // ---------------------------------------------------------------- FanCtrl.Core
                case "core.init":
                    lock (Program.CoreGate) return JsonValue.Create((int)FanService.Kernel.FanCore.Initialize());
                case "core.status":
                    lock (Program.CoreGate) return JsonValue.Create((int)FanService.Kernel.FanCore.Status);
                case "core.statusText":
                    lock (Program.CoreGate) return JsonValue.Create(FanService.Kernel.FanCore.StatusText ?? "");
                case "core.setTempSource":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.SetTempSource((int)a["mode"]); return null; }
                case "core.setUnified":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.SetUnified((bool)a["on"]); return null; }
                case "core.forceRefresh":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.ForceRefreshSpeeds(); return null; }
                case "core.pumpControl":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.PumpControl(); return null; }
                case "core.pollTemp":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.PollTemperatureOnly(); return null; }
                case "core.pollDisplay":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.PollDisplayOnly(); return null; }
                case "core.pollOnly":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.PollOnly(); return null; }
                case "core.shutdown":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.Shutdown(); return null; }
                case "core.stopAndRelease":
                    lock (Program.CoreGate) { FanService.Kernel.FanCore.StopAndReleaseFans(); return null; }
                case "core.calibrateEc":
                    lock (Program.CoreGate) return JsonValue.Create(FanService.Kernel.FanCore.AutoCalibrateEc());
                case "core.ecMap":
                    lock (Program.CoreGate) return JsonValue.Create(FanService.Kernel.FanCore.EcMapSummary);
                case "core.telemetry":
                    lock (Program.CoreGate)
                    {
                        var t = FanService.Kernel.FanCore.GetTelemetry();
                        return new JsonObject
                        {
                            ["cpuTemp"] = t.CpuTemp,
                            ["gpuTemp"] = t.GpuTemp,
                            ["fan1Rpm"] = t.Fan1Rpm,
                            ["fan2Rpm"] = t.Fan2Rpm,
                            ["fan1GoalRpm"] = t.Fan1GoalRpm,
                            ["fan2GoalRpm"] = t.Fan2GoalRpm,
                            ["fan1PwmPercent"] = t.Fan1PwmPercent,
                            ["fan2PwmPercent"] = t.Fan2PwmPercent,
                            ["sensor1Ok"] = t.Sensor1Ok,
                            ["sensor2Ok"] = t.Sensor2Ok,
                            ["autoRunning"] = t.AutoRunning,
                            ["platformNote"] = t.PlatformNote ?? ""
                        };
                    }
                case "core.readConfig":
                    lock (Program.CoreGate)
                    {
                        var cfg = FanService.Kernel.FanCore.ReadConfig();
                        var f1 = new JsonArray();
                        var f2 = new JsonArray();
                        for (int i = 0; i < 14; i++) { f1.Add(cfg.GetFanRpm(0, i)); f2.Add(cfg.GetFanRpm(1, i)); }
                        return new JsonObject { ["fan1"] = f1, ["fan2"] = f2 };
                    }
                case "core.applyCurve":
                    lock (Program.CoreGate)
                    {
                        var cfg = FanService.Kernel.FanCore.ReadConfig();
                        for (int i = 0; i < 14; i++)
                        {
                            cfg.SetFanRpm(0, i, (int)a["fan1"][i]);
                            cfg.SetFanRpm(1, i, (int)a["fan2"][i]);
                        }
                        cfg.WriteToCoreGlobals();
                        FanService.Kernel.FanCore.ForceRefreshSpeeds();
                        return null;
                    }
                case "core.writeCurveCfg":
                    lock (Program.CoreGate)
                    {
                        string err = "";
                        bool ok = FanService.Kernel.FanCore.WriteCurveToSettingCfg(out err);
                        return new JsonObject { ["ok"] = ok, ["err"] = err ?? "" };
                    }
                case "core.reloadCfg":
                    lock (Program.CoreGate) return JsonValue.Create(FanService.Kernel.FanCore.ReloadSettingCfgFromDisk());

                // ---------------------------------------------------------------- Ryzen SMU
                case "ryzen.read":
                    lock (Program.CoreGate)
                    {
                        bool refresh = a == null || a["refresh"] == null || (bool)a["refresh"];
                        var i = FanUi.Services.Ryzen.Read(refresh);
                        if (i == null) return null;
                        return new JsonObject
                        {
                            ["stapmLimit"] = i.StapmLimit,
                            ["stapmValue"] = i.StapmValue,
                            ["fastLimit"] = i.FastLimit,
                            ["fastValue"] = i.FastValue,
                            ["slowLimit"] = i.SlowLimit,
                            ["slowValue"] = i.SlowValue,
                            ["tctlLimit"] = i.TctlLimit,
                            ["tctlValue"] = i.TctlValue,
                            ["skinValue"] = i.SkinValue
                        };
                    }
                case "ryzen.setPreset":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.Ryzen.SetPreset((int)a["preset"]));
                case "ryzen.setLimits":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.Ryzen.SetLimits((float)a["slow"], (float)a["fast"], (float)a["tctl"]));
                case "ryzen.setTctl":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.Ryzen.SetTctl((float)a["tctl"]));
                case "ryzen.shutdown":
                    lock (Program.CoreGate) { FanUi.Services.Ryzen.Shutdown(); return null; }
                case "ryzen.state":
                    lock (Program.CoreGate)
                    {
                        return new JsonObject
                        {
                            ["available"] = FanUi.Services.Ryzen.Available,
                            ["stale"] = FanUi.Services.Ryzen.Stale,
                            ["lastError"] = FanUi.Services.Ryzen.LastError ?? ""
                        };
                    }

                // ---------------------------------------------------------------- Bitland WMI
                case "mi.getMode":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.GetMode());
                case "mi.setMode":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.SetMode((int)a["idx"]));
                case "mi.getGpuMode":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.GetGpuMode());
                case "mi.setGpuMode":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.SetGpuMode((int)a["mode"]));
                case "mi.getKey":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.GetKey((byte)(int)a["sub"]));
                case "mi.setKey":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.MiWmi.SetKey((byte)(int)a["sub"], (bool)a["locked"]));

                // ---------------------------------------------------------------- 触控板锁热键
                // 由 FanHotkey.exe（计划任务、最高权限）调用：读当前状态然后翻转。
                case "tp.toggle":
                    lock (Program.CoreGate)
                    {
                        const byte tp = FanUi.Services.MiWmi.KeyTouchpad;
                        int cur = FanUi.Services.MiWmi.GetKey(tp);
                        bool want = cur != 1;
                        bool ok = FanUi.Services.MiWmi.SetKey(tp, want);
                        return new JsonObject { ["ok"] = ok, ["locked"] = ok ? (want ? 1 : 0) : cur };
                    }

                // 其它开关锁的快捷键：sub 0 触控板锁 / 2 Win 键锁，值和 tp.toggle 一样返回 {ok, locked}
                case "key.toggle":
                    lock (Program.CoreGate)
                    {
                        byte sub = (byte)(int)a["sub"];
                        int cur = FanUi.Services.MiWmi.GetKey(sub);
                        bool want = cur != 1;
                        bool ok = FanUi.Services.MiWmi.SetKey(sub, want);
                        return new JsonObject { ["ok"] = ok, ["locked"] = ok ? (want ? 1 : 0) : cur };
                    }

                // ---------------------------------------------------------------- 睿频开关
                case "turbo.get":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.TurboSwitch.Get());
                case "turbo.set":
                    lock (Program.CoreGate) return JsonValue.Create(FanUi.Services.TurboSwitch.Set((bool)a["on"]));

                // ---------------------------------------------------------------- 内存清理
                case "mem.clean":
                    lock (Program.MemGate)
                    {
                        bool ws = (bool)a["ws"], fc = (bool)a["fc"], sb = (bool)a["sb"], ml = (bool)a["ml"];
                        string detail = "";
                        long freed = FanService.Kernel.MemClean.Run(ws, fc, sb, ml, out detail);
                        return new JsonObject { ["freed"] = freed, ["detail"] = detail ?? "" };
                    }
            }
            throw new ArgumentException("unknown op: " + op);
        }
    }
}
