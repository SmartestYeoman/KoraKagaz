using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>
/// Pictures of single pages for the home screen. They live in memory only: nothing of a document is written to disk.
/// One file at a time and in the background, so that opening a file never waits for them.
/// </summary>
internal static class PagePreviews
{
    internal enum State { Ready, Locked, Missing, NotAvailable }
    internal sealed record Preview(State State, BitmapSource? Picture = null);

    private const long LargestFile = 60L * 1024 * 1024;
    private const int Kept = 48;
    // The file lies in the cloud and reading it would download it
    private const FileAttributes OnlyInTheCloud = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private static readonly ConcurrentDictionary<string, Preview> Done = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    internal static async Task<Preview> GetAsync(string path, int pixelWidth, CancellationToken ct, int page = 1)
    {
        await OneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => Make(path, pixelWidth, page), ct).ConfigureAwait(false); }
        finally { OneAtATime.Release(); }
    }

    /// <summary>The picture if it is there already, so that a second visit to the home screen shows it at once.</summary>
    internal static Preview? Known(string path, int page = 1) => Done.TryGetValue(Latest(path, page), out Preview? p) && p.State == State.Ready ? p : null;

    internal static void Forget(string path) => Done.TryRemove(Latest(path, 1), out _);

    private static string Latest(string path, int page) => $"{path}|{page}";

    private static Preview Make(string path, int pixelWidth, int page)
    {
        try
        {
            // A server that is switched off would hold up all pictures after it
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
                return new(State.NotAvailable);
            var file = new FileInfo(path);
            if (!file.Exists) return new(State.Missing);
            if ((file.Attributes & OnlyInTheCloud) != 0 || file.Length is 0 or > LargestFile) return new(State.NotAvailable);

            string version = $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{pixelWidth}|{page}";
            if (Done.TryGetValue(version, out Preview? known)) { Done[Latest(path, page)] = known; return known; }

            byte[] bytes;
            using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[s.Length];
                s.ReadExactly(bytes);
            }
            using PdfEngine engine = PdfEngine.OpenBytes(bytes, "preview.pdf", "preview.pdf");
            int index = Math.Clamp(page - 1, 0, engine.PageCount - 1);
            PdfPageSize size = engine.PageSizes[index];
            int height = (int)Math.Clamp(pixelWidth * size.HeightPt / Math.Max(1, size.WidthPt), 40, pixelWidth * 3);
            var made = new Preview(State.Ready, engine.RenderPage(index, pixelWidth, height, forPrint: false, lcdText: false));
            if (Done.Count > Kept * 2) Done.Clear();
            Done[version] = Done[Latest(path, page)] = made;
            return made;
        }
        catch (PdfPasswordRequiredException) { return new(State.Locked); }
        catch (Exception ex)
        {
            AppLogger.Warn("Home", "No picture of a recent file", ex.GetType().Name);
            return new(State.NotAvailable);
        }
    }
}
