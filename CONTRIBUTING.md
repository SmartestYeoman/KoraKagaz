# Contributing

Thank you for helping. Reports, ideas, translations and code are all welcome.

## Report a mistake

Use the [form for mistakes](https://github.com/SmartestYeoman/KoraKagaz/issues/new/choose). Say what you did, what happened and what you expected.

**Never attach a private document.** Issues are public for ever. If a file is needed, make a small one with invented content that shows the same problem. Check pictures of your screen for names, numbers and folder names too.

## Change the code

1. For anything larger than a small fix, open an issue first so that nobody works in vain.
2. Install the .NET 10 SDK and run `dotnet build`. It must end without warnings.
3. Keep the change small and about one thing.
4. Try it with several files: with text, scanned, turned pages, signed, with a password.
5. Open a pull request and say how you tested it.

## Rules that never change

- Tools work without internet. Whatever goes online is off by default or asked for, and it is listed in [PRIVACY.md](PRIVACY.md).
- A user's file is never lost: write to a new file first, then replace.
- Redaction takes the content out of the file. Covering it is not enough.
- New libraries need a permissive licence (MIT, Apache 2.0 or BSD) and an entry in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- Texts in the app use plain words.

The automatic tests are not in this repository, because part of them works with private documents. The maintainer runs them on your change before it is merged.

By contributing you agree that your work is published under the [MIT licence](LICENSE).
