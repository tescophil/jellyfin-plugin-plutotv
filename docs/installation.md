# Installation

Pick one method. All of them need a Jellyfin restart afterwards.

> **Which Jellyfin version?** Each release is built for both **Jellyfin 12.x** and **Jellyfin 10.11.x**. Plugins
> are tied to the server's version, so a 12 build will not load on 10.11 and the reverse. The plugin repository
> (method 1) picks the right build for you. For a manual install, take the zip ending in `.12.zip` for Jellyfin 12
> or `.11.zip` for Jellyfin 10.11.

## Method 1: plugin repository (recommended)

Jellyfin installs and updates the plugin for you.

1. **Dashboard > Plugins > Repositories**, click **+**.
2. Repository name `Pluto TV`, URL:
   `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-plutotv/main/manifest.json`
3. Open **Catalog**, find **Pluto TV** under Live TV, and install the latest version.
4. Restart Jellyfin (Dashboard > Restart, or `sudo systemctl restart jellyfin`).

Updates then show up in **Dashboard > Plugins** like any other plugin. If Jellyfin shows
*"An error occurred while getting the plugin details from the repository"*, that is the catalog failing to
download something; it does not affect an installed plugin.

## Method 2: manual install from a release

1. Download the zip for your Jellyfin from the [Releases](../../releases) page: `pluto-tv_<version>.12.zip` for
   Jellyfin 12.x, `pluto-tv_<version>.11.zip` for Jellyfin 10.11.x. (Releases before 1.1.2 have one zip, for 12.x.)
2. Unzip it into a new folder inside Jellyfin's plugins directory, named after the plugin and version:

   | Install type | Plugins directory |
   | --- | --- |
   | Debian / Ubuntu package (apt) | `/var/lib/jellyfin/plugins/` |
   | Docker | the `/config` volume, so `/config/plugins/` inside the container |
   | Windows | `%ProgramData%\Jellyfin\Server\plugins\` |

   Example on Debian:

   ```bash
   sudo mkdir -p "/var/lib/jellyfin/plugins/Pluto TV_1.0.0.0"
   sudo unzip pluto-tv_1.0.0.0.zip -d "/var/lib/jellyfin/plugins/Pluto TV_1.0.0.0"
   sudo chown -R jellyfin:jellyfin "/var/lib/jellyfin/plugins/Pluto TV_1.0.0.0"
   sudo systemctl restart jellyfin
   ```

   The folder should contain `Jellyfin.Plugin.PlutoTV.dll`, `meta.json` and `logo.png`.
3. If you are not sure where your plugins directory is, look at an existing plugin's folder under
   **Dashboard > Plugins**, or check **Dashboard > General** for the data path; `plugins` sits inside it.

## Method 3: build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (the SDK, not just the runtime),
`zip` and `git`.

```bash
git clone https://github.com/tescophil/jellyfin-plugin-plutotv.git
cd jellyfin-plugin-plutotv
./build.sh            # or ./build.sh 1.1.0.0 to set the version
```

The result is `dist/Pluto_TV_<version>/` (copy it into the plugins directory as above) and
`dist/pluto-tv_<version>.zip`. Building on a Raspberry Pi works; the output runs on any CPU, see
[releasing](releasing.md#cpu-architectures).

## First-time setup

1. Open **Dashboard > Plugins > Pluto TV**. A newly installed plugin should show as *Active*.
2. **Lineup** tab: check **Your regions**. `local` is your server's own location. Save.
3. **Channels** tab: click **Refresh channels and check streams now**. The progress bar shows the run, which takes
   a few minutes the first time because every region is listed and your own channels are checked.
4. **Live TV setup** tab: click **Add to Live TV**. This creates:
   - an **M3U tuner** called *Pluto TV (plugin)*, and
   - an **XMLTV guide provider**,

   under **Dashboard > Live TV**. If the button reports an error on your server, add them by hand using the two
   URLs shown on that tab (Live TV > Tuner Devices > M3U, and Live TV > TV Guide Data Providers > XMLTV).
5. **Dashboard > Scheduled Tasks**, run **Refresh Guide Data**, and wait for it to finish. Channels and guide data
   then appear under **Live TV**.
6. If you used a Docker scraper or a stream proxy (like SynthIPTV or ThreadFin) for Pluto before, stop it and remove
   its old tuner and guide entries so channels do not appear twice.

> **Server address.** The playlist contains links back to your Jellyfin server. The plugin builds them from the
> address you used in the browser when you clicked *Add to Live TV*. If Jellyfin cannot reach itself on that
> address, set **Server URL override** on the *Live TV setup* tab (for example `http://127.0.0.1:8096`) and click
> *Add to Live TV* again.
