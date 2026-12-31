**KoraKagaz 2.3.0** is the largest update so far: a new look, better results from almost every tool, and far more testing.

## New

- A start screen that shows at once what can be done with a file you drop on it
- All 38 tools in one list with plain names; Ctrl+K finds each of them
- Tools and printing run in the background with progress and Cancel, while you keep working
- Scan from paper, repair damaged PDFs, delete table rows and columns
- A signed PDF shows who signed it and whether it was changed

## Better

- Compress: smaller files, sharp text, and a look at the result before saving
- Scans in English and Hindi: a new offline engine that reads numbers much better and lists the doubtful ones
- Word, Excel and PowerPoint files that look more like the PDF
- Redaction and reconciliation, for single files and for many at once

About 170 mistakes were corrected. [All changes](https://github.com/SmartestYeoman/KoraKagaz/blob/main/CHANGELOG.md)

## Which file?

| File | For whom |
| :-- | :-- |
| `KoraKagaz_Setup_2.3.0_x64.exe` | Most people. Installs for your Windows account, without administrator rights. |
| `KoraKagaz_v2.3.0_Portable_win-x64.zip` | No installation. Unpack it and start `KoraKagaz.exe`. |

For 64-bit Windows 10 (version 2004 or newer) and Windows 11. It installs over older versions and keeps your settings.

## If Windows shows a warning

The app is not signed with a certificate Windows knows yet, so "Windows protected your PC" can appear. First compare the file with the fingerprint below:

```powershell
Get-FileHash .\KoraKagaz_Setup_2.3.0_x64.exe
```

If it is the same and you trust the project, choose **More info**, then **Run anyway**. If not, delete the file. [Why this happens and what we plan](https://github.com/SmartestYeoman/KoraKagaz/blob/main/docs/CODE_SIGNING.md)

## SHA-256

```text
{SUMS}
```
