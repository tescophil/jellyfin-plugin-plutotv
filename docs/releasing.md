# Building and releasing

## CPU architectures

**You do not need a separate build for each CPU.** The plugin is a managed .NET assembly (a single
`Jellyfin.Plugin.PlutoTV.dll` of intermediate code with no native parts). Jellyfin's own .NET runtime compiles it
for the machine it runs on, so the same file works on x86-64, ARM64 (Raspberry Pi 4/5) and 32-bit ARM. A file built
on a Raspberry Pi can be installed on an Intel server unchanged, and the other way round. (Tools such as `file`
may describe it as "Intel 80386 .Net assembly"; that is just how the any-CPU format is labelled.)

What the build *does* depend on is the **Jellyfin version**:

| Jellyfin | .NET | Needed changes |
| --- | --- | --- |
| 12.x (current) | `net10.0` | none - this is what the repository builds |
| 10.11.x | `net9.0` | in `Jellyfin.Plugin.PlutoTV.csproj` set `TargetFramework` to `net9.0` and the `Jellyfin.Controller` package to `10.11.0`; set `targetAbi` to `10.11.0.0` in `build.yaml`, `build.sh` and the manifest |

The `Jellyfin.Controller` package version must match the server, otherwise Jellyfin lists the plugin as
*NotSupported*. Pre-release 12.x builds can change plugin interfaces; if a Jellyfin update breaks the plugin,
raise the package version and rebuild.

## Building

```bash
./build.sh 1.1.0.0
```

Needs the .NET 10 SDK, `zip` and `md5sum`. Outputs:

- `dist/Pluto_TV_1.1.0.0/` - the plugin folder for a manual install
- `dist/pluto-tv_1.1.0.0.zip` - the release zip (files at the top level), and its MD5 printed at the end

The version must be four numbers (`major.minor.patch.build`).

## Publishing a release

Releases are what Jellyfin's plugin repository points at, so every version is a GitHub release carrying one zip.

### Automatic (recommended)

Push a tag. A GitHub Action builds on Linux, attaches the zip to a GitHub release, and updates `manifest.json`
on `main` with the new version, download link and checksum:

```bash
git tag v1.1.0
git push origin v1.1.0
```

Tag `v1.1.0` produces plugin version `1.1.0.0`. Write the release notes first in `release-notes/v1.1.0.md` (named
after the tag) and commit them: the Action uses that file for both the GitHub release notes and the manifest
changelog that Jellyfin shows. Without the file, the release notes are generated from your commits and the manifest
changelog is just "Release v1.1.0".

The Action does nothing if a release for the tag already exists, so you can also publish by hand (below) without it
interfering.

### Manual

1. `./build.sh 1.1.0.0` (on any machine).
2. Create a GitHub release for tag `v1.1.0` and upload `dist/pluto-tv_1.1.0.0.zip`.
3. Add an entry at the top of `versions` in `manifest.json`:

   ```bash
   python3 scripts/update_manifest.py 1.1.0.0 dist/pluto-tv_1.1.0.0.zip "What changed" --repo tescophil/jellyfin-plugin-plutotv
   ```
4. Commit and push `manifest.json` to `main`.

## The plugin repository manifest

`manifest.json` is the catalogue Jellyfin reads when you add the repository URL:

```
https://raw.githubusercontent.com/tescophil/jellyfin-plugin-plutotv/main/manifest.json
```

Each version has a `sourceUrl` (the release zip), a `checksum` (MD5 of that zip, which Jellyfin verifies on
install), the `targetAbi` (the Jellyfin version it needs) and a `changelog`. The repository must be public for
Jellyfin to read the file and the zips.

## Release checklist

1. Test the build on a real Jellyfin: install, refresh, check channels and playback, run Refresh Guide Data.
2. Bump nothing by hand: the version comes from the tag (or the `build.sh` argument).
3. Tag and push (or do the manual steps).
4. On a test server, add the repository URL and confirm the new version installs and starts.
