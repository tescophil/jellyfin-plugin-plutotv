# Pluto TV for Jellyfin

<p align="center"><img src="assets/logo.png" alt="Jellyfin Pluto TV plugin logo" width="480"></p>

<p align="center"><a href="https://jellywatch.app/hub/pluto-tv"><img src="https://jellywatch.app/hub/pluto-tv/badge.svg" alt="Listed on JellyWatch Hub"></a></p>

A Jellyfin plugin that puts [Pluto TV](https://pluto.tv)'s free live channels into Jellyfin Live TV, and
**checks that each channel is really streaming video** before it shows up.

It replaces the usual workaround of running a separate scraper and/or stream proxy. Just install the plugin and
restart Jellyfin; it fetches and checks your channels by itself and you're done.

![Pluto TV channels in the Jellyfin guide](docs/images/jellyfin-guide.png)

## Why

- Pluto lists hundreds of channels per country, and many of them do not work: they return empty playlists,
  "not available" slates or errors. Importing them blindly gives you a guide full of dead channels.
- Pluto stream links carry a token that expires, so a static M3U file goes stale.
- Keeping a Docker container, its output folder and two Jellyfin imports in sync is fiddly.

## What it does

- **One-click setup.** Install the plugin and restart Jellyfin. The plugin adds its own tuner and guide to
  Jellyfin's Live TV, then its startup task checks your region's channels and loads them into the guide. No URLs to
  copy, no tuner or guide provider to add by hand.
- **Fetches channels and guide data itself** - no Docker container, no files to import.
- **Stream links that never expire.** The playlist points back at the plugin, which opens a fresh Pluto session
  and fetches the real stream each time you tune in.
- **Smooth playback through ad breaks.** Pluto stitches programmes, ads and bumpers together in a way that makes
  Jellyfin freeze. The plugin repackages each stream into one steady feed before Jellyfin sees it, with three video
  modes to suit your server ([details below](#smooth-playback)):
  - **Copy as it is** (default): the picture passes through untouched, almost no CPU.
  - **Re-encode everything to 720p**: one fixed picture size for every channel, moderate CPU.
  - **Re-encode everything to 1080p**: the same at full HD, the most CPU.
- **Subtitles while you watch.** Jellyfin can't show subtitles on live channels itself, so this plugin passes them to
  the [Now and Next](https://github.com/tescophil/jellyfin-plugin-nownext) plugin (1.37 or later), which draws them
  over the picture. It works on every channel where Pluto sends a subtitle track, and pauses during ad breaks, which
  have none. They are only fetched while someone has them on, or the channel is being recorded.
  - **Yellow button** on the remote turns them on and off. They are matched to the picture, and can be shifted earlier
    or later on each device if a TV shows them out of step.
  - **CC badges** show which channels have subtitles, on this plugin's Channels tab and in Now and Next's guide: solid
    once words were seen, dashed when the channel only lists subtitles so far. The channel refresh looks for words,
    and so does watching with subtitles on.
- **Subtitles with your recordings.** When Jellyfin records a channel that has subtitles, the plugin saves them as an
  `.srt` file next to the recording, with the same name, so they show up in Jellyfin like any others. The file appears
  when the recording ends. Several recordings at once each get their own, also on one channel, and whether or not
  someone is watching. It doesn't need Now and Next. Turn it off under **Playback > Save subtitles with recordings**
  (press **Show advanced** first).
- **Health checks.** A scheduled task (at startup and every day at 3am) downloads and decrypts the start of each
  channel's newest video segment and confirms a real video stream is flowing. Channels that keep failing are hidden
  and re-checked every run, so they come back on their own when they start working.
- **All regions, your choice of channels.** It lists the channels of every known Pluto region, but only the ones
  you tick are checked and sent to Jellyfin. Your own region(s) are ticked by default.
- **Channel numbers your way** (Lineup tab, off by default). Without numbers the channels are listed A to Z in
  Jellyfin's guide. Turn them on to choose:
  - **Pluto TV's own channel numbers**, as in Pluto's guide. Each region numbers its channels separately, so when
    two regions' channels share a number, the one from the region listed first keeps it and the others get a
    sub-number, such as 50.1.
  - **Sequential numbers**: 1, 2, 3 and so on over the channels sent to Jellyfin, in alphabetical order.
  - An **offset** added to either scheme, for example 1000 to put Pluto after another tuner's channels.
  - **Your own number for any channel**, typed in the No. column of the Channels tab. It replaces the scheme's
    number, without the offset.
- **You choose when Jellyfin updates.** Ticking channels, typing channel numbers and saving Lineup settings that
  change the channel list (numbering, regions, groups, filters) don't refresh anything by themselves. The Channels
  tab lists the pending changes and highlights **Refresh Channels**. The list clears once Jellyfin has fetched the
  guide, from that button or a scheduled refresh.
- **A Status tab** that opens first and shows what is going on right now (screenshots below):
  - **Counters** for how many people are watching, recordings in progress, scheduled recordings and channels in
    Live TV. Only Pluto channels are counted, so other Live TV sources on the same server don't get mixed in.
  - **Streaming now**: a table of every running Pluto stream with its status, region, how long it has run, the CPU
    used by the plugin to fetch it and by Jellyfin to play it, and for each viewer the user, the device (with app and IP address) and how Jellyfin plays it
    (direct play, direct stream or transcoding, with codecs, resolution and data rate). Under it, a CPU bar shows
    the Pluto streams' share of the machine in blue and the rest of the system in orange (100% means every core is busy).
    The plugin's work inside Jellyfin itself can't be measured on its own, so it is counted in the orange part.
  - **Coming up**: scheduled recordings on Pluto channels, with the programme and episode, channel, time, and
    whether it is a series or a one-off recording, 5 per page.
  - **Channels**: a card for each channel in Live TV with its logo, when it last streamed and how many times it has
    streamed, with search, sorting and pages. Channels streaming now come first, marked *watching* or *recording*.
- **A proper channel manager** on the Channels tab: searchable, sortable, filterable table with logos,
  channel numbers, descriptions, status and checkboxes, totals you can click to filter, and when the last refresh
  ran, with the Refresh Channels button beside it.
- **Active streams at a glance.** A chip at the top of every tab shows how many Pluto streams are running.
- **A live activity log** on the Log tab: timestamped and colour-coded, it shows streams starting and stopping, ad
  breaks, stitching between pieces, silence fills, refreshes and every channel that fails its check.
- **No duplicate channels across plugins.** A shared duplicate check (also in the BBC and Plex TV plugins) leaves
  out a Pluto channel when a higher-priority tuner (by default the BBC plugin) already has a working copy. The order
  is yours to change on the Duplicates tab. A channel Pluto itself lists twice under two names is left out once too.
- **A simple settings page.** Only Status, Channels and Log show by default; **Show advanced** reveals the duplicate
  check, lineup, stream check, playback and data source settings.
- **Better categories** (Movies, Kids, Sports...) from Pluto's own lists, plus manual overrides.
- **Generated icons** with the channel name for channels that have no logo.
- **Configurable data sources**, in case Pluto changes its web addresses.

### Status tab

![Status tab: counters, and Streaming now with eight streams, six watched and two recording](docs/images/status-streaming-now.png)

| Icon | Meaning |
| :---: | --- |
| Green eye | Someone is watching this channel. The row says who, on which device, and how it plays. |
| Red dot | Jellyfin is recording this channel. The row names the programme and when the recording ends. |
| Amber hourglass | Nobody is watching or recording, so the idle guard will stop the stream within about 2 minutes. |

A stream that is both watched and recorded shows the eye and the dot. A channel watched on several devices gets a
row for each viewer.

**Light on CPU.** The screenshot above is from a Jellyfin server on a **Raspberry Pi 4 Model B with 4 GB of RAM**,
running eight Pluto streams at once (six people watching, two of them through Jellyfin transcoding, plus two
recordings) in the default Copy video mode. All eight together use **33% of the Pi's CPU** (each stream's ffmpeg
takes 0 to 11%). That was measured before 1.2.5, so it doesn't include the two transcodes Jellyfin ran itself.

![Status tab: Coming up recordings and the channel cards with last streamed and times streamed](docs/images/status-coming-up.png)

### Channels tab

![Channels tab: totals, last refresh and the channel table filtered to Working channels](docs/images/channels-tab.png)

Each channel is in one of these states:

| Status | Meaning |
| --- | --- |
| **Working** | Ticked, checked, and sent to Jellyfin |
| **Hidden** | Ticked, but failing its stream check, so left out of Jellyfin until it works again |
| **Available** | Not ticked. Pluto lists it, but it is not checked or sent to Jellyfin |
| Pending check / Failing | Short-lived states: ticked but not checked yet, or failed once but not often enough to hide |

## Smooth playback

### Why repackaging is needed

A Pluto TV channel is not one continuous recording. Pluto stitches it together live from separate pieces:
programme chunks, ad clips, "back soon" cards and station bumpers. Jellyfin expects a live channel to behave like
a broadcast, and several things about those joins break it:

- **The clock resets at every join.** Each piece carries its own timestamps, so time jumps (often backwards) at
  every ad break. Jellyfin keeps the original timestamps, so playback freezes on the title card or stutters and stops.
- **Every ad is packaged differently.** Ads use their own encryption keys and their own track ids, which FFmpeg treats
  as brand-new streams it never follows, so playback stopped at the first ad.
- **Some pieces have no sound at all.** Bumpers and some ads carry pictures only. A long stretch of picture with no
  sound makes Jellyfin wait for audio and stall.
- **The picture size changes.** Programmes and bumpers are often 1080p and ads often 720p. Players cope with that,
  but when Jellyfin has to transcode for a device, some hardware encoders (a Raspberry Pi's, for one) jam at the switch.

So each channel link points at the plugin instead. When you tune in, the plugin follows the Pluto stream itself,
decrypts every piece, gives programmes and ads the same track ids, rewrites the timestamps so each piece carries on
exactly where the last one ended (keeping sound and picture in sync), and fills any missing sound with silence.
The result goes through Jellyfin's own bundled FFmpeg, and Jellyfin receives one continuous MPEG-TS feed. FFmpeg
stops as soon as Jellyfin stops reading, and if Pluto's stream stalls the plugin restarts it on a fresh session
without breaking the feed. While a channel can't be played at all, you see its logo and "Sorry, this channel is
temporarily unavailable" instead of a playback error; the plugin keeps trying, and the channel starts by itself when
it is back.

If Jellyfin has to transcode a channel for a player (4K in a browser, say) and the server can't do it in real time, the plugin stops
that transcode and shows the viewer a message. Other viewers and recordings aren't affected.

Every stream is repackaged this way. More in [How it works](docs/how-it-works.md#playing-a-channel).

### The three video modes

The **Video** setting on the *Playback* tab decides what happens to the picture:

| Mode | What it does | CPU cost | When to use it |
| --- | --- | --- | --- |
| **Copy as it is** (default) | Passes the picture through untouched; only the sound is re-encoded | Almost none | Most setups. Your players handle Pluto's size changes themselves |
| **Re-encode everything to 720p** | Scales every piece into one fixed 1280×720 picture at 30 fps | Moderate | Playback freezes at ad breaks while Jellyfin is transcoding, or a low-powered server |
| **Re-encode everything to 1080p** | The same at 1920×1080 | Highest | As above, on a server with power to spare |

The re-encode modes use the hardware encoder set under *Dashboard > Playback > Transcoding* (Intel QSV or VAAPI,
NVENC, V4L2 on a Raspberry Pi, Rockchip, VideoToolbox or AMF). They fall back to software (x264) automatically if
there is none or it fails to start. With a hardware encoder the cost is small; an Intel N100 with Quick Sync handles
it easily. In software it needs a reasonably powerful CPU, and a Raspberry Pi will struggle, especially at 1080p.
Changes apply to streams started after you save.

### Tuner settings

On Jellyfin's M3U tuner for Pluto (*Dashboard > Live TV > Tuner Devices*), leave **Read input at native frame
rate** and **Ignore DTS** unticked. The plugin already sends the stream at real-time speed with clean timestamps,
and with those options on Jellyfin's own FFmpeg can freeze at ad breaks. Channels also start faster without them.

### Ads you may not see

Pluto only fills some ad slots for web-type sessions like the plugin's. Where it has no ad, it shows its own looping
bumper or "back soon" card instead, so you may see those in Jellyfin where the official app shows ads. That is
Pluto's choice, not a fault.

## Programme pictures

**Programme pictures in the guide** (on the Guide tab) is **off** by default. With it off, every programme shows its
channel's logo instead, on a 16:9 card with an even margin, so the guide still looks tidy. On Jellyfin 12, films
also get a tall version of the card, so the logo fits the poster-shaped cards in the Movies list.

Turning it on gives each programme its own picture, but it costs a lot of time and disk space:

- **Refresh Guide is much slower.** Jellyfin downloads and saves a separate copy of every programme's picture each
  time it refreshes the guide. On one Raspberry Pi with a 7-day guide across all of its tuners, Refresh Guide took about **106 minutes**
  with pictures and about **20 minutes** without.
- **The pictures fill up the disk.** Jellyfin keeps every downloaded picture in its metadata folder. On the same
  server they took about **11 GB**.

The channel logos take almost no time and space: the plugin saves each logo once, and Jellyfin uses that one file
for every programme on the channel without downloading anything.

Changing the default only affects new installs. If you already have the plugin, your saved setting stays as it is.

## Requirements

- **Jellyfin 12.x or 10.11.x.** Each release has two builds, one per Jellyfin version, and the plugin repository
  gives your server the right one automatically. Versions ending in `.12` are for Jellyfin 12, `.11` for 10.11.
- Any CPU: x86-64, ARM64 (Raspberry Pi 4/5) and so on. The plugin is a single architecture-neutral .NET file.
- Your Jellyfin server must be able to reach `pluto.tv` and its stream servers.

## Install

The simplest way is to add the plugin repository to Jellyfin:

1. **Dashboard > Plugins > Repositories > +**
2. Name: `Pluto TV`, URL: `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-plutotv/main/manifest.json`
3. **Catalog**, find **Pluto TV**, install, then restart Jellyfin.

**Want the other plugins too?** Use this address instead, in the same place. It lists Pluto TV together with BBC TV, Plex TV, Now and Next, Stream Monitor and WhisperSubs, so one repository covers them all ([jellyfin-plugins](https://github.com/tescophil/jellyfin-plugins)):

```
https://raw.githubusercontent.com/tescophil/jellyfin-plugins/main/manifest.json
```

Manual install and building from source are covered in [docs/installation.md](docs/installation.md).

## Quick start (one click)

1. Install the plugin and restart Jellyfin. The plugin adds its tuner and guide to Live TV by itself; the badge at
   the top of its page says *Added to Live TV*.
2. Wait a few minutes. On startup the plugin's scheduled task (*Refresh Pluto TV channels and check streams*)
   fetches and checks your region's channels, then refreshes Jellyfin's guide, and the channels appear in Live TV.
   There's nothing to click; **Refresh Channels** on the plugin's page is only needed after you change settings.

That's it. Optionally, tick extra channels from other regions on the Channels tab, or use **Show advanced** to
change regions and other settings, then refresh again. If you used a Docker scraper or a stream proxy for Pluto
before, remove its tuner and guide entries so channels don't appear twice.

## Documentation

- [Installation](docs/installation.md) - repository, manual and build-from-source installs, plus first-time setup
- [Configuration](docs/configuration.md) - every setting, tab by tab
- [Maintenance](docs/maintenance.md) - updating, backups, troubleshooting, uninstalling
- [How it works](docs/how-it-works.md) - the pipeline, the checks and the endpoints
- [Releasing](docs/releasing.md) - building, versions, CPU architectures and publishing a release

## Disclaimer

This is an unofficial community project. It is not affiliated with or endorsed by Pluto TV or Paramount. Pluto TV
and its logo are trademarks of their owners. The plugin only reads the same web addresses Pluto's own website uses
to list and play its free channels; it does not remove DRM or bypass any access control. Use it for personal use
and follow Pluto TV's terms of service in your country. Pluto may change its service at any time, which can break
the plugin.

## Licence

[MIT](LICENSE). The generated channel icons use outlines from Liberation Sans Bold (SIL Open Font License 1.1).
