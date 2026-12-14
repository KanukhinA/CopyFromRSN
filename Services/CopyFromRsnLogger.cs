using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using SP_CopyFromRSN.Revit;

namespace SP_CopyFromRSN.Services
{
    /// <summary>
    /// Журналирование add-in: сессионный лог в AppData и рабочие логи в папке загрузки.
    /// Потокобезопасная запись; необработанные исключения — в FATAL.
    /// </summary>
    public static class CopyFromRsnLogger
    {
        public enum Level
        {
            Info,
            Warning,
            Error,
            Fatal
        }

        private static readonly object Sync = new object();
        private static string _revitVersion = "2023";
        private static string? _preferredFolder;
        private static bool _crashHandlersRegistered;
        private static bool _dispatcherHandlerRegistered;
        private static DateTime _lastScheduleHeartbeatUtc = DateTime.MinValue;
        private static string? _lastScheduleSkipKey;
        private static DateTime _lastScheduleSkipUtc = DateTime.MinValue;

        /// <summary>Интервал heartbeat расписания (без спама каждые 15 с).</summary>
        public static readonly TimeSpan ScheduleHeartbeatInterval = TimeSpan.FromMinutes(5);

        public static void Initialize(string revitVersion)
        {
            if (!string.IsNullOrWhiteSpace(revitVersion))
                _revitVersion = revitVersion.Trim();

            try
            {
                Directory.CreateDirectory(GetSessionLogsFolder());
            }
            catch
            {
                // Папку создадим при первой записи
            }

            RegisterCrashHandlers();
        }

        /// <summary>Папка загрузки текущего профиля — дублируем туда рабочие/UI события.</summary>
        public static void SetPreferredFolder(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                _preferredFolder = null;
                return;
            }

            string trimmed = folder.Trim();
            if (!trimmed.EndsWith("\\", StringComparison.Ordinal) &&
                !trimmed.EndsWith("/", StringComparison.Ordinal))
                trimmed += "\\";

            _preferredFolder = trimmed;
        }

        public static string GetSessionLogsFolder() =>
            Path.Combine(CopyFromRsnProfileStorage.GetConfigRoot(_revitVersion), "Logs");

        public static void Info(string category, string message) =>
            Write(Level.Info, category, message);

        public static void Warning(string category, string message) =>
            Write(Level.Warning, category, message);

        public static void Error(string category, string message, Exception? exception = null) =>
            Write(Level.Error, category, message, exception);

        public static void Fatal(string category, string message, Exception? exception = null) =>
            Write(Level.Fatal, category, message, exception);

        /// <summary>
        /// Рабочий лог операции (как раньше CopyFiles2RSN_*.log) + зеркало в сессионный журнал.
        /// </summary>
        public static void WriteOperation(string? folder, string message, bool isError = false)
        {
            Level level = isError ? Level.Error : Level.Info;
            Write(level, "Copy", message, exception: null, operationFolder: folder);
        }

        public static void Write(
            Level level,
            string category,
            string message,
            Exception? exception = null,
            string? operationFolder = null)
        {
            string text = message ?? string.Empty;
            if (exception != null)
            {
                text = string.IsNullOrWhiteSpace(text)
                    ? exception.ToString()
                    : text + Environment.NewLine + exception;
            }

            string line = FormatLine(level, category, text);

            lock (Sync)
            {
                // Сессионный журнал в AppData\...\SP_CopyFromRSN\Logs
                AppendSafe(GetSessionLogFilePath(), line);

                // Та же сессия + рабочий CopyFiles2RSN_* — в папку загрузки, если известна
                string? preferred = ResolvePreferredFolder(operationFolder);
                if (!string.IsNullOrWhiteSpace(preferred) &&
                    !PathsEqual(preferred!, GetSessionLogsFolder()))
                {
                    AppendSafe(GetSessionLogFilePathIn(preferred!), line);
                    AppendSafe(GetOperationLogFilePath(preferred!), line);
                }
            }
        }

        /// <summary>
        /// Heartbeat расписания: не чаще <see cref="ScheduleHeartbeatInterval"/>.
        /// </summary>
        public static void ScheduleHeartbeat(string message)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc - _lastScheduleHeartbeatUtc < ScheduleHeartbeatInterval)
                return;

            _lastScheduleHeartbeatUtc = nowUtc;
            Info("Schedule", message);
        }

        /// <summary>
        /// Причина пропуска слота — не чаще раза в минуту для одного и того же ключа.
        /// </summary>
        public static void ScheduleSkipOnce(string key, string message)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (string.Equals(_lastScheduleSkipKey, key, StringComparison.Ordinal) &&
                nowUtc - _lastScheduleSkipUtc < TimeSpan.FromMinutes(1))
                return;

            _lastScheduleSkipKey = key;
            _lastScheduleSkipUtc = nowUtc;
            Info("Schedule", message);
        }

        public static void ResetScheduleSkipThrottle()
        {
            _lastScheduleSkipKey = null;
            _lastScheduleSkipUtc = DateTime.MinValue;
        }

        public static void DeleteOldLogs(string? folder, int keepDays = 14)
        {
            DateTime threshold = DateTime.Now.AddDays(-keepDays);
            DeleteOldInFolder(GetSessionLogsFolder(), threshold);
            if (!string.IsNullOrWhiteSpace(folder))
                DeleteOldInFolder(folder!, threshold);
        }

        public static void RegisterCrashHandlers()
        {
            if (!_crashHandlersRegistered)
            {
                _crashHandlersRegistered = true;

                AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                {
                    var ex = args.ExceptionObject as Exception;
                    Fatal(
                        "Crash",
                        "Необработанное исключение AppDomain" +
                        (args.IsTerminating ? " (завершение процесса)." : "."),
                        ex);
                };

                TaskScheduler.UnobservedTaskException += (_, args) =>
                {
                    Fatal("Crash", "UnobservedTaskException.", args.Exception);
                    args.SetObserved();
                };
            }

            TryRegisterDispatcherHandler();
        }

        /// <summary>
        /// WPF Application появляется позже OnStartup add-in — вызываем при открытии окна.
        /// </summary>
        public static void TryRegisterDispatcherHandler()
        {
            if (_dispatcherHandlerRegistered)
                return;

            try
            {
                if (System.Windows.Application.Current == null)
                    return;

                System.Windows.Application.Current.DispatcherUnhandledException += (_, args) =>
                {
                    Fatal("Crash", "DispatcherUnhandledException.", args.Exception);
                    // Не глотаем — Revit/WPF решают сами; только фиксируем
                };
                _dispatcherHandlerRegistered = true;
            }
            catch
            {
                // WPF Application может ещё не существовать
            }
        }

        private static string FormatLine(Level level, string category, string message)
        {
            string levelText = level switch
            {
                Level.Warning => "WARN ",
                Level.Error => "ERROR",
                Level.Fatal => "FATAL",
                _ => "INFO "
            };

            string cat = string.IsNullOrWhiteSpace(category) ? "App" : category.Trim();
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            int tid = Environment.CurrentManagedThreadId;

            return stamp + " - " + levelText + " - [" + cat + "] [T" + tid + "] " +
                   message.Replace("\r\n", " | ").Replace("\n", " | ") +
                   Environment.NewLine;
        }

        private static string GetSessionLogFilePath() =>
            GetSessionLogFilePathIn(GetSessionLogsFolder());

        private static string GetSessionLogFilePathIn(string folder) =>
            Path.Combine(
                folder,
                "SP_CopyFromRSN_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");

        private static string GetOperationLogFilePath(string folder) =>
            Path.Combine(
                folder,
                "CopyFiles2RSN_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");

        private static string? ResolvePreferredFolder(string? operationFolder)
        {
            if (!string.IsNullOrWhiteSpace(operationFolder))
                return NormalizeFolder(operationFolder!);

            if (!string.IsNullOrWhiteSpace(_preferredFolder))
                return _preferredFolder;

            try
            {
                string? fromProfile = CopyFromRsnRuntime.ActiveProfile?.LocalDownloadFolder;
                if (!string.IsNullOrWhiteSpace(fromProfile))
                    return NormalizeFolder(fromProfile!);
            }
            catch
            {
                // runtime ещё не готов
            }

            return null;
        }

        private static string NormalizeFolder(string folder)
        {
            string trimmed = folder.Trim();
            if (!trimmed.EndsWith("\\", StringComparison.Ordinal) &&
                !trimmed.EndsWith("/", StringComparison.Ordinal))
                trimmed += "\\";
            return trimmed;
        }

        private static bool PathsEqual(string a, string b)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd('\\', '/'),
                    Path.GetFullPath(b).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void AppendSafe(string filePath, string line)
        {
            try
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                File.AppendAllText(filePath, line, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                try
                {
                    Debug.WriteLine("CopyFromRsnLogger: " + ex.Message);
                }
                catch
                {
                    // ignore
                }
            }
        }

        private static void DeleteOldInFolder(string folder, DateTime threshold)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return;

                foreach (string pattern in new[] { "CopyFiles2RSN_*.log", "SP_CopyFromRSN_*.log" })
                {
                    foreach (string file in Directory.GetFiles(folder, pattern))
                    {
                        if (File.GetLastWriteTime(file) < threshold)
                            File.Delete(file);
                    }
                }
            }
            catch
            {
                // Очистка журналов не критична
            }
        }
    }
}
