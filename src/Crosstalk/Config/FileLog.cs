using System.Text;

namespace Crosstalk.Config;

/// <summary>
/// Appends log lines to a daily file under the app's data folder and keeps the last week of files.
/// Deliberately tiny: no external logging stack, no async queue. Writes are short and rare enough
/// that a lock around an append is fine.
/// </summary>
public sealed class FileLogSink : IDisposable
{
    const int KeepDays = 7;
    readonly object _lock = new();
    readonly string _dir;
    StreamWriter? _writer;
    string _openDay = "";

    public FileLogSink(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(_dir);
        CleanUp();
    }

    public string Directory_ => _dir;

    public string CurrentFile => Path.Combine(_dir, $"crosstalk-{DateTime.Now:yyyy-MM-dd}.log");

    public void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                EnsureOpen();
                _writer!.WriteLine(line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Last <paramref name="maxLines"/> lines across today's and, if needed, yesterday's file.</summary>
    public IReadOnlyList<string> Tail(int maxLines)
    {
        lock (_lock)
        {
            try { _writer?.Flush(); } catch (IOException) { }
            var files = System.IO.Directory.GetFiles(_dir, "crosstalk-*.log").OrderByDescending(f => f).Take(2).Reverse();
            var lines = new List<string>();
            foreach (var f in files)
            {
                try
                {
                    using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    while (sr.ReadLine() is { } l) lines.Add(l);
                }
                catch (IOException) { }
            }
            return lines.Count <= maxLines ? lines : lines.GetRange(lines.Count - maxLines, maxLines);
        }
    }

    void EnsureOpen()
    {
        var day = DateTime.Now.ToString("yyyy-MM-dd");
        if (_writer is not null && day == _openDay) return;
        _writer?.Dispose();
        _writer = new StreamWriter(new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        _openDay = day;
        CleanUp();
    }

    void CleanUp()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var f in System.IO.Directory.GetFiles(_dir, "crosstalk-*.log"))
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}

/// <summary>Routes Microsoft.Extensions.Logging output into <see cref="FileLogSink"/>. App categories at Information, framework noise at Warning.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    readonly FileLogSink _sink;

    public FileLoggerProvider(FileLogSink sink) => _sink = sink;

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _sink);

    public void Dispose() { }

    sealed class FileLogger(string category, FileLogSink sink) : ILogger
    {
        readonly LogLevel _min = category.StartsWith("Crosstalk", StringComparison.Ordinal) ? LogLevel.Information : LogLevel.Warning;
        readonly string _short = category.StartsWith("Crosstalk.", StringComparison.Ordinal) ? category["Crosstalk.".Length..] : category;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _min && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var sb = new StringBuilder(160)
                .Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append(' ')
                .Append(Level(logLevel)).Append(' ')
                .Append(_short).Append(": ")
                .Append(formatter(state, exception));
            if (exception is not null) sb.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);
            sink.Write(sb.ToString());
        }

        static string Level(LogLevel l) => l switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "???",
        };
    }
}
