using Ignis.Plugins.Protocol;

namespace Ignis.Plugins.Sdk;

/// <summary>Writes to the plugin's log in the launcher. Never throws, and never waits for the launcher.</summary>
public interface IPluginLogger
{
    /// <summary>Writes <paramref name="message"/> at the debug level.</summary>
    void Debug(string message);

    /// <summary>Writes <paramref name="message"/> at the info level.</summary>
    void Info(string message);

    /// <summary>Writes <paramref name="message"/> as a warning, with <paramref name="exception"/> when given.</summary>
    void Warn(string message, Exception? exception = null);

    /// <summary>Writes <paramref name="message"/> as an error, with <paramref name="exception"/> when given.</summary>
    void Error(string message, Exception? exception = null);
}

/// <summary>Sends each line to the launcher as a <c>log</c> notification.</summary>
internal sealed class ConnectionLogger(JsonRpcConnection connection) : IPluginLogger
{
    public void Debug(string message) => Send("debug", message, null);
    public void Info(string message) => Send("info", message, null);
    public void Warn(string message, Exception? exception = null) => Send("warn", message, exception);
    public void Error(string message, Exception? exception = null) => Send("error", message, exception);

    private void Send(string level, string message, Exception? exception)
    {
        try
        {
            Write(new LogParams(level, message, exception?.ToString()), message.Length);
        }
        catch
        {
            // Logging must never throw into plugin code.
        }
    }

    private void Write(LogParams line, int messageLength)
    {
        var write = connection.NotifyAsync(ProtocolInfo.Log, line, ProtocolJsonContext.Default.LogParams);

        // Fire and forget, but look at a failure (the output is gone) so it is not left unobserved. A line too large
        // to send is replaced by a short one, so the log shows that something was left out.
        _ = write.ContinueWith(
            t =>
            {
                if (t.Exception!.InnerException is MessageTooLargeException)
                    TryWriteTooLarge(messageLength);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void TryWriteTooLarge(int messageLength)
    {
        try
        {
            var notice = new LogParams("warn", $"A log message of {messageLength} characters was too large to send and was left out.", null);
            _ = connection.NotifyAsync(ProtocolInfo.Log, notice, ProtocolJsonContext.Default.LogParams)
                .ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
        catch
        {
            // Logging must never throw into plugin code.
        }
    }
}
