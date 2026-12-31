using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FanUi.Services
{
    /// <summary>
    /// 通过 PawnIO 的官方 RyzenSMU 模块读写 SMU：不需要 WinRing0。
    /// PM 表偏移在这台机器上实测过（Rembrandt，PM 表 0x00450005）。
    /// </summary>
    public static class Ryzen
    {
        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int pawnio_open(out IntPtr handle);

        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);

        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int pawnio_execute(IntPtr handle, string name,
                                                 ulong[] input, UIntPtr inSize,
                                                 ulong[] output, UIntPtr outSize,
                                                 out UIntPtr written);

        [DllImport("PawnIOLib.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int pawnio_close(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenMutex(uint access, bool inherit, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr h, uint ms);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReleaseMutex(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        private const int PM_QWORDS = 512;

        // Rembrandt / Vangogh 的 MP1 邮箱（RyzenAdj nb_smu_ops.c 的 MP1_C2PMSG_*_2）。
        // PawnIO 的 ioctl_send_smu_command 固定走 RSMU(0x3B10A20)，那条路上 0x14/0x15/0x16 无效；
        // 必须自己用寄存器读写接口操作 MP1 邮箱，限制才真的写得进去。
        private const uint MP1_MSG = 0x3B10528;
        private const uint MP1_RSP = 0x3B10578;
        private const uint MP1_ARGS = 0x3B10998;

        private static IntPtr _h = IntPtr.Zero;
        private static bool _ready;
        private static string _error = "";
        private static int _code = -1;

        /// <summary>最近一次 ioctl_update_pm_table 是否成功；失败时读到的是旧快照。</summary>
        public static bool LastUpdateOk = true;
        /// <summary>SMU 邮箱被占用 / PM 表不再是新值。</summary>
        public static bool Stale = false;
        public static int FailStreak = 0;
        /// <summary>PM 表更新连续失败次数：偶发一次不算坏，连续失败才判定陈旧。</summary>
        public static int UpdFailStreak = 0;
        public static int LastHr;
        public static int LastN;

        public static bool Available => _ready;
        public static string LastError => _error;
        public static int CodeName => _code;

        public sealed class Info
        {
            public float StapmLimit, StapmValue;
            public float FastLimit, FastValue;
            public float SlowLimit, SlowValue;
            public float TctlLimit, TctlValue;
            public float SkinValue;
            public float PackageW => StapmValue;
            public int CpuTemp => (int)Math.Round(TctlValue);
        }

        public static bool Init()
        {
            if (_ready) return true;

            string dir = AppContext.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(dir, "PawnIOLib.dll"),
                "PawnIOLib.dll",
                @"C:\Program Files\PawnIO\PawnIOLib.dll"
            };

            bool loaded = false;
            foreach (var c in candidates)
            {
                try
                {
                    pawnio_close(IntPtr.Zero);
                    break;
                }
                catch (DllNotFoundException) { continue; }
                catch (BadImageFormatException) { continue; }
            }

            try
            {
                // 先触发一次绑定，确认 DLL 可加载
                int r = pawnio_open(out IntPtr probe);
                if (probe != IntPtr.Zero) pawnio_close(probe);
                loaded = true;
            }
            catch (Exception ex)
            {
                _error = "找不到 PawnIOLib.dll：" + ex.GetType().Name;
                return false;
            }

            if (!loaded) return false;

            int hr = pawnio_open(out _h);
            if (hr < 0 || _h == IntPtr.Zero)
            {
                _error = $"pawnio_open 失败（需要管理员权限）0x{hr:X8}";
                return false;
            }

            string blobPath = Path.Combine(dir, "RyzenSMU.bin");
            if (!File.Exists(blobPath))
            {
                _error = "缺少 RyzenSMU.bin（应与程序同目录）";
                return false;
            }

            byte[] blob = File.ReadAllBytes(blobPath);
            hr = pawnio_load(_h, blob, (UIntPtr)(ulong)blob.Length);
            if (hr < 0)
            {
                _error = $"RyzenSMU 模块加载失败 0x{hr:X8}";
                return false;
            }

            var o = new ulong[8];
            if (Call("ioctl_get_code_name", null, o, 1) && o[0] > 0)
                _code = (int)o[0];

            if (!Call("ioctl_resolve_pm_table", null, o, 2))
            {
                bool busy = LastHr == unchecked((int)0x800700AA);
                _error = busy ? "SMU 忙（被其它调压/超频软件或驱动占用）"
                              : "定位 PM 表失败（这颗 CPU 可能不在支持列表里）";
                Stale = true;
                try { if (_h != IntPtr.Zero) { pawnio_close(_h); _h = IntPtr.Zero; } } catch { }
                return false;
            }

            _ready = true;
            return true;
        }

        private static bool Call(string fn, ulong[] input, ulong[] output, int outCount)
        {
            UIntPtr written;
            ulong[] inBuf = input ?? Array.Empty<ulong>();
            int hr = pawnio_execute(_h, fn, inBuf, (UIntPtr)(ulong)inBuf.Length,
                                    output, (UIntPtr)(ulong)outCount, out written);
            LastHr = hr;
            return hr >= 0;
        }

        /// <summary>丢掉当前 PawnIO 会话，下次 Read 会重新 open + load 模块。</summary>
        public static void ResetSession()
        {
            try { if (_h != IntPtr.Zero) pawnio_close(_h); } catch { }
            _h = IntPtr.Zero;
            _ready = false;
        }

        private static byte[] ReadTable()
        {
            IntPtr mx = OpenMutex(0x00100000 /*SYNCHRONIZE*/, false, @"Global\Access_PCI");
            bool owned = false;
            if (mx != IntPtr.Zero)
            {
                uint w = WaitForSingleObject(mx, 200);
                owned = (w == 0 || w == 0x80);
            }

            var q = new ulong[PM_QWORDS];
            LastUpdateOk = Call("ioctl_update_pm_table", null, Array.Empty<ulong>(), 0);
            if (!LastUpdateOk)
            {
                // 单次更新失败很常见（SMU 采样期间会短暂 busy），只有连续失败才判定陈旧
                if (++UpdFailStreak >= 5)
                {
                    Stale = true;
                    _error = LastHr == unchecked((int)0x800700AA)
                        ? "SMU 忙（PM 表更新被占用）"
                        : "PM 表更新失败";
                }
            }
            else
            {
                UpdFailStreak = 0;
            }

            if (mx != IntPtr.Zero)
            {
                if (owned) ReleaseMutex(mx);
                CloseHandle(mx);
            }

            UIntPtr written;
            int hr = pawnio_execute(_h, "ioctl_read_pm_table", Array.Empty<ulong>(), UIntPtr.Zero,
                                    q, (UIntPtr)(ulong)PM_QWORDS, out written);
            LastHr = hr;
            LastN = (int)(ulong)written;
            if (hr < 0)
            {
                Stale = true;
                if (LastUpdateOk) _error = "PM 表读取失败";
                return null;
            }

            int n = (int)(ulong)written;
            if (n < 12) return null;

            /* 读到新数据了：清掉陈旧标记与临时错误（初始化错误保留） */
            if (LastUpdateOk) { Stale = false; _error = null; }

            var bytes = new byte[n * 8];
            Buffer.BlockCopy(q, 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static float F(byte[] b, int off) => BitConverter.ToSingle(b, off);

        // 开机初期 SMU 的 PM 表可能还是未初始化的垃圾（1e38、NaN 这类）。原样拿去显示，
        // 「封装功耗」就会渲染成一长串数字，把卡片撑破。明显不可能的读数一律当无效（-1）。
        private static float Sane(byte[] b, int off, float max)
        {
            float v = F(b, off);
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f || v > max) return -1f;
            return v;
        }

        public static Info Read(bool refresh = true)
        {
            if (!Init())
            {
                if (++FailStreak >= 5) { FailStreak = 0; ResetSession(); }
                return null;
            }
            byte[] t = ReadTable();
            if (t == null)
            {
                if (++FailStreak >= 5) { FailStreak = 0; ResetSession(); }
                return null;
            }
            FailStreak = 0;

            var i = new Info
            {
                StapmLimit = Sane(t, 0x00, 500f),
                StapmValue = Sane(t, 0x04, 500f),
                FastLimit = Sane(t, 0x08, 500f),
                FastValue = Sane(t, 0x0C, 500f),
                SlowLimit = Sane(t, 0x10, 500f),
                SlowValue = Sane(t, 0x14, 500f),
                TctlLimit = Sane(t, 0x40, 130f),
                TctlValue = Sane(t, 0x44, 130f),
            };
            if (t.Length > 0x60) i.SkinValue = Sane(t, 0x5C, 130f);
            return i;
        }

        /// <summary>把 PM 表前 0x80 字节按 float 展开，用于核对偏移。</summary>
        public static string Dump(string tag)
        {
            byte[] t = ReadTable();
            if (t == null) return tag + ": <读表失败>";
            var sb = new System.Text.StringBuilder(tag + ":");
            for (int off = 0; off < 0x80 && off + 4 <= t.Length; off += 4)
                sb.Append($" [{off:X2}]={F(t, off):0.##}");
            return sb.ToString();
        }

        /// <summary>0=省电 35W 1=平衡 54W 2=满血 80W 3=出厂值。返回 null 表示成功，否则是错误信息。</summary>
        public static string SetPreset(int preset)
        {
            float stapm, fast, slow;
            switch (preset)
            {
                case 0: stapm = 35; slow = 35; fast = 50; break;
                case 1: stapm = 54; slow = 54; fast = 70; break;
                case 2: stapm = 80; slow = 80; fast = 96; break;
                case 3: stapm = 80; slow = 80; fast = 96; break;
                default: return "未知档位";
            }
            return Apply(stapm, fast, slow);
        }

        /// <summary>自定义：持续（PPT slow）15~80 W，加速（PPT fast）≥ 持续、≤ 96 W。</summary>
        public static string SetLimits(float slowW, float fastW, float tctlC = 0f)
        {
            float slow = Math.Clamp(slowW, 15f, 80f);
            float fast = Math.Clamp(fastW, slow, 96f);
            return Apply(slow, fast, slow, tctlC);
        }

        private static string Apply(float stapm, float fast, float slow, float tctlC = 0f)
        {
            if (!Init()) return _error;

            string err = null;
            IntPtr mx = OpenMutex(0x00100000, false, @"Global\Access_PCI");
            bool owned = false;
            if (mx != IntPtr.Zero)
            {
                uint w = WaitForSingleObject(mx, 200);
                owned = (w == 0 || w == 0x80);
            }
            try
            {
                // 先抬到安全的上限再落到目标：避免瞬间被压得过低导致降频抖动
                err = SendLimit(0x16, Math.Max(slow, 80))   // slow（持续）
                      ?? SendLimit(0x15, Math.Max(fast, 96)) // fast（短时）
                      ?? SendLimit(0x16, slow)
                      ?? SendLimit(0x15, fast)
                      ?? SendLimit(0x14, stapm);             // STAPM：本机固件不认，失败不作为错误
                SendLimit(0x14, stapm);

                // 温度墙（Tctl）：SMU 单位是摄氏度整数，跟 RyzenAdj --tctl-temp 一致
                if (tctlC > 0f)
                {
                    float tc = Math.Clamp(tctlC, 60f, 100f);
                    err = err ?? SendRaw(0x19, (uint)Math.Round(tc), $"{tc:0}°C");
                }

            }
            finally
            {
                if (mx != IntPtr.Zero)
                {
                    if (owned) ReleaseMutex(mx);
                    CloseHandle(mx);
                }
            }
            return err;
        }

        /// <summary>单独设置温度墙（Tctl，摄氏度整数）。与功耗档位互不影响。</summary>
        public static string SetTctl(float c)
        {
            if (!Init()) return _error;
            float tc = Math.Clamp(c, 60f, 100f);
            string err = null;
            IntPtr mx = OpenMutex(0x00100000, false, @"Global\Access_PCI");
            bool owned = false;
            if (mx != IntPtr.Zero)
            {
                uint w = WaitForSingleObject(mx, 200);
                owned = (w == 0 || w == 0x80);
            }
            try
            {
                err = SendRaw(0x19, (uint)Math.Round(tc), $"{tc:0}°C");
            }
            finally
            {
                if (mx != IntPtr.Zero)
                {
                    if (owned) ReleaseMutex(mx);
                    CloseHandle(mx);
                }
            }
            return err;
        }

        private static uint RdSmu(uint addr)
        {
            var o = new ulong[1];
            if (!Call("ioctl_read_smu_register", new ulong[] { addr }, o, 1))
                throw new InvalidOperationException("读 SMU 寄存器 0x" + addr.ToString("X") + " 失败");
            return (uint)(o[0] & 0xFFFFFFFF);
        }

        private static void WrSmu(uint addr, uint val)
        {
            if (!Call("ioctl_write_smu_register", new ulong[] { addr, val }, Array.Empty<ulong>(), 0))
                throw new InvalidOperationException("写 SMU 寄存器 0x" + addr.ToString("X") + " 失败");
        }

        /// <summary>往 MP1 邮箱发一条命令。返回 SMU 响应码（0x01 = OK）。</summary>
        private static int SendMp1(int msg, float watts)
            => SendMp1Raw(msg, (uint)Math.Round(watts * 1000.0));

        private static int SendMp1Raw(int msg, uint value)
        {
            for (int i = 0; i < 4000 && RdSmu(MP1_RSP) == 0; i++) Thread.Sleep(0);
            WrSmu(MP1_RSP, 0);
            WrSmu(MP1_ARGS + 0, value);
            for (uint i = 1; i < 6; i++) WrSmu(MP1_ARGS + 4 * i, 0);
            WrSmu(MP1_MSG, (uint)msg);
            Thread.Sleep(2);

            uint rsp = 0;
            for (int i = 0; i < 8000; i++)
            {
                rsp = RdSmu(MP1_RSP);
                if (rsp != 0) break;
                Thread.Sleep(0);
            }
            return (int)(rsp & 0xFF);
        }

        private static string SendLimit(int msg, float watts)
            => SendRaw(msg, (uint)Math.Round(watts * 1000.0), $"{watts:0}W");

        private static string SendRaw(int msg, uint value, string what)
        {
            try
            {
                int rsp = SendMp1Raw(msg, value);
                if (rsp == 0x01 || rsp == 0x00) return null;
                return $"SMU 拒绝 {what}（响应 0x{rsp:X2}）";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public static void Shutdown()
        {
            try
            {
                if (_h != IntPtr.Zero) pawnio_close(_h);
            }
            catch { }
            _h = IntPtr.Zero;
            _ready = false;
        }
    }
}
