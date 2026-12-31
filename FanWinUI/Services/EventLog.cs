// EventLog.cs —— 异常事件快照。
// 内存里一直留最近 3 分钟（60 拍，3 秒一拍）的遥测，撞到异常时把这段 + 触发后再 10 拍一起写进 events\，
// 方便事后复盘“刚才到底发生了什么”。文件数、总字节数都有上限，旧的自动删，不会无限长大。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FanUi.Services
{
    public sealed class EventLog
    {
        public const int PreSamples = 60;          // 触发前保留的拍数（3 秒一拍 → 3 分钟）
        public const int PostSamples = 10;         // 触发后再记 10 拍（30 秒）
        public const int MaxFiles = 30;            // 最多留 30 个快照
        public const long MaxTotalBytes = 5 * 1024 * 1024;   // 总量上限 5 MB
        private const int DedupeSeconds = 600;     // 同类事件 10 分钟内不重复记

        private readonly Queue<string> _ring = new Queue<string>();
        private readonly Dictionary<string, DateTime> _recent = new Dictionary<string, DateTime>();
        private StreamWriter _writer;
        private string _writerPath;
        private int _postLeft;

        public string Dir { get; }

        public EventLog()
        {
            Dir = Path.Combine(AppContext.BaseDirectory, "log", "events");
        }

        /// <summary>每次采样调用一次：环形缓冲一直滚动，有正在写的快照就续写。</summary>
        public void Sample(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            _ring.Enqueue(line);
            while (_ring.Count > PreSamples) _ring.Dequeue();

            if (_writer == null) return;
            try
            {
                _writer.WriteLine(line);
                if (--_postLeft <= 0) CloseWriter();
            }
            catch { CloseWriter(); }
        }

        /// <summary>触发一次快照。返回 true 表示确实写了文件（被去重拦下时返回 false）。</summary>
        public bool Trigger(string kind, string detail)
        {
            DateTime now = DateTime.Now;
            if (_recent.TryGetValue(kind, out var last) && (now - last).TotalSeconds < DedupeSeconds) return false;
            _recent[kind] = now;

            try
            {
                Directory.CreateDirectory(Dir);
                string name = now.ToString("yyyyMMdd-HHmmss") + "-" + Safe(kind) + ".log";
                _writerPath = Path.Combine(Dir, name);
                _writer = new StreamWriter(_writerPath, false) { AutoFlush = true };
                _writer.WriteLine("# REDMI G PRO 2022 FanController · 异常事件快照");
                _writer.WriteLine("# 时间：" + now.ToString("yyyy-MM-dd HH:mm:ss"));
                _writer.WriteLine("# 事件：" + kind + " · " + detail);
                _writer.WriteLine("# 触发前 " + PreSamples + " 拍 + 触发后 " + PostSamples + " 拍，一拍 " + "3 秒左右");
                _writer.WriteLine("# ---- 触发前的记录 ----");
                foreach (var l in _ring) _writer.WriteLine(l);
                _writer.WriteLine("# ---- 触发之后的记录 ----");
                _postLeft = PostSamples;
                Trim();
                return true;
            }
            catch
            {
                CloseWriter();
                return false;
            }
        }

        /// <summary>按时间倒序列出快照文件（只给文件名，诊断里用）。</summary>
        public string[] Files()
        {
            try
            {
                if (!Directory.Exists(Dir)) return Array.Empty<string>();
                return new DirectoryInfo(Dir).GetFiles("*.txt")
                    .OrderByDescending(f => f.LastWriteTime)
                    .Select(f => f.Name).ToArray();
            }
            catch { return Array.Empty<string>(); }
        }

        public string LastPath => _writerPath;

        private void CloseWriter()
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            _postLeft = 0;
        }

        /// <summary>文件数 / 总字节超限就从最旧的开始删。</summary>
        private void Trim()
        {
            try
            {
                var files = new DirectoryInfo(Dir).GetFiles("*.txt").OrderByDescending(f => f.LastWriteTime).ToList();
                long total = files.Sum(f => f.Length);
                for (int i = files.Count - 1; i >= 0; i--)
                {
                    bool tooMany = i >= MaxFiles;          // 下标 >= 30 的都属于“第 31 个以后”
                    bool tooBig = total > MaxTotalBytes;
                    if (!tooMany && !tooBig) break;
                    try { total -= files[i].Length; files[i].Delete(); } catch { }
                }
            }
            catch { }
        }

        private static string Safe(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }
    }
}
