using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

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
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KoraKagaz",
        "saved_images");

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
                File.Copy(idx, $"{idx}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}.bak", overwrite: false);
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
            File.Move(tmpPng, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPng)) { try { File.Delete(tmpPng); } catch (Exception) { /* Best-effort temp file cleanup */ } }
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
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { /* Best-effort temp file cleanup */ }
        return true;
    }

    private static void WriteIndex(string dir, List<SavedImageEntry> items)
    {
        Directory.CreateDirectory(dir);
        string idxPath = IndexPath(dir);
        string tmp = idxPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, JsonOpts));
            File.Move(tmp, idxPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) { try { File.Delete(tmp); } catch (Exception) { /* Best-effort temp file cleanup */ } }
        }
    }
}

public enum SavedImageLibraryAction { Cancel, ImportNew, PlaceSaved }

public sealed class SavedImageLibraryDialog : FluentWindow
{
    private readonly string? _customDir;
    private readonly WrapPanel _cardsPanel;
    private readonly TextBlock _emptyText;

    public SavedImageLibraryAction Action { get; private set; } = SavedImageLibraryAction.Cancel;
    public BitmapSource? SelectedBitmap { get; private set; }
    public string SelectedName { get; private set; } = string.Empty;

    public SavedImageLibraryDialog(string? customDir = null)
    {
        _customDir = customDir;
        Grid body = DialogChrome.CreateShell(this, "Insert Image & Saved Stamps Library", 740, 520, resizable: true);
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var importBtn = new Button
        {
            Content = "+ Import New Image...",
            Padding = new Thickness(14, 6, 14, 6),
            FontWeight = FontWeights.SemiBold
        };
        importBtn.Click += (_, _) => { Action = SavedImageLibraryAction.ImportNew; DialogResult = true; };
        DockPanel.SetDock(importBtn, Dock.Right);

        var subtitle = new TextBlock
        {
            Text = "Place a saved signature, seal, or logo in 1 click, edit/delete stored items, or import a new image.",
            Opacity = 0.80,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 12, 0)
        };
        topDock.Children.Add(importBtn);
        topDock.Children.Add(subtitle);
        Grid.SetRow(topDock, 0);
        body.Children.Add(topDock);

        var hostGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _cardsPanel = new WrapPanel();
        scroll.Content = _cardsPanel;
        _emptyText = new TextBlock
        {
            Text = "No saved images yet.\nClick '+ Import New Image...' above, clean or crop it in Photo Studio, and click 'Save to Library' to reuse it anytime.",
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.68,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(32)
        };
        hostGrid.Children.Add(scroll);
        hostGrid.Children.Add(_emptyText);
        Grid.SetRow(hostGrid, 1);
        body.Children.Add(hostGrid);

        var closeBtn = new Button { Content = "Close", IsCancel = true, Padding = new Thickness(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(closeBtn, 2);
        body.Children.Add(closeBtn);

        RebuildCards();
    }

    private void RebuildCards()
    {
        _cardsPanel.Children.Clear();
        List<SavedImageEntry> entries = SavedImageLibrary.List(_customDir);
        _emptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (SavedImageEntry entry in entries)
        {
            BitmapSource? bmp = SavedImageLibrary.LoadBitmap(entry, _customDir);
            if (bmp is null) continue;

            var card = new Border
            {
                Width = 216,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

            var sp = new StackPanel();
            var thumbBox = new Border
            {
                Height = 96,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromRgb(236, 238, 242)),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new Image { Source = bmp, Stretch = Stretch.Uniform }
            };
            RenderOptions.SetBitmapScalingMode(thumbBox.Child, BitmapScalingMode.HighQuality);
            sp.Children.Add(thumbBox);

            sp.Children.Add(new TextBlock
            {
                Text = entry.Name,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            sp.Children.Add(new TextBlock
            {
                Text = $"{entry.PixelWidth} × {entry.PixelHeight} px",
                FontSize = 11,
                Opacity = 0.68,
                Margin = new Thickness(0, 1, 0, 8)
            });

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal };
            var placeBtn = new Button { Content = "Place", Padding = new Thickness(9, 4, 9, 4), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 4, 0) };
            var editBtn = new Button { Content = "Edit", Padding = new Thickness(8, 4, 8, 4), FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0) };
            var renameBtn = new Button { Content = "Rename", Padding = new Thickness(7, 4, 7, 4), FontSize = 11, Margin = new Thickness(0, 0, 4, 0) };
            var delBtn = new Button { Content = "✕", Padding = new Thickness(6, 4, 6, 4), FontSize = 11, ToolTip = "Delete from library" };

            SavedImageEntry cur = entry;
            BitmapSource curBmp = bmp;
            placeBtn.Click += (_, _) =>
            {
                SelectedBitmap = curBmp;
                SelectedName = cur.Name;
                Action = SavedImageLibraryAction.PlaceSaved;
                DialogResult = true;
            };
            editBtn.Click += (_, _) =>
            {
                var studio = new ImageEditorDialog(curBmp, cur.Name) { Owner = this };
                if (studio.ShowDialog() == true && studio.ResultImage is not null)
                {
                    try
                    {
                        SavedImageLibrary.SaveImage(studio.ResultImage, cur.Name, replaceId: cur.Id, customDir: _customDir);
                        RebuildCards();
                    }
                    catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "Saved Image Library", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning); }
                }
            };
            renameBtn.Click += (_, _) =>
            {
                string? updated = PromptRename(cur.Name);
                if (!string.IsNullOrWhiteSpace(updated))
                {
                    try
                    {
                        SavedImageLibrary.Rename(cur.Id, updated, _customDir);
                        RebuildCards();
                    }
                    catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "Saved Image Library", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning); }
                }
            };
            delBtn.Click += (_, _) =>
            {
                try
                {
                    SavedImageLibrary.Delete(cur.Id, _customDir);
                    RebuildCards();
                }
                catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "Saved Image Library", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning); }
            };

            btnRow.Children.Add(placeBtn);
            btnRow.Children.Add(editBtn);
            btnRow.Children.Add(renameBtn);
            btnRow.Children.Add(delBtn);
            sp.Children.Add(btnRow);

            card.Child = sp;
            _cardsPanel.Children.Add(card);
        }
    }

    private string? PromptRename(string currentName)
    {
        var d = new FluentWindow { Owner = this };
        Grid b = DialogChrome.CreateShell(d, "Rename Saved Image", 380);
        var st = new StackPanel();
        var tb = new TextBox { Text = currentName, Margin = new Thickness(0, 0, 0, 12) };
        st.Children.Add(tb);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 6, 0) };
        var ok = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(14, 5, 14, 5), FontWeight = FontWeights.SemiBold };
        ok.Click += (_, _) => d.DialogResult = true;
        row.Children.Add(cancel);
        row.Children.Add(ok);
        st.Children.Add(row);
        b.Children.Add(st);
        d.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return d.ShowDialog() == true ? tb.Text.Trim() : null;
    }
}
