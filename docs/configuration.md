# Configuration

Everything is under **Dashboard > Plugins > Pluto TV**. The **Save** button on any settings tab saves all of them.

Only the **Status**, **Channels** and **Log** tabs show at first; Status is the one that opens. **Show advanced** (at the right of the tab bar) adds the
Duplicates, Lineup, Stream checks, Playback and Sources tabs; the browser remembers your choice.

## Status tab

What the plugin is doing right now. It refreshes itself every 5 seconds.

- **Counters:** Watching (people playing a Pluto channel), Recording (recordings in progress), Scheduled
  (recordings waiting to start) and Channels (Pluto channels in Live TV). Only Pluto channels are counted. Click a
  counter to jump to its section.
- **Streaming now:** one row per running stream (one per viewer when several people watch it): status, region,
  running time, the CPU of every ffmpeg running for it (*feed* is the plugin fetching the channel, *playback* is
  Jellyfin re-encoding or repackaging it for a player), user, device (with the app and IP address), and how Jellyfin plays it
  (direct play, direct stream or transcoding, with codecs, resolution and data rate). The CPU bar under it shows
  the same for all Pluto streams in blue and the rest of the machine in orange, over about the last 10 seconds.
- **Coming up:** scheduled recordings on Pluto channels: programme and episode, channel, when, and *Series* or
  *One-off*. 5 per page by default.
- **Channels:** a card per channel in Live TV with when it last streamed and how many times it has streamed.
  Search, sort by last streamed, times streamed or name, and page through them. Channels streaming now come first.
  The counts are kept in `stream-stats.json` in the plugin's `plutotv` folder under Jellyfin's data directory and start at zero when you first install
  a version that has them (1.1.16).

## Channels tab

The day-to-day channel manager. The totals are at the top, then when the last refresh ran, then a table of every
channel Pluto lists.

- **Refresh Channels** (next to the last refresh line, above the table) starts the same job as the scheduled task,
  with a progress bar. When it finishes, Jellyfin's guide is refreshed too.
- **Totals** (the cards at the top): how many channels are Working, Hidden, Left out (duplicate) and Available. Click one to show
  only those channels.
- The badge at the top right says whether the plugin is in Jellyfin's Live TV. It adds itself at startup.
- **Tick box** (first column): include the channel in the checked and exported lineup. A channel you tick or
  untick by hand stays that way. Channels you have not touched follow your region and exclusion settings.
  Changes are saved straight away but wait for the next refresh: the box above the table lists them as pending
  changes and highlights **Refresh Channels** until Jellyfin has fetched the guide (from that button, a scheduled
  refresh). Nothing refreshes by itself. A newly ticked channel shows as *Pending check* until it has been checked.
- **Include all shown / Exclude all shown / Follow filters for shown**: apply to every channel that matches the
  current table filters (across all pages, not just the visible page). *Follow filters* removes your hand choice
  so the channel goes back to following the settings.
- **No.** (channel number): with channel numbers on (Lineup tab), shows each channel's number in Jellyfin. Type a
  number (such as `12` or `12.1`) to set it by hand; it replaces the numbering scheme's number and the offset is
  not added to it. Clear the box or click ↺ to go back to the scheme's number. Only channels sent to Jellyfin get
  a number. Like the tick boxes, a typed number is listed as a pending change until Jellyfin next fetches the
  guide.
- **Sorting:** click a column heading. **Filtering:** the boxes under the headings. The Status filter starts on
  *Working*.
- **Rows per page** and Prev/Next paginate the list.
- Hover a channel name for Pluto's description of it. **Last problem** shows why a channel is failing or hidden.

## Duplicates tab

Shown with **Show advanced**. Leaves out Pluto TV channels that another tuner in Jellyfin's Live TV already has
working, using the same shared check as the BBC and Plex TV plugins. The other tuners and their channels are only
read, never changed.

| Setting | Default | |
| --- | --- | --- |
| Leave out duplicate channels | on | |
| Priority | `BBC`, `Pluto`, `Plex`, `Samsung` | Highest first, matched against tuner names and addresses. `*` = every other tuner. |
| Only leave a channel out when the other copy works | on | Off: a higher-priority copy always wins. |
| Name matching | Strict | Loose also ignores TV/Channel/The and allows one name to start the other. |
| Also compare programmes to find duplicates under other names | on | Similar name and 70% or more of the programmes the same, at any time: left out. The same name is always a duplicate. Two Pluto TV channels whose names share a word are the same channel when 90% or more of their programmes are the same at the same times: one that works is kept. |
| Always keep / Always leave out | empty | One channel name per line. |

Between tuners, a channel is only left out when a source **higher** in the priority list has a working copy, so with the default
order Pluto TV gives way to the BBC plugin and never to Plex. The list of skipped channels, with the reason for each,
is at the top of the tab. After each check Pluto TV also shares its own stream-check results (in Jellyfin's data
folder, under `livetv-dedupe/`) so lower-priority plugins such as Plex TV can tell whether a Pluto copy works.
Changes apply at the next Refresh Channels.

## Lineup tab

| Setting | What it does |
| --- | --- |
| Your regions | One per line: `code` or `code,ip-address`. These regions are always fetched and their channels are ticked by default. `local` uses the server's own location. For another country use an IP address located there, for example `gb,81.2.69.142`. |
| Also list the channels of every known region | Fetches the other regions too, so you can see and tick their channels (shown as *Available*). A region with nothing ticked costs one request per refresh and no guide is downloaded for it. Switch off to fetch only your own regions. The list of regions is on the *Advanced* tab. |
| Show channel numbers | Off by default: Jellyfin then lists the channels by name, in alphabetical order. On: each channel sent to Jellyfin gets a number, from the scheme below. |
| Use Pluto TV's channel numbers | The numbers Pluto gives its channels in its own guide. Each region has its own numbers, so when channels from more than one region would share a number, the one from the region listed first keeps it and the others get a sub-number (50, 50.1, 50.2). Channels Pluto gives no number to go unnumbered. |
| Sequential channel numbers | Numbers the channels sent to Jellyfin 1, 2, 3 and so on, in alphabetical order. Numbers move when channels are added or hidden. |
| Offset | Added to every number from the scheme (not to numbers set by hand), for example 1000 to put Pluto TV after another tuner's channels. Default 0. |
| Group channels by | Category (Movies, Sports, Kids...) or region. |
| Use Pluto's category lists instead of each channel's own category | Replaces the per-channel category with Pluto's category lists. Recommended. |
| Manual group overrides | One `regex => Group name` per line. The regex is matched against the channel name; the first match wins. Example: `(?i)^(Mayday\|Wildest) => Documentaries`. |
| Exclude groups / Exclude channels | Regexes. Matching channels are not ticked by default (you can still tick them by hand). |

Saving a change to the channel numbers, regions, groups or filters doesn't refresh anything by itself: the change is
listed as pending on the Channels tab until Jellyfin next fetches the guide (Refresh Channels, or a scheduled refresh).

## Guide tab

| Setting | What it does |
| --- | --- |
| Hours of guide data | How much guide data to fetch for ticked channels (1-72, default 48). Pluto gives out about 12 hours per request, so the plugin asks for the guide in 12-hour pieces until it has this many hours. |
| Programme pictures in the guide | On by default. Jellyfin downloads and saves a picture for every new programme each time it refreshes its guide, which is most of Refresh Guide's time on a small server such as a Raspberry Pi. Untick it for a much quicker refresh; the guide then shows channel logos only. The first refresh after unticking updates every programme once, so it is not quicker until the one after. |
| Refresh Jellyfin's guide after each channel refresh | On by default. Deletes Jellyfin's saved copy of the Pluto guide and starts Jellyfin's *Refresh Guide* task whenever the plugin finishes a refresh. Jellyfin otherwise reuses a downloaded guide for up to an hour, so new programmes could take a while to appear. With this on you do not need a schedule of your own for Refresh Guide Data. |

## Stream checks tab

| Setting | What it does |
| --- | --- |
| Check that channels are streaming | Turns the health checks on or off. Off means every ticked channel is exported unchecked. |
| Treat a finished/looping "not available" playlist as a failure | Pluto serves a finished playlist for channels it cannot provide. Leave on. |
| Hide channels that keep failing | Failing channels are left out of Jellyfin. If off, they stay in the lineup. |
| Hide after this many failed checks in a row | Default 2. An empty or missing playlist counts as a definite failure straight away. |
| Channels checked at once | Default 4. Raise carefully; Pluto may rate-limit. |
| Make the first open of each channel fast | On. The check also saves the details Jellyfin needs before it plays a channel. The first check takes a few MB of each channel; after that only new ones and those Jellyfin has cleared out (after 30 days at most). Left to the next check while somebody is watching a Pluto channel. |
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

**Stop transcodes this server can't keep up with** (on): when Jellyfin transcodes a channel for a player and falls more than four seconds
behind real time with the CPU fully used, the plugin stops that transcode and shows the viewer a message. It remembers this until
Jellyfin's transcoding settings change: for a week for pictures larger than 1080p (then for all channels with the same kind of picture), and for an hour for others.
The Log tab says when it happens and how fast the transcode was.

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
