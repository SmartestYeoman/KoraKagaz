using System.Runtime.InteropServices;

namespace KoraKagaz;

/// <summary>The order the Explorer shows: "Annexure 2" before "Annexure 10".</summary>
internal sealed class NameOrder : IComparer<string>
{
    internal static readonly NameOrder AsInExplorer = new();

    public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "") is var by and not 0 ? by : string.CompareOrdinal(x, y);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string x, string y);
}
