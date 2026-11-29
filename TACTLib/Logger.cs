namespace TACTLib;

public static class Logger
{
    public delegate void LogEvent(string category, string message);

    public static event LogEvent? OnInfo;
    public static event LogEvent? OnDebug;
    public static event LogEvent? OnWarn;
    public static event LogEvent? OnError;

    public static void Info(string category, string message)
    {
        OnInfo?.Invoke(category, message);
    }

    public static void Debug(string category, string message)
    {
        OnDebug?.Invoke(category, message);
    }

    public static void Warn(string category, string message)
    {
        OnWarn?.Invoke(category, message);
    }

    public static void Error(string category, string message)
    {
        OnError?.Invoke(category, message);
    }

    public static void RegisterBasic()
    {
        OnInfo += LogBasic;
        OnDebug += LogBasic;
        OnWarn += LogBasic;
        OnError += LogBasic;
    }

    private static void LogBasic(string category, string message)
    {
        Console.Out.WriteLine($"[{category}] {message}");
    }

    /// <summary>
    /// Writes every message that is logged (info, debug, warn and error) to a file, until the returned object is disposed.
    /// </summary>
    /// <param name="path">The path of the log file. It is created, or overwritten if it exists, and so is its directory if it does not exist.</param>
    /// <param name="timeStamp">Whether each line starts with the local date and time it was logged.</param>
    /// <returns>An object that stops writing to the file and closes it when it is disposed.</returns>
    /// <remarks>
    /// Each line is written to the file as it is logged, so the file is complete even if the process ends without disposing it.
    /// Messages can be logged from more than one thread. Other listeners, such as <see cref="RegisterBasic"/>, still get every message.
    /// </remarks>
    public static IDisposable RegisterFile(string path, bool timeStamp = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return new FileLog(path, timeStamp);
    }

    private sealed class FileLog : IDisposable
    {
        private readonly Lock m_lock = new();
        private readonly StreamWriter m_writer;
        private readonly bool m_timeStamp;
        private readonly LogEvent m_onInfo;
        private readonly LogEvent m_onDebug;
        private readonly LogEvent m_onWarn;
        private readonly LogEvent m_onError;
        private bool m_isDisposed;

        public FileLog(string path, bool timeStamp)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // shared, so the file can be read while it is written
            m_writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            m_timeStamp = timeStamp;

            m_onInfo = (category, message) => Write("INFO", category, message);
            m_onDebug = (category, message) => Write("DEBUG", category, message);
            m_onWarn = (category, message) => Write("WARN", category, message);
            m_onError = (category, message) => Write("ERROR", category, message);

            OnInfo += m_onInfo;
            OnDebug += m_onDebug;
            OnWarn += m_onWarn;
            OnError += m_onError;
        }

        public void Dispose()
        {
            OnInfo -= m_onInfo;
            OnDebug -= m_onDebug;
            OnWarn -= m_onWarn;
            OnError -= m_onError;

            lock (m_lock)
            {
                if (m_isDisposed) return;
                m_isDisposed = true;
                m_writer.Dispose();
            }
        }

        private void Write(string level, string category, string message)
        {
            lock (m_lock)
            {
                // a message logged on another thread while this was being disposed
                if (m_isDisposed) return;

                if (m_timeStamp) m_writer.Write($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] ");
                m_writer.WriteLine($"[{level}] [{category}] {message}");
            }
        }
    }
}