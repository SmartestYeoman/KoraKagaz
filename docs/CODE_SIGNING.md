# Code signing and the Windows warning

## How it is today

The installer and the app are **not signed** with a certificate Windows trusts. Windows SmartScreen therefore shows "Windows protected your PC" for new downloads. Version 2.2.0 and earlier carried a certificate made by the project itself. Windows treats that like no signature, so it was dropped.

What you can check today:

- Downloads come only from the [release page](https://github.com/SmartestYeoman/KoraKagaz/releases).
- `SHA256SUMS.txt` in every release holds the fingerprint of each file. The [README](../README.md#why-windows-shows-a-warning) shows how to compare it.
- The app's own update refuses a file whose fingerprint does not match.
- The source is here, and [GitHub builds it](https://github.com/SmartestYeoman/KoraKagaz/actions) after every change. Those builds carry a proof of origin that can be checked with `gh attestation verify <file> --repo SmartestYeoman/KoraKagaz`.

## What we plan

1. **Microsoft Store.** Microsoft signs apps in its Store, and they start without this warning. The package description is in [`packaging/msix`](../packaging/msix).
2. **A trusted certificate for the download**, through a programme for open-source projects. With a new certificate the warning can still appear until enough people have used the app.

A project cannot switch the warning off by itself, and we will never ask you to turn off the protection of Windows.

## Who may release

| Role | Who |
| :-- | :-- |
| Writes and reviews changes | [@SmartestYeoman](https://github.com/SmartestYeoman) |
| Approves a release | [@SmartestYeoman](https://github.com/SmartestYeoman) |

Changes by others are reviewed before they are merged. What the app sends over the internet is listed in [PRIVACY.md](../PRIVACY.md).
