# Configuration

Everything is under **Dashboard > Plugins > Pluto TV**. The **Save** button on any settings tab saves all of them.

Only the **Channels** and **Log** tabs show at first. **Show advanced** (at the right of the tab bar) adds the
Lineup, Stream checks, Playback and Sources tabs; the browser remembers your choice.

## Channels tab

The day-to-day view. It is a table of every channel Pluto lists.

- **Refresh Channels** starts the same job as the scheduled task, with a progress bar. When it finishes, Jellyfin's
  guide is refreshed too.
- **Totals** (the cards under the button): how many channels are Working, Hidden and Available. Click one to show
  only those channels.
- The badge at the top right says whether the plugin is in Jellyfin's Live TV. It adds itself at startup.
- **Tick box** (first column): include the channel in the checked and exported lineup. A channel you tick or
  untick by hand stays that way. Channels you have not touched follow your region and exclusion settings.
  Changes apply from the next refresh, and a newly ticked channel shows as *Pending check* until then.
- **Include all shown / Exclude all shown / Follow filters for shown**: apply to every channel that matches the
  current table filters (across all pages, not just the visible page). *Follow filters* removes your hand choice
  so the channel goes back to following the settings.
- **Sorting:** click a column heading. **Filtering:** the boxes under the headings. The Status filter starts on
  *Working*.
- **Rows per page** and Prev/Next paginate the list.
- Hover a channel name for Pluto's description of it. **Last problem** shows why a channel is failing or hidden.

## Lineup tab

| Setting | What it does |
| --- | --- |
| Your regions | One per line: `code` or `code,ip-address`. These regions are always fetched and their channels are ticked by default. `local` uses the server's own location. For another country use an IP address located there, for example `gb,81.2.69.142`. |
| Hours of guide data | How much guide data to fetch for ticked channels (1-72, default 48). Pluto gives out about 12 hours per request, so the plugin asks for the guide in 12-hour pieces until it has this many hours. |
| Programme pictures in the guide | On by default. Jellyfin downloads and saves a picture for every new programme each time it refreshes its guide, which is most of Refresh Guide's time on a small server such as a Raspberry Pi. Untick it for a much quicker refresh; the guide then shows channel logos only. The first refresh after unticking updates every programme once, so it is not quicker until the one after. |
| Also list the channels of every known region | Fetches the other regions too, so you can see and tick their channels (shown as *Available*). Switch off to fetch only your own regions. The list of regions is on the *Advanced* tab. |
| Group channels by | Category (Movies, Sports, Kids...) or region. |
| Use Pluto's own category lists | Replaces the per-channel category with Pluto's category lists. Recommended. |
| Manual group overrides | One `regex => Group name` per line. The regex is matched against the channel name; the first match wins. Example: `(?i)^(Mayday\|Wildest) => Documentaries`. |
| Exclude groups / Exclude channels | Regexes. Matching channels are not ticked by default (you can still tick them by hand). |

## Stream checks tab

| Setting | What it does |
| --- | --- |
| Check that channels are streaming | Turns the health checks on or off. Off means every ticked channel is exported unchecked. |
| Treat a finished/looping "not available" playlist as a failure | Pluto serves a finished playlist for channels it cannot provide. Leave on. |
| Hide channels that keep failing | Failing channels are left out of Jellyfin. If off, they stay in the lineup. |
| Hide after this many failed checks in a row | Default 2. An empty or missing playlist counts as a definite failure straight away. |
| Channels checked at once | Default 4. Raise carefully; Pluto may rate-limit. |
| Also run ffmpeg on each stream | Experimental. Currently fails on Pluto's encrypted streams. Leave off. |

## Sources tab

Where the data comes from, plus connection and troubleshooting options. Leave a field blank to use the built-in default (shown in grey).

| Setting | Default |
| --- | --- |
| Known regions | `es`, `us`, `uk`, `fr`, `de`, `it`, `br`, `ca`, each with an IP address located in that country |
| Session endpoint | `https://boot.pluto.tv/v4/start` |
| Session parameters | `name=value` lines describing the web player (`appName=web`, ...) |
| Channel list with guide | `https://api.pluto.tv/v2/channels` |
| Fallback channel list | `https://service-channels.clusters.pluto.tv/v2/guide/channels` |
| Category lists | `https://service-channels.clusters.pluto.tv/v2/guide/categories` |
| Stream address pattern | `{host}/v2/stitch/hls/channel/{id}/master.m3u8?{query}` |
| User-Agent | a current desktop Chrome string |

**Test saved sources** opens a session, lists channels and categories with what is currently saved and shows the
result. **Restore defaults** clears the fields (then Save).

The region IP addresses come from the older scraper's configuration. They can go out of date; if a region fails to
load, replace its IP with a current one from that country. Changing an address helps only if the new one returns the
same kind of data as before.

**Server URL override** (optional): the plugin adds its tuner to Live TV using the server's local address
(for example `http://127.0.0.1:8096`). Set this only if Jellyfin cannot reach itself that way.

**Troubleshooting: save each tuned stream** writes the decrypted stream pieces to `<cache>/plutotv-capture/`. Leave
it off unless you are reproducing a problem.

## Playback tab

Every stream is repackaged by the plugin through Jellyfin's ffmpeg, which stops playback freezing at Pluto's ad
breaks (see [How it works](how-it-works.md#playing-a-channel)).

**Video** (default *Copy as it is*) can instead re-encode every channel to one fixed 720p or 1080p
picture at 30 fps. Use it only if playback freezes at ad breaks while Jellyfin is transcoding: Pluto switches between
1080p programmes and 720p ads, and some hardware encoders (a Raspberry Pi's, for one) jam at that switch. It uses the
hardware encoder set under *Dashboard > Playback > Transcoding*, or software (x264) if there is none or it fails to
start. Software encoding needs a reasonably powerful CPU. It applies to streams started after saving.

**Refresh Jellyfin's guide after each channel refresh** (on by default) deletes Jellyfin's saved copy of the Pluto
guide and starts Jellyfin's *Refresh Guide* task whenever the plugin finishes a refresh. Jellyfin otherwise reuses a
downloaded guide for up to an hour, so new programmes could take a while to appear. With this on you do not need a
schedule of your own for Refresh Guide Data.

## Log tab

**Activity**: a live, timestamped list of what the plugin is doing, newest at the bottom, colour-coded by kind:
streams starting, stopping and restarting, ad breaks, stitching (each join between programme and ad pieces, with
how far sound and picture had to be moved), silence fills for pieces with no sound, refreshes, Live TV setup,
warnings and errors. Click a kind above the list to hide or show it. The last 1000 entries are kept in memory (they
start empty when Jellyfin restarts). **Copy** puts the list on the clipboard; **Clear** empties it.

Each refresh also writes its results to the log: channels per region, whether Pluto's category list was read, every
channel that failed its stream check with the reason, the most common problems, and the totals.

With **Show advanced** on, raw **diagnostic samples** from a few failing channels (tokens removed) appear below the
log. Include these when you report a problem.
