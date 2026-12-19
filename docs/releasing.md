# Building and releasing

## CPU architectures

**You do not need a separate build for each CPU.** The plugin is a managed .NET assembly (a single
`Jellyfin.Plugin.PlutoTV.dll` of intermediate code with no native parts). Jellyfin's own .NET runtime compiles it
for the machine it runs on, so the same file works on x86-64, ARM64 (Raspberry Pi 4/5) and 32-bit ARM. A file built
on a Raspberry Pi can be installed on an Intel server unchanged, and the other way round. (Tools such as `file`
may describe it as "Intel 80386 .Net assembly"; that is just how the any-CPU format is labelled.)

What the build *does* depend on is the **Jellyfin version**:

| Jellyfin | .NET | `Jellyfin.Controller` | targetAbi | Version ends in | Build command |
| --- | --- | --- | --- | --- | --- |
| 12.x | `net10.0` | 12.0.0 | `12.0.0.0` | `.12` | `./build.sh 1.1.2.12 12` (or just `./build.sh 1.1.2.12`) |
| 10.11.x | `net9.0` | 10.11.0 | `10.11.0.0` | `.11` | `./build.sh 1.1.2.11 10.11` |

The same source builds for both: the second argument of `build.sh` sets `JellyfinTarget` in
`Jellyfin.Plugin.PlutoTV.csproj`, which picks the .NET version and the `Jellyfin.Controller` package, and the
targetAbi written to `meta.json`. The .NET 10 SDK builds both (it downloads the .NET 9 reference pack itself).
Code that only one Jellyfin version needs can be wrapped in `#if JELLYFIN_10_11`.

**Why the last number?** Both builds go into the same `manifest.json`. A 10.11 server ignores entries whose
targetAbi is newer than itself, but a 12 server sees both and installs the highest version number. Ending 12 builds
in `.12` and 10.11 builds in `.11` keeps the 12 build on top, and a server upgraded from 10.11 to 12 is offered the
`.12` build of the same release as an update.

The `Jellyfin.Controller` package version must not be newer than the server, otherwise Jellyfin lists the plugin as
*NotSupported*. Pre-release 12.x builds can change plugin interfaces; if a Jellyfin update breaks the plugin,
raise the package version and rebuild.

## Building

```bash
./build.sh 1.1.2.12 12
./build.sh 1.1.2.11 10.11
```

Needs the .NET 10 SDK, `zip` and `md5sum`. Outputs, per build:

- `dist/Pluto_TV_1.1.2.12/` - the plugin folder for a manual install
- `dist/pluto-tv_1.1.2.12.zip` - the release zip (files at the top level), and its MD5 printed at the end

The version must be four numbers (`major.minor.patch.build`).

## Publishing a release

Releases are what Jellyfin's plugin repository points at, so every version is a GitHub release carrying one zip.

### Automatic (recommended)

Add the release notes as `release-notes/vX.Y.Z.md` in a pull request and merge it into `main`. That is all: a
GitHub Action sees the new notes file, builds on Linux for both Jellyfin 12 and 10.11, creates the tag `vX.Y.Z`
and a GitHub release with both zips, and adds both to `manifest.json` on `main` with their download links,
checksums and targetAbi. No tag needs pushing.

`release-notes/v1.1.2.md` produces plugin versions `1.1.2.12` (Jellyfin 12) and `1.1.2.11` (Jellyfin 10.11);
versions must have three numbers. The file is used for both the GitHub release notes and the manifest changelog
that Jellyfin shows. A merge that adds no new notes file releases nothing, and a version that already has a tag
is never released again.

Pushing a tag by hand still works as a fallback, for example to release without a notes file (the notes are then
generated from your commits and the manifest changelog is just "Release v1.1.2"):

```bash
git tag v1.1.2
git push origin v1.1.2
```

The Action does nothing if a release for the version already exists, so a tag pushed after an automatic release,
or a release published by hand (below), does not run twice.

### Manual

1. `./build.sh 1.1.2.11 10.11` and `./build.sh 1.1.2.12 12` (on any machine).
2. Create a GitHub release for tag `v1.1.2` and upload both zips from `dist/`.
3. Add both entries to `versions` in `manifest.json`, 10.11 first so the 12 build ends up on top:

   ```bash
   python3 scripts/update_manifest.py 1.1.2.11 dist/pluto-tv_1.1.2.11.zip "Build for Jellyfin 10.11.x. What changed" \
       --repo tescophil/jellyfin-plugin-plutotv --tag v1.1.2 --abi 10.11.0.0
   python3 scripts/update_manifest.py 1.1.2.12 dist/pluto-tv_1.1.2.12.zip "What changed" \
       --repo tescophil/jellyfin-plugin-plutotv --tag v1.1.2 --abi 12.0.0.0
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
