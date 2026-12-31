using System.Printing;
using System.Windows;
using System.Windows.Xps;

namespace KoraKagaz;

/// <summary>Sends pages to a printer. Every sheet carries its own direction, so a wide page is printed wide even between tall ones.</summary>
public static partial class PrintService
{
    /// <summary>Writes the pages. <paramref name="job"/> holds copies, paper, colour and two sides; the direction comes from the pages.</summary>
    internal static void Write(XpsDocumentWriter writer, PdfEngine.PdfPrintPaginator pages, PrintTicket job)
    {
        if (pages.PageCount == 0) return;
        Prepare(writer, pages, job);
        writer.Write(pages);
    }

    private static void Prepare(XpsDocumentWriter writer, PdfEngine.PdfPrintPaginator pages, PrintTicket job) =>
        writer.WritingPrintTicketRequired += (_, e) =>
        {
            if (e.CurrentPrintTicketLevel == System.Windows.Xps.Serialization.PrintTicketLevel.FixedDocumentSequencePrintTicket)
            {
                PrintTicket first = job.Clone();
                first.PageOrientation = Direction(pages.IsPaperLandscape(0));
                e.CurrentPrintTicket = first;
            }
            else if (e.CurrentPrintTicketLevel == System.Windows.Xps.Serialization.PrintTicketLevel.FixedPagePrintTicket)
            {
                int page = Math.Clamp(e.Sequence - 1, 0, pages.PageCount - 1);
                e.CurrentPrintTicket = new PrintTicket { PageOrientation = Direction(pages.IsPaperLandscape(page)), PageMediaSize = job.PageMediaSize };
            }
        };

    private static PageOrientation Direction(bool wide) => wide ? PageOrientation.Landscape : PageOrientation.Portrait;

    /// <summary>The paper the job really uses, in 1/96 inch.</summary>
    internal static Size PaperOf(PrintTicket job, PrintPaperSize asked)
    {
        if (job.PageMediaSize is { Width: double w, Height: double h } && w > 100 && h > 100) return new Size(w, h);
        Size pt = PdfEngine.GetPaperSizePt(asked);
        return new Size(pt.Width / 72 * 96, pt.Height / 72 * 96);
    }

    /// <summary>How far from the edge the printer starts to print, in 1/96 inch. 0 when the printer does not say.</summary>
    internal static double MarginOf(PrintQueue queue, PrintTicket job)
    {
        try
        {
            PrintCapabilities c = queue.GetPrintCapabilities(job);
            if (c.PageImageableArea is not { } a || c.OrientedPageMediaWidth is not double w || c.OrientedPageMediaHeight is not double h) return 0;
            return Math.Max(0, new[] { a.OriginWidth, a.OriginHeight, w - a.OriginWidth - a.ExtentWidth, h - a.OriginHeight - a.ExtentHeight }.Max());
        }
        catch (Exception ex) { AppLogger.Warn("Print", "The printer does not tell its margins", ex.Message); return 0; }
    }
}
