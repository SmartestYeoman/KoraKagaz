# Third-Party Notices

KoraKagaz bundles or depends on the following third-party open-source components. Their respective copyrights and licenses apply independently of KoraKagaz's MIT `LICENSE` (see `LICENSE` in the application/repository root).

## 1. QPDF (`QPdf.RuntimeLibraries` / `qpdf29.dll`)
- **Version:** 11.9.1
- **License:** Apache-2.0 (full license text included at `LICENSES/APACHE-2.0.txt`)
- **Authors / Copyright:** Jay Berkenbilt (QPDF) and Stephen (Sven) Vernyi (`QPdf.RuntimeLibraries` NuGet packaging)
- **Project URL:** https://github.com/qpdf/qpdf
- **Notes:** Redistributed unmodified as native runtime binaries (`qpdf29.dll`). This notice and `LICENSES/APACHE-2.0.txt` accompany all redistributed builds.

## 2. MinGW-w64 / GCC Runtime Libraries
- **Components:** `libgcc_s_seh-1.dll`, `libstdc++-6.dll`, `libwinpthread-1.dll`
- **License / Terms:** GNU General Public License (GPL) with GCC Runtime Library Exception (GCC RLE) and MinGW-w64 permissive runtime terms depending on component.
- **Notes:** Bundled alongside `qpdf29.dll` for Windows x64 execution. Detailed runtime licensing references are included at `LICENSES/MINGW-RUNTIME-NOTES.txt`.

## 3. PDFium (`bblanchon.PDFium.Win32` / `pdfium.dll`)
- **Version:** 161.0.8206
- **License:** Apache-2.0 / BSD-3-Clause (upstream Chromium PDFium; full Apache-2.0 text at `LICENSES/APACHE-2.0.txt`)
- **Project URL:** https://github.com/bblanchon/pdfium-binaries

## 4. TesseractOCR & Offline Language Models (`eng`, `hin`)
- **Version:** `TesseractOCR` 5.5.9; `TesseractOCR.Languages.English` 1.0.0; `TesseractOCR.Languages.Hindi` 1.0.0
- **License:** Apache-2.0 (full license text included at `LICENSES/APACHE-2.0.txt`)
- **Project URLs:** https://github.com/Sicos1977/TesseractOCR | https://github.com/tesseract-ocr/tesseract

## 5. WPF-UI
- **Version:** 4.3.0
- **License:** MIT
- **Project URL:** https://github.com/lepoco/wpfui

## 6. PDFsharp-WPF
- **Version:** 6.2.4 *(MIT release)*
- **License:** MIT
- **Project URL:** https://github.com/empira/PDFsharp

## 7. Open XML SDK (`DocumentFormat.OpenXml`)
- **Version:** 3.5.1
- **License:** MIT
- **Project URL:** https://github.com/dotnet/Open-XML-SDK

## 8. ONNX Runtime (`onnxruntime.dll`)
- **Version:** 1.32.0
- **License:** MIT, Copyright (c) Microsoft Corporation (`LICENSES/ONNXRUNTIME-MIT.txt`; components it contains: `LICENSES/ONNXRUNTIME-THIRD-PARTY.txt`)
- **Project URL:** https://github.com/microsoft/onnxruntime

## 9. PP-OCR models (`ocrmodels/*.onnx`)
- **Version:** PP-OCRv6 small (detection, recognition); PP-OCRv5 mobile (Devanagari recognition), in the ONNX form published by RapidOCR
- **License:** Apache-2.0 (full text at `LICENSES/APACHE-2.0.txt`)
- **Project URLs:** https://github.com/PaddlePaddle/PaddleOCR | https://github.com/RapidAI/RapidOCR

## 10. Web page only (`docs/`, not part of the app)
- **Anek Devanagari** typeface (`docs/assets/anek-*.woff2`, reduced to the letters the page needs): SIL Open Font License 1.1, Copyright 2021 The Anek Project Authors (`LICENSES/ANEK-OFL.txt`), https://github.com/EkType/Anek
- **hairline** 0.5.1, one figure (`docs/assets/riffle.js`): MIT, Copyright (c) 2026 Lucas Marques (`LICENSES/hairline.txt`), https://github.com/lucasmarkes/hairline
- Made with ideas from **unslop** by Damir Sokolovsky (CC BY 4.0, https://github.com/heydamir/unslop) and **Hallmark** (MIT, https://github.com/nutlope/hallmark); none of their files are included.
