using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace GraamFlows.Api.Logging;

/// <summary>
///     One line per log entry: a UTC timestamp, a level tag only when it is a warning or worse, and
///     the message. The built-in console formatter spends two lines on every entry
///     (<c>info: GraamFlows.Api.Controllers.WaterfallController[0]</c>, then the message) and stamps
///     no time. An exception's stack trace follows its line.
/// </summary>
public sealed class TightConsoleFormatter : ConsoleFormatter
{
    public const string FormatterName = "tight";

    public TightConsoleFormatter() : base(FormatterName)
    {
    }

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        var message = logEntry.Formatter(logEntry.State, logEntry.Exception);
        if (string.IsNullOrEmpty(message) && logEntry.Exception is null)
            return;

        textWriter.Write(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        textWriter.Write(' ');
        textWriter.Write(logEntry.LogLevel switch
        {
            LogLevel.Warning => "WARN ",
            LogLevel.Error => "ERROR ",
            LogLevel.Critical => "FATAL ",
            _ => ""
        });
        // A refusal's message can run to several lines; the entry stays one.
        textWriter.WriteLine(message.ReplaceLineEndings(" "));
        if (logEntry.Exception is not null)
            textWriter.WriteLine(logEntry.Exception.ToString());
    }
}
