# Privacy

*For KoraKagaz 2.3.2. Last changed on 2 January 2027.*

KoraKagaz works on your computer. It has no account, no advertising and no usage statistics. The people behind the project get no data about you or your documents.

## What can go online

| What | Where to | When | What is sent |
| :-- | :-- | :-- | :-- |
| Check for a new version | api.github.com | After the first-start window is closed, unless you switch it off there or in Settings; or when you press the button. Never in strict offline mode | The app's name and version. Nothing about you or your documents |
| Download of a new version | github.com | When you ask for it | Nothing about your documents |
| Check of the Visual C++ package | Microsoft's package list (winget) | Only if you say yes | The name of the package |
| Certificate check of a signed PDF | The issuer of the certificate | When you press Check now or Check Signatures. On opening only if you chose Always check | The certificate's serial number |
| Time stamp for a signature | DigiCert, Sectigo or a server you choose | When you sign with a time stamp | A fingerprint (hash) of the signature, not the document |
| Long-term proof for a signature | The issuer of your certificate | When you sign with it | The certificate's serial number |
| AI assistant | The service you chose | When you ask something | Your question and text from the pages you allowed, with private details masked |
| Links in a PDF | The page, in your browser | When you click one | What your browser always sends |

As with every connection, the other side sees your internet address.

**Settings → Strict offline mode** blocks everything in this table except links you click. An AI that runs on your own computer still works.

## AI

AI is off until you set it up. Names, tax and identity numbers, bank details, phone numbers, e-mail and postal addresses are replaced by placeholders on your computer before text is sent. Automatic masking can miss something. If you use an online service, its own privacy rules apply to what it receives. A model on your own computer (Ollama) sends nothing to the internet.

The connection for other AI programs (MCP) can only be reached from your own computer and is off by default.

## What is kept on your computer

Settings, the list of recent files, saved stamps, redaction choices and a log are kept in `%LocalAppData%\KoraKagaz`. The portable version keeps them in its own `Data` folder.

- Copies for recovery after a crash and for Undo are encrypted for your Windows account and removed when they are no longer needed.
- Keys for AI services are encrypted for your Windows account.
- **Clear all** on the start screen empties the list of recent files.
- To remove everything, uninstall the app and delete the folder.

## Questions

Please [open an issue](https://github.com/SmartestYeoman/KoraKagaz/issues). Issues are public, so leave out private details.
