# Changes

## 2.3.2

About 60 mistakes fixed. Errors were set off on purpose in 422 places of the program, to see that nothing crashes and that you are told.

**Better**

- Word, Excel and PowerPoint to PDF also draw charts, diagrams, text boxes, shapes, bullets and the design of slides.
- Exports keep pale watermarks pale, hyphens at the end of a line, typewriter fonts and medium headings.
- Edit Text works on text chosen over several pages, and on a scan the old words leave the picture too.
- Edit Bookmarks keeps levels and exact places, and can move bookmarks in and out.
- Tables in PowerPoint and PDF to PowerPoint keep their size, and fonts that the PDF carries inside keep their real name and weight.
- Redact Many Files: a scan with several pages is checked page by page.
- When a PDF names its letters wrongly, the page is read as it looks, so that redaction finds what you can see.

**Fixed**

- Redact Many Files: a box drawn by hand on a scanned picture could cover the wrong place.
- Redact Many Files: old signatures, pivot tables and damaged parts of Office files could keep private details. Files left out are all named now.
- Forms: a value typed quickly could land in another field, and in many government forms it did not reach what Adobe Reader shows.
- Tick boxes and lists of government forms get the values the form itself expects.
- Reconcile read amounts of some Excel files, such as those from Tally with Dr and Cr, as dates, and lost the Cr.
- Markdown and the text for the AI lost the minus of an amount at the start of a line.
- Closing Change settings without doing anything keeps the result, and its bar with Undo comes back.
- Working on several protected files at the same time could fail.
- The Updates window said that the app was up to date when it could not look, and Cancel Download closed the window.
- Empty signature boxes were shown as invalid signatures.
- Notes and stamps made by other programs stay as they are when moved.
- Printing both sides by hand with an odd number of pages put the wrong pages together.
- Combine Annexures left out Word and Excel files without a word, and sorted 10 before 2.
- Times over 24 hours in Excel sheets were shown as plain numbers.
- Opening many files at once on a busy computer could lose them.

## 2.3.1

About 80 mistakes fixed, found by going through the program line by line.

**Better**

- Word, Excel, PowerPoint and web pages look like the PDF: fonts, colours, lines, pictures, links and places, also from scans.
- Redaction also searches and cleans form fields, comments, attachments and the hidden parts of Word and Excel files, and pages with fields or stamps stay searchable.
- Ctrl+K finds every tool and every command.
- Tools that only make a small change no longer wait for an "Accept". Run Again is beside the result.
- When something has to be left out of a result, the program says what.

**Fixed**

- Edit Text, Delete and Smart Erase made other parts of the page disappear on some PDFs.
- A result saved over a file that is open could be lost with the next Ctrl+S.
- Convert to PDF/A failed from its window.
- Pack Many Files left out pages that only looked alike.
- Erasing on a scan only covered the place; now it is removed.
- Changes made to a signed PDF after signing are recognised more reliably.
- Government forms (XFA) showed values in parts of the form that were empty.
- After No to an installation the program said that everything was installed.
- Double-clicking a PDF opens it at once, also at the very first start.

## 2.3.0

The largest update so far: a new look, better results from almost every tool, and far more testing.

**New**

- New start screen: drop a file and see at once what can be done with it.
- All 38 tools in one list with plain names. Ctrl+K finds each of them.
- Tools run in the background, with progress and Cancel at the bottom, while you keep reading and working.
- Printing shows how many pages were sent and can be cancelled.
- Scan from paper to PDF, repair damaged PDFs, delete table rows and columns, redact many files with a check before saving.
- A signed PDF shows at the top who signed it and whether it was changed.
- After reading a scan, numbers that look doubtful are listed for checking.

**Better**

- Compress makes scans and photos much smaller while text stays sharp, and never hands back a larger file.
- New offline engine for scans in English and Hindi, much better with numbers and amounts.
- Word, Excel and PowerPoint files come out closer to the PDF.
- Redaction takes the text out and keeps the page searchable where that is safe.
- Reconcile handles large statements in seconds and explains why entries differ.
- Private details are masked more thoroughly before anything goes to an AI.
- "Auto" in the print window prints wide pages wide.

**Fixed**

- About 170 mistakes, among them lost words in form fields, results written over files of the same name, a crash on closing, and signature details that were not shown correctly.

## 2.2.0 (24 December 2026)

- Compression with QPDF, search across all open tabs, adding up numbers in a frame, tables to Word and Excel, portable version.

## 2.1.0

- Reading scans in Hindi and English, conversion from and to Office files, PDF/A, reconciliation, optional AI with masking.

## 2.0.5

- First public release.
