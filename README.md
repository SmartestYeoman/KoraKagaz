<div align="center">

<img src="KoraKagaz_Logo.png" alt="KoraKagaz Logo" width="112" height="112" />

# KoraKagaz

**Open-source, local-first native PDF studio for Windows.**  
Fast, offline-first, and built for the complete PDF workflow — zero cloud uploads, zero subscriptions, zero telemetry.

[![Latest Release](https://img.shields.io/github/v/release/SmartestYeoman/KoraKagaz?include_prereleases&style=for-the-badge&color=DC2638&labelColor=1A181B)](https://github.com/SmartestYeoman/KoraKagaz/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-2563EB?style=for-the-badge&labelColor=1A181B)](LICENSE)
[![Platform](https://img.shields.io/badge/Windows%2010%2F11-x64-0078D6?style=for-the-badge&labelColor=1A181B)](#system-requirements)
[![.NET 10](https://img.shields.io/badge/.NET%2010-WPF%20%2B%20PDFium%20%2B%20QPDF-512BD4?style=for-the-badge&labelColor=1A181B)](#building-from-source)

<br />

**[Download Latest Installer (.exe)](https://github.com/SmartestYeoman/KoraKagaz/releases/latest)** &nbsp;·&nbsp; **[All Releases](https://github.com/SmartestYeoman/KoraKagaz/releases)** &nbsp;·&nbsp; **[What's New in v2.2.0](#whats-new-in-v220)** &nbsp;·&nbsp; **[Screenshots](#screenshots)** &nbsp;·&nbsp; **[Capabilities](#capabilities)** &nbsp;·&nbsp; **[Privacy](#privacy--network-transparency)** &nbsp;·&nbsp; **[Build from Source](#building-from-source)**

<br />

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/hero-light.png" />
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/hero-dark.png" />
  <img src="docs/screenshots/hero-dark.png" alt="KoraKagaz v2.2.0 PDF Studio Workspace" width="100%" />
</picture>

</div>

---

## Why KoraKagaz?

Most desktop PDF suites are locked behind recurring subscriptions, weighed down by mandatory cloud upsells, or force you to upload confidential client files to third-party servers. KoraKagaz is engineered natively for Windows on **.NET 10 (WPF)**, **PDFium**, and **QPDF** so everything runs locally at native speed — from quick reading to heavy audit, tax, legal, and document production workflows.

| | |
| :--- | :--- |
| **Local-First by Design** | Every document stays on your machine. No accounts, no cloud uploads, no bundled AI models, no telemetry. Supports both per-user install and zero-trace Portable Mode (`portable.flag`). |
| **Hardware-Aware Native Performance** | Auto-tunes zero-copy streaming thresholds (`6 MB` / `14 MB` / `32 MB`), page cache budgets, and render caps to your host RAM & CPU cores, paired with precision touchpad scrolling and per-monitor DPI crispness. |
| **One Unified Studio** | 34 consolidated studios (and 50+ direct `Ctrl+K` actions) covering reading, editing, forms, organization, comparison, reconciliation, pro printing, DSC signing, permanent redaction, bilingual OCR, bidirectional conversion, PDF/A archival, and batch automation. |
| **Opt-In Privacy-First AI & MCP** | 100% dormant until configured. Includes a **Dual-View Privacy Firewall**, token-efficient Compact Markdown extraction, and a local loopback JSON-RPC 2.0 MCP server. |
| **Permissively Open Source** | MIT-licensed codebase built strictly on MIT / Apache-2.0 / BSD libraries (`PDFsharp-WPF` pinned to `6.2.4`, the last MIT release). |

---

## What's New in v2.2.0

- **Hybrid QPDF v11.9.1 + PDFium Compression Engine:** Native in-memory **QPDF** lossless structural compaction (Object Streams, XRef Streams, Flate recompression, orphaned-object GC) combined with PDFium placed-DPI in-place image optimization — preserving vector text, bookmarks, forms, links, and encryption intact while guarding digitally signed PDFs against accidental signature invalidation.
- **Hardware-Aware Zero-Copy Streaming & Precision UX:** Automatically scales disk-streaming thresholds (`6 MB` on low-RAM devices, `14 MB` mid-range, `32 MB` high-end), bitmap cache budgets, and multi-open concurrency to your machine, paired with refined high-precision touchpad/wheel scrolling, official Win32 single-instance focus handoff (zero taskbar blinking or focus traps), and global Open/Save folder memory.
- **Power Search (`Ctrl+Shift+F`), Reading Continuity & Quick-Sum Snip (`Ctrl+Alt+S`):** Collapsible search results sidebar with Whole-Word, Regex, context snippets, and **"Search Across All Open Tabs"**; per-document last page/zoom/layout memory on reopen; drag-select **Quick-Sum Instant Tally Snip** (Count, Sum, Average, Min, Max across digital & scanned PDFs with 1-click copy); and descriptive Undo/Redo action labels.
- **Pro Table Snip (Word + Excel), Direct Click-to-Sign DSC & Annexure Compiler v2:** Upgraded `Ctrl+Alt+T` table engine with header-anchored columns, wrapped-cell merging, live preview, and dual `CF_HTML` + TSV clipboard (**Copy Table to Word** & **Copy Table to Excel**); direct on-page clickable empty DSC boxes on MCA/statutory forms; flexible Annexure Compiler output modes (Separate Cleaned Files, Consolidated Pack, Portal-Cap ZIP) with interactive side-by-side Duplicate Review; and a modern card-based dialog design system (`DialogChrome` v2).
- **Zero-Trace Portable Mode, WinGet Manifest & Pre-Overwrite `.bak` Safety:** Ship or run from any folder/USB via `publish_portable.bat` (`portable.flag` stores all settings, logs, stamps, and recovery snapshots cleanly inside `.\Data\`), optional pre-overwrite `.bak` backup on in-place saves, and WinGet 1.6 manifest templates under `packaging/winget/`.

*(Builds on **v2.1.0**'s Extreme color-agnostic bilingual OCR & broken-font rescue, bidirectional Office/HTML/Markdown/PDF-A archival converters, Universal Document Reconciliation Studio, and Opt-In Privacy-Firewall AI & local MCP server.)*

---

## Screenshots

| 50/50 Side-by-Side Split View | Interactive DSC Signature Placement |
| :---: | :---: |
| <img src="docs/screenshots/split-view.png" alt="50/50 Side-by-Side Split View" width="100%" /> | <img src="docs/screenshots/dsc-signing.png" alt="Interactive DSC Signature Placement" width="100%" /> |

| Organize Pages Grid (+ Blank & Drag Reorder) | Pro Print Studio (Live Duplex Preview) |
| :---: | :---: |
| <img src="docs/screenshots/organize-grid.png" alt="Organize Pages Grid" width="100%" /> | <img src="docs/screenshots/print-studio.png" alt="Pro Print Studio Duplex Preview" width="100%" /> |

| Permanent PII Redaction & Live Staging (Light) | Universal Document Reconciliation Studio |
| :---: | :---: |
| <img src="docs/screenshots/redact-studio.png" alt="Permanent PII Redaction Studio" width="100%" /> | <img src="docs/screenshots/reconcile-studio.png" alt="Universal Document Reconciliation Studio" width="100%" /> |

| Opt-In AI Assistant & Privacy Firewall Sidebar | Interactive AcroForms & Form Designer |
| :---: | :---: |
| <img src="docs/screenshots/ai-sidebar.png" alt="Opt-In AI Assistant and Privacy Firewall Sidebar" width="100%" /> | <img src="docs/screenshots/forms-studio.png" alt="Interactive AcroForm Viewer" width="100%" /> |

| Pro Table Snip Preview (Copy to Word & Excel) | Annexure Compiler — Interactive Duplicate Review |
| :---: | :---: |
| <img src="docs/screenshots/table-snip.png" alt="Pro Table Snip Preview for Word and Excel" width="100%" /> | <img src="docs/screenshots/duplicate-review.png" alt="Annexure Compiler Side-by-Side Duplicate Review" width="100%" /> |

---

## Capabilities

### Reading & Workspace
- **Multi-Tab, Multi-Window & Symmetric Split View** — Drag tabs to reorder, detach into separate windows, re-attach across windows, or drag any tab or external file onto the Left or Right half to open **50/50 Side-by-Side Split View** with independent `[L]`/`[R]` reading-progress bars.
- **Universal Multi-Format Drag-and-Drop** — Drop PDFs, Word (`.docx`), Excel (`.xlsx`), PowerPoint (`.pptx`), Markdown (`.md`), HTML, CSV, TXT, images, or `.zip` archives straight onto the window.
- **Flexible Reading Modes** — Continuous scroll, two-page book spread, night reading mode, smooth zoom, horizontal touchpad/tilt-wheel scrolling, live `Ctrl+Hover` / `Ctrl+Click` hyperlinks, and automatic non-stacking contextual banners.
- **Keyboard-First Navigation** — Instant `Ctrl+F` search with match highlighting, Bookmarks (TOC) sidebar, `Ctrl+K` Command Palette covering 100% of individual actions, Home quick-resume deck, right-click Pinned Tools, and global `Esc` dismissal.

### Editing, Markup & Forms
- **In-Place PDF Text Editor (Beta)** — Edit, resize, recolor, or delete vector PDF text directly on the page (including Unicode / Devanagari CID TTF support) and patch scanned text seamlessly.
- **Complete Annotation Suite** — Highlight, underline, strikeout, sticky notes, custom stamps, freehand ink, shapes, arrows, and typewriter text with direct move, resize, recolor, and Comments sidebar.
- **Stamps, Seals & Photo Studio** — Place date-stamped seals, reusable saved images, and logos with built-in cropping, edge-connected background removal, brush refinement, and opacity presets.
- **Interactive AcroForms, Form Designer & Dynamic XFA** — Fill and flatten standard AcroForms, design new text/checkbox/radio/dropdown fields and empty DSC signature boxes, and edit or convert dynamic XFA forms to standard editable PDFs.

### Page Organization, Page Prep & Pro Printing
- **Organize Pages Grid** — Drag-and-drop reorder, batch rotate, duplicate, **`+ Blank`** vector page insertion, reverse, delete, insert PDF, extract, undo/redo, merge with custom page plans, and split by range, page count, or target file size (MB).
- **Page Setup, Stamping & Cleanup** — Normalize mixed-size documents to uniform ISO A4, auto-deskew tilted scans, enhance scan contrast, crop margins, add headers/footers/Bates numbers, diagonal watermarks, clickable hyperlinks, and in-place TOC bookmarks.
- **Annexure Compiler & Batch Processing Studio** — Deduplicate pages (`dhash`), compile size-capped portal packs with TOC bookmarks and Bates numbering, and batch-process entire folders offline (Compress, Watermark, Continuous Bates, Deskew/A4, OCR, Auto-Redact PII, Sanitize, and **Convert to PDF/A-2b**) with cancellable progress.
- **Pro Print Studio** — Live duplex front/back preview (long-edge book flip and short-edge flip), manual duplex wizard, N-up imposition, saddle-stitch booklets, grayscale, and toner-saver modes.

### Security, Digital Signatures & Permanent Redaction
- **Digital Signature Studio (DSC)** — Sign PDFs with Windows Certificate Store / USB tokens or PFX files, place and resize ISO 32000-2 vector signatures, co-sign incrementally, lock documents (`/DocMDP P=1`), add RFC 3161 timestamps & LTV (`/DSS`), verify chains, and detect post-sign tampering.
- **True Permanent Redaction (Single PDF & Bulk ZIP/Office)** — Auto-detect PAN, GSTIN, Aadhaar (Verhoeff), TAN, DIN/UDIN/CIN, bank/IFSC/UPI, emails, phones, client names/addresses, and QR codes across digital PDFs, broken-font PDFs (auto-OCR rescued), hybrid/scanned PDFs, `.docx`, `.xlsx`, `.csv`, `.txt`, images, and `.zip` archives. Supports visual staging, permanent pixel burn-in, reversible placeholder maps, and post-burn zero-leak verification.
- **AES-256 Encryption & Sanitization** — Structure-preserving AES-256 password protection/unlocking with permission controls, metadata/XMP/bookmark stripping, and annotation flattening.

### Offline OCR, Bidirectional Conversion & Comparison
- **Bilingual Offline OCR (Hindi + English)** — Combines bundled Tesseract 5.5 LSTM (`hin` + `eng`) with Windows built-in WinRT OCR, Extreme chromatic/inverted-banner rescue, and broken-font detection to make scanned and hybrid PDFs searchable offline.
- **Bidirectional Converters & PDF/A Archival** — Export PDFs offline to **Word (`.docx`)**, formula-aware **Excel (`.xlsx`)** (plus `Ctrl+Alt+T` drag-select Copy Table Snip), **PowerPoint (`.pptx`)**, **HTML5 (`.html`)**, **Markdown (`.md`)**, **PNG/JPG** images, or **ISO 19005 PDF/A-1b / PDF/A-2b**; convert `.docx`, `.xlsx`, `.pptx`, `.md`, `.html`, `.csv`, `.txt`, and images (including CMYK/multi-page TIFF) to PDF offline.
- **Visual & Text Diff + Universal Reconciliation** — Compare two PDF revisions visually and line-by-line (including form field deltas), or reconcile any pair of PDF, Excel, and CSV ledgers offline with 3-sheet formula Excel variance exports.

### Opt-In AI Assistant & Local MCP Server
- **100% Dormant by Default** — Zero AI network calls run unless you connect Local Ollama, an OpenAI-compatible endpoint, or Gemini (API keys protected locally via Windows DPAPI).
- **Dual-View Privacy Firewall & Token Efficiency** — You view the unredacted PDF on screen while AI/MCP receives compact Markdown with deterministic placeholders (`[PAN_1]`, `[NAME_1]`), stripped running headers/footers, broken-font auto-OCR, and explicit context-budget notices.
- **Local MCP Server (`2024-11-05`)** — Supports both headless stdio (`--mcp-server`) and opt-in loopback-only HTTP (`127.0.0.1` with random Bearer token) exposing `get_document_info`, `get_document_outline`, `read_pages`, `search_document`, `extract_tables`, `reconcile_documents`, and `stage_redaction_terms`.

---

## Privacy & Network Transparency

KoraKagaz never uploads documents without your explicit opt-in and never collects telemetry. Optional network activity is strictly limited to the items below and can be blocked completely via **Settings → Strict air-gapped offline mode**:

| Feature | Network Activity | Default |
| :--- | :--- | :--- |
| Viewing, editing, OCR, redaction, conversion, PDF/A, reconciliation, printing, batch tools | **None (100% offline)** | Always offline |
| In-app update check | Reads public GitHub Releases metadata (`api.github.com`) with ETag/304 caching | Optional (toggle in Settings) |
| Visual C++ runtime check | Queries local `winget` catalog every 7 days | Optional (toggle in Settings) |
| DSC Timestamp (RFC 3161) & LTV (CRL/OCSP) | Sends only a 32-byte signature hash / checks CA revocation | Only when enabled during signing |
| Opt-In AI Sidebar / Cloud AI Provider | Sends firewall-redacted Markdown context only to your chosen provider (`127.0.0.1` Ollama stays local even in air-gapped mode) | **Disabled (100% offline)** |
| Local MCP Server | Bound strictly to `127.0.0.1` loopback with per-session Bearer auth (never exposed on LAN/internet) | **Disabled** |

Unsaved crash-recovery snapshots are encrypted locally via Windows DPAPI and purged automatically on clean exit.

---

## Installation

### System Requirements
- **OS:** Windows 10 (version 2004 / build 19041 or later) or Windows 11 — **64-bit (`x64`)**
- **Runtime:** Self-contained installer — no separate .NET runtime required. *(Offline Hindi OCR uses the Microsoft Visual C++ x64 Redistributable, which KoraKagaz detects and can update via WinGet if needed.)*

### Installing
1. **Standard Installer:** Download `KoraKagaz_Setup_2.2.0_x64.exe` from the **[Releases](https://github.com/SmartestYeoman/KoraKagaz/releases)** page and run it (per-user install, no Administrator rights required).
2. **Zero-Install Portable ZIP:** Download `KoraKagaz_v2.2.0_Portable_win-x64.zip`, extract anywhere, and run `KoraKagaz.exe` directly. Because `portable.flag` sits beside the executable, all settings, recent files, stamps, and logs stay inside `.\Data\` with zero trace on the host PC.
3. **Note on Windows SmartScreen:** Release binaries are currently signed with a self-signed Authenticode certificate rather than a commercial EV certificate, so Windows Defender SmartScreen may show an *"Unknown publisher"* prompt on first run. Click **More info → Run anyway**, or build directly from source below.

---

## Project Structure

```text
KoraKagaz/
├── Core/         # PDFium engine, P/Invoke, TextQualitySanitizer, logger, motion, DPAPI stores & Windows shell integration
├── Operations/   # Vector PDF edits, annotations, in-place text editor, page prep, permanent redaction, DSC/LTV & AcroForm/XFA
├── Services/     # Bilingual OCR, Office/Web/Image converters, PDF/A archival, diff, reconciliation, batch, AI/MCP & updaters
├── Views/        # WPF MainWindow shell, virtualized PdfViewControl canvas, OrganizePagesControl grid & PasswordDialog
├── Dialogs/      # Studio dialogs & unified tool hubs (Export, Create, Page Setup, Bookmarks & Links, Stamps & Photos)
└── docs/         # Showcase screenshots
```

---

## Building from Source

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`winget install Microsoft.DotNet.SDK.10`)
- *(Optional, for installer packaging)* [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Run & Publish
```bat
git clone https://github.com/SmartestYeoman/KoraKagaz.git
cd KoraKagaz

:: Build and launch
run.bat

:: Publish standalone win-x64 release (dist\KoraKagaz_win-x64\)
publish_release.bat

:: Build zero-install Portable ZIP (dist\KoraKagaz_v2.2.0_Portable_win-x64.zip)
publish_portable.bat

:: Build Windows installer (dist\installer\KoraKagaz_Setup_2.2.0_x64.exe)
build_installer.bat
```

---

## Key Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + O` / `Ctrl + S` / `Ctrl + Shift + S` | Open PDF / Save / Save As |
| `Ctrl + K` | Open Command Palette (direct jump to any tool, tab, or bookmark) |
| `F2` / `Ctrl + B` | Toggle All Tools sidebar / Pages & Bookmarks sidebar |
| `Ctrl + Shift + A` | Toggle Opt-In AI Assistant & Privacy Firewall sidebar |
| `Ctrl + F` / `F3` | Find in document / Next match |
| `Ctrl + Shift + F` | Power Search panel (Whole-Word, Regex, Snippets & All Open Tabs) |
| `Ctrl + P` | Pro Print Studio |
| `Ctrl + Shift + E` | In-place PDF Text Editor |
| `Ctrl + Shift + O` | Organize Pages Grid |
| `Ctrl + Alt + T` | Copy Table to Word / Excel (Drag-Select Snip) |
| `Ctrl + Alt + S` | Quick-Sum Instant Tally Snip (Count, Sum, Avg, Min, Max) |
| `Ctrl + Shift + N` / `Ctrl + Shift + T` | New KoraKagaz Window / Reopen last closed tab |
| `Esc` | Cancel active tool, search, selection, sidebar, or dialog |
| `F1` | Full Keyboard Shortcuts reference |

---

## Tech Stack & Third-Party Libraries

| Component | Version | License |
| :--- | :--- | :--- |
| [.NET / WPF](https://github.com/dotnet/wpf) | 10.0 | MIT |
| [PDFium (`bblanchon.PDFium.Win32`)](https://github.com/bblanchon/pdfium-binaries) | 161.0.8206 | Apache-2.0 / BSD |
| [QPDF (`QPdf.RuntimeLibraries`)](https://github.com/qpdf/qpdf) | 11.9.1 | Apache-2.0 |
| [WPF-UI](https://github.com/lepoco/wpfui) | 4.3.0 | MIT |
| [PDFsharp-WPF](https://github.com/empira/PDFsharp) | 6.2.4 *(pinned to last MIT release)* | MIT |
| [Open XML SDK (`DocumentFormat.OpenXml`)](https://github.com/dotnet/Open-XML-SDK) | 3.5.1 | MIT |
| [TesseractOCR](https://github.com/Sicos1977/TesseractOCR) + `hin`/`eng` models | 5.5.9 | Apache-2.0 |

---

## License

Released under the [MIT License](LICENSE).  
Built by **SmartestYeoman**.
