namespace KoraKagaz;

/// <summary>What a person gets to read when something fails. Messages written for programmers say nothing to them.</summary>
internal static class PlainError
{
    internal static string Plain(this Exception ex) => ex switch
    {
        AggregateException { InnerException: { } inner } => inner.Plain(),
        System.Reflection.TargetInvocationException { InnerException: { } inner } => inner.Plain(),
        OutOfMemoryException => "There is not enough free memory for this. Close other documents or programs and try again.",
        System.IO.InvalidDataException when ex.Message.StartsWith("Saved PDF '", StringComparison.Ordinal) => "The new file would have been damaged, so it was not saved. Your original is unchanged. Try \"Repair\" on the original first.",
        _ when IsProgrammingError(ex) => "Part of this document could not be processed. It may be damaged. The log file has the details.",
        _ => ex.Message
    };

    /// <summary>Errors that no code of ours words for people. An ArgumentException can carry a text of ours, its two special forms never do.</summary>
    internal static bool IsProgrammingError(Exception ex) =>
        ex is NullReferenceException or IndexOutOfRangeException or InvalidCastException or KeyNotFoundException or DivideByZeroException or OverflowException
            or ArgumentNullException or ArgumentOutOfRangeException or System.Runtime.InteropServices.SEHException
        || string.IsNullOrWhiteSpace(ex.Message);
}
