using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;

namespace KoraKagaz;

public partial class PdfViewControl
{
    /// <summary>The print window, then the job in the bar at the bottom: pages sent, pages printed, Cancel. The document stays free meanwhile.</summary>
    public async void PrintDocument()
    {
        if (_engine is not { PageCount: > 0 }) return;
        CloseActiveFormEditor(commit: true);
        PdfEngine engine = _engine;
        var owner = Window.GetWindow(this);
        var ask = new PrintPreviewDialog(engine, _currentPage, _rotationSteps) { Owner = owner };
        try
        {
            if (ask.ShowDialog() != true || ask.ResultOptions is not { } opts)
            {
                if (DialogChrome.ShellOf(ask)?.Background is { } saving && await saving.Taken.Task && ask.SavedPdf is { } saved && File.Exists(saved)) (owner as MainWindow)?.OpenPdfFile(saved);
                return;
            }
            if (Outside.Instead is { } note && PrintService.Instead is null) { note("print"); return; }

            string? printer = ask.SelectedPrinterName, ticket = null;
            if (ask.UseSystemPrintDialog)
            {
                var windows = new PrintDialog();
                if (!string.IsNullOrWhiteSpace(printer))
                    try { using var server = new LocalPrintServer(); windows.PrintQueue = server.GetPrintQueue(printer); }
                    catch (Exception ex) { AppLogger.Warn("Print", "The chosen printer is not there", ex.Message); }
                PrintTicket job = PrintService.TicketFor(windows.PrintTicket ?? new PrintTicket(), engine, opts, _rotationSteps);
                PageOrientation? offered = job.PageOrientation;
                windows.PrintTicket = job;
                if (windows.ShowDialog() != true) return;
                job = windows.PrintTicket ?? job;
                if (job.PageOrientation != offered && opts.LayoutMode != PrintLayoutMode.Booklet)
                    opts = opts with { Orientation = job.PageOrientation == PageOrientation.Landscape ? PrintOrientationMode.Landscape : PrintOrientationMode.Portrait };
                printer = windows.PrintQueue?.FullName;
                using MemoryStream xml = job.GetXmlStream();
                ticket = System.Text.Encoding.UTF8.GetString(xml.ToArray());
            }

            var order = new PrintOrder(PrintService.CopyOf(engine), opts, _rotationSteps, printer, ticket, null, engine.FileName);
            int sides = PdfEngine.ComputeTotalPrintSides(opts);
            if (!opts.ManualDuplex || opts.DuplexMode == 0 || sides < 2)
            {
                if (await PrintInBackgroundAsync(order))
                    AppLogger.Action("Print", $"Printed {opts.PageIndices.Count} page(s) ({opts.LayoutMode}, {opts.PagesPerSheet}-up, {opts.PaperSize}, {opts.ColorMode}) of '{engine.FileName}'");
                return;
            }

            List<int> front = [.. Enumerable.Range(0, sides).Where(s => s % 2 == 0)];
            if (!await PrintInBackgroundAsync(order with { Sides = front, Title = $"{order.Title} (Front Sides)" })) return;
            // Whether the stack has to be turned over differs from printer to printer, and with it the order of the sheets. The sheet on top tells it.
            var turn = new ToolHubDialog("Print the Back Sides",
                $"Wait until {(front.Count == 1 ? "the sheet is" : $"all {front.Count} sheets are")} out. Then put the stack back into the paper tray so that the empty sides get printed. "
                + (opts.DuplexMode == 2 ? "The top of the pages goes to the other end of the tray." : "The top of the pages stays at the same end of the tray.")
                + " Which sheet now lies on top? If you are not sure how your printer takes the paper, try it with two sheets first.",
                [
                    new("first", "The first sheet", "Usual when the stack was turned over", "spread"),
                    new("last", "The last sheet", "Usual when the stack went back as it came out", "spread")
                ]) { Owner = owner };
            if (turn.ShowDialog() == true)
                await PrintInBackgroundAsync(order with { Sides = PrintService.BackSides(sides, lastOnTop: turn.SelectedKey == "last"), Title = $"{order.Title} (Back Sides)" });
            else ShowToast("Only the front sides were printed");
        }
        catch (Exception ex)
        {
            AppLogger.Error("Print", "Printing failed", ex);
            MessageBox.Show($"Printing failed: {ex.Plain()}", "Print", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>True when all pages went out.</summary>
    private async Task<bool> PrintInBackgroundAsync(PrintOrder order)
    {
        var main = Window.GetWindow(this) as MainWindow;
        using var cancel = new CancellationTokenSource();
        MainWindow.BackgroundJob? job = null;
        bool counted = main is not null; // while pages are still being sent, closing the app asks first
        void NoLongerNeeded() { if (counted) { counted = false; main!.EndTaskProgress(cancel, inDialog: true); } }
        void Report(string text, double? percent) => Dispatcher.BeginInvoke(() => job?.Report(text, percent));
        main?.BeginTaskProgress($"Printing {order.Title}", cts: cancel, inDialog: true);
        Task<PrintOutcome> work = PrintService.RunAsync(order, Report, () => Dispatcher.BeginInvoke(NoLongerNeeded), cancel.Token);
        async Task<bool> Done() => !(await work).Cancelled;
        Task<bool> done = Done();
        job = main?.MoveToBackground($"Printing {order.Title}", cancel, done, stopLabel: "Cancel");
        if (job is not null) (job.NothingToShow, job.Outcome) = (true, order.Printer?.Contains("PDF", StringComparison.OrdinalIgnoreCase) == true ? "The file is saved" : "All pages went to the printer");
        try
        {
            if (await done) { if (main is null) ShowToast($"Sent {order.Title} to the printer"); return true; }
            PrintOutcome o = await work;
            AppLogger.Info("Print", $"Printing cancelled after {o.Sent} of {o.Total} pages");
            ShowToast(o.Sent == 0 ? "Printing cancelled, nothing was sent"
                : $"Printing cancelled after page {o.Sent} of {o.Total}. " + (order.Printer?.Contains("PDF", StringComparison.OrdinalIgnoreCase) == true ? "Windows may leave an empty file behind" : "What the printer already holds may still come out"));
            return false;
        }
        catch (Exception ex) when (IsUserCanceledPrint(ex)) { ShowToast("Printing cancelled"); return false; }
        finally { NoLongerNeeded(); }
    }

    private static bool IsUserCanceledPrint(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is OperationCanceledException) return true;
            if (cur is System.ComponentModel.Win32Exception w32 && w32.NativeErrorCode == 1223) return true;
            string msg = cur.Message ?? string.Empty;
            if (msg.Contains("canceled by the user", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("cancelled by the user", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
