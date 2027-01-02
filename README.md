<div align="center">

<img src="KoraKagaz_Logo.png" alt="KoraKagaz logo" width="104" height="104" />

# KoraKagaz

### The PDF app that blacks out what is private, for people and for AI

It finds names, tax numbers and bank accounts on its own, takes them out of the file, and masks them before any AI reads the text.<br />
Free and open source, for Windows. 38 tools, works offline, no account.

[![Latest release](https://img.shields.io/github/v/release/SmartestYeoman/KoraKagaz?color=C62233&label=release)](https://github.com/SmartestYeoman/KoraKagaz/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/SmartestYeoman/KoraKagaz/total?color=C62233)](https://github.com/SmartestYeoman/KoraKagaz/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-2563EB)](LICENSE)
[![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011%20(64--bit)-0078D6)](#install)

**[Download for Windows](https://github.com/SmartestYeoman/KoraKagaz/releases/latest)** · [See it in 3D on the website](https://smartestyeoman.github.io/KoraKagaz/) · [Redaction](#automatic-redaction) · [AI tunnel](#the-ai-tunnel) · [Tools](#38-tools-in-one-app) · [Install](#install) · [Privacy](#privacy)

<a href="https://smartestyeoman.github.io/KoraKagaz/"><img src="docs/screenshots/web/gate.webp" alt="A sheet of paper goes through a red frame: private words are found, lifted off and left on your PC, the page goes on to the AI with placeholders, and the answer comes back with the real names" width="100%" /></a>

</div>

## Automatic redaction

- **It finds private details on its own.** Names, addresses, e-mail, phone numbers, bank accounts, PAN, Aadhaar, GSTIN and more, plus any words you add.
- **It takes them out.** A black box drawn over text often leaves the text underneath. KoraKagaz removes the text and the picture parts under the box from the file.
- **It works on more than PDFs.** Scans, Word, Excel and ZIP files too, and many files in one go.
- **You decide.** Every place is listed and marked on the page before anything is saved.
- **Black bars or placeholders.** Bars are final. Placeholders such as `[PAN_1]` come with a key file that brings the real values back later.

<img src="docs/screenshots/redact.png" alt="Redact window listing tax numbers, e-mail addresses, phone numbers and a bank account found in an invoice" width="100%" />

The search can miss something, so look through the pages before you send them.

## The AI tunnel

Ask a question about a PDF, and its text goes through a tunnel on your own PC first:

```mermaid
flowchart LR
    A["Your PDF<br/>Asha Verma owes 36,120.00"] --> B["KoraKagaz on your PC<br/>masks private details"]
    B -- "[NAME_1] owes 36,120.00" --> C["The AI you chose"]
    C -- "answer about [NAME_1]" --> D["KoraKagaz on your PC<br/>puts the names back"]
    D --> E["You read<br/>Asha Verma"]
```

- **Only placeholders go out.** The list that says who `[NAME_1]` is stays on your PC.
- **You can read what will be sent** before you send it, choose the pages, and add words that must always be masked.
- **Use the AI you like.** An online service with your own key, or a model on your own PC with Ollama, which sends nothing to the internet.
- **It works inside other programs.** Claude Desktop, Cursor and VS Code can read, search and compare PDFs through the same masking, over a local [MCP](https://modelcontextprotocol.io) connection. They can never save or change your PDF.
- **Pictures stay off** until you allow them, because a picture cannot be masked reliably.

The AI part is off until you set it up, and every tool works without it. Masking can miss something, so choose the pages with care.

<img src="docs/screenshots/ai-privacy.png" alt="Settings for what the AI may see, with an example of masked private data" width="70%" />

## Also not in every PDF program

- **Two statements in, the missing entry out.** Match a bank statement with a ledger entry by entry, from PDF, Excel or CSV.
- **Hindi and English scans, offline.** Scanned pages become searchable, and numbers that look doubtful are listed for you to check.
- **Signatures checked properly.** See who signed a PDF and whether it was changed afterwards.
- **See the result first.** Compress shows before and after, redaction shows every mark, and long jobs run in the background.

## How it differs

| | KoraKagaz | Most PDF websites | Most paid PDF programs |
| :-- | :-- | :-- | :-- |
| Where the work is done | **On your PC** | On their server | Mostly on your PC |
| Without internet | **Every tool** | No | Most tools |
| Private details before AI | **Replaced on your PC** | Ask the service | Ask the maker |
| Price | **Free, also for work** | Free with limits, or monthly | Monthly or a licence |
| Account | **None** | Often | Usually |
| Source code | **Open** | Usually closed | Usually closed |
| Mac, phone, browser | No, Windows only | Yes | Often |
| Paid support | No | Often | Yes |

A general picture, not a statement about one product.

## 38 tools in one app

| | |
| :-- | :-- |
| **Pages** | Organize, merge, split and compress. Build one pack from many files with an index and a size limit. Do the same step for a whole folder. Repair damaged files. |
| **Edit** | Change text on the page, erase an area, delete table rows or columns, add pictures, stamps, form fields, bookmarks and links. Highlight, draw and comment. |
| **Convert** | PDF to Word, Excel, PowerPoint, HTML, Markdown, pictures and PDF/A. Word, Excel, PowerPoint, HTML, text and pictures to PDF. Copy a table straight into Excel. Add up a column by drawing a frame around it. Scan from paper. |
| **Read scans (OCR)** | Makes scanned pages searchable in English and Hindi, offline, and lists numbers that look doubtful so you can check them. |
| **Protect** | Find and black out private data for good, also in many files, ZIP, Word and Excel. Set or remove a password. Remove hidden data. |
| **Sign** | Sign with a USB token, a Windows certificate or a certificate file. See who signed a PDF and whether it was changed afterwards. |
| **Finish** | Page numbers, headers, watermark, crop, straighten scans. |
| **Compare** | Show what differs between two PDFs. Match two statements or ledgers entry by entry (PDF, Excel, CSV) and list what is missing. |
| **Read and print** | Tabs, split view, two pages, full screen, dark pages, search across all open files. Print booklets, both sides and several pages per sheet, with progress and Cancel. |

Press <kbd>Ctrl</kbd>+<kbd>K</kbd> and type what you want to do. <kbd>F1</kbd> shows all keyboard shortcuts.

## Pictures

*All documents and names in these pictures are made up.*

| Start screen | All tools in one list |
| :-: | :-: |
| <img src="docs/screenshots/home-light.png" alt="Start screen with file drop area, PDF tools and recent files" /> | <img src="docs/screenshots/all-tools.png" alt="List of all PDF tools beside the open document" /> |
| **Compress, with before and after** | **Reading** |
| <img src="docs/screenshots/compress.png" alt="Compress PDF window comparing the original with the smaller file" /> | <img src="docs/screenshots/viewer-light.png" alt="KoraKagaz showing a report with page previews at the side" /> |
| **Organize pages** | **Place your signature** |
| <img src="docs/screenshots/organize-pages.png" alt="Reorder, rotate and delete PDF pages in a grid" /> | <img src="docs/screenshots/sign.png" alt="Digital signature being placed on a PDF contract" /> |
| **Compare two PDFs** | **Reconcile two statements** |
| <img src="docs/screenshots/compare.png" alt="Two versions of a PDF contract with the differences marked" /> | <img src="docs/screenshots/reconcile.png" alt="Bank statement matched with a ledger, differences listed" /> |
| **Copy a table to Excel or Word** | **Dark look** |
| <img src="docs/screenshots/copy-table.png" alt="Table taken from a PDF, ready to copy to Excel or Word" /> | <img src="docs/screenshots/home-dark.png" alt="Start screen in the dark theme" /> |

## Install

You need 64-bit Windows 10 (version 2004 or newer) or Windows 11. Nothing else has to be installed first.

1. Open the [latest release](https://github.com/SmartestYeoman/KoraKagaz/releases/latest).
2. Take one of the two files:
   - **`KoraKagaz_Setup_…_x64.exe`** installs the app for your Windows account. It needs no administrator rights.
   - **`KoraKagaz_…_Portable_win-x64.zip`** needs no installation. Unpack it and start `KoraKagaz.exe`. Settings stay in its own `Data` folder, so it also runs from a USB stick.

### Why Windows shows a warning

On the first start Windows may say **"Windows protected your PC"** and name an unknown publisher. That happens because the app is not signed with a certificate Windows knows. It does not mean that a virus was found, and it does not prove that a file is safe either. So check that you have the real file:

1. Download only from [this project's releases](https://github.com/SmartestYeoman/KoraKagaz/releases).
2. Compare the file's fingerprint with the one in `SHA256SUMS.txt` of the same release. In PowerShell:

   ```powershell
   Get-FileHash .\KoraKagaz_Setup_2.3.2_x64.exe
   ```

3. If both are the same and you trust the project, choose **More info**, then **Run anyway**. If they differ, delete the file and [tell us](https://github.com/SmartestYeoman/KoraKagaz/issues).

Please leave SmartScreen and Smart App Control switched on. If Smart App Control blocks the app, it cannot be started on that PC for now. [How we want to get rid of the warning](docs/CODE_SIGNING.md).

## Privacy

There is no account and no usage data is collected. Your documents are not sent anywhere unless you set up an online AI service yourself.

| What can go online | When | What is sent |
| :-- | :-- | :-- |
| Check for a new version | On, until you switch it off on the first start or in Settings | Nothing about you or your documents |
| Certificate check of a signed PDF | When you press Check now, or chose Always check | The certificate's serial number |
| Time stamp for a signature | When you sign with a time stamp | A fingerprint (hash) of the signature |
| AI assistant | Off until you set it up | Your question and text from the PDF, with private details masked |

**Settings → Strict offline mode** blocks all four; only an AI on your own computer still works. More in [PRIVACY.md](PRIVACY.md).

## How it is tested

Version 2.3.2 passed these checks before its release:

- An automatic test with 170 sections that also presses the buttons and shortcuts.
- Every tool at every setting on 38 difficult files: 5,206 results. 63 known gaps are left.
- Redaction on 41 files: no letter was left under the boxes, read back with a different program.
- Signatures on 55 files, all accepted by OpenSSL.
- OCR on 40 pages it had never seen: 99.2% of the amounts were right. So **always check numbers that come from a scan**.

### What it cannot do well yet

- Handwriting and very poor scans are often read wrongly.
- Some PDFs hold incomplete Hindi text. An export can only be as good as that text; recognising the page again (OCR) often helps.
- There is no version for Mac, Linux or phones.

## Questions

**Is it really free?** Yes, also for work. The [MIT licence](LICENSE) lets you use, copy and change it.

**Can it replace a paid PDF program or a PDF website?** For the tools listed above, yes. Try it on a copy of your own files and see whether the result suits you.

**Do I need Word or Excel for converting?** No.

**Is redacted text really gone?** Yes. The text and picture parts under the boxes are taken out of the file, not just covered. Automatic search can miss something, so look through the pages before you send them.

**What does the name mean?** *Kora kagaz* (कोरा काग़ज़) is Hindi for "blank paper".

## Build it yourself

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/SmartestYeoman/KoraKagaz.git
cd KoraKagaz
dotnet run -c Release
```

`publish_portable.bat` makes the portable ZIP. `build_installer.bat` makes the installer and needs [Inno Setup 6](https://jrsoftware.org/isinfo.php).

| Folder | What is in it |
| :-- | :-- |
| `Core` | Opening, drawing and saving PDFs |
| `Operations` | What changes a PDF: pages, text, redaction, signatures, compression |
| `Services` | OCR, conversion, reconciliation, printing, updates, AI |
| `Views`, `Dialogs` | Windows and controls (WPF) |

Built on [PDFium](https://pdfium.googlesource.com/pdfium/), [QPDF](https://github.com/qpdf/qpdf), [PDFsharp](https://github.com/empira/PDFsharp), [Open XML SDK](https://github.com/dotnet/Open-XML-SDK), [ONNX Runtime](https://github.com/microsoft/onnxruntime) with PP-OCR models, [Tesseract](https://github.com/tesseract-ocr/tesseract) and [WPF UI](https://github.com/lepoco/wpfui). Licences are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Help the project

Found a mistake or missing something? [Open an issue](https://github.com/SmartestYeoman/KoraKagaz/issues/new/choose), but **never attach a private document**. [CONTRIBUTING.md](CONTRIBUTING.md) explains how to change the code. If the app is useful to you, a star helps others find it.

[What changed](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Security](SECURITY.md) · [MIT licence](LICENSE)
