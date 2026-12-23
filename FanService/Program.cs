// FanService.exe —— 以 LocalSystem 运行的 Windows 服务。
// 所有需要管理员权限的事情（PawnIO 读 EC、Ryzen SMU、Bitland WMI、内存清理）都在这里做；
// 普通权限的 GUI（FanUi）通过命名管道 RedmiGFanService 发 JSON 请求。
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace FanService
{
    internal static class Program
    {
        public const string ServiceName = "RedmiFanService";
        public const string PipeName = "RedmiGFanService";

        internal static readonly object CoreGate = new object();
        internal static readonly object MemGate = new object();
        private static readonly CancellationTokenSource Cts = new CancellationTokenSource();

        // ------------------------------------------------------------------ Win32 服务接口
        private delegate void ServiceMainProc(int argc, IntPtr argv);
        private delegate int HandlerExProc(int control, int eventType, IntPtr eventData, IntPtr context);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SERVICE_TABLE_ENTRY
        {
            public string lpServiceName;
            public IntPtr lpServiceProc;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRY[] lpServiceStartTable);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, IntPtr handlerProc, IntPtr context);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

        private static IntPtr _statusHandle;
        private static ServiceMainProc _mainProc;
        private static HandlerExProc _handlerProc;

        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--console")
            {
                StartWork();
                Cts.Token.WaitHandle.WaitOne();
                return 0;
            }

            _mainProc = ServiceMain;
            var table = new SERVICE_TABLE_ENTRY[2];
            table[0].lpServiceName = ServiceName;
            table[0].lpServiceProc = Marshal.GetFunctionPointerForDelegate(_mainProc);
            table[1].lpServiceName = null;
            table[1].lpServiceProc = IntPtr.Zero;

            bool ok = StartServiceCtrlDispatcherW(table);
            if (!ok) Log("StartServiceCtrlDispatcher failed err=" + Marshal.GetLastWin32Error());
            return ok ? 0 : 1;
        }

        private static void ServiceMain(int argc, IntPtr argv)
        {
            _handlerProc = Handler;
            _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, Marshal.GetFunctionPointerForDelegate(_handlerProc), IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero) return;
            Report(2, 3000);        // START_PENDING
            try { StartWork(); } catch (Exception ex) { Log("StartWork: " + ex); }
            Report(4, 0);           // RUNNING
            Cts.Token.WaitHandle.WaitOne();
            Report(1, 0);           // STOPPED
            Environment.Exit(0);
        }

        private static void Report(int state, int waitHint)
        {
            if (_statusHandle == IntPtr.Zero) return;
            var s = new SERVICE_STATUS();
            s.dwServiceType = 0x10;          // SERVICE_WIN32_OWN_PROCESS
            s.dwCurrentState = state;
            s.dwControlsAccepted = state == 4 ? 0x5 : 0;   // STOP | SHUTDOWN
            s.dwWaitHint = waitHint;
            s.dwCheckPoint = state == 2 ? 1 : 0;
            SetServiceStatus(_statusHandle, ref s);
        }

        private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
        {
            if (control == 1 || control == 5) TryCancel();    // SERVICE_CONTROL_STOP / SHUTDOWN
            return 0;
        }

        private static void TryCancel()
        {
            try { Cts.Cancel(); } catch { }
        }

        // ------------------------------------------------------------------ 工作线程
        private static void StartWork()
        {
            try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { }
            Log("service start cwd=" + Environment.CurrentDirectory);
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "pipe-accept" };
            t.Start();
        }

        private static void AcceptLoop()
        {
            PipeSecurity pipeSec = BuildPipeSecurity();
            while (!Cts.IsCancellationRequested)
            {
                NamedPipeServerStream server = null;
                try
                {
                    // 服务跑在 LocalSystem 下，默认的管道 DACL 只允许 SYSTEM/Administrators 连接；
                    // 显式放行 Authenticated Users（已登录的普通用户）读写，GUI 才能以普通权限连上。
                    server = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.None,
                        0, 0, pipeSec);
                    server.WaitForConnection();
                    var s = server;
                    server = null;
                    var th = new Thread(() => Handle(s)) { IsBackground = true, Name = "pipe-conn" };
                    th.Start();
                }
                catch (Exception ex)
                {
                    Log("accept: " + ex.Message);
                    try { server?.Dispose(); } catch { }
                    Thread.Sleep(200);
                }
            }
        }

        private static PipeSecurity BuildPipeSecurity()
        {
            var sec = new PipeSecurity();
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            return sec;
        }

        private static void Handle(NamedPipeServerStream pipe)
        {
            try
            {
                using (pipe)
                using (var reader = new StreamReader(pipe, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string resp;
                        try
                        {
                            var req = JsonNode.Parse(line).AsObject();
                            string op = (string)req["op"];
                            JsonNode args = req["args"];
                            JsonNode result = Dispatcher.Execute(op, args);
                            resp = new JsonObject { ["ok"] = true, ["r"] = result }.ToJsonString();
                        }
                        catch (Exception ex)
                        {
                            resp = new JsonObject { ["ok"] = false, ["err"] = ex.Message }.ToJsonString();
                        }
                        writer.WriteLine(resp);
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { Log("handle: " + ex.Message); }
        }

        // ------------------------------------------------------------------ 日志
        internal static void Log(string msg)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RedmiFanService");
                Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, "service.log");
                var fi = new FileInfo(f);
                if (fi.Exists && fi.Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("MM-dd HH:mm:ss.fff") + " " + msg + "\n");
            }
            catch { }
        }
    }
}
