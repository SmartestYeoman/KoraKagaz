using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace KoraKagaz;

// Reading aids: the first page on its own in the two-page view, Space to page on, printed page numbers, files attached to the PDF
public partial class PdfViewControl
{
    /// <summary>In the two-page view the first page stands alone, so that the pages lie side by side as in a bound book.</summary>
    public static bool FirstPageAlone { get; set; }

    private static int PairStart(int page) => FirstPageAlone ? page == 0 ? 0 : (page - 1) / 2 * 2 + 1 : page / 2 * 2;

    private bool HasPartner(int pairStart) => pairStart + 1 < _slots.Count && !(FirstPageAlone && pairStart == 0);

    private void ToggleFirstPageAlone()
    {
        FirstPageAlone = !FirstPageAlone;
        SetLayoutMode(PdfPageLayoutMode.Continuous);
        SetLayoutMode(PdfPageLayoutMode.TwoPageSpread);
    }

    // ----- Space: one screen on, with Shift one screen back. Held down while dragging it moves the page instead. -----

    private bool _spaceMovedPage;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Space && !e.IsRepeat) _spaceMovedPage = false;
        base.OnPreviewKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.Key == Key.Space && !_spaceMovedPage && !_isPanning && _engine is not null && Keyboard.FocusedElement is not (TextBoxBase or ButtonBase or ComboBox or Selector or TreeViewItem))
        {
            e.Handled = true;
            PageOn((e.KeyboardDevice.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
        }
        base.OnKeyUp(e);
    }

    /// <summary>One screen on or back. If a whole page is on screen, exactly one page (two in the two-page view).</summary>
    internal void PageOn(int direction)
    {
        if (_engine is null || _slots.Count == 0) return;
        int at = Math.Clamp(_currentPage - 1, 0, _slots.Count - 1);
        if (_slots[at].Height > PageScroller.ViewportHeight + 1)
        {
            ScrollViewportBy(direction * ViewportHeightDip * 0.88);
            return;
        }
        int next = at + direction;
        if (_layoutMode == PdfPageLayoutMode.TwoPageSpread)
        {
            int start = PairStart(at);
            next = direction > 0 ? start + (HasPartner(start) ? 2 : 1) : PairStart(Math.Max(0, start - 1));
        }
        if (next >= 0 && next < _slots.Count) ScrollToPage(next + 1);
    }

    // ----- Printed page numbers -----

    /// <summary>The number printed on a page if the PDF names its pages differently from 1, 2, 3 (such as iv or A-1), otherwise null.</summary>
    internal string? PrintedNumber(int oneBasedPage)
        => _engine?.PageLabels is { } labels && oneBasedPage >= 1 && oneBasedPage <= labels.Count && labels[oneBasedPage - 1] != oneBasedPage.ToString() ? labels[oneBasedPage - 1] : null;

    /// <summary>Goes to what was typed: the place in the file (12), or a printed number (iv, A-3).</summary>
    internal bool GoToTypedPage(string text)
    {
        text = text.Trim();
        if (int.TryParse(text, out int page)) { ScrollToPage(page, recordHistory: true); return true; }
        int at = _engine?.PageLabels?.FindIndex(l => l.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? -1;
        if (at < 0 || text.Length == 0) return false;
        ScrollToPage(at + 1, recordHistory: true);
        return true;
    }

    // ----- Files attached to the PDF -----

    private void UpdateAttachmentsBar()
    {
        List<string> names = _engine?.AttachedFiles ?? [];
        AttachmentsBanner.Visibility = names.Count == 0 || _engine!.AttachmentsBarClosed ? Visibility.Collapsed : Visibility.Visible;
        if (names.Count == 0) return;
        AttachmentsText.Text = names.Count == 1 ? $"A file is attached to this PDF: {names[0]}" : $"{names.Count} files are attached to this PDF: {string.Join(", ", names.Take(3))}{(names.Count > 3 ? " ..." : "")}";
    }

    private void AttachmentsSave_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is null) return;
        List<string> names = _engine.AttachedFiles;
        try
        {
            if (names.Count == 1)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog { FileName = names[0], Filter = "All files|*.*" };
                DialogPathMemory.ApplySaveDirectory(dlg);
                if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
                SafeFile.WriteBytes(dlg.FileName, _engine.ReadAttachedFile(0), allowEmpty: true);
                ShowToast($"Saved {Path.GetFileName(dlg.FileName)}");
                return;
            }
            var folder = new Microsoft.Win32.OpenFolderDialog { Title = "Save the attached files in" };
            if (folder.ShowDialog(Window.GetWindow(this)) != true) return;
            int n = SaveAttachedFiles(_engine, folder.FolderName);
            ShowToast($"{n} files saved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowToast($"Could not save: {ex.Plain()}");
        }
    }

    /// <summary>Saves every attached file. Nothing that is already in the folder is replaced, and no name can lead out of it.</summary>
    internal static int SaveAttachedFiles(PdfEngine engine, string folder)
    {
        List<string> names = engine.AttachedFiles;
        for (int i = 0; i < names.Count; i++)
        {
            string stem = Path.GetFileNameWithoutExtension(names[i]), ext = Path.GetExtension(names[i]), path = Path.Combine(folder, names[i]);
            for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{stem} ({n}){ext}");
            SafeFile.WriteBytes(path, engine.ReadAttachedFile(i), allowEmpty: true);
        }
        return names.Count;
    }

    private void AttachmentsClose_Click(object sender, RoutedEventArgs e)
    {
        if (_engine is not null) _engine.AttachmentsBarClosed = true;
        UpdateAttachmentsBar();
        StateChanged?.Invoke();
    }
}
