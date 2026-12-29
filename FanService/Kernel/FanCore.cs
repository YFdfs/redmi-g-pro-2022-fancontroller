// =============================================================================================
//  FanCore.cs —— 风扇内核
//
//  整台机器“自动调速”的全部决策：按温度找档位，把档位写进 EC 的 FANx_Set_RPM。
//  温度带 → 转速档；温度突变时加速检查；>=95°C 固定 50 档，再由
//  OverrideHotBand 抬到 60 = 6000 RPM。
//
//  档位数组 Max[0..13] 和 FanSetting.cfg 的 $0_0..$0_D / $2_0..$2_D 一一对应：
//    [0] 是“>95°C 那一档”（由 >95 的固定 50 接管，cfg 值不参与）
//    [1]=>90, [2]=>85, ... [12]=>35, [13]=<=35 (MAX00)
// =============================================================================================
using System;
using System.Globalization;
using System.IO;
using System.Text;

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
        }

        private static readonly Channel _ch1 = new Channel();
        private static readonly Channel _ch2 = new Channel();

        private static EcPort _port;
        private static CoreStatus _status = CoreStatus.NotInitialised;
        private static string _detail = "";
        private static int _tempSource;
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

        private static string SettingPath => Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg");

        // EC 自动校准结果（ec-map.txt）：v1.1 起地址一律来自这里，代码里没有任何写死的 EC 坐标。
        // _calTemp1/_calTemp2 = 温度字节地址（两者相同表示两个风扇共用同一个温度传感器）；
        // _calFanBase = 风扇块起始地址（= 风扇1 转速高字节；风扇2 转速 = +2，目标/设定依次 +4/+5、+12/+13）。
        // 0 = 还没校准：温度读数按无效处理，且不会往 EC 写任何转速。
        private static ushort _calTemp1, _calTemp2, _calFanBase;
        private static bool Calibrated => _calTemp1 != 0 && _calFanBase != 0;
        private static string _calLog = "";
        private static string EcMapPath => Path.Combine(AppContext.BaseDirectory, "ec-map.txt");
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
                if (!Calibrated) return "未校准（没有 ec-map.txt）";
                return "temp1=0x" + _calTemp1.ToString("X4") + " · temp2=0x" + _calTemp2.ToString("X4") + " · fanbase=0x" + _calFanBase.ToString("X4");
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

        // ------------------------------------------------------------------------------------ 调速
        /// <summary>自动调速的一拍：10 次阶梯 + 高温档抬升。会临时把 _autoRun 置 true。</summary>
        public static void PumpControl()
        {
            if (_status != CoreStatus.Ready) return;
            if (_intel) return;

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

                for (int i = 0; i < 10; i++)
                {
                    Step(_ch1, t1);
                    _ch1.Index = (_ch1.Index == _ch1.Cycle) ? 0 : _ch1.Index + 1;
                    Step(_ch2, t2);
                    _ch2.Index = (_ch2.Index == _ch2.Cycle) ? 0 : _ch2.Index + 1;
                }

                OverrideHotBand(use1, use2);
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
            ch.LastTemp = temp;
        }

        private static int BandSpeed(Channel ch, int temp)
        {
            if (temp > 95) return 50;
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
            if (first) _set1 = speed; else _set2 = speed;
        }

        /// <summary>>=95°C：不管曲线怎么填，直接给 60（6000 RPM）。GUI 每拍也会单独调一次。</summary>
        public static void OverrideHotBand() => OverrideHotBand(_temp1, _temp2);

        private static void OverrideHotBand(int t1, int t2)
        {
            if (_intel) return;
            if (_calFanBase == 0) return;
            if (t1 >= 95 && _set1 != 60)
            {
                _port.Write(A_Fan1Set, 60);
                _set1 = 60;
                _ch1.CurrentSpeed = 50;   // 让阶梯的 >95 分支（50）下次判“没变”，不再来回写
            }
            if (t2 >= 95 && _set2 != 60)
            {
                _port.Write(A_Fan2Set, 60);
                _set2 = 60;
                _ch2.CurrentSpeed = 50;
            }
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
            if (!File.Exists(EcMapPath)) return;
            foreach (string raw in File.ReadAllLines(EcMapPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                int v = ParseCalNum(line.Substring(eq + 1));
                if (k == "temp1" && v >= 0xC400 && v <= 0xC4FF) _calTemp1 = (ushort)v;
                else if (k == "temp2" && v >= 0xC400 && v <= 0xC4FF) _calTemp2 = (ushort)v;
                else if (k == "fanbase" && v >= 0xC800 && v <= 0xC8F2) _calFanBase = (ushort)v;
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
            File.WriteAllText(EcMapPath, sb.ToString(), new UTF8Encoding(false));
        }

        private static byte CalRead(ushort addr)
        {
            try { return _port.Read(addr); } catch { return 0; }
        }

        private static int CalRpm(byte hi, byte lo) => (hi != 0 && hi != lo) ? ((hi << 8) | lo) : lo;

        /// <summary>
        /// EC 自动校准（只读）：用 BIOS WMI 功能 9 的读数（CPU/GPU 温度、两个风扇转速）当标尺，
        /// 扫 0xC400–0xC4FF（温度）和 0xC800–0xC8FF（风扇块），找同一组数值的地址；
        /// 找到了就生成 ec-map.txt 并立刻生效（重启后仍有效）。
        /// v1.1 起首次启动（没有 ec-map.txt）会自动调用一次；之后也可在设置页手动重跑。
        /// </summary>
        public static string AutoCalibrateEc()
        {
            if (_intel) return "酷睿版：固件没有开放 EC 读写，不需要也无法校准（转速/温度直接来自 BIOS WMI）。";
            string log = AutoCalibrateEcCore();
            _calLog = log;
            return log;
        }

        private static string AutoCalibrateEcCore()
        {
            var sb = new StringBuilder();
            sb.AppendLine("EC 自动校准（只读扫描，不写 EC）");
            if (_status != CoreStatus.Ready || _port == null)
            {
                sb.AppendLine("风扇内核没就绪：" + StatusText);
                return sb.ToString();
            }

            int wFan1, wFan2, wCpu, wGpu;
            if (!FanUi.Services.MiWmi.GetFanTemp(out wFan1, out wFan2, out wCpu, out wGpu))
            {
                sb.AppendLine("读不到 BIOS WMI 的参考读数（功能 9）。需要管理员权限 / FanService 在线。");
                return sb.ToString();
            }
            sb.AppendLine("BIOS WMI 参考值：CPU " + wCpu + "°C · GPU " + wGpu + "°C · 风扇1 " + wFan1 + " RPM · 风扇2 " + wFan2 + " RPM");

            bool tempValid = wCpu > 0 && wCpu < 130;
            bool fanValid = wFan1 > 0 && wFan1 < 20000 && wFan2 > 0 && wFan2 < 20000;
            if (!tempValid && !fanValid)
            {
                sb.AppendLine("WMI 给的参考值也不正常，没法校准。");
                return sb.ToString();
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool changed = false;
            _port.SetReadPhase(false);
            try
            {
                // ---------------- 温度：0xC400–0xC4FF ----------------
                if (tempValid)
                {
                    var tv = new byte[256];
                    for (int i = 0; i < 256; i++) tv[i] = CalRead((ushort)(0xC400 + i));
                    int cnt = 0, pick = -1, best = -1;
                    var cand = new StringBuilder();
                    for (int i = 0; i < 256; i++)
                    {
                        if (tv[i] != wCpu) continue;
                        cnt++;
                        if (cnt <= 8) cand.Append(" 0x").Append((0xC400 + i).ToString("X4"));
                        int sc = 0;
                        for (int j = Math.Max(0, i - 3); j <= Math.Min(255, i + 3); j++)
                            if (tv[j] >= 20 && tv[j] <= 110) sc++;
                        if (sc > best) { best = sc; pick = i; }
                    }

                    if (cnt == 0)
                    {
                        sb.AppendLine("温度扫描：0xC400–0xC4FF 里没有找到 = " + wCpu + " 的字节 → 不是这块地址的问题，改地址表也没用。");
                    }
                    else
                    {
                        sb.AppendLine("温度扫描：= " + wCpu + " 的候选" + cand + (cnt > 8 ? " … 共 " + cnt + " 个" : ""));
                        if (pick >= 0)
                        {
                            ushort addr = (ushort)(0xC400 + pick);
                            if (addr == TempAddr1) sb.AppendLine("温度地址和当前一致（0x" + addr.ToString("X4") + "），不用改。");
                            else
                            {
                                _calTemp1 = addr; _calTemp2 = addr; changed = true;
                                sb.AppendLine("温度地址改为 0x" + addr.ToString("X4"));
                            }
                        }
                    }
                }

                // ---------------- 风扇转速：0xC800–0xC8FF ----------------
                if (fanValid)
                {
                    var fv = new byte[256];
                    for (int i = 0; i < 256; i++) fv[i] = CalRead((ushort)(0xC800 + i));

                    int f1i = -1, f2i = -1, c1 = 0, c2 = 0;
                    for (int i = 0; i < 255; i++)
                    {
                        int v = CalRpm(fv[i], fv[i + 1]);
                        if (v == wFan1) { c1++; if (f1i < 0) f1i = i; }
                        if (v == wFan2) { c2++; if (f2i < 0) f2i = i; }
                    }

                    int baseAddr = -1;
                    if (wFan1 == wFan2)
                    {
                        for (int i = 0; i + 3 < 256; i++)
                            if (CalRpm(fv[i], fv[i + 1]) == wFan1 && CalRpm(fv[i + 2], fv[i + 3]) == wFan1)
                            { baseAddr = 0xC800 + i; break; }
                    }
                    else if (f1i >= 0 && (f2i == f1i + 2 || f2i < 0)) baseAddr = 0xC800 + f1i;
                    else if (f1i < 0 && f2i >= 0) baseAddr = 0xC800 + f2i - 2;

                    if (baseAddr >= 0xC800 && baseAddr <= 0xC8F2)
                    {
                        if (baseAddr == _calFanBase) sb.AppendLine("风扇地址和当前一致，不用改。");
                        else
                        {
                            _calFanBase = (ushort)baseAddr; changed = true;
                            sb.AppendLine("风扇地址块：风扇1 转速 0x" + A_Fan1RpmHi.ToString("X4") + " · 风扇2 转速 0x" + A_Fan2RpmHi.ToString("X4") + "（目标/设定按同块偏移跟随）");
                        }
                    }
                    else
                    {
                        sb.AppendLine("风扇扫描：0xC800–0xC8FF 里没找到匹配的转速对（风扇1 " + wFan1 + " → " + c1 + " 个候选，风扇2 " + wFan2 + " → " + c2 + " 个候选）。");
                    }
                }
            }
            finally { _port.SetReadPhase(false); }

            if (changed)
            {
                try { SaveEcMap(); sb.AppendLine("已写入 ec-map.txt。"); } catch (Exception ex) { sb.AppendLine("写 ec-map.txt 失败：" + ex.Message); }
            }

            PollTempCore(); PollDisplayCore();
            var t = GetTelemetry();
            sb.AppendLine("校准后读数：CPU " + t.CpuTemp + "°C · GPU " + t.GpuTemp + "°C · 风扇1 " + t.Fan1Rpm + "（目标 " + t.Fan1GoalRpm + "）· 风扇2 " + t.Fan2Rpm + "（目标 " + t.Fan2GoalRpm + "）RPM");
            sb.AppendLine("耗时 " + (sw.ElapsedMilliseconds / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " 秒。");
            return sb.ToString();
        }

    }
}
