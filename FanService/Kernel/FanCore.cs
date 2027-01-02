// =============================================================================================
//  FanCore.cs —— 风扇内核
//
//  整台机器“自动调速”的全部决策：按温度找档位，把档位写进 EC 的 FANx_Set_RPM。
//  温度带 → 转速档；温度突变时加速检查。14 档全部由曲线控制，
//  最右的 >95°C 档对应 Max[0]，不再强制 6000 RPM。
//
//  档位数组 Max[0..13] 和 FanSetting.cfg 的 $0_0..$0_D / $2_0..$2_D 一一对应：
//    [0] 是“>95°C 那一档”
//    [1]=>90, [2]=>85, ... [12]=>35, [13]=<=35 (MAX00)
// =============================================================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace FanService.Kernel
{
    public enum CoreStatus { NotInitialised = 0, WinIoFailed = 1, ConfigMissing = 2, Ready = 3 }

    public struct Telemetry
    {
        public int CpuTemp, GpuTemp;
        public int Fan1Rpm, Fan2Rpm;
        public int Fan1GoalRpm, Fan2GoalRpm;
        public int Fan1PwmPercent, Fan2PwmPercent;
        public bool Sensor1Ok, Sensor2Ok, AutoRunning;
        /// <summary>本机不在适配范围（别的品牌 / 固件没有提供 Bitland WMI 接口）。</summary>
        public bool PlatformUnsupported;
        /// <summary>不在适配范围时给用户看的一句话；正常时为空。</summary>
        public string PlatformNote;
    }

    /// <summary>14 档曲线（下标 = cfg 的节点号，0 = 最高温档 … 13 = MAX00）。</summary>
    public sealed class FanCurveConfig
    {
        internal const int Bands = 14;
        internal readonly int[] F1 = new int[Bands];
        internal readonly int[] F2 = new int[Bands];

        public int GetFanRpm(int fan, int node) => (fan == 0 ? F1 : F2)[node];
        public void SetFanRpm(int fan, int node, int rpm) => (fan == 0 ? F1 : F2)[node] = rpm;

        /// <summary>把这份曲线写进内核的当前档位表（= 原 WriteToCoreGlobals）。</summary>
        public void WriteToCoreGlobals() => FanCore.ApplyConfig(this);
    }

    public static class FanCore
    {
        private const int Bands = 14;

        // v1.1：EC 地址不写死在代码里（旧版写死的风扇块 0xC830–0xC83D、温度 0xC417–0xC41F、PWM 0x1805/0x1804 已删除）。
        // 首次启动自动校准后写进程序目录的 ec-map.txt，之后每次启动都从那里读。

        private sealed class Channel
        {
            public int[] Max = { 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60 };
            public int Cycle = 40;
            public int SuddenCycle = 10;
            public int TempDiff = 6;
            public int RaiseCounter;
            public int Index;
            public int LastTemp;
            public int CurrentSpeed = 1;   // 上一次下发的档位（初值 1：第一次一定写）
            public long LastWriteTick;
        }

        private static readonly Channel _ch1 = new Channel();
        private static readonly Channel _ch2 = new Channel();

        private static EcPort _port;
        private static CoreStatus _status = CoreStatus.NotInitialised;
        private static string _detail = "";
        private static int _tempSource;
        private static bool _unified;   // true = 一条曲线管两个风扇（两路同温同速）
        private static bool _autoRun;
        private static bool _intel;        // 酷睿版：没有 EC 读写入口，只走 BIOS WMI 监控
        private static bool _outOfScope;   // 酷睿版里 WMI 接口也不在（别的品牌机器）→ 本程序不适配
        private static int _intelFailStreak;   // 连续多少拍读不到数据，用来区分“偶发失败”和“根本不适配”
        private static bool _forcedOutOfScope; // 自测用：FANUI_FORCE_OUT_OF_SCOPE=1 强制模拟不适配

        /// <summary>不在适配范围时统一用这句话，界面和诊断都显示它。</summary>
        public const string OutOfScopeNote = "此机器不在程序适配范围";

        private static int _temp1, _temp2;
        private static int _fan1Rpm, _fan2Rpm, _fan1Goal, _fan2Goal;
        private static int _set1, _set2;

        // ---- EC 映射自检：地址漂了就用转速/温度看出来，然后自己找回来（不依赖 WMI 读数） ----
        private static long _readyAtMs;          // 初始化完成时刻，前 5 秒不判
        private static long _lastWatchMs;        // 上次自检时刻（每秒一次）
        private static int _bigRpmStreak, _zeroRpmStreak, _tempBadStreak;
        private static long _repairBlockUntilMs; // 修复失败后的冷却截止（10 分钟）
        private static bool _repairing;
        private static string _repairNote = "";
        // 整块平移最常见（拆电池后 EC 复位把 0xC41C 那一片挪到 0x041C），偏移量正负都试一遍，
        // 再配合“只挪温度”“只挪风扇块”两种半偏移。
        private static readonly int[] RepairDeltas =
        {
            0xC000, -0xC000, 0x8000, -0x8000, 0x4000, -0x4000,
            0x0100, -0x0100, 0x0040, -0x0040,
        };

        private static string SettingPath => Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg");

        // EC 自动校准结果（ec-map.txt）：v1.1 起地址一律来自这里，代码里没有任何写死的 EC 坐标。
        // _calTemp1/_calTemp2 = 温度字节地址（两者相同表示两个风扇共用同一个温度传感器）；
        // _calFanBase = 风扇块起始地址（= 风扇1 转速高字节；风扇2 转速 = +2，目标/设定依次 +4/+5、+12/+13）。
        // 0 = 还没校准：温度读数按无效处理，且不会往 EC 写任何转速。
        private static ushort _calTemp1, _calTemp2, _calFanBase;
        private static bool Calibrated => _calTemp1 != 0 && _calFanBase != 0;
        private static string _calLog = "";
        private static string EcMapPath => Path.Combine(AppContext.BaseDirectory, "ec-map.cfg");
        private static ushort TempAddr1 => _calTemp1;
        private static ushort TempAddr2 => _calTemp2;
        private static bool SameSensor => _calTemp1 == _calTemp2;
        private static ushort A_Fan1RpmHi => _calFanBase;
        private static ushort A_Fan1RpmLo => (ushort)(_calFanBase + 1);
        private static ushort A_Fan2RpmHi => (ushort)(_calFanBase + 2);
        private static ushort A_Fan2RpmLo => (ushort)(_calFanBase + 3);
        private static ushort A_Fan1Goal => (ushort)(_calFanBase + 4);
        private static ushort A_Fan2Goal => (ushort)(_calFanBase + 5);
        private static ushort A_Fan1Set => (ushort)(_calFanBase + 12);
        private static ushort A_Fan2Set => (ushort)(_calFanBase + 13);

        /// <summary>最近一次 EC 自动校准的输出（诊断用）。</summary>
        public static string CalibrationLog => _calLog;

        /// <summary>诊断用：当前 EC 校准映射（来自 ec-map.txt / 自动校准的结果）。</summary>
        public static string EcMapSummary
        {
            get
            {
                if (_outOfScope) return OutOfScopeNote;
                if (_intel) return "酷睿版：无 EC 映射（固件没有开放风扇读写）";
                if (!Calibrated) return "未校准（没有 ec-map.cfg）";
                string map = "temp1=0x" + _calTemp1.ToString("X4") + " · temp2=0x" + _calTemp2.ToString("X4") + " · fanbase=0x" + _calFanBase.ToString("X4");
                if (_repairNote.Length > 0) map += "（" + _repairNote + "）";
                return map;
            }
        }

        // ------------------------------------------------------------------------------------ 状态
        public static CoreStatus Status => _status;

        public static string StatusText
        {
            get
            {
                switch (_status)
                {
                    case CoreStatus.Ready:
                        if (_outOfScope) return OutOfScopeNote;
                        if (_intel) return "酷睿版：监控模式（不控风扇）";
                        return Calibrated ? "EC 链路就绪" : "EC 链路就绪（未校准）";
                    case CoreStatus.WinIoFailed:
                        return string.IsNullOrEmpty(_detail) ? "PawnIO 初始化失败" : "PawnIO 初始化失败：" + _detail;
                    case CoreStatus.ConfigMissing: return "缺少 FanSetting.cfg";
                    default: return "未初始化";
                }
            }
        }

        public static CoreStatus Initialize()
        {
            if (_status == CoreStatus.Ready) return _status;
            _detail = "";

            // 酷睿版：固件只开放了 Bitland WMI，没有 EC 读写入口，所以不碰 PawnIO，
            // 监控数据直接从 BIOS WMI（命令 9）来。
            if (Platform.IsIntel)
            {
                _intel = true;
                try { if (File.Exists(SettingPath)) ReloadSettingCfgFromDisk(); } catch { }
                // 酷睿版靠 Bitland 那套私有 WMI 取数，别的品牌的机器上连这个类都不存在。
                // 先问一次接口在不在：不在就直接标成“不适配”，界面不会挂一堆空白卡片。
                // 诊断用：FANUI_FORCE_OUT_OF_SCOPE=1 可强制模拟“不适配的机器”，用来验证提示界面。
                _forcedOutOfScope = Environment.GetEnvironmentVariable("FANUI_FORCE_OUT_OF_SCOPE") == "1";
                if (!FanUi.Services.MiWmi.Available) MarkOutOfScope();
                IntelPoll();
                if (_forcedOutOfScope) MarkOutOfScope();
                _status = CoreStatus.Ready;
                return _status;
            }

            try
            {
                if (_port == null) _port = new EcPort();
                if (!_port.Open())
                {
                    _detail = _port.LastError;
                    _status = CoreStatus.WinIoFailed;
                    return _status;
                }

                // FanSetting.cfg 是可选的：存在就按它覆盖内置默认值，没有就用上面的内置表。
                if (File.Exists(SettingPath)) ReloadSettingCfgFromDisk();
                try { LoadEcMap(); } catch { }

                _port.SetReadPhase(false);
                _status = CoreStatus.Ready;
                // 首次使用（程序目录里还没有 ec-map.txt）：自动校准一次，写 ec-map.txt 并立即生效。
                if (!Calibrated)
                {
                    try { AutoCalibrateEc(); } catch { }
                }
                _readyAtMs = Environment.TickCount64;
                PollTempCore();
                PollDisplayCore();
                return _status;
            }
            catch (Exception ex)
            {
                _detail = ex.Message;
                _status = CoreStatus.WinIoFailed;
                return _status;
            }
        }

        public static Telemetry GetTelemetry()
        {
            var t = new Telemetry();
            if (_status != CoreStatus.Ready) return t;
            t.CpuTemp = _temp1;
            t.GpuTemp = _temp2;
            t.Sensor1Ok = _temp1 > 0 && _temp1 < 130;
            t.Sensor2Ok = _temp2 > 0 && _temp2 < 130;
            t.Fan1Rpm = _fan1Rpm;
            t.Fan2Rpm = _fan2Rpm;
            t.Fan1GoalRpm = _fan1Goal;
            t.Fan2GoalRpm = _fan2Goal;
            t.Fan1PwmPercent = 0;   // v1.1：PWM 地址（旧版写死的 0x1805/0x1804）已删除，不再读
            t.Fan2PwmPercent = 0;
            t.AutoRunning = _autoRun;
            t.PlatformUnsupported = _outOfScope;
            t.PlatformNote = _outOfScope ? OutOfScopeNote : "";
            return t;
        }

        // ------------------------------------------------------------------------------------ 读温度
        public static void PollTemperatureOnly()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) { IntelPoll(); return; }
            PollTempCore();
        }

        private static void PollTempCore()
        {
            // 温度统一用 BIOS WMI 功能 9：CPU、GPU 各一个（和 EC 温度字节同源，GPU 也由它给出）。
            try
            {
                int wf1, wf2, wcpu, wgpu;
                if (FanUi.Services.MiWmi.GetFanTemp(out wf1, out wf2, out wcpu, out wgpu))
                {
                    if (wcpu > 0 && wcpu < 130) _temp1 = wcpu;
                    if (wgpu > 0 && wgpu < 130) _temp2 = wgpu;
                    return;
                }
            }
            catch { }

            // WMI 读不到时退回 EC 直读（原来那一路）。
            if (_calTemp1 == 0) return;
            _port.SetReadPhase(true);
            try
            {
                try { _temp1 = _port.Read(TempAddr1); } catch { }
                if (!SameSensor) { try { _temp2 = _port.Read(TempAddr2); } catch { } }
                else _temp2 = _temp1;
            }
            finally { _port.SetReadPhase(false); }
        }

        // ------------------------------------------------------------------------------------ 读显示
        public static void PollDisplayOnly()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) { IntelPoll(); return; }
            PollDisplayCore();
        }

        private static void PollDisplayCore()
        {
            if (_calFanBase == 0) return;
            _port.SetReadPhase(true);
            try
            {
                try { _fan1Rpm = ReadRpm(A_Fan1RpmHi, A_Fan1RpmLo); } catch { }
                try { _fan2Rpm = ReadRpm(A_Fan2RpmHi, A_Fan2RpmLo); } catch { }
                try { _fan1Goal = 100 * _port.Read(A_Fan1Goal); } catch { }
                try { _fan2Goal = 100 * _port.Read(A_Fan2Goal); } catch { }
            }
            finally { _port.SetReadPhase(false); }
        }

        public static void PollOnly() => PollDisplayOnly();

        private static int ReadRpm(ushort hiAddr, ushort loAddr)
        {
            int hi = _port.Read(hiAddr);
            int lo = _port.Read(loAddr);
            return (hi != 0 && hi != lo) ? ((hi << 8) | lo) : lo;
        }

        /// <summary>酷睿版的一拍：温度和两个风扇转速都来自 BIOS WMI（命令 9）。</summary>
        private static void IntelPoll()
        {
            try
            {
                int f1, f2, cpu, gpu;
                if (!FanUi.Services.MiWmi.GetFanTemp(out f1, out f2, out cpu, out gpu))
                {
                    // 接口在、命令却被固件拒了：偶发一次不算数，连续 5 拍才判为不适配。
                    if (++_intelFailStreak >= 5) MarkOutOfScope();
                    return;
                }
                _intelFailStreak = 0;
                // 之前判过不适配，这里能读到数据就自动恢复（强制模拟的时候不恢复，否则测不出来）
                if (!_forcedOutOfScope) _outOfScope = false;
                if (cpu > 0 && cpu < 130) _temp1 = cpu;
                if (gpu > 0 && gpu < 130) _temp2 = gpu;
                if (f1 > 0) _fan1Rpm = f1;
                if (f2 > 0) _fan2Rpm = f2;
                _fan1Goal = -1;   // 酷睿版没有目标转速可读
                _fan2Goal = -1;
            }
            catch { }
        }

        /// <summary>判定“本机不在适配范围”：清掉可能残留的转速/目标值，剩下的交给界面。</summary>
        private static void MarkOutOfScope()
        {
            _outOfScope = true;
            _intelFailStreak = 0;
            _fan1Goal = -1;
            _fan2Goal = -1;
        }

        // ------------------------------------------------------------------------------------ 取温来源
        public static void SetTempSource(int mode)
        {
            if (mode < 0) mode = 0;
            if (mode > 2) mode = 2;
            _tempSource = mode;
        }

        /// <summary>两路是否用同一条曲线（同一温度）。false = 每个风扇各跟自己的温度。</summary>
        public static void SetUnified(bool on) => _unified = on;

        /// <summary>Drop cached speed and force the next check to write both fans to EC immediately.</summary>
        public static void ForceRefreshSpeeds()
        {
            _ch1.CurrentSpeed = -1;
            _ch2.CurrentSpeed = -1;
            _ch1.Index = _ch1.Cycle;
            _ch2.Index = _ch2.Cycle;
        }

        // ------------------------------------------------------------------------------------ 调速
        /// <summary>自动调速的一拍：10 次阶梯 + 高温档抬升。会临时把 _autoRun 置 true。</summary>
        public static void PumpControl()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) return;

            EcWatchdog();   // 一秒一次的廉价自检：映射漂了就靠转速/温度看出来

            _autoRun = true;
            try
            {
                int use1 = _temp1, use2 = _temp2;
                if (_tempSource != 0)
                {
                    int g = GpuTemp.ReadCelsius();
                    if (g >= 5)
                    {
                        if (_tempSource == 1)
                        {
                            use1 = g;
                            if (!SameSensor) use2 = g;
                        }
                        else
                        {
                            if (g > use1) use1 = g;
                            if (!SameSensor && g > use2) use2 = g;
                        }
                    }
                }

                // 原 autoControl(): 自己的传感器读到 0 时借另一个传感器的温度
                int t1 = use1 == 0 ? use2 : use1;
                int t2 = use2 == 0 ? use1 : use2;

                // 「一条曲线管两个」：两路取同一个温度（取高的那个），转速就不会一个 6000 一个 3500。
                if (_unified)
                {
                    int m = t1 > t2 ? t1 : t2;
                    t1 = m; t2 = m;
                    use1 = m; use2 = m;
                }

                for (int i = 0; i < 10; i++)
                {
                    Step(_ch1, t1);
                    _ch1.Index = (_ch1.Index == _ch1.Cycle) ? 0 : _ch1.Index + 1;
                    Step(_ch2, t2);
                    _ch2.Index = (_ch2.Index == _ch2.Cycle) ? 0 : _ch2.Index + 1;
                }
            }
            finally
            {
                _autoRun = false;
            }
        }

        private static void Step(Channel ch, int temp)
        {
            bool check = false;

            if (ch.LastTemp != 0 && Math.Abs(temp - ch.LastTemp) > ch.TempDiff)
            {
                if (ch.RaiseCounter >= ch.SuddenCycle)
                {
                    check = true;
                    ch.RaiseCounter = 0;
                }
                else
                {
                    ch.RaiseCounter++;
                    if (ch.Index == ch.Cycle)
                    {
                        check = true;
                        ch.RaiseCounter = 0;
                    }
                }
            }
            else if (ch.Index == ch.Cycle)
            {
                check = true;
                ch.RaiseCounter = 0;
            }

            if (!check) return;

            ch.RaiseCounter = 0;
            int newSpeed = BandSpeed(ch, temp);
            if (newSpeed != ch.CurrentSpeed)
            {
                WriteSpeed(ch, newSpeed);
            }
            else if (ch.CurrentSpeed >= 1 && ch.LastWriteTick != 0
                     && Environment.TickCount64 - ch.LastWriteTick > 15000)
            {
                WriteSpeed(ch, newSpeed);   // re-assert: an EC write may have been dropped silently
            }
            ch.LastTemp = temp;
        }

        private static int BandSpeed(Channel ch, int temp)
        {
            if (temp > 95) return ch.Max[0];
            if (temp > 90) return ch.Max[1];
            if (temp > 85) return ch.Max[2];
            if (temp > 80) return ch.Max[3];
            if (temp > 75) return ch.Max[4];
            if (temp > 70) return ch.Max[5];
            if (temp > 65) return ch.Max[6];
            if (temp > 60) return ch.Max[7];
            if (temp > 55) return ch.Max[8];
            if (temp > 50) return ch.Max[9];
            if (temp > 45) return ch.Max[10];
            if (temp > 40) return ch.Max[11];
            if (temp > 35) return ch.Max[12];
            return ch.Max[13];
        }

        private static void WriteSpeed(Channel ch, int speed)
        {
            if (_calFanBase == 0) return;   // 还没校准：不知道 Set_RPM 在哪，绝不写 EC
            bool first = ReferenceEquals(ch, _ch1);
            _port.Write(first ? A_Fan1Set : A_Fan2Set, (byte)speed);
            ch.CurrentSpeed = speed;
            ch.LastWriteTick = Environment.TickCount64;
            if (first) _set1 = speed; else _set2 = speed;
        }

        /// <summary>交还 EC：两个 Set_RPM 写 0，之后由 EC 自己的曲线接管。</summary>
        public static void StopAndReleaseFans()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) return;
            if (_calFanBase != 0)
            {
                try
                {
                    _port.Write(A_Fan1Set, 0);
                    _port.Write(A_Fan2Set, 0);
                }
                catch { }
            }
            _set1 = 0; _set2 = 0;
            PollDisplayOnly();
        }

        public static void Shutdown()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) return;
            if (_calFanBase != 0)
            {
                try
                {
                    _port.Write(A_Fan1Set, 0);
                    _port.Write(A_Fan2Set, 0);
                }
                catch { }
            }
            _port.Close();
            _status = CoreStatus.NotInitialised;
            _set1 = 0; _set2 = 0;
        }

        // ------------------------------------------------------------------------------------ 曲线配置
        public static FanCurveConfig ReadConfig()
        {
            var c = new FanCurveConfig();
            Array.Copy(_ch1.Max, c.F1, Bands);
            Array.Copy(_ch2.Max, c.F2, Bands);
            return c;
        }

        public static void ApplyConfig(FanCurveConfig c)
        {
            Array.Copy(c.F1, _ch1.Max, Bands);
            Array.Copy(c.F2, _ch2.Max, Bands);
        }

        private static int NodeFromKey(string key)
        {
            char c = char.ToUpperInvariant(key[3]);
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'A' && c <= 'D') return 10 + (c - 'A');
            return -1;
        }

        private static bool TryParseLeadingInt(string s, out int v)
        {
            v = 0;
            if (string.IsNullOrEmpty(s)) return false;
            int i = 0;
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
            int start = i;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            if (i == start) return false;
            return int.TryParse(s.Substring(start, i - start), out v);
        }

        /// <summary>重读 FanSetting.cfg：返回读到的项目数，-1 = 读不到文件。</summary>
        public static int ReloadSettingCfgFromDisk()
        {
            if (!File.Exists(SettingPath)) return -1;
            string[] lines;
            try { lines = File.ReadAllLines(SettingPath); } catch { return -1; }

            int applied = 0;
            foreach (string raw in lines)
            {
                string t = raw.Trim();
                if (t.Length < 4 || t[0] != '$') continue;
                int hash = t.IndexOf('#');
                if (hash < 0) continue;
                if (!TryParseLeadingInt(t.Substring(hash + 1), out int v)) continue;

                string key = t.Substring(0, 4);
                char sel = char.ToUpperInvariant(key[3]);

                bool f1 = key.StartsWith("$0_"), f2 = key.StartsWith("$2_");
                if (!f1 && !f2) continue;
                Channel ch = f1 ? _ch1 : _ch2;

                if (sel == 'X') { ch.Cycle = v; applied++; }
                else if (sel == 'Y') { ch.SuddenCycle = v; applied++; }
                else if (sel == 'Z') { ch.TempDiff = v; applied++; }
                else
                {
                    int node = NodeFromKey(key);
                    if (node < 0) continue;
                    ch.Max[node] = v;
                    applied++;
                }
            }
            return applied;
        }

        /// <summary>把内核当前的 14 档曲线写回 FanSetting.cfg（只改 $0_ / $2_ 的数字档位）。</summary>
        public static bool WriteCurveToSettingCfg(out string err)
        {
            err = "";
            try
            {
                if (!File.Exists(SettingPath)) { err = "找不到 FanSetting.cfg"; return false; }
                string[] lines = File.ReadAllLines(SettingPath);

                for (int i = 0; i < lines.Length; i++)
                {
                    string t = lines[i].Trim();
                    if (t.Length < 4 || t[0] != '$') continue;
                    string key = t.Substring(0, 4);
                    bool f1 = key.StartsWith("$0_"), f2 = key.StartsWith("$2_");
                    if (!f1 && !f2) continue;
                    int node = NodeFromKey(key);
                    if (node < 0) continue;
                    int hash = t.IndexOf('#');
                    if (hash < 0) continue;

                    int v = f2 ? _ch2.Max[node] : _ch1.Max[node];
                    string head = t.Substring(0, hash);
                    string tail = t.Substring(hash + 1).Trim();
                    int semi = tail.IndexOf(';');
                    string after = semi >= 0 ? tail.Substring(semi) : ";";
                    lines[i] = head + "#" + v.ToString(CultureInfo.InvariantCulture) + after;
                }

                var sb = new StringBuilder();
                for (int i = 0; i < lines.Length; i++)
                {
                    sb.Append(lines[i]);
                    if (i + 1 < lines.Length) sb.Append("\n");
                }
                File.WriteAllText(SettingPath, sb.ToString(), new UTF8Encoding(true));
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
        }
        // ------------------------------------------------------------------------------------ EC 自动校准
        private static int ParseCalNum(string s)
        {
            s = (s ?? "").Trim();
            try
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return int.Parse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                return int.Parse(s, CultureInfo.InvariantCulture);
            }
            catch { return -1; }
        }

        private static void LoadEcMap()
        {
            // 老版本叫 ec-map.txt：第一次跑新版时改名成 .cfg（配置文件统一用 ini/cfg）
            try
            {
                string old = Path.Combine(AppContext.BaseDirectory, "ec-map.txt");
                if (!File.Exists(EcMapPath) && File.Exists(old)) File.Move(old, EcMapPath);
            }
            catch { }
            if (!File.Exists(EcMapPath)) return;
            foreach (string raw in File.ReadAllLines(EcMapPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                if (k == "repair") { _repairNote = val; continue; }   // 上次修复记录，跟映射一起存
                int v = ParseCalNum(val);
                // 地址不再限定在 0xC4xx / 0xC8xx：拆装电池后 EC 复位能把整块数据挪到 0x0xxx。
                if (k == "temp1" && v > 0 && v <= 0xFFFF) _calTemp1 = (ushort)v;
                else if (k == "temp2" && v > 0 && v <= 0xFFFF) _calTemp2 = (ushort)v;
                else if (k == "fanbase" && v > 0 && v <= 0xFFF2) _calFanBase = (ushort)v;
                // 旧版 v1.0 的 fandelta 行忽略：没有 fanbase 就当作未校准，启动时重新自动校准。
            }
        }

        private static void SaveEcMap()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# EC 自动校准结果（首次启动自动生成）。删掉这个文件并重启程序就会重新自动校准。");
            sb.AppendLine("temp1=" + (_calTemp1 != 0 ? "0x" + _calTemp1.ToString("X4") : "0"));
            sb.AppendLine("temp2=" + (_calTemp2 != 0 ? "0x" + _calTemp2.ToString("X4") : "0"));
            sb.AppendLine("fanbase=" + (_calFanBase != 0 ? "0x" + _calFanBase.ToString("X4") : "0"));
            if (_repairNote.Length > 0) sb.AppendLine("repair=" + _repairNote);
            File.WriteAllText(EcMapPath, sb.ToString(), new UTF8Encoding(false));
        }

        // ---- EC 映射自检 / 修复 ---------------------------------------------------------------
        /// <summary>
        /// 每秒一次的自检：多读 5 个 EC 字节（温度 1 + 两路转速 4），不碰 WMI。
        /// 判据只用我们自己的写值和风扇转速线，WMI 只在真要修的时候当裁判。
        /// </summary>
        private static void EcWatchdog()
        {
            if (_status != CoreStatus.Ready || _intel || !Calibrated) return;
            long now = Environment.TickCount64;
            if (now - _readyAtMs < 5000) return;     // 刚启动读数还没稳
            if (now - _lastWatchMs < 1000) return;   // 一秒一次
            if (_repairing) return;
            _lastWatchMs = now;

            int t, r1, r2;
            _port.SetReadPhase(true);
            try
            {
                t = _port.Read(TempAddr1);
                r1 = ReadRpm(A_Fan1RpmHi, A_Fan1RpmLo);
                r2 = ReadRpm(A_Fan2RpmHi, A_Fan2RpmLo);
            }
            catch { return; }
            finally { _port.SetReadPhase(false); }

            // 实测上限约 5800/5600（60 档就是峰值，写 66/70 会被固件钳回 60），所以 >6500 必是垃圾字节；
            // 0 值只在“我们确实要求它转”时才算数（曲线填 0 = 交还 EC，此时不判）。
            bool tooBig = r1 > 6500 || r2 > 6500;
            bool zeroWhileDriving = (_set1 >= 20 && r1 < 200) || (_set2 >= 20 && r2 < 200);
            bool tempBad = t == 0 || t > 105;        // 0xFF / 0xFFFF 也落在这里

            _bigRpmStreak = tooBig ? _bigRpmStreak + 1 : 0;
            _zeroRpmStreak = zeroWhileDriving ? _zeroRpmStreak + 1 : 0;
            _tempBadStreak = tempBad ? _tempBadStreak + 1 : 0;

            if (_bigRpmStreak < 3 && _tempBadStreak < 3 && _zeroRpmStreak < 5) return;
            _bigRpmStreak = _zeroRpmStreak = _tempBadStreak = 0;
            if (Environment.TickCount64 < _repairBlockUntilMs) return;   // 刚失败过，冷却中
            TryRepairEcMap();
        }

        /// <summary>候选地址上读一组值，结构对得上才认（温度 ±3°C、转速 ±250 RPM）。</summary>
        private static bool MapLooksRight(ushort temp, ushort fanbase, int wcpu, int wf1, int wf2,
                                          out int t1, out int r1, out int r2)
        {
            t1 = r1 = r2 = 0;
            _port.SetReadPhase(true);
            try
            {
                t1 = _port.Read(temp);
                r1 = ReadRpm(fanbase, (ushort)(fanbase + 1));
                r2 = ReadRpm((ushort)(fanbase + 2), (ushort)(fanbase + 3));
            }
            catch { return false; }
            finally { _port.SetReadPhase(false); }

            if (t1 < 15 || t1 > 110) return false;
            if (Math.Abs(t1 - wcpu) > 3) return false;
            if (wf1 > 0 && Math.Abs(r1 - wf1) > 250) return false;
            if (wf2 > 0 && Math.Abs(r2 - wf2) > 250) return false;
            return true;
        }

        private static void RepairLog(string text)
        {
            try
            {
                string dir = Path.Combine(AppContext.BaseDirectory, "log");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "ec-repair.log"), text, new UTF8Encoding(false));
            }
            catch { }
        }

        private static bool TryRepairEcMap()
        {
            if (_repairing) return false;
            _repairing = true;
            var sb = new StringBuilder();
            sb.AppendLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] 自检：EC 映射可疑，开始试探");
            bool ok = false;
            try
            {
                int wf1, wf2, wcpu, wgpu;
                if (!FanUi.Services.MiWmi.GetFanTemp(out wf1, out wf2, out wcpu, out wgpu) || wcpu <= 0)
                {
                    sb.AppendLine("  BIOS WMI 拿不到参考值，跳过自动修复");
                }
                else
                {
                    sb.AppendLine("  WMI 参考：CPU " + wcpu + "°C · GPU " + wgpu + "°C · 风扇 " + wf1 + "/" + wf2 + " RPM");
                    ushort oldT = _calTemp1, oldT2 = _calTemp2, oldF = _calFanBase;
                    foreach (int d in RepairDeltas)
                    {
                        for (int mode = 0; mode < 3 && !ok; mode++)
                        {
                            int to = mode == 1 ? 0 : d;
                            int fo = mode == 2 ? 0 : d;
                            int t = oldT + to, f = oldF + fo;
                            if (t <= 0 || t > 0xFFFF || f <= 0 || f > 0xFFF2) continue;
                            if (t == oldT && f == oldF) continue;
                            int t1, r1, r2;
                            if (!MapLooksRight((ushort)t, (ushort)f, wcpu, wf1, wf2, out t1, out r1, out r2)) continue;
                            sb.AppendLine("  候选 temp 0x" + t.ToString("X4") + " / fanbase 0x" + f.ToString("X4")
                                + " → " + t1 + "°C · " + r1 + "/" + r2 + " RPM，结构相符");

                            // 写-回读验证：读对、写也得对。曲线填 0（交还 EC）时不写，只认读值。
                            if (_set1 >= 1)
                            {
                                _port.SetReadPhase(false);
                                try { _port.Write((ushort)(f + 12), (byte)_set1); } catch { }
                                Thread.Sleep(900);
                                int g = 0;
                                _port.SetReadPhase(true);
                                try { g = _port.Read((ushort)(f + 4)); } catch { }
                                finally { _port.SetReadPhase(false); }
                                if (g <= 0 || Math.Abs(g - _set1) > 3)
                                {
                                    sb.AppendLine("  写验证失败（回读目标 " + g + " ≠ " + _set1 + "），换下一个候选");
                                    continue;
                                }
                            }

                            _calTemp1 = (ushort)t;
                            int t2 = oldT2 == oldT ? t : t + ((int)oldT2 - (int)oldT);
                            _calTemp2 = (ushort)(t2 > 0 && t2 <= 0xFFFF ? t2 : t);
                            _calFanBase = (ushort)f;
                            _repairNote = "修复 " + DateTime.Now.ToString("MM-dd HH:mm") + " 0x" + oldT.ToString("X4")
                                + "/0x" + oldF.ToString("X4") + " → 0x" + t.ToString("X4") + "/0x" + f.ToString("X4");
                            try { SaveEcMap(); } catch { }   // 映射和「上次修复」一起写进 ec-map.cfg
                            sb.AppendLine("  已写回 ec-map.cfg，新映射生效");
                            ok = true;
                            PollDisplayCore();
                        }
                    }
                    if (!ok) sb.AppendLine("  没有找到结构相符的地址，保留原映射，等人工校准");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("  试探出错：" + ex.Message);
            }
            finally
            {
                _repairing = false;
                RepairLog(sb.ToString());
                if (!ok)
                {
                    _repairBlockUntilMs = Environment.TickCount64 + 10 * 60 * 1000;
                    _repairNote = "自检失败（待人工校准）";
                }
            }
            return ok;
        }

        private static byte CalRead(ushort addr)
        {
            try { return _port.Read(addr); } catch { return 0; }
        }

        private static int CalRpm(byte hi, byte lo) => (hi != 0 && hi != lo) ? ((hi << 8) | lo) : lo;

        /// <summary>
        /// EC 自动校准：用 BIOS WMI 功能 9 的读数（CPU/GPU 温度、两个风扇转速）当标尺，
        /// 扫整个 0x0000–0xFFFF（温度、风扇块都在这片地址里），找同一组数值的地址；
        /// 温度候选做时序比对；风扇候选临时写入两个错开的测试档位并回读 WMI 验证，测完恢复原值；
        /// 一轮没完全对上会自动再试，最多 3 轮。找到了就写 ec-map.cfg 并立刻生效。
        /// 首次启动（没有 ec-map.cfg）会自动调用一次；之后也可在设置页手动重跑。
        /// </summary>
        // ---- 校准辅助：WMI 参考、候选评分、时序比对、写入回读验证 --------------------------
        private static bool CalWmi(out int f1, out int f2, out int cpu, out int gpu)
        {
            f1 = f2 = cpu = gpu = 0;
            try { return FanUi.Services.MiWmi.GetFanTemp(out f1, out f2, out cpu, out gpu); }
            catch { return false; }
        }

        private static int CalReadByte(ushort addr)
        {
            _port.SetReadPhase(false);
            try { return _port.Read(addr); }
            catch { return -1; }
        }

        private static int CalRpmAt(ushort hi)
        {
            int h = CalReadByte(hi);
            int l = CalReadByte((ushort)(hi + 1));
            if (h < 0 || l < 0) return -1;
            return (h != 0 && h != l) ? ((h << 8) | l) : l;
        }

        /// <summary>温度候选的短时序比对：隔一会儿再采几次，看 EC 字节是否一直跟 WMI 的 CPU 温度对得上。</summary>
        private static bool CalVerifyTemp(ushort addr, int samples, out string why)
        {
            why = "";
            int ok = 0, total = 0, follow = 0, bad = 0;
            int lastW = -1, lastE = -1;
            for (int k = 0; k < samples; k++)
            {
                int f1, f2, cpu, gpu;
                if (!CalWmi(out f1, out f2, out cpu, out gpu)) { Thread.Sleep(250); continue; }
                int e = CalReadByte(addr);
                if (e < 0) { Thread.Sleep(250); continue; }
                total++;
                if (Math.Abs(e - cpu) <= 1) ok++;
                if (lastW >= 0 && lastE >= 0 && cpu != lastW)
                {
                    if (e != lastE) { if ((cpu - lastW) * (e - lastE) > 0) follow++; else bad++; }
                    else bad++;
                }
                lastW = cpu; lastE = e;
                if (k < samples - 1) Thread.Sleep(250);
            }
            if (total == 0) { why = "读不到"; return false; }
            if (ok < total - 1) { why = "只对上 " + ok + "/" + total + " 次"; return false; }
            if (bad > follow) { why = "WMI 变了它不跟"; return false; }
            why = "对上 " + ok + "/" + total + " 次" + (follow > 0 ? "，同步变化 " + follow + " 次" : "");
            return true;
        }

        /// <summary>风扇候选的被动时序比对：隔一会儿读一次候选块的转速，和 WMI 报的两个转速比。</summary>
        private static bool CalVerifyFanPassive(ushort baseAddr, int samples, out string why)
        {
            why = "";
            int ok = 0, total = 0, follow = 0, bad = 0;
            int lw1 = -1, lw2 = -1, le1 = -1, le2 = -1;
            for (int k = 0; k < samples; k++)
            {
                int f1, f2, cpu, gpu;
                if (!CalWmi(out f1, out f2, out cpu, out gpu)) { Thread.Sleep(200); continue; }
                int r1 = CalRpmAt(baseAddr), r2 = CalRpmAt((ushort)(baseAddr + 2));
                if (r1 < 0 || r2 < 0) { Thread.Sleep(200); continue; }
                total++;
                if (Math.Abs(r1 - f1) <= 200 && Math.Abs(r2 - f2) <= 200) ok++;
                if (lw1 >= 0)
                {
                    bool moved = Math.Abs(f1 - lw1) >= 80 || Math.Abs(f2 - lw2) >= 80;
                    if (moved)
                    {
                        bool f1ok = Math.Abs(f1 - lw1) < 80 || (f1 - lw1) * (r1 - le1) > 0;
                        bool f2ok = Math.Abs(f2 - lw2) < 80 || (f2 - lw2) * (r2 - le2) > 0;
                        if (f1ok && f2ok) follow++; else bad++;
                    }
                }
                lw1 = f1; lw2 = f2; le1 = r1; le2 = r2;
                if (k < samples - 1) Thread.Sleep(200);
            }
            if (total == 0) { why = "读不到"; return false; }
            if (ok < total - 1) { why = "只对上 " + ok + "/" + total + " 次"; return false; }
            if (bad > follow) { why = "WMI 变了它不跟"; return false; }
            why = "对上 " + ok + "/" + total + " 次" + (follow > 0 ? "，同步变化 " + follow + " 次" : "");
            return true;
        }

        /// <summary>
        /// 写入回读验证：把候选风扇块的 Set_RPM 临时写成两个明显不同的档位（错开两个风扇），
        /// 再看 EC 自己的目标档位寄存器（fanbase+4 / +5）是不是立刻跟到了这两个值——EC 接受设定后
        /// 才会把 Set 抄进 Goal；测完把原来的 Set 值写回去。
        /// 不用 WMI 的 RPM 当判据：风扇加减速有惯性（实测 5 秒才动约 250 RPM），跟不上 60→42 的大跳变。
        /// </summary>
        private static bool CalVerifyFanActive(ushort baseAddr, int wFan1, int wFan2, out string detail)
        {
            detail = "";
            int old1 = CalReadByte((ushort)(baseAddr + 12));
            int old2 = CalReadByte((ushort)(baseAddr + 13));
            if (old1 < 0 || old2 < 0) { detail = "读不到候选块的 Set 寄存器"; return false; }
            int cur = Math.Max(Math.Max(wFan1, wFan2), 3000);
            int hi = cur / 100 + 6; if (hi > 60) hi = 60; if (hi < 35) hi = 35;
            int lo = hi - 18; if (lo < 20) lo = 20;
            if (hi - lo < 12) hi = Math.Min(60, lo + 12);
            bool ok = false;
            int g1 = -1, g2 = -1;
            try
            {
                _port.SetReadPhase(false);
                _port.Write((ushort)(baseAddr + 12), (byte)hi);
                _port.Write((ushort)(baseAddr + 13), (byte)lo);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 3000)
                {
                    Thread.Sleep(150);
                    g1 = CalReadByte((ushort)(baseAddr + 4));
                    g2 = CalReadByte((ushort)(baseAddr + 5));
                    if (g1 >= 0 && g2 >= 0 && Math.Abs(g1 - hi) <= 1 && Math.Abs(g2 - lo) <= 1) { ok = true; break; }
                }
            }
            catch (Exception ex) { detail = "写入测试出错：" + ex.Message; }
            finally
            {
                try
                {
                    _port.SetReadPhase(false);
                    _port.Write((ushort)(baseAddr + 12), (byte)old1);
                    _port.Write((ushort)(baseAddr + 13), (byte)old2);
                }
                catch { }
            }
            if (detail == "")
                detail = "写 风扇1=" + hi + "档 / 风扇2=" + lo + "档 → EC 目标档位回读 " + g1 + " / " + g2 + " 档" + (ok ? "，跟上了" : "，没跟上");
            return ok;
        }

        /// <summary>风扇块结构自检：目标/设定字节都在合法档位范围、PWM 小、保留区为 0，避免往不像风扇块的地址写测试值。</summary>
        private static bool CalFanBlockPlausible(byte[] ec, int i)
        {
            if (i < 0 || i + 15 >= ec.Length) return false;
            // 两个风扇的目标档位必须都是 1–60：镜像块（如 0x049B）目标字节是 0，绝不能拿去写测试值
            if (ec[i + 4] == 0 || ec[i + 5] == 0) return false;
            if (ec[i + 4] > 60 || ec[i + 5] > 60) return false;
            if (ec[i + 6] > 10 || ec[i + 7] > 10) return false;
            for (int k = 8; k < 12; k++) if (ec[i + k] != 0) return false;
            if (ec[i + 12] > 60 || ec[i + 13] > 60) return false;
            return true;
        }

        /// <summary>
        /// EC 自动校准：用 BIOS WMI 功能 9 的读数（CPU/GPU 温度、两个风扇转速）当标尺，
        /// 扫整个 0x0000–0xFFFF 找候选；候选要再过两道关：
        ///   1) 时序比对——隔一会儿再采几次，数值要一直跟 WMI 对得上；
        ///   2) 风扇块做写入回读验证——临时把两个风扇错开成不同档位，看 EC 目标档位寄存器跟不跟；
        /// 一轮没完全对上会自动再试，最多 3 轮。找到就写 ec-map.cfg 并立刻生效。
        /// </summary>
        public static string AutoCalibrateEc()
        {
            if (_intel) return "酷睿版：固件没有开放 EC 读写，不需要也无法校准（转速/温度直接来自 BIOS WMI）。";
            string log = AutoCalibrateEcCore();
            _calLog = log;
            // 手动校准完给自检一个缓冲期，顺便清掉之前的失败冷却
            _readyAtMs = Environment.TickCount64;
            _repairBlockUntilMs = 0;
            _bigRpmStreak = _zeroRpmStreak = _tempBadStreak = 0;
            return log;
        }

        private static string AutoCalibrateEcCore()
        {
            var sb = new StringBuilder();
            sb.AppendLine("EC 自动校准（多轮尝试 + 时序比对 + 写入回读验证）");
            if (_status != CoreStatus.Ready || _port == null)
            {
                sb.AppendLine("风扇内核没就绪：" + StatusText);
                return sb.ToString();
            }

            int wFan1, wFan2, wCpu, wGpu;
            if (!CalWmi(out wFan1, out wFan2, out wCpu, out wGpu))
            {
                sb.AppendLine("读不到 BIOS WMI 的参考读数（功能 9）。需要管理员权限 / FanService 在线。");
                return sb.ToString();
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool changed = false;
            bool tempDone = false, fanDone = false;
            const int MaxRounds = 3;

            for (int round = 1; round <= MaxRounds && (!tempDone || !fanDone); round++)
            {
                if (round > 1)
                {
                    Thread.Sleep(900);
                    if (!CalWmi(out wFan1, out wFan2, out wCpu, out wGpu))
                    {
                        sb.AppendLine("第 " + round + " 轮：读不到 WMI 参考值，跳过。");
                        continue;
                    }
                }
                sb.AppendLine("第 " + round + " 轮 WMI 参考：CPU " + wCpu + "°C · GPU " + wGpu + "°C · 风扇1 " + wFan1 + " RPM · 风扇2 " + wFan2 + " RPM");
                bool tempValid = wCpu > 0 && wCpu < 130;
                bool fanValid = wFan1 > 0 && wFan1 < 20000 && wFan2 > 0 && wFan2 < 20000;
                if (!tempValid && !fanValid)
                {
                    sb.AppendLine("  WMI 给的参考值也不正常，这轮跳过。");
                    continue;
                }

                // 整个 0x0000–0xFFFF 都扫：拆装电池后 EC 复位可能把数据块搬到别处
                var ec = new byte[0x10000];
                int badRead = 0;
                _port.SetReadPhase(false);
                for (int i = 0; i < ec.Length; i++)
                {
                    try { ec[i] = _port.Read((ushort)i); }
                    catch { ec[i] = 0; badRead++; }
                }
                if (badRead > 0) sb.AppendLine("  扫描时有 " + badRead + " 个地址读取失败（按 0 处理）。");

                // ---------------- 温度 ----------------
                if (!tempDone && tempValid)
                {
                    int cnt = 0;
                    var cand = new StringBuilder();
                    var cands = new List<int[]>();
                    for (int i = 0; i < ec.Length; i++)
                    {
                        if (ec[i] != wCpu) continue;
                        cnt++;
                        if (cnt <= 8) cand.Append(" 0x").Append(i.ToString("X4"));
                        int sc = 0;
                        // CPU/GPU 两个温度字节紧挨着（GPU 在 CPU 后一个地址）：这是最硬的线索
                        if (i + 1 < ec.Length && ec[i + 1] == wGpu) sc += 100;
                        else if (i + 1 < ec.Length && Math.Abs(ec[i + 1] - wGpu) <= 2) sc += 60;
                        for (int j = Math.Max(0, i - 3); j <= Math.Min(ec.Length - 1, i + 3); j++)
                            if (ec[j] >= 20 && ec[j] <= 110) sc++;
                        cands.Add(new[] { i, sc });
                    }

                    if (cnt == 0)
                    {
                        sb.AppendLine("  温度：整个 0x0000–0xFFFF 里没有找到 = " + wCpu + " 的字节。");
                    }
                    else
                    {
                        sb.AppendLine("  温度：= " + wCpu + " 的候选" + cand + (cnt > 8 ? " … 共 " + cnt + " 个" : ""));
                        cands.Sort((a, b) => b[1].CompareTo(a[1]));
                        int tried = 0;
                        foreach (var c in cands)
                        {
                            if (tried >= 4) break;
                            tried++;
                            string why;
                            if (!CalVerifyTemp((ushort)c[0], 4, out why))
                            {
                                sb.AppendLine("    候选 0x" + c[0].ToString("X4") + "（静态分 " + c[1] + "）未通过时序比对：" + why);
                                continue;
                            }
                            ushort addr = (ushort)c[0];
                            sb.AppendLine("    选中 0x" + addr.ToString("X4") + "（静态分 " + c[1] + "）：" + why);
                            if (addr == TempAddr1) sb.AppendLine("  温度地址和当前一致（0x" + addr.ToString("X4") + "），不用改。");
                            else
                            {
                                _calTemp1 = addr; _calTemp2 = addr; changed = true;
                                sb.AppendLine("  温度地址改为 0x" + addr.ToString("X4"));
                            }
                            tempDone = true;
                            break;
                        }
                        if (!tempDone) sb.AppendLine("  温度：候选都没通过时序比对，这轮不采用，稍后重试。");
                    }
                }

                // ---------------- 风扇转速 ----------------
                if (!fanDone && fanValid)
                {
                    int c1 = 0, c2 = 0;
                    for (int i = 0; i < ec.Length - 1; i++)
                    {
                        int v = CalRpm(ec[i], ec[i + 1]);
                        if (v == wFan1) c1++;
                        if (v == wFan2) c2++;
                    }
                    var cands = new List<int[]>();
                    // 先找完全相等的（扫描 10 秒里转速可能漂移，所以相等找不到时再放宽到 ±200）
                    for (int pass = 0; pass < 2 && cands.Count == 0; pass++)
                    {
                        int tol = pass == 0 ? 0 : 200;
                        for (int i = 0; i <= ec.Length - 14; i++)
                        {
                            int r1 = CalRpm(ec[i], ec[i + 1]);
                            int r2 = CalRpm(ec[i + 2], ec[i + 3]);
                            int d1 = Math.Abs(r1 - wFan1), d2 = Math.Abs(r2 - wFan2);
                            if (d1 > tol || d2 > tol) continue;
                            int sc = 0;
                            int goal = ec[i + 4];   // 目标转速，单位 100 RPM
                            if (goal > 0 && Math.Abs(goal * 100 - wFan1) <= 800) sc += 4;
                            if ((i & 0xF) == 0) sc += 2;   // 风扇块是 16 字节对齐的
                            if (ec[i + 4] != 0 || ec[i + 5] != 0) sc += 1;
                            if (ec[i + 6] <= 10 && ec[i + 7] <= 10) sc += 1;
                            sc += Math.Max(0, 3 - Math.Max(d1, d2) / 70);
                            cands.Add(new[] { i, sc, CalFanBlockPlausible(ec, i) ? 1 : 0 });
                        }
                    }

                    if (cands.Count == 0)
                    {
                        sb.AppendLine("  风扇：整个 0x0000–0xFFFF 里没找到匹配的转速对（风扇1 " + wFan1 + " → " + c1 + " 个候选，风扇2 " + wFan2 + " → " + c2 + " 个候选）。");
                    }
                    else
                    {
                        cands.Sort((a, b) => b[1].CompareTo(a[1]));
                        sb.AppendLine("  风扇：找到 " + cands.Count + " 个候选，最高静态分 " + cands[0][1] + "（0x" + cands[0][0].ToString("X4") + "），逐个验证…");
                        int tried = 0;
                        foreach (var c in cands)
                        {
                            if (tried >= 4) break;
                            if (c[2] == 0) continue;   // 结构不像风扇块（档位/PWM/保留区/Set 越界）的不做写入测试
                            tried++;
                            ushort candBase = (ushort)c[0];
                            string why;
                            if (!CalVerifyFanPassive(candBase, 3, out why))
                            {
                                sb.AppendLine("    候选 0x" + candBase.ToString("X4") + "（静态分 " + c[1] + "）未通过时序比对：" + why);
                                continue;
                            }
                            string detail;
                            bool act = CalVerifyFanActive(candBase, wFan1, wFan2, out detail);
                            sb.AppendLine("    候选 0x" + candBase.ToString("X4") + "（静态分 " + c[1] + "）" + why + "；" + detail);
                            if (!act) continue;
                            if (candBase == _calFanBase) sb.AppendLine("  风扇地址和当前一致，不用改。");
                            else
                            {
                                _calFanBase = candBase; changed = true;
                                sb.AppendLine("  风扇地址块：风扇1 转速 0x" + A_Fan1RpmHi.ToString("X4") + " · 风扇2 转速 0x" + A_Fan2RpmHi.ToString("X4") + "（目标/设定按同块偏移跟随）");
                            }
                            fanDone = true;
                            break;
                        }
                        if (!fanDone) sb.AppendLine("  风扇：候选都没通过写入回读验证，这轮不采用，稍后重试。");
                    }
                }

                if (round < MaxRounds && ((!tempDone && tempValid) || (!fanDone && fanValid)))
                    sb.AppendLine("  第 " + round + " 轮未完全对上，稍后自动再试。");
            }

            if (changed)
            {
                _repairNote = "";
                try { SaveEcMap(); sb.AppendLine("已写入 ec-map.cfg。"); } catch (Exception ex) { sb.AppendLine("写 ec-map.cfg 失败：" + ex.Message); }
                ForceRefreshSpeeds();   // 校准期间临时改过 Set 值，让下一拍控制把转速重新写一遍
            }

            PollTempCore(); PollDisplayCore();
            var t = GetTelemetry();
            sb.AppendLine("校准后读数：CPU " + t.CpuTemp + "°C · GPU " + t.GpuTemp + "°C · 风扇1 " + t.Fan1Rpm + "（目标 " + t.Fan1GoalRpm + "）· 风扇2 " + t.Fan2Rpm + "（目标 " + t.Fan2GoalRpm + "）RPM");
            sb.AppendLine("耗时 " + (sw.ElapsedMilliseconds / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " 秒。");
            return sb.ToString();
        }

    }
}
