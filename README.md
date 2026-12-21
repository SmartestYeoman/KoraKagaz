<div align="center">

<img src="KoraKagaz_Logo.png" alt="KoraKagaz Logo" width="112" height="112" />

# KoraKagaz

**Open-source, local-first native PDF studio for Windows.**  
Fast, offline-first, and built for the complete PDF workflow — zero cloud uploads, zero subscriptions, zero telemetry.

[![Latest Release](https://img.shields.io/github/v/release/SmartestYeoman/KoraKagaz?include_prereleases&style=for-the-badge&color=DC2638&labelColor=1A181B)](https://github.com/SmartestYeoman/KoraKagaz/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-2563EB?style=for-the-badge&labelColor=1A181B)](LICENSE)
[![Platform](https://img.shields.io/badge/Windows%2010%2F11-x64-0078D6?style=for-the-badge&labelColor=1A181B)](#system-requirements)
[![.NET 10](https://img.shields.io/badge/.NET%2010-WPF%20%2B%20PDFium-512BD4?style=for-the-badge&labelColor=1A181B)](#building-from-source)

<br />

**[Download Latest Installer (.exe)](https://github.com/SmartestYeoman/KoraKagaz/releases/latest)** &nbsp;·&nbsp; **[All Releases](https://github.com/SmartestYeoman/KoraKagaz/releases)** &nbsp;·&nbsp; **[Screenshots](#screenshots)** &nbsp;·&nbsp; **[Capabilities](#capabilities)** &nbsp;·&nbsp; **[Privacy](#privacy--network-transparency)** &nbsp;·&nbsp; **[Build from Source](#building-from-source)**

<br />

<picture>
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/hero-light.png" />
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/hero-dark.png" />
  <img src="docs/screenshots/hero-dark.png" alt="KoraKagaz PDF Studio Workspace" width="100%" />
</picture>

</div>

---

## Why KoraKagaz?

Most desktop PDF suites are locked behind recurring subscriptions, weighed down by cloud and AI upsells, or force you to upload sensitive files to third-party web servers. KoraKagaz is engineered natively for Windows on **.NET 10 (WPF)** and **PDFium** so everything runs locally at native speed — from quick reading to heavy document production.

| | |
| :--- | :--- |
| **Local-First by Design** | Every document stays on your machine. No accounts, no cloud uploads, no bundled AI models, no telemetry. |
| **Native Windows Performance** | Hardware-accelerated WPF chrome, streaming PDFium core for large multi-hundred-page PDFs, and per-monitor DPI crispness. |
| **One Complete Studio** | 45+ integrated offline tools spanning reading, editing, forms, organization, comparison, pro printing, signing, permanent redaction, OCR, conversion, and batch automation. |
| **Permissively Open Source** | MIT-licensed codebase built strictly on MIT / Apache-2.0 / BSD libraries (`PDFsharp-WPF` pinned to `6.2.4`, the last MIT release). |

---

## Screenshots

| 50/50 Side-by-Side Split View | Interactive DSC Signature Placement |
| :---: | :---: |
| <img src="docs/screenshots/split-view.png" alt="50/50 Side-by-Side Split View" width="100%" /> | <img src="docs/screenshots/dsc-signing.png" alt="Interactive DSC Signature Placement" width="100%" /> |

| Organize Pages Grid | Pro Print Studio (Live Duplex Preview) |
| :---: | :---: |
| <img src="docs/screenshots/organize-grid.png" alt="Organize Pages Grid" width="100%" /> | <img src="docs/screenshots/print-studio.png" alt="Pro Print Studio Duplex Preview" width="100%" /> |

| Permanent PII Redaction & Live Staging | Cotton Light Theme & Instant Search |
| :---: | :---: |
| <img src="docs/screenshots/redact-studio.png" alt="Permanent PII Redaction Studio" width="100%" /> | <img src="docs/screenshots/hero-light.png" alt="KoraKagaz Light Theme" width="100%" /> |

---

## Capabilities

### Reading & Workspace
- **Multi-Tab & Multi-Window** — Drag tabs to reorder, detach into separate windows, re-attach across windows, or drop into **50/50 Side-by-Side Split View**.
- **Flexible Reading Modes** — Continuous scroll, two-page book spread, night reading mode, smooth zoom, horizontal touchpad/tilt-wheel scrolling, and live tab reading-progress tracks.
- **Keyboard-First Navigation** — Instant `Ctrl+F` search with match highlighting, Bookmarks (TOC) sidebar, `Ctrl+K` Command Palette, Home quick-resume deck, and global `Esc` dismissal.
- **Obsidian Dark & Cotton Light Themes** — High-contrast stationery themes with clean focus indicators and optional Reduced Motion mode.

### Editing, Markup & Forms
- **In-Place PDF Text Editor (Beta)** — Edit, resize, recolor, or delete vector PDF text directly on the page (including Unicode / Devanagari font support) and patch scanned text seamlessly.
- **Complete Annotation Suite** — Highlight, underline, strikeout, sticky notes, custom stamps, freehand ink, shapes, arrows, and typewriter text with direct move, resize, recolor, and Comments sidebar.
- **Photo & Seal Studio** — Place signatures, seals, and images with built-in cropping, edge-connected background removal, brush refinement, opacity presets, and a reusable Saved Stamps Library.
- **Interactive Forms & XFA** — Fill and flatten standard AcroForms, design new form fields and empty digital signature boxes, and edit or convert dynamic XFA forms to standard PDFs.

### Page Organization, Comparison & Pro Printing
- **Organize Pages Grid** — Drag-and-drop reorder, batch rotate, duplicate, reverse, delete, insert, extract, merge with custom page plans, and split by range, page count, or target file size (MB).
- **Page Prep & Cleanup** — Normalize mixed-size documents to uniform A4, auto-deskew tilted scans, enhance scan contrast, crop margins, add headers/footers/Bates numbers, watermarks, clickable hyperlinks, and edit TOC bookmarks.
- **Annexure Compiler & Batch Studio** — Deduplicate pages, compile size-capped document packs with TOC bookmarks and Bates numbering, and batch-process entire folders offline with cancellable progress.
- **Visual & Text PDF Compare** — Side-by-side and pixel-highlighted diff with line-level text and form field deltas.
- **Pro Print Studio** — Live duplex front/back preview (long-edge and short-edge flip), manual duplex wizard, N-up imposition, saddle-stitch booklets, grayscale, and toner-saver modes.

### Security, Digital Signatures & Permanent Redaction
- **Digital Signature Studio (DSC)** — Sign PDFs with Windows Certificate Store / USB tokens or PFX files, place and resize ISO 32000-2 vector signatures, co-sign incrementally, lock documents, verify chains, and detect post-sign tampering.
- **True Permanent Redaction** — Auto-detect sensitive IDs, names/addresses, and QR codes, review staged boxes visually, permanently burn pixels, and verify zero text leaks.
- **Bulk ZIP & Office Auto-Redactor** — Scan and redact mixed `.zip`, `.pdf`, `.docx`, `.xlsx`, `.csv`, `.txt`, and image sets with permanent burn-in or reversible placeholder maps.
- **AES-256 Encryption & Sanitization** — Password-protect or unlock PDFs, strip hidden metadata/XMP/bookmarks, and flatten annotations.

### Offline OCR & Document Conversion
- **Bilingual Offline OCR (Hindi + English)** — Combines bundled Tesseract 5.5 LSTM (`hin` + `eng`) with Windows built-in WinRT OCR to make scanned and hybrid PDFs searchable offline.
- **Bidirectional Office & Image Conversion** — Export PDFs to editable **Word (`.docx`)**, formula-aware **Excel (`.xlsx`)** (plus drag-select Table Snip), and crisp PNG/JPG images; convert `.docx`, `.xlsx`, `.md`, `.csv`, `.html`, `.txt`, and images to PDF offline.

---

## Privacy & Network Transparency

KoraKagaz never uploads documents or collects telemetry. Optional network checks are strictly limited to the items below and can be disabled completely in **Settings → Strict air-gapped offline mode**:

| Feature | Network Activity | Default |
| :--- | :--- | :--- |
| Viewing, editing, OCR, redaction, conversion, printing, batch tools | **None (100% offline)** | Always offline |
| In-app update check | Reads public GitHub Releases metadata (`api.github.com`) | Optional (toggle in Settings) |
| Visual C++ runtime check | Queries local `winget` catalog every 7 days | Optional (toggle in Settings) |
| DSC Timestamp (RFC 3161) & LTV (CRL/OCSP) | Sends only a 32-byte signature hash / checks CA revocation | Only when enabled during signing |

Unsaved crash-recovery snapshots are encrypted locally via Windows DPAPI and deleted automatically on clean exit.

---

## Installation

### System Requirements
- **OS:** Windows 10 (version 2004 / build 19041 or later) or Windows 11 — **64-bit (`x64`)**
- **Runtime:** Self-contained installer — no separate .NET runtime required. *(Offline Hindi OCR uses the Microsoft Visual C++ x64 Redistributable, which KoraKagaz can detect and install via WinGet if needed.)*

### Installing
1. Download `KoraKagaz_Setup_<version>_x64.exe` from the **[Releases](https://github.com/SmartestYeoman/KoraKagaz/releases)** page.
2. Run the installer (per-user install, no Administrator rights required by default).
3. **Note on Windows SmartScreen:** Release binaries are currently signed with a self-signed Authenticode certificate rather than a commercial EV certificate, so Windows Defender SmartScreen may show an *"Unknown publisher"* prompt on first run. Click **More info → Run anyway**, or build directly from source below.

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

:: Build Windows installer (dist\installer\KoraKagaz_Setup_2.0.5_x64.exe)
build_installer.bat
```

---

## Key Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + O` / `Ctrl + S` | Open PDF / Save |
| `Ctrl + K` | Open Command Palette |
| `F2` / `Ctrl + B` | Toggle All Tools sidebar / Pages & Bookmarks sidebar |
| `Ctrl + F` / `F3` | Find in document / Next match |
| `Ctrl + P` | Pro Print Studio |
| `Ctrl + Shift + E` | In-place PDF Text Editor |
| `Ctrl + Shift + O` | Organize Pages Grid |
| `Esc` | Cancel active tool, search, selection, sidebar, or dialog |
| `F1` | Full Keyboard Shortcuts reference |

---

## Tech Stack & Third-Party Libraries

| Component | Version | License |
| :--- | :--- | :--- |
| [.NET / WPF](https://github.com/dotnet/wpf) | 10.0 | MIT |
| [PDFium (`bblanchon.PDFium.Win32`)](https://github.com/bblanchon/pdfium-binaries) | 161.0.8206 | Apache-2.0 / BSD |
| [WPF-UI](https://github.com/lepoco/wpfui) | 4.3.0 | MIT |
| [PDFsharp-WPF](https://github.com/empira/PDFsharp) | 6.2.4 *(pinned to last MIT release)* | MIT |
| [Open XML SDK (`DocumentFormat.OpenXml`)](https://github.com/dotnet/Open-XML-SDK) | 3.5.1 | MIT |
| [TesseractOCR](https://github.com/Sicos1977/TesseractOCR) + `hin`/`eng` models | 5.5.9 | Apache-2.0 |

---

## License

Released under the [MIT License](LICENSE).  
Built by **SmartestYeoman**.
