# Putting StealthPDF on the Microsoft Store

The Store build is the same app, packed as an MSIX. Microsoft signs it when it is published, so
people who install it from the Store never see the "unknown publisher" warning. The Store also
keeps it up to date, so this copy skips its own update check, install badge and installer.

The build is automatic. What needs a person is the Partner Center side, once, and then one upload
per release.

## Once

1. **Make a Partner Center account.** Go to https://storedeveloper.microsoft.com and sign up as an
   individual developer (free) with your Microsoft account. Microsoft checks who you are with a
   photo of a government ID and a selfie, so have those handy.
2. **Reserve the name.** In Partner Center open *Apps and games*, choose *New product > MSIX or
   PWA app* and reserve **StealthPDF**. The package uses exactly that name, so if you reserve a
   different one, tell me and I'll change the manifest to match.
3. **Copy the identity.** Open the app, then *Product management > Product identity*. Keep that
   page open; you need four values from it:
   - `Package/Identity/Name`
   - `Package/Identity/Publisher` (starts with `CN=`)
   - `Package/Properties/PublisherDisplayName`
   - the **Store ID** (12 characters, for the website's Store button)
4. **Tell the build about it.** In GitHub open this repository's *Settings > Secrets and variables >
   Actions*, then the *Variables* tab, and add three repository variables:

   | Variable | Value from Partner Center |
   |---|---|
   | `MSIX_IDENTITY_NAME` | `Package/Identity/Name` |
   | `MSIX_PUBLISHER` | `Package/Identity/Publisher` |
   | `MSIX_PUBLISHER_DISPLAY_NAME` | `Package/Properties/PublisherDisplayName` |

   These are not secrets; they appear inside every Store package anyway.

## Each release

1. Run *Actions > Release* on `main` with the new version, as usual. A dry run is enough for the
   Store; the package does not depend on the GitHub release.
2. When the run finishes, open it and download the artifact **StealthPDF-Store-X.Y.Z**. It is a
   zip with one `.msix` file inside.
3. In Partner Center open the app and start a submission (or *Update* on the last one). Upload the
   `.msix` under *Packages*. Each upload needs a higher version than the last.

## What to fill in on the first submission

- **Pricing and availability:** Free, all markets.
- **Properties:** category *Productivity*. Privacy policy: https://stealthpdf.com/privacy
- **Age ratings:** answer the questionnaire. StealthPDF has no user-to-user content, no ads and no
  purchases.
- **Restricted capability (runFullTrust):** Partner Center asks why. You can use:
  > StealthPDF is a Windows desktop (WPF) app packaged as MSIX. It needs full trust to work as a
  > normal desktop program: open and save the PDF files the user picks, scan from TWAIN scanners,
  > and run its own bundled helpers. It collects no data, has no account and uploads nothing.
- **Store listing:** a description, at least one screenshot (1366 x 768 or larger; the
  *Screenshots* workflow makes real ones), and the short description. A starting point:
  > Read, fill, sign, compress and edit PDFs, all on your own computer. StealthPDF is free and
  > open source, with no account, no ads and no uploads.

Certification usually takes a few days. Once the listing is live, the website can point to the
Store first using the Store ID.

## Checking a package before uploading

Without the three variables the release still builds a *preview* package, so the packaging itself
is checked on every release. Partner Center will refuse that preview because its identity is a
placeholder, which is expected.
