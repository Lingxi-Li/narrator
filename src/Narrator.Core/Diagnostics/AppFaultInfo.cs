namespace Narrator.Core.Diagnostics;

public sealed record AppFaultInfo(
    string Context,
    string ExceptionTypeName,
    string Message,
    string Details,
    DateTime TimestampUtc)
{
    public static AppFaultInfo FromException(string context, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        string typeName = exception.GetType().Name;
        string message = string.IsNullOrWhiteSpace(exception.Message)
            ? typeName
            : exception.Message;

        string details;
        try
        {
            details = exception.ToString();
        }
        catch
        {
            details = $"{typeName}: {message}";
        }

        return new AppFaultInfo(
            string.IsNullOrWhiteSpace(context) ? "Unexpected application error." : context,
            typeName,
            message,
            details,
            DateTime.UtcNow);
    }
}

public interface IUnexpectedExceptionSource
{
    event Action<string, Exception>? UnexpectedExceptionOccurred;
}
