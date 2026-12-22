using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using RadioButton = System.Windows.Controls.RadioButton;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;

namespace KoraKagaz;

public enum ExtendedExportKind { PowerPoint, Html, Markdown }

/// <summary>Export options dialog for PDF -> PowerPoint (.pptx), HTML (.html), and Markdown (.md).</summary>
public sealed class ExportExtendedDialog : FluentWindow
{
    private readonly TextBox _rangeBox;
    private readonly CheckBox _chkOcrScanned;
    private readonly CheckBox? _chkSecondary;
    private readonly int _totalPages;

    public List<int> SelectedPages { get; private set; } = [];
    public bool UseOcrForScanned => _chkOcrScanned.IsChecked == true;
    public bool SecondaryOptionChecked => _chkSecondary?.IsChecked == true;

    public ExportExtendedDialog(string fileName, int totalPages, ExtendedExportKind kind)
    {
        _totalPages = totalPages;
        string fmtLabel = kind switch
        {
            ExtendedExportKind.PowerPoint => "PowerPoint (.pptx)",
            ExtendedExportKind.Html => "HTML (.html)",
            _ => "Markdown (.md)"
        };

        Grid body = DialogChrome.CreateShell(this, $"Export PDF to {fmtLabel}", 540);
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"{fileName} — {totalPages} page(s)",
            Opacity = 0.78,
            Margin = new Thickness(0, 0, 0, 12),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        stack.Children.Add(DialogChrome.SectionLabel("Pages to export (All or e.g. 1-5, 8):"));
        _rangeBox = new TextBox { Text = "All", Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(_rangeBox);

        if (kind == ExtendedExportKind.Html)
        {
            _chkSecondary = new CheckBox
            {
                Content = "Embed images directly inside HTML (single self-contained .html file)",
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 10)
            };
            stack.Children.Add(_chkSecondary);
        }
        else if (kind == ExtendedExportKind.Markdown)
        {
            _chkSecondary = new CheckBox
            {
                Content = "Extract embedded figures as PNG files beside the .md file",
                IsChecked = false,
                Margin = new Thickness(0, 0, 0, 10)
            };
            stack.Children.Add(_chkSecondary);
        }

        _chkOcrScanned = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Auto-run offline bilingual OCR on scanned (image-only) pages",
                TextWrapping = TextWrapping.Wrap
            },
            IsChecked = true,
            Margin = new Thickness(0, 0, 0, 16)
        };
        stack.Children.Add(_chkOcrScanned);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        var exportBtn = new Button { Content = $"Export to {fmtLabel}...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        exportBtn.Click += (_, _) =>
        {
            try
            {
                SelectedPages = PdfOperations.ParsePageRanges(_rangeBox.Text, _totalPages);
                DialogResult = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, $"Export to {fmtLabel}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(exportBtn);
        stack.Children.Add(footer);
        body.Children.Add(stack);
    }
}

/// <summary>ISO 19005 PDF/A Archival Conversion &amp; Compliance Inspection Dialog.</summary>
public sealed class ConvertToPdfADialog : FluentWindow
{
    private readonly RadioButton _rb2b;
    private readonly RadioButton _rb1b;
    private readonly CheckBox _chkFlatten;

    public PdfAConformance SelectedConformance => _rb1b.IsChecked == true ? PdfAConformance.PdfA1b : PdfAConformance.PdfA2b;
    public bool FlattenAnnotations => _chkFlatten.IsChecked == true;

    public ConvertToPdfADialog(string fileName, PdfAValidationReport currentStatus)
    {
        Grid body = DialogChrome.CreateShell(this, "Convert to PDF/A (Archival Standard)", 580);
        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = $"{fileName} — ISO 19005 Long-Term Archival Compliance",
            Opacity = 0.80,
            Margin = new Thickness(0, 0, 0, 10),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var statusCard = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12),
            BorderBrush = new SolidColorBrush(currentStatus.IsCompliant ? Color.FromRgb(22, 163, 74) : Color.FromRgb(217, 119, 6))
        };
        statusCard.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorSecondaryBrush");
        statusCard.Child = new TextBlock
        {
            Text = $"Current Status: {currentStatus.Summary}",
            FontSize = 11.8,
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(statusCard);

        stack.Children.Add(DialogChrome.SectionLabel("Archival Conformance Level:"));
        _rb2b = new RadioButton { Content = "PDF/A-2b (ISO 19005-2 — Recommended; supports transparency & JPEG2000)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
        _rb1b = new RadioButton { Content = "PDF/A-1b (ISO 19005-1 — Strict legacy court & statutory archive)", Margin = new Thickness(0, 0, 0, 12) };
        stack.Children.Add(_rb2b);
        stack.Children.Add(_rb1b);

        _chkFlatten = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Flatten interactive annotations & form fields into permanent vector appearances",
                TextWrapping = TextWrapping.Wrap
            },
            IsChecked = true,
            Margin = new Thickness(0, 0, 0, 8)
        };
        stack.Children.Add(_chkFlatten);

        stack.Children.Add(new TextBlock
        {
            Text = "Embeds an sRGB v2.1 ICC OutputIntent, writes ISO 19005 XMP metadata (pdfaid), removes encryption, and strips prohibited JavaScript/multimedia actions.",
            FontSize = 11.2,
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        var convertBtn = new Button { Content = "Convert & Save PDF/A...", IsDefault = true, Padding = new Thickness(16, 6, 16, 6), FontWeight = FontWeights.SemiBold };
        convertBtn.Click += (_, _) => DialogResult = true;
        footer.Children.Add(cancelBtn);
        footer.Children.Add(convertBtn);
        stack.Children.Add(footer);
        body.Children.Add(stack);
    }
}
