// Diagnostics.cs —— 设置页「运行诊断」。
// 一次自检：版本/权限、驱动与文件、风扇内核、服务连接、实时读数、WMI、热键助手、开机自启。
// 没发现问题就直说；发现问题就写清「现象 + 该怎么做」。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace FanUi.Services
{
    public static class Diagnostics
    {
        public static string Run()
        {
            var sb = new StringBuilder();
            var problems = new List<string>();
            string dir = AppContext.BaseDirectory;

            string ver = "1.0";
            try { ver = typeof(Diagnostics).Assembly.GetName().Version?.ToString(2) ?? ver; } catch { }
#if DIRECT
            const string modeName = "Direct（管理员直连）";
#else
            const string modeName = "Service（FanService 后台服务）";
#endif
            sb.AppendLine("REDMI G PRO 2022 FanController v" + ver + " · " + modeName);
            sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            AppendSystemInfo(sb);

            // ---------- 权限 ----------
            bool admin = IsAdmin();
            sb.AppendLine("权限：" + (admin ? "管理员" : "普通权限"));
#if DIRECT
            if (!admin)
                problems.Add("这个版本要管理员权限才能读写 EC。\n    → 退出程序，右键 exe 选「以管理员身份运行」；开机自启请用设置里的「不弹 UAC」方式。");
#endif

            // ---------- 文件 / 驱动 ----------
            bool lpc = File.Exists(Path.Combine(dir, "LpcIO.bin"));
            bool lib = File.Exists(Path.Combine(dir, "PawnIOLib.dll"));
            bool drv = false;
            try { using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO")) drv = k != null; } catch { }
            sb.AppendLine("发布文件：LpcIO.bin " + (lpc ? "在" : "缺失") + " · PawnIOLib.dll " + (lib ? "在" : "缺失") + " · PawnIO 驱动 " + (drv ? "已安装" : "未检测到"));
            if (!lpc || !lib)
                problems.Add("发布包不完整（缺 " + (!lpc ? "LpcIO.bin " : "") + (!lib ? "PawnIOLib.dll" : "") + "）。\n    → 重新解压完整发布包，别只拷 exe；缺失的文件要和 exe 放在同一目录。");
            if (!drv)
                problems.Add("没检测到 PawnIO 驱动（它负责在用户态访问 EC 端口）。\n    → 到 https://pawnio.eu 下载安装 PawnIO，装好后重启电脑；安全软件如果拦了驱动要放行。");

            // ---------- 后台服务（只有Service有） ----------
#if !DIRECT
            bool svcPing = false, svcProc = false;
            string svcErr = "";
            try { var pr = FanPipe.Call("ping"); svcPing = pr != null && (string)pr == "pong"; } catch (Exception ex) { svcErr = ex.Message; }
            try { svcProc = Process.GetProcessesByName("FanService").Length > 0; } catch { }
            sb.AppendLine("后台服务：FanService " + (svcPing ? "已连接（在线）" : "连不上") + " · 进程" + (svcProc ? "在" : "不在") + (svcErr != "" ? " · " + svcErr : ""));
            if (!svcPing)
                problems.Add("后台服务 FanService 没有正常运行（进程" + (svcProc ? "在但连不上（可能卡住了）" : "不在") + "）。\n    → 在设置页「其他」里点「安装服务」按钮（会弹 UAC，点「是」）；或者退出程序，右键发布目录里的「安装服务.bat」选「以管理员身份运行」，装完再打开程序。\n    → 还是不行看日志：C:\\ProgramData\\RedmiFanService\\service.log，以及 Windows「服务」里的 RedmiFanService。");
#endif

            // ---------- 风扇内核 ----------
            int status = -1;
            string statusText = "";
            try { status = (int)FanCtrl.Core.Status; statusText = FanCtrl.Core.StatusText ?? ""; } catch (Exception ex) { statusText = "查询异常：" + ex.Message; }
            sb.AppendLine("风扇内核：状态 " + status + " · " + (statusText == "" ? "（无说明）" : statusText));
            if (status != 3)
            {
                string detail = statusText;
                if (detail.Contains("缺少 LpcIO.bin"))
                    problems.Add("内核找不到 LpcIO.bin。\n    → 重新解压完整发布包（LpcIO.bin 必须和 exe 同目录）。");
                else if (detail.Contains("缺少 FanSetting.cfg"))
                    problems.Add("内核找不到 FanSetting.cfg。\n    → 现在默认配置内置在程序里，正常情况下不需要这个文件；出现这个提示说明装到了旧版内核，重装本发布包即可。");
                else if (detail.Contains("PawnIO 打不开"))
                    problems.Add("PawnIO 驱动打不开（服务没跑或没装）。\n    → 到 https://pawnio.eu 安装 PawnIO 并重启；管理员命令行运行 sc query PawnIO 应看到 RUNNING。");
                else if (detail.Contains("加载 LpcIO.bin 失败") || detail.Contains("ioctl_select_slot"))
                    problems.Add("PawnIO 拒绝加载 LpcIO.bin。\n    → 多半是 PawnIO 版本太旧或模块被拦：重装最新 PawnIO；不要改动 LpcIO.bin。");
                else if (detail.Contains("读 EC 端口"))
                    problems.Add("PawnIO 在，但读 EC 端口 0x4E 失败。\n    → 重启电脑后再试；开了其它强读 EC 的工具（旧版风扇软件/监控）先关掉。");
                else if (detail.Contains("PawnIO 不可用"))
                    problems.Add("PawnIO 调用抛异常：" + detail + "\n    → 重装 PawnIO 并重启；仍不行把这段文字发给作者。");
                else
                    problems.Add("风扇内核没准备好：" + (detail == "" ? "状态 " + status : detail) + "\n    → 先点「重新诊断」；不行就退出重开程序，仍不行重启电脑。");
            }
            else
            {
                try
                {
                    var t = FanCtrl.Core.GetTelemetry();
                    sb.AppendLine("实时数据：CPU " + t.CpuTemp + "°C · GPU " + t.GpuTemp + "°C · 风扇1 " + t.Fan1Rpm + " / 目标 " + t.Fan1GoalRpm + " RPM · 风扇2 " + t.Fan2Rpm + " / 目标 " + t.Fan2GoalRpm + " RPM");
                    if (!string.IsNullOrEmpty(t.PlatformNote))
                        sb.AppendLine("适配检查：" + t.PlatformNote + "（本程序只适配 Bitland 方案固件的 Redmi G 2022）");
#if DIRECT
                    sb.AppendLine("如果目标转速与设定转速不符，可尝试完全退出软件重新打开。");
#else
                    sb.AppendLine("如果目标转速与设定转速不符，可尝试重新安装一遍服务或完全退出软件重新打开。");
#endif
                    if (!t.Sensor1Ok && !t.Sensor2Ok)
                        problems.Add("EC 通了但读不到温度（两个传感器都无效）。\n    → 重启电脑；若仍无读数，本机 EC 固件可能和 LpcIO.bin 不匹配，把这段结果发给作者。");
                }
                catch (Exception ex) { sb.AppendLine("实时数据：读取失败：" + ex.Message); }
            }

            // ---------- WMI 接口（性能模式 / 硬件开关） ----------
            try
            {
                int pm = MiWmi.GetMode();
                if (pm >= 0 && pm < MiWmi.ModeNames.Length)
                    sb.AppendLine("BIOS 性能模式：可读（当前「" + MiWmi.ModeNames[pm] + "」）");
                else
                {
                    sb.AppendLine("BIOS 性能模式：读不到");
                    problems.Add("读不到 BIOS 性能模式（小米 WMI 接口）。\n    → 这个接口只有部分机型/BIOS 有；没有它照样能调风扇和功耗上限，只是首页的「性能档位」和托盘菜单里的性能模式不能用。");
                }
            }
            catch (Exception ex) { sb.AppendLine("BIOS 性能模式：查询异常：" + ex.Message); }

            // ---------- Ryzen SMU（功耗上限 / 温度墙） ----------
            try
            {
                Ryzen.Read();
                var info = Ryzen.Available ? Ryzen.Read() : null;
                if (info != null)
                    sb.AppendLine("Ryzen SMU：可用（当前持续 " + info.StapmValue.ToString("0") + " W · 加速 " + info.FastValue.ToString("0") + " W · 温度墙 " + info.TctlLimit.ToString("0") + "°C）");
                else
                {
                    sb.AppendLine("Ryzen SMU：不可用（" + (Ryzen.LastError ?? "未知原因") + "）");
                    problems.Add("Ryzen SMU 读写不可用，功耗上限/温度墙页面会改不动。\n    → 确认这是锐龙 CPU 的机器；重装 PawnIO 并重启；仍不行把这段文字发给作者。EC 风扇调速不受它影响。");
                }
            }
            catch (Exception ex) { sb.AppendLine("Ryzen SMU：查询异常：" + ex.Message); }

            // ---------- 热键助手（只有Service需要） ----------
#if !DIRECT
            bool hk = false;
            try { hk = Process.GetProcessesByName("FanHotkey").Length > 0; } catch { }
            sb.AppendLine("热键助手：FanHotkey " + (hk ? "运行中" : "未运行"));
            if (!hk)
                problems.Add("热键助手 FanHotkey 没在运行，触控板锁 / Win 键锁的快捷键不会生效（风扇等功能不受影响）。\n    → 右键发布目录里的「安装热键.bat」选「以管理员身份运行」；装完重新登录（或重启）。管理员身份运行本程序时快捷键也能直接用。");
#endif

            // ---------- 开机自启 ----------
            bool run = false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    run = k != null && k.GetValue("REDMI G PRO 2022 FanController") != null;
            }
            catch { }
#if DIRECT
            bool bootTask = BootTaskExists();
            if (bootTask && run)
                sb.AppendLine("开机自启：已登记（计划任务 + 注册表 Run 都在，登录时可能启动两次）");
            else if (bootTask)
                sb.AppendLine("开机自启：已登记（计划任务 · 登录后静默启动，不弹 UAC）");
            else if (run)
                sb.AppendLine("开机自启：已登记（注册表 Run · 登录后会弹一次 UAC）");
            else
                sb.AppendLine("开机自启：未登记（在设置页打开「开机自启动」即可）");
#else
            sb.AppendLine("开机自启：" + (run ? "已登记（注册表 Run · 登录后启动）" : "未登记（在设置页打开「开机自启动」即可）"));
#endif

            // ---------- 异常事件快照 ----------
            try
            {
                string evDir = Path.Combine(dir, "log", "events");
                var evFiles = Directory.Exists(evDir)
                    ? new DirectoryInfo(evDir).GetFiles("*.log")
                    : new FileInfo[0];
                if (evFiles.Length == 0)
                    sb.AppendLine("异常事件：无");
                else
                {
                    var newest = evFiles.OrderByDescending(f => f.LastWriteTime).ToArray();
                    sb.AppendLine("异常事件：" + evFiles.Length + " 份，最近一份 " + newest[0].Name
                        + "（" + newest[0].LastWriteTime.ToString("MM-dd HH:mm") + "）");
                    sb.AppendLine("  目录：" + evDir);
                }
            }
            catch { }

            // ---------- 结论 ----------
            sb.AppendLine();
            if (problems.Count == 0)
            {
                sb.AppendLine("结论：没有发现会阻止运行的问题。EC 链路、驱动、权限都正常。");
                sb.AppendLine("如果某个功能不工作：先看上面的各项检查结果；风扇不转时要先插原装电源/检查是否被别的风扇软件占用。");
            }
            else
            {
                sb.AppendLine("发现 " + problems.Count + " 个问题：");
                for (int i = 0; i < problems.Count; i++)
                {
                    sb.AppendLine();
                    sb.AppendLine("[" + (i + 1) + "] " + problems[i]);
                }
            }

            return sb.ToString();
        }

        /// <summary>机型 / BIOS / EC 固件 / Windows / 显卡驱动 / PawnIO / EC 映射 —— 方便判断兼容性问题。</summary>
        private static void AppendSystemInfo(StringBuilder sb)
        {
            try
            {
                var cs = WmiRow("Win32_ComputerSystem", "Manufacturer", "Model", "SystemFamily");
                var bb = WmiRow("Win32_BaseBoard", "Manufacturer", "Product");
                if (cs != null)
                {
                    string line = "机型：" + (cs[0] + " " + cs[1]).Trim();
                    if (!string.IsNullOrEmpty(cs[2])) line += "（" + cs[2] + "）";
                    if (bb != null && bb[1] != "") line += " · 主板 " + bb[0] + " " + bb[1];
                    sb.AppendLine(line.Trim());
                }
                var bios = WmiRow("Win32_BIOS", "SMBIOSBIOSVersion", "ReleaseDate", "EmbeddedControllerMajorVersion", "EmbeddedControllerMinorVersion");
                string cpu = "";
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                        cpu = ((k == null ? null : k.GetValue("ProcessorNameString")) as string ?? "").Trim();
                }
                catch { }
                sb.AppendLine("平台：" + (PlatformInfo.IsIntel ? "酷睿版（Intel）· 只监控，风扇不可调" : "锐龙版（AMD）· 可调速")
                    + (cpu == "" ? "" : " · " + cpu));
                if (bios != null)
                {
                    string date = "";
                    try { date = System.Management.ManagementDateTimeConverter.ToDateTime(bios[1]).ToString("yyyy-MM-dd"); } catch { }
                    sb.AppendLine("BIOS：" + bios[0] + (date == "" ? "" : "（" + date + "）"));
                    int maj = 0, min = 0;
                    int.TryParse(bios[2], out maj);
                    int.TryParse(bios[3], out min);
                    sb.AppendLine(maj > 0 ? "EC 固件：" + maj + "." + min : "EC 固件：BIOS 未上报");
                }
                var os = WmiRow("Win32_OperatingSystem", "Caption", "Version", "OSArchitecture");
                if (os != null) sb.AppendLine("Windows：" + os[0] + " · " + os[1] + " · " + os[2]);
                try
                {
                    using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController"))
                    using (var c = s.Get())
                    {
                        var parts = new List<string>();
                        foreach (System.Management.ManagementObject o in c)
                            using (o) parts.Add((Convert.ToString(o["Name"]) + " " + Convert.ToString(o["DriverVersion"])).Trim());
                        if (parts.Count > 0) sb.AppendLine("显卡驱动：" + string.Join(" · ", parts));
                    }
                }
                catch { }
                try
                {
                    string pf = @"C:\Program Files\PawnIO\PawnIOLib.dll";
                    if (File.Exists(pf))
                    {
                        var fv = FileVersionInfo.GetVersionInfo(pf).FileVersion;
                        if (!string.IsNullOrEmpty(fv)) sb.AppendLine("PawnIO：" + fv);
                    }
                }
                catch { }
                try { sb.AppendLine("EC 映射：" + FanCtrl.Core.EcMapSummary); } catch { }
            }
            catch { }
        }

        /// <summary>WMI 单行查询：取第一行的几个属性；失败返回 null。</summary>
        private static string[] WmiRow(string cls, params string[] props)
        {
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT " + string.Join(", ", props) + " FROM " + cls))
                using (var c = s.Get())
                {
                    foreach (System.Management.ManagementObject o in c)
                    {
                        using (o)
                        {
                            var vals = new string[props.Length];
                            for (int i = 0; i < props.Length; i++) vals[i] = Convert.ToString(o[props[i]]) ?? "";
                            return vals;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

#if DIRECT
        /// <summary>Direct 版「不弹 UAC」自启用的是计划任务；看看它在不在。</summary>
        private static bool BootTaskExists()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/Query /TN \"REDMI G PRO 2022 FanController\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return false;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(4000)) return false;
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }
#endif

        private static bool IsAdmin()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }
        /// <summary>设置页「风扇控制校准」按钮：走当前变体的 FanCtrl 门面。</summary>
        public static string CalibrateEc()
        {
            try { return FanCtrl.Core.AutoCalibrateEc(); }
            catch (Exception ex) { return "风扇控制校准出错：" + ex.Message; }
        }

    }
}
