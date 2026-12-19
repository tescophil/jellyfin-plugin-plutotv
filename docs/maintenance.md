# Maintenance

## Day to day

Nothing. The scheduled task **Refresh Pluto TV channels and check streams** (Dashboard > Scheduled Tasks > Live TV)
runs at Jellyfin startup and every day at 3am. It re-fetches channels and guide data and re-checks every ticked
channel. Hidden channels are checked again each run and return on their own when they work.

Jellyfin itself refreshes Live TV guide data on its own schedule. After you change the lineup, run
**Refresh Guide Data** under Scheduled Tasks to pick it up straight away.

Things you might do from time to time on the **Channels** tab:

- Tick channels from other regions you want, then **Refresh Channels**.
- Untick channels you do not want.
- Look at the *Hidden* count after a few days. A channel that stays hidden for weeks has probably been removed by Pluto.

## Updating

- **Installed from the repository:** Jellyfin shows the update under Dashboard > Plugins. Update, then restart Jellyfin.
- **Installed manually:** download the new release zip, delete the old plugin folder from the plugins directory,
  unzip the new one in a new folder (named with the new version), and restart Jellyfin.

Your settings, channel selections and the stored channel list survive an update. The plugin checks its tuner and guide entries in
Live TV at every start and repairs them if needed, without adding duplicates.

> **Jellyfin upgrades.** Plugins are tied to the server's major version. After moving to a new major version of
> Jellyfin, the plugin may show as *NotSupported* until a release built for that version exists.

## Where things are stored

| What | Where |
| --- | --- |
| Plugin settings | `Jellyfin.Plugin.PlutoTV.xml` in Jellyfin's `plugins/configurations` folder (config directory) |
| Channel list, health results and your tick choices | `state.json` in `plutotv` under Jellyfin's data directory (`/var/lib/jellyfin/data/plutotv` on Linux). Versions before 1.1.23 kept it in the plugin's install folder, which a catalogue update replaced |
| Guide data Jellyfin has downloaded | Jellyfin's cache directory (`xmltv` folder) |

To back up your setup, copy the settings file and `state.json`.

## Troubleshooting

Start with **Dashboard > Logs** in Jellyfin and the plugin's **Log** tab.

**The plugin shows as NotSupported or does not appear.**
Use the `.12` build on Jellyfin 12.x and the `.11` build on Jellyfin 10.11.x. Builds up to 1.1.20 need Jellyfin
12.4 or newer on the 12 line; from 1.1.21 the `.12` build runs on any 12.x. Otherwise the folder may be incomplete or
not owned by the `jellyfin` user. The folder must contain `Jellyfin.Plugin.PlutoTV.dll`.

**Many or all channels are failing.**
Open the Log tab. If most failures are network errors, timeouts or HTTP 401/403/429, the plugin treats that as a
connection problem, does not hide anything, and says so. Check the server can reach `pluto.tv`, and try a lower
*Channels checked at once* value. Pluto can also block some server IP ranges (for example certain cloud hosts).

**A region says it failed.**
The IP address used for that region may no longer map to that country. Replace it on the Sources tab
(use **Test saved sources**). Your other regions keep their previous channel list.

**Channels have no guide data.**
Guide data is only kept for ticked channels, and only as of the last refresh. After ticking a channel, refresh
the plugin and then run Refresh Guide Data in Jellyfin.

**Generated icons or new categories do not appear in Jellyfin.**
Jellyfin stores what it downloaded earlier. The plugin puts a version number on its guide and icon addresses to
force a fresh download. If an old guide is still being used, delete the files in Jellyfin's `xmltv` cache folder
and run Refresh Guide Data. If channels were created earlier with a broken logo address, removing the Pluto tuner
and restarting Jellyfin makes the plugin add it again and Jellyfin recreate the channels (this resets favourites on those channels).

**A channel plays in the plugin test but not in a client.**
Some clients are fussy about Pluto's encrypted HLS streams, particularly ones that restream through ffmpeg.
Try another client, and report the client name and the channel in an issue.

**Everything stopped working at once.**
Pluto may have changed its web addresses. Use **Test saved sources** on the Sources tab; it shows which
step fails (session, channel list or categories). If the addresses changed you can enter the new ones there;
if the response format changed, the plugin needs an update.

## Reporting a problem

Open an issue with: Jellyfin version, how it is installed, the plugin version, what you expected, the **Log**
tab summary and diagnostic samples, and the relevant lines from the Jellyfin log. Remove any `key=` values from
URLs before pasting.

## Uninstalling

1. Remove the Pluto TV tuner and guide provider under **Dashboard > Live TV**.
2. **Dashboard > Plugins > Pluto TV > Uninstall** (or delete the plugin folder), then restart Jellyfin.
3. Optionally delete `Jellyfin.Plugin.PlutoTV.xml` and the `plutotv` folder in Jellyfin's data directory.
