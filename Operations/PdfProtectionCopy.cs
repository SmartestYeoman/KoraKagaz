using System.IO;
using System.Runtime.InteropServices;

namespace KoraKagaz;

/// <summary>
/// Puts the protection of a document back exactly as it was: the same open password, the same permissions password and the same limits,
/// also when only one of the two passwords is known. Edits work on a copy without protection, so this is needed before saving.
/// </summary>
public static class PdfProtectionCopy
{
    [DllImport("qpdf29", CallingConvention = CallingConvention.Cdecl)]
    private static extern int qpdfjob_run_from_wide_argv([MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string?[] argv);

    /// <summary>An empty document with the protection of the given one, a few hundred bytes. Null when it cannot be read.</summary>
    public static byte[]? Remember(byte[] pdf, string? password)
        => Run([("in.pdf", pdf)], dir => ["--empty", $"--copy-encryption={Path.Combine(dir, "in.pdf")}", $"--encryption-file-password={password}"]);

    /// <summary>The document with the remembered protection. Null when that fails; the caller then has to protect it in another way.</summary>
    public static byte[]? Apply(byte[] pdf, byte[] remembered, string? password)
    {
        // Nothing readable goes to the disk, not even for a moment.
        string own = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        byte[] closed = PdfOperations.Protect(pdf, null, own, own, true, true, true);
        return Run([("in.pdf", closed), ("like.pdf", remembered)],
            dir => [Path.Combine(dir, "in.pdf"), $"--password={own}", $"--copy-encryption={Path.Combine(dir, "like.pdf")}", $"--encryption-file-password={password}"]);
    }

    /// <summary>
    /// The document with the remembered protection, or at least with the same password and limits. It never comes back open:
    /// what was protected must not be written without protection unnoticed.
    /// </summary>
    public static byte[] Keep(byte[] pdf, byte[]? remembered, string? password, uint limits)
    {
        if (PdfOperations.InspectPdfSecurity(pdf, password).IsEncrypted) return pdf;
        return (remembered is null ? null : Apply(pdf, remembered, password))
            ?? (string.IsNullOrEmpty(password) ? throw new InvalidOperationException("The protection of this file could not be kept, so nothing was saved.")
                : PdfOperations.Protect(pdf, null, password, password, (limits & 0x0004u) != 0, (limits & 0x0010u) != 0, (limits & 0x0008u) != 0));
    }

    private static byte[]? Run((string Name, byte[] Data)[] files, Func<string, string[]> args)
    {
        string dir = Path.Combine(TempCopies.Folder(TempCopies.Protection), Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            foreach (var (name, data) in files) File.WriteAllBytes(Path.Combine(dir, name), data);
            string result = Path.Combine(dir, "out.pdf");
            string?[] argv = ["qpdf", .. args(dir), "--allow-weak-crypto", "--no-warn", result, null];
            int code;
            lock (QpdfNativeOptimizer.QpdfSyncRoot) code = qpdfjob_run_from_wide_argv(argv); // two at once and one of them sometimes reports a wrong password
            if (code is 0 or 3 && File.Exists(result)) return File.ReadAllBytes(result);
            AppLogger.Warn("Security", "The protection could not be copied", $"code {code}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            AppLogger.Warn("Security", "The protection could not be copied", ex.Message);
            return null;
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLogger.Warn("Security", "Temporary copies stay until the app closes", ex.Message); }
        }
    }
}
