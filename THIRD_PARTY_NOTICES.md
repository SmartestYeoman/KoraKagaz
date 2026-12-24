# Third-Party Notices

KoraKagaz bundles or depends on third-party open-source components. Their respective copyrights and licenses apply independently of KoraKagaz's MIT `LICENSE` (see `LICENSE` in the repository root).

## 1. QPDF (`QPdf.RuntimeLibraries` / `qpdf29.dll`)
- **Version:** 11.9.1
- **License:** Apache-2.0 (full text included at `LICENSES/APACHE-2.0.txt`)
- **Authors / Copyright:** Jay Berkenbilt and Stephen (Sven) Vernyi (NuGet wrapper `QPdf.RuntimeLibraries`)
- **Project URL:** https://github.com/qpdf/qpdf
- **Notes:** Redistributed as native runtime binaries (`qpdf29.dll`). No modifications were made to QPDF source code; this notice and `LICENSES/APACHE-2.0.txt` accompany redistributed builds.

## 2. MinGW-w64 / GCC Runtime Libraries
- **Components:** `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, `libwinpthread-1.dll`
- **License / Terms:** GNU General Public License (GPL) with GCC Runtime Library Exception (GCC RLE) / MinGW-w64 permissive headers/runtime terms depending on component.
- **Notes:** Bundled alongside `qpdf29.dll` for Windows x64 execution. Source availability and exception terms are documented in `LICENSES/MINGW-RUNTIME-NOTES.txt`.

## 3. PDFium (`bblanchon.PDFium.Win32`)
- **Version:** 161.0.8206
- **License:** Apache-2.0 / BSD-style terms (upstream Chromium PDFium)
- **Project URL:** https://github.com/bblanchon/pdfium-binaries

## 4. WPF-UI
- **Version:** 4.3.0
- **License:** MIT
- **Project URL:** https://github.com/lepoco/wpfui
