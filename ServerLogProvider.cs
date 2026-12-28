using Microsoft.Extensions.Logging;

namespace OcEditor.Server;

/// <summary>把 ASP.NET Core / Kestrel / 主机框架日志转发进统一运行日志（source = aspnet）。</summary>
public sealed class ServerLogProvider : ILoggerProvider
{
    private static readonly ServerLogProvider Instance = new();

    public static ServerLogProvider Create() => Instance;

    public ILogger CreateLogger(string categoryName) => new ForwardingLogger(categoryName);

    public void Dispose()
    {
    }

    private sealed class ForwardingLogger : ILogger
    {
        private readonly string _category;

        public ForwardingLogger(string category)
        {
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.None) return;
            var level = logLevel switch
            {
                LogLevel.Trace or LogLevel.Debug => ServerLogLevel.Debug,
                LogLevel.Information => ServerLogLevel.Info,
                LogLevel.Warning => ServerLogLevel.Warn,
                _ => ServerLogLevel.Error
            };
            var message = formatter(state, exception);
            if (exception is not null && !message.Contains(exception.Message, StringComparison.Ordinal))
            {
                message = $"{message}：{exception}";
            }
            else if (exception is not null && string.IsNullOrEmpty(message))
            {
                message = exception.ToString();
            }
            ServerLog.Write(level, "aspnet", $"{_category}: {message}");
        }
    }
}
