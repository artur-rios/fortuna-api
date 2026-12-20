namespace ArturRios.Fortuna.Shared.Jobs;

/// <summary>
///     Thrown by a handler whose work could not start or go on for a reason that passes (storage briefly down, a
///     dropped database connection): the job is put back on the queue with its work left as it was, instead of
///     failing. The handler bounds how often that may happen.
/// </summary>
public sealed class BackgroundJobRetryException(string message, Exception? innerException = null)
    : Exception(message, innerException);
