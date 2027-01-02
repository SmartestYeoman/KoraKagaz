**KoraKagaz 2.3.2** corrects about 140 mistakes. It also holds everything of 2.3.1, which was not released on its own. If you redact, reconcile or fill in government forms, please update.

## Important corrections

- **Redaction:** comments, form fields, attachments, hidden parts of Word and Excel files, and some scans could keep private details
- **Reconcile:** amounts with Dr and Cr in some Excel files, such as those from Tally, were read as dates
- **Government forms:** tick boxes and lists get the values the form expects, and Adobe Reader shows what you typed
- **Edit Text and Erase:** other parts of a page could disappear, and on scans the old words were only covered
- **Signatures:** more kinds of changes after signing are noticed

## Better

- Word, Excel and PowerPoint to PDF also draw charts, diagrams, text boxes and shapes
- Edit Text works over several pages
- Bookmarks keep their levels and exact places
- Closing "Change settings" without doing anything keeps your result

[All changes](https://github.com/SmartestYeoman/KoraKagaz/blob/main/CHANGELOG.md)

## Which file?

| File | For whom |
| :-- | :-- |
| `KoraKagaz_Setup_2.3.2_x64.exe` | Most people. Installs for your Windows account, without administrator rights. |
| `KoraKagaz_v2.3.2_Portable_win-x64.zip` | No installation. Unpack it and start `KoraKagaz.exe`. |

For 64-bit Windows 10 (version 2004 or newer) and Windows 11. It installs over older versions and keeps your settings.

## If Windows shows a warning

The app is not signed with a certificate Windows knows yet, so "Windows protected your PC" can appear. First compare the file with the fingerprint below:

```powershell
Get-FileHash .\KoraKagaz_Setup_2.3.2_x64.exe
```

If it is the same and you trust the project, choose **More info**, then **Run anyway**. If not, delete the file. [Why this happens and what we plan](https://github.com/SmartestYeoman/KoraKagaz/blob/main/docs/CODE_SIGNING.md)

## SHA-256

```text
{SUMS}
```
