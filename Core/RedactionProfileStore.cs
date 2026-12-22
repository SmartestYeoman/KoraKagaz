using System.IO;
using System.Text.Json;

namespace KoraKagaz;

public sealed record RedactionProfile(
    string Name,
    bool Pan = true,
    bool Aadhaar = true,
    bool Gstin = true,
    bool Tan = true,
    bool DinUdinCin = true,
    bool Mobile = true,
    bool Email = true,
    bool Ifsc = false,
    bool BankAndUpi = true,
    bool ClientNamesAddresses = true,
    bool QrCodes = true,
    bool AutoOcr = true,
    bool ScrubFilenames = true,
    string CustomKeywordsCsv = "",
    bool IsBuiltIn = false)
{
    public override string ToString() => IsBuiltIn ? $"{Name} (Built-In)" : Name;

    public PiiScanOptions ToPiiScanOptions()
    {
        string[] custom = (CustomKeywordsCsv ?? string.Empty)
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new PiiScanOptions(
            Pan: Pan,
            Aadhaar: Aadhaar,
            Gstin: Gstin,
            Mobile: Mobile,
            Email: Email,
            Ifsc: Ifsc,
            DinCin: DinUdinCin,
            CustomKeywords: custom,
            Tan: Tan,
            BankPassport: BankAndUpi,
            AutoOcrScannedPages: AutoOcr,
            ClientNamesAddresses: ClientNamesAddresses,
            RedactQrCodes: QrCodes);
    }
}

/// <summary>100% local storage for reusable redaction profiles (%LocalAppData%\KoraKagaz\redaction_profiles.json).</summary>
public static class RedactionProfileStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KoraKagaz",
        "redaction_profiles.json");

    public static readonly RedactionProfile[] BuiltInPresets =
    [
        new RedactionProfile("Indian Tax & Audit (Standard)", Ifsc: false, ClientNamesAddresses: true, IsBuiltIn: true),
        new RedactionProfile("Strict Privacy (All IDs + IFSC)", Ifsc: true, ClientNamesAddresses: true, IsBuiltIn: true),
        new RedactionProfile("Statutory IDs Only (Keep Names)", Ifsc: false, ClientNamesAddresses: false, IsBuiltIn: true)
    ];

    private enum ReadState { Ok, IoFailure, Corrupt }

    public static List<RedactionProfile> LoadAll(string? customPath = null)
        => LoadAllCore(customPath, out _);

    private static List<RedactionProfile> LoadAllCore(string? customPath, out ReadState state)
    {
        var list = new List<RedactionProfile>(BuiltInPresets);
        string path = customPath ?? StorePath;
        state = ReadState.Ok;

        // A sharing violation (another instance mid-write, AV scan) is transient: retry briefly before giving up.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return list;
                var userProfiles = JsonSerializer.Deserialize<List<RedactionProfile>>(File.ReadAllText(path));
                if (userProfiles is not null)
                {
                    foreach (RedactionProfile? p in userProfiles)
                    {
                        if (p is not null && !string.IsNullOrWhiteSpace(p.Name))
                            list.Add(p with { IsBuiltIn = false });
                    }
                }
                state = ReadState.Ok;
                return list;
            }
            catch (IOException ex) when (attempt < 2)
            {
                AppLogger.Warn("RedactionProfiles", "redaction_profiles.json busy, retrying", ex.Message);
                Thread.Sleep(60 * (attempt + 1));
            }
            catch (Exception ex)
            {
                state = ex is JsonException ? ReadState.Corrupt : ReadState.IoFailure;
                AppLogger.Warn("RedactionProfiles", "Could not read redaction_profiles.json", ex.Message);
                list = new List<RedactionProfile>(BuiltInPresets);
                return list;
            }
        }
        return list;
    }

    /// <summary>
    /// Called before any write that is based on a failed read. Corrupt file: keep a .bak copy, then proceed.
    /// Unreadable-but-present file (I/O failure): refuse to write, because overwriting would destroy profiles
    /// that merely could not be read right now.
    /// </summary>
    private static void GuardAgainstDataLoss(string path, ReadState state)
    {
        if (state == ReadState.Ok) return;
        if (state == ReadState.IoFailure)
            throw new IOException("Saved redaction profiles could not be read right now, so nothing was changed. Close other KoraKagaz windows and try again.");
        try
        {
            File.Copy(path, $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}.bak", overwrite: false);
            AppLogger.Warn("RedactionProfiles", "Corrupt redaction_profiles.json backed up before being replaced");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("RedactionProfiles", "Could not back up corrupt redaction_profiles.json", ex.Message);
        }
    }

    public static void SaveUserProfile(RedactionProfile profile, string? customPath = null)
    {
        if (string.IsNullOrWhiteSpace(profile.Name))
            throw new ArgumentException("Profile name cannot be empty.");
        if (BuiltInPresets.Any(b => b.Name.Equals(profile.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Choose a custom name instead of overwriting a built-in preset.");

        string storePath = customPath ?? StorePath;
        List<RedactionProfile> existing = LoadAllCore(customPath, out ReadState readState).Where(p => !p.IsBuiltIn).ToList();
        GuardAgainstDataLoss(storePath, readState);
        string cleanName = profile.Name.Trim();
        existing.RemoveAll(p => p.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase));
        existing.Add(profile with { Name = cleanName, IsBuiltIn = false });
        WriteUserList(existing, customPath);
    }

    public static bool DeleteUserProfile(string name, string? customPath = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string cleanName = name.Trim();
        string storePath = customPath ?? StorePath;
        List<RedactionProfile> existing = LoadAllCore(customPath, out ReadState readState).Where(p => !p.IsBuiltIn).ToList();
        GuardAgainstDataLoss(storePath, readState);
        int removed = existing.RemoveAll(p => p.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) WriteUserList(existing, customPath);
        return removed > 0;
    }

    private static void WriteUserList(List<RedactionProfile> profiles, string? customPath)
    {
        string path = customPath ?? StorePath;
        string tmp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(profiles, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }
}
