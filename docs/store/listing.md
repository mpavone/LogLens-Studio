# Microsoft Store submission: what to enter

The values and texts for Partner Center, section by section. How to build the package is in
[release.md](../release.md#microsoft-store).

## Pricing and availability

- **Base price:** Free
- **Markets, audience, discoverability, schedule:** keep the defaults (all markets, public, as soon as possible)

## Properties

- **Category:** Developer tools
- **Privacy policy URL:** https://github.com/mpavone/LogLens-Studio/blob/main/PRIVACY.md
- **Website:** https://github.com/mpavone/LogLens-Studio
- **Support contact:** https://github.com/mpavone/LogLens-Studio/issues

## Age ratings

Answer the questionnaire for a utility: no violence, sexual content, gambling, purchases, user
interaction or location sharing. The app has no web browser of its own: Help menu links open in the user's browser.

## Packages

`artifacts/store-<version>/LogLensStudio-<version>-x64.msix` (not the one ending in `-TEST`).

## Store listing (English, United States)

**Product name:** LogLens Studio

**Short description**

> Open, search and follow log files of any size, even while another program is still writing them.

**Description**

> LogLens Studio opens text and log files of any size, from a few lines to tens of gigabytes. The first lines appear at once, while the rest of the file is indexed in the background. You can scroll, search and copy in the meantime.
>
> It never locks your files. Files are opened read-only and shared, so the program that writes the log can keep writing, renaming and rotating it.
>
> FOLLOW A LIVE LOG
> Turn on Follow to stay at the end of the file as new lines arrive, even when the log is rotated or truncated.
>
> FIND WHAT MATTERS
> Search for text or regular expressions, list every match, or show only the matching lines with their original line numbers. Find in Files searches a whole folder.
>
> READ STRUCTURED DATA
> See JSON, JSON Lines and XML indented and coloured, with blocks you can collapse. Check YAML syntax. View CSV and TSV files as a table you can sort and filter.
>
> MADE FOR EVERYDAY WORK
> Tabs, bookmarks, go to line, drag and drop, automatic encoding detection, full Unicode text, and light and dark themes.
>
> PRIVATE BY DESIGN
> No telemetry, no account, no ads. Your files stay on your computer.
>
> LogLens Studio is a viewer: it does not edit files. A file that another program has opened with exclusive access cannot be read until that program releases it.
>
> Free and open source (MIT License).

**Product features** (one per field)

- Opens text and log files of tens of gigabytes
- Never locks the files it reads
- Follows logs as they grow, through rotation and truncation
- Text and regular expression search, with a list of all matches
- Filtered view with the original line numbers
- Find in Files across a folder
- Formatted JSON, JSON Lines and XML with collapsible blocks
- YAML syntax check
- CSV and TSV files as a sortable table
- Light and dark themes

**Search terms** (one per field): `log viewer`, `large files`, `tail`, `json viewer`, `csv viewer`, `text viewer`, `logs`

**Screenshots:** the PNG files in [screenshots](screenshots), in order. Suggested captions:

1. `1-log.png`: Open log files of any size
2. `2-filter.png`: Search, and list every match
3. `3-json.png`: Read JSON indented and coloured
4. `4-csv.png`: View CSV files as a table

**Store logo (1:1, 300 × 300):** `artifacts/store-<version>/store-logo-300.png`

**Copyright:** Copyright (c) 2026 mpavone. MIT License.

## Submission options

**Why the app needs `runFullTrust`**

> LogLens Studio is a packaged Win32 desktop application (.NET and Avalonia). It needs runFullTrust to run as a classic desktop app and to read the log files and folders the user chooses, including files that other programs are writing. It does not require elevation, install services or drivers, or change system settings.

**Notes for certification**

> No account or setup is needed. To test: start the app, choose File > Open and pick any text, log, JSON or CSV file. Ctrl+F searches; View > Follow follows a file that is growing. The app only reads the files it opens.
