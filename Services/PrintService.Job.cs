using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Xps;

namespace KoraKagaz;

/// <summary>What is to be printed. The document is opened a second time for it, so that it can be changed or closed meanwhile.</summary>
/// <param name="Ticket">The settings from the window of Windows, as XML. Without them they are made from the options.</param>
internal sealed record PrintOrder(Func<PdfEngine> Open, PrintJobOptions Options, int Rotation, string? Printer, string? Ticket, List<int>? Sides, string Title);

/// <param name="Sent">Pages given to Windows.</param>
internal sealed record PrintOutcome(int Sent, int Total, bool Cancelled);

public static partial class PrintService
{
    /// <summary>Tests write into a file instead of printing.</summary>
    internal static Func<XpsDocumentWriter>? Instead { get; set; }

    /// <summary>The back sides for a stack that lies in the tray with its first or its last sheet on top. An odd number of sides leaves one back empty:
    /// it is sent too, otherwise every sheet after it gets the back of its neighbour.</summary>
    internal static List<int> BackSides(int sides, bool lastOnTop)
    {
        List<int> back = [.. Enumerable.Range(0, (sides + 1) / 2).Select(sheet => 2 * sheet + 1)];
        if (lastOnTop) back.Reverse();
        return back;
    }

    /// <summary>Keeps the bytes of a document as it is now. A large file that is read from the disk page by page is read when the printing begins.</summary>
    internal static Func<PdfEngine> CopyOf(PdfEngine e)
    {
        (string path, string name, string? password) = (e.FilePath, e.FileName, e.OpenedPassword);
        byte[]? bytes = e.IsFileBackedStreaming && !e.HasMaterializedRawBytes ? null : e.RawBytes;
        return () => PdfEngine.OpenBytes(bytes ?? File.ReadAllBytes(path), path, name, password);
    }

    /// <summary>Prints on a thread of its own, so that the app stays usable, and follows the job in the queue of Windows until it is out. Cancelling takes it out of the queue.</summary>
    /// <param name="handedOver">Called when Windows has all pages: from then on the app may be closed.</param>
    internal static Task<PrintOutcome> RunAsync(PrintOrder order, Action<string, double?> report, Action handedOver, CancellationToken ct)
    {
        var end = new TaskCompletionSource<PrintOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher here = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(here));
            async Task Work()
            {
                try { end.TrySetResult(await PrintHereAsync(order, report, handedOver, ct)); }
                catch (Exception ex) { end.TrySetException(ex); }
                finally { here.BeginInvokeShutdown(DispatcherPriority.Background); }
            }
            here.BeginInvoke(() => { _ = Work(); });
            Dispatcher.Run();
        }) { IsBackground = true, Name = "Printing" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return end.Task;
    }

    private static async Task<PrintOutcome> PrintHereAsync(PrintOrder order, Action<string, double?> report, Action handedOver, CancellationToken ct)
    {
        report("Preparing...", null);
        using PdfEngine engine = order.Open();
        PrintQueue? queue = null;
        int total = 0, sent = 0;
        try
        {
            PrintTicket ticket;
            double margin = 0;
            if (Instead is null)
            {
                queue = QueueOf(order.Printer);
                ticket = order.Ticket is { } xml ? new PrintTicket(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml))) : TicketFor(queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? new PrintTicket(), engine, order.Options, order.Rotation);
                margin = MarginOf(queue, ticket);
            }
            else ticket = TicketFor(new PrintTicket(), engine, order.Options, order.Rotation);

            PdfEngine.PdfPrintPaginator pages = engine.CreatePrinterPaginator(order.Options, PaperOf(ticket, order.Options.PaperSize), order.Rotation, order.Sides, margin, side =>
            {
                sent = side;
                report($"Page {side} of {total} sent", 100.0 * side / Math.Max(1, total));
                if (side == total) report("All pages sent, finishing...", null);
            });
            total = pages.PageCount;
            if (ct.IsCancellationRequested) return new PrintOutcome(0, total, true);
            if (total == 0) return new PrintOutcome(0, 0, false);

            HashSet<int> before = queue is null ? [] : JobsIn(queue, order.Title);
            if (queue is not null) queue.CurrentJobSettings.Description = order.Title;
            XpsDocumentWriter writer = Instead?.Invoke() ?? PrintQueue.CreateXpsDocumentWriter(queue!);
            bool cancelled = await WriteAsync(writer, pages, ticket, ct);
            int id = queue is null ? 0 : JobsIn(queue, order.Title).Except(before).DefaultIfEmpty(0).Max();
            if (cancelled)
            {
                if (id != 0) TakeOut(queue!, id);
                return new PrintOutcome(sent, total, true);
            }
            handedOver();
            return new PrintOutcome(total, total, id != 0 && await FollowAsync(queue!, id, total, report, ct));
        }
        finally { queue?.Dispose(); }
    }

    /// <summary>True when it was cancelled.</summary>
    private static async Task<bool> WriteAsync(XpsDocumentWriter writer, PdfEngine.PdfPrintPaginator pages, PrintTicket ticket, CancellationToken ct)
    {
        var end = new TaskCompletionSource<bool>();
        writer.WritingCompleted += (_, e) =>
        {
            if (e.Cancelled || ct.IsCancellationRequested && e.Error is not null) end.TrySetResult(true);
            else if (e.Error is not null) end.TrySetException(e.Error);
            else end.TrySetResult(false);
        };
        writer.WritingCancelled += (_, _) => end.TrySetResult(true); // "Cancel" in the window in which Windows asks for the file name
        Prepare(writer, pages, ticket);
        Dispatcher here = Dispatcher.CurrentDispatcher;
        writer.WriteAsync(pages);
        using CancellationTokenRegistration stop = ct.Register(() => here.BeginInvoke(DispatcherPriority.Send, () =>
        {
            if (end.Task.IsCompleted) return;
            try { writer.CancelAsync(); } catch (Exception ex) { AppLogger.Warn("Print", "The writing could not be stopped at once", ex.Message); }
        }));
        return await end.Task;
    }

    internal static PrintQueue QueueOf(string? name)
    {
        using var server = new LocalPrintServer();
        if (!string.IsNullOrWhiteSpace(name))
            try { return server.GetPrintQueue(name); }
            catch (Exception ex) { throw new InvalidOperationException($"The printer \"{name}\" cannot be reached. Check that it is switched on and connected.", ex); }
        return LocalPrintServer.GetDefaultPrintQueue() ?? throw new InvalidOperationException("Windows has no printer set up.");
    }

    /// <summary>Own jobs of this name that are in the queue.</summary>
    internal static HashSet<int> JobsIn(PrintQueue queue, string title)
    {
        try
        {
            queue.Refresh();
            using PrintJobInfoCollection jobs = queue.GetPrintJobInfoCollection();
            var ids = new HashSet<int>();
            foreach (PrintSystemJobInfo j in jobs)
                using (j)
                    if (j.Name == title && string.Equals(j.Submitter, Environment.UserName, StringComparison.OrdinalIgnoreCase)) ids.Add(j.JobIdentifier);
            return ids;
        }
        catch (Exception ex) { AppLogger.Warn("Print", "The queue of the printer cannot be read", ex.Message); return []; }
    }

    internal static bool TakeOut(PrintQueue queue, int id)
    {
        try { using PrintSystemJobInfo job = queue.GetJob(id); job.Cancel(); return true; }
        catch (Exception ex) { AppLogger.Warn("Print", "The job was not taken out of the queue", ex.Message); return false; }
    }

    /// <summary>Tells how far the printer is until the job has left the queue. True when it was cancelled.</summary>
    private static async Task<bool> FollowAsync(PrintQueue queue, int id, int total, Action<string, double?> report, CancellationToken ct)
    {
        while (true)
        {
            if (ct.IsCancellationRequested) return TakeOut(queue, id);
            try
            {
                using PrintSystemJobInfo job = queue.GetJob(id);
                job.Refresh();
                queue.Refresh();
                if (job.IsPrinted || job.IsCompleted || job.IsDeleted || job.IsRetained) return false;
                int all = Math.Max(total, job.NumberOfPages), out1 = job.NumberOfPagesPrinted;
                string? wait = queue.IsPaperJammed ? "Paper is jammed in the printer"
                    : job.IsPaperOut || queue.IsOutOfPaper ? "The printer has no paper"
                    : queue.IsDoorOpened ? "A door of the printer is open"
                    : job.IsOffline || queue.IsOffline ? "Waiting: printer off or not connected"
                    : job.IsPaused || queue.IsPaused ? "Waiting: the printer is paused"
                    : job.IsInError || queue.IsInError || job.IsUserInterventionRequired ? "The printer needs attention"
                    : null;
                report(wait ?? (out1 > 0 ? $"Page {Math.Min(out1, all)} of {all} printed" : "All pages sent, printing..."), wait is null && out1 > 0 ? 100.0 * Math.Min(out1, all) / all : null);
            }
            catch (Exception ex) when (ex is PrintQueueException or PrintSystemException or PrintJobException or NullReferenceException or ArgumentException)
            {
                AppLogger.Info("Print", $"The job is no longer in the queue, so it is out ({ex.GetType().Name})");
                return false;
            }
            try { await Task.Delay(600, ct); } catch (OperationCanceledException) { /* the loop sees it */ }
        }
    }

    /// <summary>The settings of the printer with the choices of the print window.</summary>
    internal static PrintTicket TicketFor(PrintTicket ticket, PdfEngine engine, PrintJobOptions opts, int rotation)
    {
        try
        {
            ticket.CopyCount = Math.Clamp(opts.Copies, 1, 99);
            ticket.Collation = opts.Collate ? Collation.Collated : Collation.Uncollated;
            Size paperPt = PdfEngine.GetPaperSizePt(opts.PaperSize);
            ticket.PageMediaSize = opts.PaperSize switch
            {
                PrintPaperSize.Letter => new PageMediaSize(PageMediaSizeName.NorthAmericaLetter),
                PrintPaperSize.Legal => new PageMediaSize(PageMediaSizeName.NorthAmericaLegal),
                PrintPaperSize.A3 => new PageMediaSize(PageMediaSizeName.ISOA3),
                PrintPaperSize.A5 => new PageMediaSize(PageMediaSizeName.ISOA5),
                PrintPaperSize.Folio => new PageMediaSize(paperPt.Width / 72.0 * 96.0, paperPt.Height / 72.0 * 96.0),
                _ => new PageMediaSize(PageMediaSizeName.ISOA4)
            };
            // The window of Windows starts with the direction of the first sheet; when printing, each sheet has its own.
            ticket.PageOrientation = Direction(PdfEngine.ResolveSheetLandscape(engine, opts, 0, rotation));
            ticket.OutputColor = opts.ColorMode == PrintColorMode.Color ? OutputColor.Color : OutputColor.Monochrome;
            ticket.Duplexing = opts.ManualDuplex ? Duplexing.OneSided : opts.DuplexMode switch { 1 => Duplexing.TwoSidedLongEdge, 2 => Duplexing.TwoSidedShortEdge, _ => Duplexing.OneSided };
        }
        catch (Exception ex) { AppLogger.Warn("Print", "The driver does not take all print settings", ex.Message); }
        return ticket;
    }
}
