# StealthPDF

StealthPDF is a free and open-source PDF editor for Windows. It can view, annotate, edit, OCR, merge, split, compress, stamp, fill, sign, unlock, print, and flatten PDFs locally - no account, no telemetry, and no cloud upload.

**Website & downloads: [stealthpdf.com](https://stealthpdf.com)** · Source code: [github.com/aabhpsy/StealthPDF](https://github.com/aabhpsy/StealthPDF)

> **StealthPDF** is a community fork and rebrand of the original **KillerPDF** project by **Steve the Killer**, released under GPLv3. This fork is maintained by **[@aabhpsy](https://github.com/aabhpsy)**.

![StealthPDF in the light theme](pdf-landing/screenshots/main-light.webp)

## Features

### Viewing & navigation
- High-quality PDF rendering via PDFium.
- Single Page, Continuous, Two-Page, and Grid view modes.
- Tabbed documents with per-tab page, zoom, view, search, annotation, form, and stamp state.
- Full-text search with highlighted results and drag-select text copy.
- Outline/bookmark navigation and clickable links.
- Fit to Width, Fit Page, zoom presets, mouse-wheel zoom, and full-screen mode.
- Dark pages for reading at night (View > Dark pages, Ctrl+Shift+D): light text on dark paper, photos untouched, files saved and printed unchanged.
- Recent files on the start screen and Open menu.

### Menus, toolbar, and shortcuts
- Traditional **File / Edit / View / Tools / Help** menu bar plus an icon toolbar.
- Tooltips on toolbar buttons and a keyboard shortcut overlay.
- Search commands (Ctrl+K): type a few letters to find and run any menu command.
- Localized UI in multiple languages, including English, English (UK), Nepali, Spanish, Chinese, German, French, Turkish, and Bengali.

### Annotate, edit, and mark up
- Add text/typewriter annotations with font, size, color, bold/italic/underline/strike, and optional background fill.
- Edit existing text-based PDF content with a cover-and-text replacement workflow that matches the detected text color and size where possible.
- Draw freehand ink, straight lines, and highlights with configurable color, width, and opacity.
- Insert images as resizable annotations and burn them into the saved PDF.
- Move, resize, multi-select, restyle, and delete annotations in place.

### Stamping
- Add page numbers and watermarks across a page range.
- Add certification stamps with configurable label, name, date/time, signature image, logo, border style, placement, and scale.
- Certification stamp fill is transparent by default; enable the fill box when a document needs a distinct backing panel.
- Stamp state is per document tab so applying a stamp to one PDF does not auto-apply it to another.

### Fill, sign, and forms
- Fill PDF form text fields, checkboxes, and radio buttons.
- Use Fill & Sign tools for free-placement text, checkmarks, and signatures.
- Store reusable signatures or import a one-off signature image.
- Save or flatten filled/signed PDFs.

### OCR (built in, no cloud)
- OCR a whole page or a dragged region straight to the clipboard.
- Make Searchable PDF by adding an invisible text layer over scanned pages.
- Extract all recognized text to `.txt` or `.md`.
- English and Nepali OCR work offline out of the box (about 5 MB of models inside the app).
- 24 OCR languages in the picker, including Spanish, Hindi, Arabic, Russian, Japanese (horizontal and vertical), Korean and Chinese. Each downloads once on first use (typically 1 to 4 MB) and is cached; an optional High Quality mode fetches the larger, more accurate models.

### Scan and import
- Scan pages from WIA or TWAIN scanners into a new PDF.
- Choose DPI, color mode, flatbed/feeder options, and duplex where supported.
- Import images or combine selected files into a PDF.

### Organize and convert
- Merge PDFs, split/extract pages, rotate pages, crop pages, and reorder pages.
- Compress PDFs in the app itself: oversized images are downsampled to a target DPI and re-encoded, while text, vectors and page rotation are left untouched.
- Redact for real: find words, names, emails, phone, card and bank numbers, dates and web addresses, and save a copy with them removed from the file (not just covered), checked by reading it back.
- Repair damaged PDFs where possible.
- Remove hidden info before sharing: author, software, dates, XMP metadata, attached files, scripts, editor leftovers and (if you choose) comments, saved as a clean copy.
- Open password-protected PDFs and save an unlocked/unencrypted copy when permitted.
- Print with preview and save flattened output.

### App and privacy
- Portable folder, or installer that installs per user to `%LOCALAPPDATA%\Programs\StealthPDF\`.
- No administrator rights required for normal use or per-user install.
- Registers as a PDF handler with branded icons when installed.
- Local-only processing: no account, no telemetry, no phone-home.
- Unsaved changes survive a crash: a recovery copy is kept on your PC while you edit and offered back on the next start.

## Portable or installed?

Both ship the same tree. PDF compression is built into the app. TWAIN scanning
runs in a small 32-bit helper in `TwainHelper\` beside the executable, so keep the
folder together - a lone `StealthPDF.exe` runs, but cannot talk to TWAIN scanners.

| | Portable | Installed |
|---|---|---|
| Admin rights | None | None |
| Location | Wherever you place it | `%LOCALAPPDATA%\Programs\StealthPDF\` |
| Start Menu shortcut | No | Yes |
| Desktop shortcut | No | Optional |
| Open PDFs by default | No | Yes, if selected |
| Add/Remove Programs entry | No | Yes |

If you are just trying StealthPDF, unzip the portable build and run it. If you use it
regularly, the installer adds shortcuts, file association and clean uninstall support.

## Requirements

- Windows 10 or Windows 11, x64.
- No separate runtime install for normal use. The app targets .NET Framework 4.8, which is present on supported Windows releases.

## Download

- **Latest release: [github.com/aabhpsy/StealthPDF/releases/latest](https://github.com/aabhpsy/StealthPDF/releases/latest)**. Each release has `StealthPDF-Setup-<version>.exe` (per-user installer, no admin rights) and `StealthPDF-Portable-<version>.zip`, plus `SHA256SUMS.txt`.
- Website: [stealthpdf.com](https://stealthpdf.com).
- Also on package managers: `choco install stealthpdf` · `winget install aabhpsy.StealthPDF`

## Build from source

```powershell
git clone https://github.com/aabhpsy/StealthPDF.git
cd StealthPDF
dotnet build StealthPDF.csproj -c Release
```

For a publish bundle with the single bundled EXE and GPL source zip:

```powershell
dotnet publish StealthPDF.csproj -c Release
```

Output lands in `bin/Release/net48/publish/`. Building requires the .NET SDK even though the app output targets .NET Framework 4.8.

To run the tests:

```powershell
dotnet test StealthPDF.Tests/StealthPDF.Tests.csproj -c Release
```

## Releasing

Push a tag such as `v1.2.0`. The [Release workflow](.github/workflows/release.yml)
builds the installer and the portable ZIP on GitHub's Windows runners, writes
`SHA256SUMS.txt`, records build attestations, signs through SignPath when it is
configured, and opens a **draft** release for review. Nothing is public until the
draft is published. The Chocolatey and winget workflows then pick up the installer
from the published release.

## Project naming note

The rename from KillerPDF is complete in code: namespaces, the assembly, the
executable, registry entries, file associations, and all user-facing branding are
**StealthPDF**. The only remnant is the `kp-` prefix on the icon files
(`Resources/kp-icon.ico`, `kp-icon.png`) and the site's `kp.css` / `kp.js`, kept
so existing links and git history stay intact.

## Credits

- Original project: **KillerPDF** by [Steve the Killer](https://thekiller.net).
- Fork/rebrand maintainer: [@aabhpsy](https://github.com/aabhpsy).
- Engines and libraries include PDFium, Tesseract OCR, PDFsharp, PdfSharpCore, PdfPig, Docnet.Core, and NTwain.

## Support StealthPDF

StealthPDF is free, with no ads, no account and no uploads, and it will stay that way.
If it saves you time, you can help keep it going:

- **Donate:** REPLACE_DONATE_URL (add your Ko-fi, GitHub Sponsors or similar link here)
- Star the repository, report bugs, or translate the interface.

Donations are optional and never unlock features.

## Changelog

See [CHANGELOG.md](CHANGELOG.md).

## License

GPLv3. See [LICENSE](LICENSE). StealthPDF is a GPLv3 fork/rebrand; forks, modifications, and redistributions must also provide GPLv3 source.
