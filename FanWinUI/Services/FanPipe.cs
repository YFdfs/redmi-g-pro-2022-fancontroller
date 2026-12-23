// FanPipe —— GUI（普通权限）与 FanService（LocalSystem 服务）之间的命名管道客户端。
// 协议：一行一个 JSON。请求 {"op":"...","args":{...}}，应答 {"ok":true,"r":...} 或 {"ok":false,"err":"..."}。
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace FanUi.Services
{
    internal static class FanPipe
    {
        private const string PipeName = "RedmiGFanService";
        private static readonly object Gate = new object();
        private static NamedPipeClientStream _pipe;
        private static StreamReader _reader;
        private static StreamWriter _writer;

        public static JsonNode Call(string op, JsonObject args = null)
        {
            lock (Gate)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (_pipe == null)
                        {
                            // 服务没在跑（比如刚点了「卸载服务」）就别再去 Connect 等超时了，立刻失败。
                            if (!ServiceProcessAlive())
                                throw new InvalidOperationException("后台服务 FanService 没在运行（可能已卸载）。");
                            Open();
                        }
                        _writer.WriteLine(new JsonObject { ["op"] = op, ["args"] = args ?? new JsonObject() }.ToJsonString());
                        string line = _reader.ReadLine();
                        if (line == null) throw new IOException("pipe closed");
                        var resp = JsonNode.Parse(line).AsObject();
                        if (!(bool)resp["ok"]) throw new InvalidOperationException((string)resp["err"] ?? "service error");
                        return resp["r"];
                    }
                    catch (Exception ex) when (attempt < 2 && IsConnError(ex) && ServiceProcessAlive())
                    {
                        Close();
                        Thread.Sleep(120);
                    }
                }
            }
        }

        private static bool IsConnError(Exception ex)
        {
            return ex is IOException || ex is TimeoutException || ex is ObjectDisposedException || ex is UnauthorizedAccessException;
        }

        private static bool ServiceProcessAlive()
        {
            try { return System.Diagnostics.Process.GetProcessesByName("FanService").Length > 0; }
            catch { return true; }
        }

        private static void Open()
        {
            var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            try { pipe.Connect(1200); }
            catch { try { pipe.Dispose(); } catch { } throw; }
            _pipe = pipe;
            _reader = new StreamReader(pipe, new UTF8Encoding(false));
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        }

        private static void Close()
        {
            try { _reader?.Dispose(); } catch { }
            try { _writer?.Dispose(); } catch { }
            try { _pipe?.Dispose(); } catch { }
            _reader = null; _writer = null; _pipe = null;
        }
    }
}
