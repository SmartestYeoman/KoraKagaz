# Package for the Microsoft Store

Work in progress: KoraKagaz is **not in the Store yet**, and this package has not been tested on a PC.

`build_msix.ps1` packs the published app. GitHub runs it with every build, which checks the description in `AppxManifest.xml`.

Before the app can be handed in:

1. Reserve the name in Partner Center and pass the three values it gives to `build_msix.ps1`.
2. Switch off the app's own update inside the package, because the Store does the updates.
3. Test the installed package: settings, printing, scanning, signing, opening a PDF from Explorer.
