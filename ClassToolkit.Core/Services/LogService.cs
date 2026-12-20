using ClassToolkit.Core.Utilities;
using System.IO;
using System.Text;

namespace ClassToolkit.Core.Services
{

    public static class LogService
    {
        // 路径初始化
        static string logDir = DataPathHelper.GetDataPath("log");
        static string logFile = Path.Combine(logDir, "running.log");
        private static string? _who;

        // 创建安全锁
        private static readonly object _fileLock = new object();

        static LogService()
        {
            Directory.CreateDirectory(logDir);
        }

        public static void Init(string who)
        {
            _who = who;
            Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
        }

        /// <summary>
        /// 完整日志实现
        /// </summary>
        /// <param name="level">日志等级</param>
        /// <param name="message">消息</param>
        public static void Log(string level, string message)
        {
            string timestamp = DateTime.Now.ToString("[yyyy-MM-dd][HH:mm:ss]");  // 时间格式
            string logFormat = $"{timestamp}[{level}][{_who}]: {message}";               // 日志格式

            byte[] bytes = Encoding.UTF8.GetBytes(logFormat + Environment.NewLine);

            // 多进程共用同一日志文件：共享写入并重试，避免并发写导致的 IOException 影响主流程
            lock (_fileLock)
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        using var stream = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        stream.Write(bytes, 0, bytes.Length);
                        return;
                    }
                    catch (IOException)
                    {
                        Thread.Sleep(15);
                    }
                    catch
                    {
                        return;
                    }
                }
            }

        }

        // 便捷使用
        public static void Info(string message) => Log("INFO", message);
        public static void Warn(string message) => Log("WARN", message);
        public static void Error(string message) => Log("ERROR", message);

    }
}
