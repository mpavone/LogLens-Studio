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
