using System.IO;

namespace KoraKagaz;

/// <summary>
/// Readable copies the app has to put on disk: dropped Office files after conversion, and an earlier signed version that is
/// being viewed. They hold the user's documents, so each run keeps them in its own folder and deletes that folder on exit;
/// what a crash leaves behind is deleted at the next start. Saving such a document always asks for a real place first.
/// </summary>
public static class TempCopies
{
    public const string Converted = "KoraKagaz_DropConverted";
    public const string Revisions = "KoraKagaz_Revisions";
    /// <summary>Protected copies only, deleted right after use.</summary>
    public const string Protection = "KoraKagaz_Protection";
    /// <summary>Pages from the scanner until they are in a PDF; deleted when the window is closed.</summary>
    public const string Scans = "KoraKagaz_Scans";
    private static readonly string s_run = $"pid_{Environment.ProcessId}_{Guid.NewGuid():N}";
    /// <summary>Copies made by version 2.3.0 and older lie directly in the folder. Younger ones may still be open there.</summary>
    private static readonly TimeSpan OldEnough = TimeSpan.FromDays(7);

    public static string Folder(string kind, string? root = null)
    {
        string dir = Path.Combine(root ?? Path.GetTempPath(), kind, s_run);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Deletes what runs that have ended left behind. Folders of a running app, this one included, stay.</summary>
    public static int DeleteLeftovers(string? root = null)
    {
        int gone = 0;
        foreach (string kind in new[] { Converted, Revisions, Protection, Scans })
        {
            string dir = Path.Combine(root ?? Path.GetTempPath(), kind);
            if (!Directory.Exists(dir)) continue;
            gone += UndoSpillStore.PurgeStaleSessions(dir);
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*.pdf"))
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > OldEnough && SafeFile.TryDeleteBool(f, "TempCopies")) gone++;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TempCopies", "Could not list old temporary copies", ex.Message);
            }
        }
        return gone;
    }

    public static void DeleteOwn(string? root = null)
    {
        foreach (string kind in new[] { Converted, Revisions, Protection, Scans })
        {
            string dir = Path.Combine(root ?? Path.GetTempPath(), kind, s_run);
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) { AppLogger.Warn("TempCopies", "Temporary copies stay until the next start", ex.Message); }
        }
    }
}
