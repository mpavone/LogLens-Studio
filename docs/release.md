# Releases and automatic checks

## Automatic checks (GitHub Actions)

`.github/workflows/ci.yml` runs on every pull request and on every push to `main`:

- **Build and test** on Linux and Windows, plus macOS when the workflow is started by hand (Actions ›
  CI › Run workflow; macOS runners can wait long in the queue): `dotnet build` and the full test suite, in Release.
  Linux is the reference platform, and only a Linux failure fails the run; it installs the Noto fonts
  first, so the Unicode rendering tests run too. Windows and macOS are not verified yet: a test failure
  there shows as a warning on the run and blocks nothing. When tests fail, their TRX reports are
  attached to the run as `test-results-<os>`.
- **Linux package and installer**: builds the Linux archive with `build/package.sh`, installs it
  with `install.sh` into a temporary home, runs `loglens`, checks the desktop entry and the icons, and
  uninstalls it. The archive is attached to the run as `loglens-linux-x64` for 14 days.

## Building the release archives

```
build/package.sh 0.3.0-alpha.3                # every platform
build/package.sh 0.3.0-alpha.3 linux-x64      # only some platforms
```

The archives and `SHA256SUMS.txt` go to `artifacts/release-<version>/` (not committed). Every platform is
built from Linux, as self-contained single files (no .NET install needed):

| Archive | Contents |
|---|---|
| `loglens-<version>-<platform>` | `loglens` and `loglens-studio`; on Linux also `install.sh`, the desktop entry and the icons (`share/`) |
| `loggen-<version>-<platform>` | `loggen`, the test log generator |

Every archive also holds `LICENSE` (MIT) and `THIRD-PARTY-NOTICES.txt`, the licenses of the software
inside the programs; the Linux installer copies both to `share/doc/loglens`. When a package reference or
the .NET version changes, regenerate the notices and commit them:

```
python3 build/third-party-notices.py
```

Platforms: `linux-x64`, `win-x64` (`.zip`), `osx-arm64` and `osx-x64` (`.tar.gz`). The scripts need
`bash`, `tar`, `zip` and `sha256sum`.

## Publishing a release

Push a tag whose name is `v` and the version:

```
git tag v0.3.0-alpha.3
git push origin v0.3.0-alpha.3
```

`.github/workflows/release.yml` then builds and tests the tagged commit, builds every archive and
attaches them to a **draft** release of the tag. A version with a `-` (`-alpha.3`) becomes a pre-release.
Review the draft on GitHub, write the notes and publish it. For a tag pushed earlier, run the workflow
by hand (Actions › Release › Run workflow) with the tag's name; if the release already exists, its
archives are replaced.

## Microsoft Store

The Store package (MSIX, Windows x64) holds LogLens Studio only, not the `loglens` command. It is built on Windows with
PowerShell 7 and the .NET SDK of `global.json`:

```
build/package-msix.ps1 -Version 1.1.3
```

The package's identity is in `assets/windows/store-identity.json`: the three values of Partner Center › Product
management › Product identity (they are public: every package contains them). If the three values are empty, the script
builds a `-TEST` package, which the Store does not accept.

The script writes `artifacts/store-<version>/` (not committed). To try the app, turn on Windows' Developer Mode,
then:

```
Add-AppxPackage -Register artifacts/store-1.1.3/package/AppxManifest.xml
```

To submit a version:

1. Publish the release first (see above): the app's User Guide command opens the page of the tag `v<version>`.
2. Build the package from that tag.
3. In Partner Center, start a submission and fill it in from [store/listing.md](store/listing.md). The Store signs the
   package.

Every submission needs a higher version than the last one.
