using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ZenlessWallpaper.Services;

/// <summary>
/// Thread-safe file logger with simple size-based rotation.
/// Never call this from the per-frame cursor path.
/// </summary>
internal static class LogService
{
    private const long MaxLogBytes = 2L * 1024L * 1024L;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _shutdown;

    private static StreamWriter? _writer;
    private static long _bytesWritten;

    internal static string LogDirectory => AppPaths.LogDirectory;

    internal static string LogPath => AppPaths.LogPath;

    internal static void Initialize()
    {
        if (_initialized || _shutdown)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (_initialized || _shutdown)
                {
                    return;
                }

                Directory.CreateDirectory(LogDirectory);
                RotateIfNeeded();
                OpenWriter();
                _initialized = true;
            }

            Info($"Log started. version={typeof(LogService).Assembly.GetName().Version} pid={Environment.ProcessId}");
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    internal static void Shutdown()
    {
        try
        {
            lock (Gate)
            {
                if (_shutdown)
                {
                    return;
                }

                _shutdown = true;
                CloseWriter();
                _bytesWritten = 0;
            }
        }
        catch
        {
            // Shutdown must never throw.
        }
    }

    internal static void Info(string message) => Write("INFO", message);

    internal static void Warn(string message) => Write("WARN", message);

    internal static void Error(string message) => Write("ERROR", message);

    internal static void Exception(string context, Exception exception)
    {
        Write("ERROR", $"{context}: {exception.GetType().Name}: {exception.Message}{Environment.NewLine}{exception}");
    }

    internal static void RegisterGlobalExceptionHandlers(System.Windows.Threading.Dispatcher dispatcher)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception exception)
            {
                Exception("AppDomain unhandled exception", exception);
            }
            else
            {
                Error($"AppDomain unhandled exception: {args.ExceptionObject}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Exception("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        dispatcher.UnhandledException += (_, args) =>
        {
            var exception = args.Exception;
            if (exception is null)
            {
                Error("Dispatcher unhandled exception: unknown (null exception).");
                args.Handled = true;
                return;
            }

            Exception("Dispatcher unhandled exception", exception);
            // Ordinary UI failures must not take the helper down. Fatal runtime
            // failures are allowed to reach the default handler.
            args.Handled = !ContainsFatal(exception);
        };
    }

    /// <summary>
    /// True when the exception (or any inner exception) is a runtime failure
    /// that must not be swallowed by a dispatcher exception handler.
    /// </summary>
    internal static bool IsFatal(Exception exception) => ContainsFatal(exception);

    private static bool ContainsFatal(Exception exception)
    {
        try
        {
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<Exception>();
            pending.Push(exception);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!visited.Add(current))
                {
                    continue;
                }

                if (current is OutOfMemoryException
                    or AccessViolationException
                    or SEHException
                    or BadImageFormatException
                    or StackOverflowException)
                {
                    return true;
                }

                if (current is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        pending.Push(inner);
                    }
                }

                if (current.InnerException is not null)
                {
                    pending.Push(current.InnerException);
                }
            }
        }
        catch
        {
            // If the chain cannot be inspected, keep the app alive.
        }

        return false;
    }

    private static void Write(string level, string message)
    {
        if (_shutdown)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (_shutdown)
                {
                    return;
                }

                Directory.CreateDirectory(LogDirectory);

                if (_writer is null)
                {
                    RotateIfNeeded();
                    OpenWriter();
                }

                if (_writer is null)
                {
                    return;
                }

                var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {Redact(message)}{Environment.NewLine}";
                _writer.Write(line);
                _writer.Flush();
                _bytesWritten += AppPaths.Utf8.GetByteCount(line);

                if (_bytesWritten >= MaxLogBytes)
                {
                    Rotate();
                }
            }
        }
        catch
        {
            // Intentionally ignored: the app stays functional without logging.
        }
    }

    private static string Redact(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message;
        }

        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                message = Regex.Replace(
                    message,
                    Regex.Escape(profile),
                    "%USERPROFILE%",
                    RegexOptions.IgnoreCase);
            }

            // Normalize any casing of the placeholder itself.
            message = Regex.Replace(
                message,
                "%USERPROFILE%",
                "%USERPROFILE%",
                RegexOptions.IgnoreCase);
        }
        catch
        {
            // Redaction is best-effort.
        }

        return message;
    }

    private static void OpenWriter()
    {
        try
        {
            if (_writer is not null)
            {
                return;
            }

            var stream = new FileStream(
                LogPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite);
            _writer = new StreamWriter(stream, AppPaths.Utf8) { AutoFlush = false };
            _bytesWritten = stream.Length;
        }
        catch
        {
            _writer = null;
            _bytesWritten = 0;
        }
    }

    private static void CloseWriter()
    {
        try
        {
            _writer?.Flush();
        }
        catch
        {
            // Best effort.
        }

        try
        {
            _writer?.Dispose();
        }
        catch
        {
            // Best effort.
        }

        _writer = null;
    }

    private static void RotateIfNeeded()
    {
        try
        {
            var info = new FileInfo(LogPath);
            if (!info.Exists || info.Length < MaxLogBytes)
            {
                return;
            }

            CloseWriter();
            RotateFiles();
            _bytesWritten = 0;
        }
        catch
        {
            // Rotation is best-effort.
        }
    }

    private static void Rotate()
    {
        try
        {
            CloseWriter();
            RotateFiles();
        }
        catch
        {
            // Rotation is best-effort.
        }
        finally
        {
            _bytesWritten = 0;
            OpenWriter();
        }
    }

    private static void RotateFiles()
    {
        var previous = Path.Combine(LogDirectory, "app.previous.log");
        if (File.Exists(previous))
        {
            File.Delete(previous);
        }

        if (File.Exists(LogPath))
        {
            File.Move(LogPath, previous);
        }
    }
}
