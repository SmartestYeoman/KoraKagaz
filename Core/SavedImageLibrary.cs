using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

public sealed record SavedImageEntry(
    string Id,
    string Name,
    string FileName,
    int PixelWidth,
    int PixelHeight,
    DateTime SavedUtc);

public static class SavedImageLibrary
{
    public static string DefaultDirectory => AppDataPaths.GetPath("saved_images");

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static string IndexPath(string dir) => Path.Combine(dir, "index.json");
    private enum ReadState { Ok, IoFailure, Corrupt }

    public static List<SavedImageEntry> List(string? customDir = null)
        => ListCore(customDir ?? DefaultDirectory, out _);

    private static List<SavedImageEntry> ListCore(string dir, out ReadState state)
    {
        state = ReadState.Ok;
        string idx = IndexPath(dir);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(idx)) return [];
                var items = JsonSerializer.Deserialize<List<SavedImageEntry>>(File.ReadAllText(idx)) ?? [];
                state = ReadState.Ok;
                return items.Where(it => it is not null && !string.IsNullOrWhiteSpace(it.FileName) && File.Exists(Path.Combine(dir, Path.GetFileName(it.FileName)))).ToList();
            }
            catch (IOException ex) when (attempt < 2)
            {
                AppLogger.Warn("ImageLibrary", "saved_images/index.json busy, retrying", ex.Message);
                Thread.Sleep(60 * (attempt + 1));
            }
            catch (Exception ex)
            {
                state = ex is JsonException ? ReadState.Corrupt : ReadState.IoFailure;
                AppLogger.Warn("ImageLibrary", "Could not read saved_images/index.json", ex.Message);
                return [];
            }
        }
        return [];
    }

    private static void GuardAgainstIndexLoss(string dir, ReadState state)
    {
        if (state == ReadState.Ok) return;
        if (state == ReadState.IoFailure)
            throw new IOException("Saved images index could not be read right now, so nothing was changed. Close other KoraKagaz windows and try again.");
        string idx = IndexPath(dir);
        try
        {
            if (File.Exists(idx))
            {
                SafeFile.CopyBackup(idx, $"{idx}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}.bak", overwrite: false);
                AppLogger.Warn("ImageLibrary", "Corrupt saved_images/index.json backed up before replacing");
            }
        }
        catch (Exception ex) { AppLogger.Warn("ImageLibrary", "Could not back up corrupt saved_images/index.json", ex.Message); }
    }

    public static SavedImageEntry SaveImage(BitmapSource image, string displayName, string? replaceId = null, string? customDir = null)
    {
        string dir = customDir ?? DefaultDirectory;
        Directory.CreateDirectory(dir);
        List<SavedImageEntry> items = ListCore(dir, out ReadState readState);
        GuardAgainstIndexLoss(dir, readState);

        string cleanName = string.IsNullOrWhiteSpace(displayName) ? "Saved Image" : displayName.Trim();
        string rawId = !string.IsNullOrWhiteSpace(replaceId)
            ? string.Concat(replaceId.Where(char.IsLetterOrDigit))
            : string.Empty;
        string id = rawId.Length > 0 ? rawId : Guid.NewGuid().ToString("N")[..10];
        string fileName = $"img_{id}.png";
        string fullPath = Path.Combine(dir, fileName);
        string tmpPng = fullPath + $".{Guid.NewGuid():N}.tmp";

        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(image));
        try
        {
            using (var fs = new FileStream(tmpPng, FileMode.Create, FileAccess.Write, FileShare.None))
                enc.Save(fs);
            SafeFile.CommitTempFile(tmpPng, fullPath);
        }
        finally
        {
            SafeFile.TryDelete(tmpPng, "ImageLibrary");
        }

        var entry = new SavedImageEntry(id, cleanName, fileName, image.PixelWidth, image.PixelHeight, DateTime.UtcNow);
        int existingIdx = items.FindIndex(x => x.Id == id);
        if (existingIdx >= 0) items[existingIdx] = entry;
        else items.Insert(0, entry);

        WriteIndex(dir, items);
        AppLogger.Action("ImageLibrary", $"Saved reusable image '{cleanName}' ({image.PixelWidth}x{image.PixelHeight})");
        return entry;
    }

    public static BitmapSource? LoadBitmap(SavedImageEntry entry, string? customDir = null)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.FileName)) return null;
        string safeFile = Path.GetFileName(entry.FileName);
        if (string.IsNullOrWhiteSpace(safeFile)) return null;
        string path = Path.Combine(customDir ?? DefaultDirectory, safeFile);
        if (!File.Exists(path)) return null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(path, UriKind.Absolute);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ImageLibrary", $"Could not decode saved image '{safeFile}'", ex.Message);
            return null;
        }
    }

    public static bool Rename(string id, string newName, string? customDir = null)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(newName)) return false;
        string dir = customDir ?? DefaultDirectory;
        List<SavedImageEntry> items = ListCore(dir, out ReadState readState);
        GuardAgainstIndexLoss(dir, readState);
        int idx = items.FindIndex(x => x.Id == id);
        if (idx < 0) return false;
        items[idx] = items[idx] with { Name = newName.Trim() };
        WriteIndex(dir, items);
        return true;
    }

    public static bool Delete(string id, string? customDir = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string dir = customDir ?? DefaultDirectory;
        List<SavedImageEntry> items = ListCore(dir, out ReadState readState);
        GuardAgainstIndexLoss(dir, readState);
        int idx = items.FindIndex(x => x.Id == id);
        if (idx < 0) return false;
        string safeFile = Path.GetFileName(items[idx].FileName);
        string path = Path.Combine(dir, safeFile);
        items.RemoveAt(idx);
        WriteIndex(dir, items);
        if (!string.IsNullOrWhiteSpace(safeFile))
            SafeFile.TryDelete(path, "ImageLibrary");
        return true;
    }

    private static void WriteIndex(string dir, List<SavedImageEntry> items)
    {
        Directory.CreateDirectory(dir);
        string idxPath = Path.Combine(dir, "index.json");
        SafeFile.WriteText(idxPath, JsonSerializer.Serialize(items, JsonOpts));
    }
}

public enum SavedImageLibraryAction { Cancel, ImportNew, PlaceSaved }
