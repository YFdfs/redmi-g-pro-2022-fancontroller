// =============================================================================================
//  EcPort.cs —— 直接和 EC（嵌入式控制器）对话的那一小层。
//
//  全部本事只有一件：经 PawnIO 的 LpcIO 模块对 0x4E / 0x4F 做 8 位端口读写。
//  EC 的“邮箱”协议：0x4E 选寄存器，0x4F 读写（这台 REDMI G PRO 2022 的 EC 习惯）。
//
//  一笔读事务 = 选 EC_SC → 写 0x11 → 选 EC_DATA → 写地址高 → 选 EC_SC → 写 0x10
//             → 选 EC_DATA → 写地址低 → 选 EC_SC → 写 0x12 → 选 EC_DATA → 读数据。
//
//  只读阶段（PollDisplayOnly 读转速/PWM 时）先看一眼 EC 的输入缓冲是不是还满着：
//  满（IBF=1）说明 EC 还没吃下上一条命令 —— 这一笔直接返回上一次的缓存值，不去硬闯。
//  连续 20 次都“忙”就认定这台机器的 EC_SC 语义和假设不符，自动关掉保护、恢复直读。
//  写事务永远不设防：丢一次转速下发比抢总线危险得多。
// =============================================================================================
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace FanService.Kernel
{
    internal sealed class EcPort
    {
        private const byte IndexPort = 0x4E;   // EC_IO_PORT
        private const byte DataPort = 0x4F;
        private const byte EcStatusPort = 0x2E; // EC_SC
        private const byte EcDataPort = 0x2F;   // EC_DATA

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

        private IntPtr _h;
        private bool _open;

        private bool _readPhase;
        private bool _guardEnabled = true;
        private int _consecBusy;
        private long _probes, _busySeen;
        private readonly Dictionary<ushort, byte> _shadow = new Dictionary<ushort, byte>();

        public string LastError { get; private set; } = "";
        public long Reads { get; private set; }
        public long Writes { get; private set; }
        public long BusySkips { get; private set; }
        public bool GuardEnabled => _guardEnabled;

        public bool IsOpen => _open;

        // ---------------------------------------------------------------------------------- 打开
        public bool Open()
        {
            if (_open) return true;
            LastError = "";
            try
            {
                int hr = pawnio_open(out IntPtr h);
                if (hr < 0 || h == IntPtr.Zero)
                {
                    LastError = $"PawnIO 打不开（0x{hr:X8}）";
                    return false;
                }
                _h = h;

                string blobPath = Path.Combine(AppContext.BaseDirectory, "LpcIO.bin");
                byte[] blob;
                try { blob = File.ReadAllBytes(blobPath); }
                catch
                {
                    LastError = "缺少 LpcIO.bin：" + blobPath;
                    Close();
                    return false;
                }

                hr = pawnio_load(_h, blob, (UIntPtr)(ulong)blob.Length);
                if (hr < 0)
                {
                    LastError = $"加载 LpcIO.bin 失败（0x{hr:X8}）";
                    Close();
                    return false;
                }

                // LpcIO 必须先选槽，不然 ioctl_pio_* 会 DEVICE_NOT_READY
                if (!Exec("ioctl_select_slot", new ulong[] { 1 }, null, 0))
                {
                    LastError = "ioctl_select_slot(1) 失败";
                    Close();
                    return false;
                }

                // 摸一下端口：确认寄存器口真的选上了
                if (!Inb(IndexPort, out _))
                {
                    LastError = "读 EC 端口 0x4E 失败";
                    Close();
                    return false;
                }

                _open = true;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "PawnIO 不可用：" + ex.Message;
                Close();
                return false;
            }
        }

        public void Close()
        {
            _open = false;
            try { if (_h != IntPtr.Zero) pawnio_close(_h); } catch { }
            _h = IntPtr.Zero;
        }

        // ---------------------------------------------------------------------------------- 端口
        private bool Exec(string name, ulong[] input, ulong[] output, int outCount)
        {
            ulong[] inBuf = input ?? Array.Empty<ulong>();
            ulong[] outBuf = output ?? Array.Empty<ulong>();
            int hr = pawnio_execute(_h, name, inBuf, (UIntPtr)(ulong)inBuf.Length,
                                    outBuf, (UIntPtr)(ulong)outCount, out UIntPtr written);
            return hr >= 0;
        }

        private bool Inb(byte port, out byte value)
        {
            value = 0;
            ulong[] o = new ulong[1];
            int hr = pawnio_execute(_h, "ioctl_pio_inb", new ulong[] { port }, (UIntPtr)1UL,
                                    o, (UIntPtr)1UL, out UIntPtr written);
            if (hr < 0 || written == UIntPtr.Zero) return false;
            value = (byte)(o[0] & 0xFF);
            return true;
        }

        private bool Outb(byte port, byte value)
        {
            return Exec("ioctl_pio_outb", new ulong[] { port, value }, null, 0);
        }

        // ---------------------------------------------------------------------------------- 事务
        /// <summary>只读遥测阶段（true）才会做 EC 忙探测 / 缓存兜底。写事务从不经过这里。</summary>
        public void SetReadPhase(bool on)
        {
            _readPhase = on;
            if (!on) _consecBusy = 0;
        }

        /// <summary>读一个 EC 字节。失败抛异常（调用方按“这一轮不更新”处理）。</summary>
        public byte Read(ushort addr)
        {
            if (!_open) throw new InvalidOperationException("EC 端口未打开");

            // 地址阶段：选 EC_SC → 0x11 → 地址高 → 选 EC_SC → 0x10 → 地址低
            bool ok = Outb(IndexPort, 0x2E) && Outb(DataPort, 0x11)
                   && Outb(IndexPort, 0x2F) && Outb(DataPort, (byte)(addr >> 8))
                   && Outb(IndexPort, 0x2E) && Outb(DataPort, 0x10)
                   && Outb(IndexPort, 0x2F) && Outb(DataPort, (byte)(addr & 0xFF));
            if (!ok) throw new InvalidOperationException("EC 读事务失败");

            // ---- 总线忙保护：只在只读遥测阶段、并且这个地址已经有影子值时探测一次 EC_SC ----
            // 探到 IBF=1 就整笔跳过（0x12 命令与数据读都不发），返回上一次成功读到的值。
            // 连续 20 次判忙 → 认为本机状态位语义与假设不符，自动关掉保护、回到直读。
            if (_readPhase && _guardEnabled && _shadow.TryGetValue(addr, out byte cached))
            {
                byte st = 0;
                bool probed = Outb(IndexPort, 0x2E) && Inb(DataPort, out st);
                if (probed)
                {
                    _probes++;
                    if ((st & 0x02) == 0)
                    {
                        _consecBusy = 0;
                    }
                    else
                    {
                        _busySeen++;
                        _consecBusy++;
                        if (_consecBusy >= 20)
                        {
                            _guardEnabled = false;
                        }
                        else
                        {
                            BusySkips++;
                            return cached;
                        }
                    }
                }
            }

            // 数据阶段：选 EC_SC → 0x12 → 选 EC_DATA → 读数据
            byte v = 0;
            ok = Outb(IndexPort, 0x2E) && Outb(DataPort, 0x12)
                 && Outb(IndexPort, 0x2F) && Inb(DataPort, out v);
            if (!ok) throw new InvalidOperationException("EC 读事务失败");

            _shadow[addr] = v;
            Reads++;
            return v;
        }

        /// <summary>写一个 EC 字节（转速下发等）。失败抛异常。</summary>
        public void Write(ushort addr, byte value)
        {
            if (!_open) throw new InvalidOperationException("EC 端口未打开");

            bool ok = Outb(IndexPort, 0x2E) && Outb(DataPort, 0x11)
                   && Outb(IndexPort, 0x2F) && Outb(DataPort, (byte)(addr >> 8))
                   && Outb(IndexPort, 0x2E) && Outb(DataPort, 0x10)
                   && Outb(IndexPort, 0x2F) && Outb(DataPort, (byte)(addr & 0xFF))
                   && Outb(IndexPort, 0x2E) && Outb(DataPort, 0x12)
                   && Outb(IndexPort, 0x2F) && Outb(DataPort, value);

            if (!ok) throw new InvalidOperationException("EC 写事务失败");
            Writes++;
        }
    }
}
