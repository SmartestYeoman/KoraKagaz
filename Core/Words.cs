using System.Globalization;

namespace KoraKagaz;

internal static class Words
{
    /// <summary>"1 page", "3 pages": the number with its word, for texts the user reads.</summary>
    public static string N(long count, string one) => string.Create(CultureInfo.CurrentCulture, $"{count} {one}{(count == 1 ? "" : "s")}");
}
