#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LMUPowerPack.App.Diagnostics;

/// <summary>
/// Small, bounded local log sink used to diagnose background failures. The provider deliberately
/// stays out of telemetry/frame paths: it is written by low-volume operation boundaries, caps each
/// file and retains a fixed number of files. Logging is best effort and never throws into the
/// operation that emitted it.
/// <para>
/// Production writes under <c>&lt;settings root&gt;\logs</c> (by default
/// <c>%LocalAppData%\LMUPowerPack\logs</c>); the isolated smoke host passes its own settings root,
/// so smoke output stays isolated as well.
/// </para>
/// </summary>
public sealed class LocalLogFileProvider : ILoggerProvider
{
    public const string FileName = "lmupowerpack.log";
    public const long DefaultMaxFileSizeBytes = 2 * 1024 * 1024;
    public const int DefaultMaxFileCount = 5;

    private readonly LogFileWriter _writer;

    public LocalLogFileProvider(string directory,
        long maxFileSizeBytes = DefaultMaxFileSizeBytes,
        int maxFileCount = DefaultMaxFileCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileSizeBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileCount, 2);
        _writer = new LogFileWriter(Path.GetFullPath(directory), maxFileSizeBytes, maxFileCount);
    }

    public string DirectoryPath => _writer.DirectoryPath;

    public ILogger CreateLogger(string categoryName) =>
        new LocalLogFileLogger(categoryName ?? string.Empty, _writer);

    public void Dispose() => _writer.Dispose();

    private sealed class LocalLogFileLogger(string categoryName, LogFileWriter writer) : ILogger
    {
        // Scopes are not used by the operation controllers; adding them would only duplicate the
        // operation identifiers already carried in each message template.
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            writer.Write(logLevel, categoryName, message, exception);
        }
    }

    private sealed class LogFileWriter : IDisposable
    {
        private readonly object _gate = new();
        private readonly string _path;
        private readonly long _maxFileSizeBytes;
        private readonly int _maxFileCount;
        private bool _disposed;

        public LogFileWriter(string directory, long maxFileSizeBytes, int maxFileCount)
        {
            DirectoryPath = directory;
            _path = Path.Combine(directory, FileName);
            _maxFileSizeBytes = maxFileSizeBytes;
            _maxFileCount = maxFileCount;
        }

        public string DirectoryPath { get; }

        public void Write(LogLevel level, string category, string message, Exception? exception)
        {
            var entry = Format(level, category, message, exception);
            lock (_gate)
            {
                if (_disposed) return;
                FileStream? stream = null;
                try
                {
                    // Created lazily so a startup-time log write cannot fail application startup.
                    Directory.CreateDirectory(DirectoryPath);
                    stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    var bytes = Encoding.UTF8.GetBytes(entry);
                    // Rotate before appending when the next entry would exceed the size cap. A single
                    // entry larger than the cap is still written whole rather than truncated.
                    if (stream.Length > 0 && stream.Length + bytes.Length > _maxFileSizeBytes)
                    {
                        stream.Dispose();
                        stream = null;
                        Rotate();
                        stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    }
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: false);
                }
                catch
                {
                    // A missing, locked or full log file must never fault the observed operation.
                }
                finally
                {
                    stream?.Dispose();
                }
            }
        }

        private void Rotate()
        {
            try
            {
                var oldest = ArchivePath(_maxFileCount - 1);
                if (File.Exists(oldest)) File.Delete(oldest);
                for (var index = _maxFileCount - 2; index >= 1; index--)
                {
                    var source = ArchivePath(index);
                    if (File.Exists(source)) File.Move(source, ArchivePath(index + 1), overwrite: true);
                }
                if (File.Exists(_path)) File.Move(_path, ArchivePath(1), overwrite: true);
            }
            catch
            {
                // Rotation is best effort; the next append still goes to the current file.
            }
        }

        private string ArchivePath(int index) =>
            _path + "." + index.ToString(CultureInfo.InvariantCulture);

        private static string Format(LogLevel level, string category, string message, Exception? exception)
        {
            var builder = new StringBuilder(message.Length + 96);
            builder.Append(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture))
                .Append(" [").Append(LevelText(level)).Append("] ")
                .Append(category).Append(": ").Append(message);
            if (exception is not null)
                builder.Append(Environment.NewLine).Append(exception);
            builder.Append(Environment.NewLine);
            return builder.ToString();
        }

        private static string LevelText(LogLevel level) => level switch
        {
            LogLevel.Trace => "Trace",
            LogLevel.Debug => "Debug",
            LogLevel.Information => "Information",
            LogLevel.Warning => "Warning",
            LogLevel.Error => "Error",
            LogLevel.Critical => "Critical",
            _ => "Unknown",
        };

        public void Dispose()
        {
            lock (_gate) _disposed = true;
        }
    }
}
