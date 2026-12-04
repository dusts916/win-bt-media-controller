using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace MediaController
{
    public static class Logger
    {
        private static readonly ConcurrentQueue<string> _logs = new();
        private const int MaxLogCount = 1000;
        private static readonly object _fileLock = new();
        private static readonly string? _logFilePath = InitLogFile();

        public static string? LogFilePath => _logFilePath;

        private static string? InitLogFile()
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BTMediaController", "logs");
                Directory.CreateDirectory(dir);

                // 只保留最近 7 個 log 檔
                var old = new DirectoryInfo(dir).GetFiles("log-*.txt");
                Array.Sort(old, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (int i = 7; i < old.Length; i++)
                {
                    try { old[i].Delete(); } catch { }
                }

                return Path.Combine(dir, $"log-{DateTime.Now:yyyyMMdd}.txt");
            }
            catch
            {
                return null;
            }
        }

        public static void Log(string message)
        {
            string entry = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
            _logs.Enqueue(entry);
            System.Diagnostics.Debug.WriteLine(entry);

            while (_logs.Count > MaxLogCount)
            {
                _logs.TryDequeue(out _);
            }

            if (_logFilePath != null)
            {
                try
                {
                    lock (_fileLock)
                    {
                        File.AppendAllText(_logFilePath, entry + Environment.NewLine, Encoding.UTF8);
                    }
                }
                catch
                {
                    // 寫檔失敗不影響主程式
                }
            }
        }

        public static string GetLogText()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== BT Media Controller Diagnostic Log ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
            sb.AppendLine($"OS: {Environment.OSVersion}");
            sb.AppendLine($"64-bit OS: {Environment.Is64BitOperatingSystem}");
            sb.AppendLine($"Runtime: .NET {Environment.Version}");
            sb.AppendLine($"Log file: {_logFilePath ?? "(disabled)"}");
            sb.AppendLine("--------------------------------------------------");
            foreach (var log in _logs)
            {
                sb.AppendLine(log);
            }
            sb.AppendLine("==================================================");
            return sb.ToString();
        }

        public static void Clear()
        {
            _logs.Clear();
        }
    }
}
