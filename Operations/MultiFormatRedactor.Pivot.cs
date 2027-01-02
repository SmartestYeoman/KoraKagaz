using System.IO;
using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace KoraKagaz;

public static partial class MultiFormatRedactor
{
    /// <summary>A pivot table keeps a copy of all its rows out of sight, also of rows deleted from the sheet long ago, and the name of who refreshed it last. Its cells stay as plain cells.</summary>
    private static void WithoutPivots(WorkbookPart wb)
    {
        S.Workbook book = wb.Workbook!;
        // The folder the file was saved in names the user, and so does "locked by"
        foreach (OpenXmlElement folder in book.ChildElements.Where(e => e.LocalName == "AlternateContent" && e.Descendants().Any(d => d.LocalName == "absPath")).ToList()) folder.Remove();
        if (book.FileSharing is { } sharing) sharing.UserName = null;

        bool any = wb.PivotTableCacheDefinitionParts.Any() || wb.WorksheetParts.Any(w => w.PivotTableParts.Any());
        if (any)
        {
            static bool Holds(OpenXmlElement e, params string[] names) => e.Descendants().Any(d => names.Contains(d.LocalName));
            List<string> buttons = [.. wb.SlicerCacheParts.Select(p => p.SlicerCacheDefinition?.Name?.Value).OfType<string>(), .. wb.TimeLineCacheParts.Select(p => p.TimelineCacheDefinition?.Name?.Value).OfType<string>()];
            foreach (WorksheetPart sheet in wb.WorksheetParts)
            {
                sheet.DeleteParts(sheet.PivotTableParts.ToList());
                sheet.DeleteParts(sheet.SlicersParts.ToList());
                sheet.DeleteParts(sheet.TimeLineParts.ToList());
                if (sheet.Worksheet is { } page)
                {
                    foreach (S.WorksheetExtension x in page.Descendants<S.WorksheetExtension>().Where(x => Holds(x, "slicerList", "timelineRefs")).ToList()) x.Remove();
                    if (page.GetFirstChild<S.WorksheetExtensionList>() is { HasChildren: false } none) none.Remove();
                    // Asks the pivot table for a number: the number stays
                    foreach (S.CellFormula f in page.Descendants<S.CellFormula>().Where(f => f.Text.Contains("GETPIVOTDATA", StringComparison.OrdinalIgnoreCase)).ToList()) f.Remove();
                    page.Save();
                }
                if (sheet.DrawingsPart?.WorksheetDrawing is not { } drawing) continue;
                foreach (OpenXmlElement button in drawing.ChildElements.Where(e => Holds(e, "slicer", "timeslicer")).ToList()) button.Remove();
                drawing.Save();
                Unbound(sheet.DrawingsPart.ChartParts);
            }
            foreach (ChartsheetPart sheet in wb.ChartsheetParts) Unbound(sheet.DrawingsPart?.ChartParts ?? []);
            wb.DeleteParts(wb.PivotTableCacheDefinitionParts.ToList());
            wb.DeleteParts(wb.SlicerCacheParts.ToList());
            wb.DeleteParts(wb.TimeLineCacheParts.ToList());
            book.PivotCaches?.Remove();
            foreach (S.WorkbookExtension x in book.Descendants<S.WorkbookExtension>().Where(x => Holds(x, "pivotCaches", "slicerCaches", "timelineCacheRefs", "timelineCachePivotCaches", "pivotTableReferences")).ToList()) x.Remove();
            foreach (S.DefinedName n in book.Descendants<S.DefinedName>().Where(n => buttons.Contains(n.Name?.Value ?? "")).ToList()) n.Remove();
            if (book.DefinedNames is { HasChildren: false } empty) empty.Remove();
        }
        book.Save();

        // A chart of a pivot table shows the cells it stands on from now on
        static void Unbound(IEnumerable<ChartPart> charts)
        {
            foreach (ChartPart c in charts)
            {
                if (c.ChartSpace is not { } space) continue;
                foreach (OpenXmlElement tie in space.Descendants().Where(e => e.LocalName is "pivotSource" or "pivotFmts" || e.LocalName == "ext" && e.Descendants().Any(d => d.LocalName.StartsWith("pivotOptions", StringComparison.Ordinal))).ToList()) tie.Remove();
                space.Save();
            }
        }
    }

    private static bool HasPivots(byte[] xlsx)
    {
        using var za = new ZipArchive(new MemoryStream(xlsx, writable: false), ZipArchiveMode.Read);
        return za.Entries.Any(e => e.FullName.Replace('\\', '/').StartsWith("xl/pivotTables/", StringComparison.OrdinalIgnoreCase));
    }
}
