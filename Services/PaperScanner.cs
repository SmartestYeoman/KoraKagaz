using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace KoraKagaz;

/// <summary>Takes a page from a paper scanner, through the scanning that is part of Windows (WIA) and its own window for colour and sharpness.</summary>
internal static class PaperScanner
{
    private const int ScannerDevice = 1, AnyIntent = 0, BestQuality = 0x20000;
    private const string Jpeg = "{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}";

    /// <summary>A scan as Windows gives it, or null when the person closed the window. Replaced in tests, which have no paper.</summary>
    internal static Func<byte[]?> Acquire = FromWindows;

    /// <returns>The path of the page, or null when the person closed the window.</returns>
    internal static Task<string?> ScanAsync(string folder)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The window of Windows needs a thread like that of a window, and blocks it until the page is through
        var thread = new Thread(() =>
        {
            try { done.SetResult(Acquire() is { } page ? Keep(page, folder) : null); }
            catch (Exception ex) { done.SetException(ex is COMException com ? new InvalidOperationException(Say(com.HResult), com) : ex); }
        }) { IsBackground = true, Name = "Scanner" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static byte[]? FromWindows()
    {
        dynamic dialog = Activator.CreateInstance(Type.GetTypeFromProgID("WIA.CommonDialog") ?? throw new InvalidOperationException("Scanning is not available on this Windows."))!;
        dynamic? image = dialog.ShowAcquireImage(ScannerDevice, AnyIntent, BestQuality, Jpeg, false, true, false);
        return image is null ? null : (byte[])image.FileData.BinaryData;
    }

    // Many scanners give a BMP whatever they are asked for: 25 MB for one page
    private static string Keep(byte[] page, string folder)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"Scanned page {Directory.GetFiles(folder).Length + 1}.jpg");
        if (page is [0xFF, 0xD8, ..]) { File.WriteAllBytes(path, page); return path; }
        using var from = new MemoryStream(page);
        var jpeg = new JpegBitmapEncoder { QualityLevel = 90, Frames = { BitmapFrame.Create(from, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad) } };
        using FileStream to = File.Create(path);
        jpeg.Save(to);
        return path;
    }

    internal static string Say(int error) => (uint)error switch
    {
        0x80210015 or 0x80210005 => "No scanner answers. Switch it on, check its cable or network, and try again.",
        0x80210006 or 0x8021000D => "The scanner is busy. Wait until it is ready and try again.",
        0x80210003 => "There is no paper in the feeder.",
        0x80210002 => "The paper is stuck in the scanner.",
        0x80210004 => "The scanner could not take the paper in. Put it in again.",
        0x80210016 => "The cover of the scanner is open.",
        0x80210007 => "The scanner is still warming up. Try again in a moment.",
        0x80210001 or _ => "The scanner did not finish the page. Try again, or switch it off and on."
    };
}
