# Third-Party Notices

KoraKagaz bundles or depends on third-party open-source components. Their respective copyrights and licenses apply to those components independently of KoraKagaz's MIT `LICENSE`.

## 1. QPDF (`QPdf.RuntimeLibraries` / `qpdf29.dll`)
- **Version:** 11.9.1
- **License:** Apache-2.0
- **Authors / Copyright:** Jay Berkenbilt and Stephen (Sven) Vernyi (NuGet wrapper `QPdf.RuntimeLibraries`)
- **Project URL:** https://github.com/qpdf/qpdf
- **Notes:** Redistributed as native runtime binaries (`qpdf29.dll`). Include the Apache-2.0 license text (https://www.apache.org/licenses/LICENSE-2.0.txt) and preserve upstream notices when redistributing.

## 2. MinGW Runtime Libraries
- **Components:** `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, `libwinpthread-1.dll`
- **Notes:** Bundled alongside the native QPDF runtime for Windows x64 execution. Subject to their respective GCC / MinGW-w64 runtime licensing terms and exceptions.

## 3. PDFium (`bblanchon.PDFium.Win32`)
- **Version:** 161.0.8206
- **License:** Apache-2.0 / BSD-style terms (upstream Chromium PDFium)
- **Project URL:** https://github.com/bblanchon/pdfium-binaries

## 4. WPF-UI
- **Version:** 4.3.0
- **License:** MIT
- **Project URL:** https://github.com/lepoco/wpfui
