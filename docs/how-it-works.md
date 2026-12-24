# How it works

## The big picture

```
 Pluto TV web services                    Jellyfin server
 ----------------------      +-----------------------------------------------+
 boot.pluto.tv   (session)   |  Pluto TV plugin                              |
 api.pluto.tv    (channels)  |   - PlutoClient   talks to Pluto              |
 service-channels (categories)|   - ChannelStore  channels, health, ticks    |
 stitcher        (streams)   |   - HealthChecker checks each stream          |
        ^                    |   - PlaylistBuilder  M3U + XMLTV              |
        |                    |   - IconGenerator    logos for blank channels |
        |                    |   - API endpoints  /PlutoTV/...               |
        |                    +--------------------+--------------------------+
        |                                         | M3U tuner + XMLTV guide
        |                                         v
        |                                 Jellyfin Live TV  <---  your clients
        +---- fresh stream, repackaged by ffmpeg, when you tune in
```

Jellyfin's Live TV only understands an M3U playlist and an XMLTV guide, each as a URL. The plugin serves both from
Jellyfin itself and fills them with the channels you chose.

## A refresh, step by step

A refresh runs as a Jellyfin scheduled task (startup, every day at 3am, or the button on the Channels tab).

1. **Regions.** The plugin works out which regions to list: yours, plus (optionally) every known region.
2. **Session.** For each region it asks `boot.pluto.tv` for a session, sending the same parameters Pluto's web
   player sends. The response holds a short-lived token and the address of the stream server. To appear in
   another country it sends that region's IP in an `X-Forwarded-For` header.
3. **Categories.** It fetches Pluto's category lists (Movies, Kids, Sports...) first, so a channel's category is
   known before deciding whether it is included.
4. **Selection.** A channel is *included* if you ticked it, or, if you never touched it, if its region is one of
   yours and it passes your exclusion filters.
5. **Channels and guide.** It fetches the channel list with each channel's programme guide, reading it a channel at
   a time as it downloads, and keeps programmes only for included channels. The rest of the guide (Pluto gives about
   12 hours per request) is then fetched for those channels only. A region with no included channels is listed from
   a single request with no guide. If the first request returns nothing it falls back to a simpler list.
6. **Health checks** on the included channels (below).
7. **Results** are stored, and the playlist and guide are rebuilt from the included, non-hidden channels the next
   time Jellyfin asks for them.
8. **Jellyfin's guide.** Unless turned off, the plugin deletes Jellyfin's saved copy of its XMLTV guide (Jellyfin
   keeps one per guide provider for up to an hour, whatever the URL) and starts Jellyfin's *Refresh Guide* task, so
   the new channels and programmes appear straight away. The URLs never change: Jellyfin derives channel ids from
   the tuner URL, so changing it would duplicate every channel.

## Playing a channel

The playlist does not contain Pluto addresses. Each entry points at the plugin:

```
http://your-server:8096/PlutoTV/live/<region>/<channelId>.ts?key=...
```

When a client tunes in, Jellyfin requests that address. The plugin opens (or reuses) a Pluto session for the
region and builds the real stream address with a fresh token. Because the token is created at play time, links
never go stale the way a static M3U file does.

The plugin then follows that stream's playlist itself (`HlsFeeder`). For each new segment it:

1. downloads and decrypts it (programmes, bumpers and every ad use their own AES keys);
2. renames its video and audio tracks to fixed ids, because Pluto's ad clips use different track ids and ffmpeg
   stops following a stream whose ids change (`TsRemapper`);
3. rewrites its timestamps. Every piece Pluto stitches in has its own clock, so at each join (marked in the
   playlist by `#EXT-X-DISCONTINUITY`, or seen as a jump) sound and picture are re-anchored together so the new
   piece starts exactly where the previous one ended;
4. fills missing sound with silent AAC frames. Bumpers and some ads have no audio track, and a long stretch of
   video with no audio makes Jellyfin's side stall waiting for sound.

The result goes into Jellyfin's own ffmpeg, which re-encodes the audio and sends Jellyfin one continuous MPEG-TS
feed (`StreamRemuxer`). The picture is copied as it is, unless **Video when repackaging** is set to 720p or
1080p. Then every piece is scaled into that one fixed size at 30 fps and encoded with Jellyfin's configured hardware
encoder, or x264 if there is none or it fails. That avoids the picture-size switches between 1080p programmes and
720p ads, which can jam a hardware encoder when Jellyfin transcodes. The ffmpeg process stops as soon as Jellyfin
stops reading. If the playlist ends or nothing arrives for 15 seconds, the plugin starts again on a fresh Pluto
session, continuing the timestamps from the last frame it sent.

The plugin keeps **Read input at native frame rate** and **Ignore DTS** off on its M3U tuner (it turns them off
if they are on): it already paces the feed and cleans its timestamps, and with them on Jellyfin's ffmpeg can freeze
at ad breaks.


## The health check

For each included channel the plugin runs these steps and stops at the first failure:

1. **Fresh session.** Every check opens its own Pluto session, so one session is never asked about hundreds of channels.
2. **Master playlist** downloads and is valid HLS.
3. **Media playlist** has segments and is *live*. A finished or empty playlist is how Pluto signals "not available".
4. **Key.** Pluto encrypts most streams with AES-128. The plugin downloads the key.
5. **Newest segment.** It downloads the first 64 KB of the newest segment, decrypts it, and reads the MPEG-TS
   structure (the program tables) to confirm there is a video stream and that video packets are present.
   Audio-only or empty segments fail.
6. **ffmpeg** (optional, off by default).

An empty playlist, a timeout, a network error or an HTTP 5xx is retried once on a new session after two seconds,
because Pluto sometimes answers a working channel with an empty playlist and serves it normally a minute later.

### Hiding channels

A channel is **Hidden** after *N* failed checks in a row (default 2). Playlists that are empty or finished, and
404/410 responses, count as definite failures and hide immediately. A single success clears the count.
Hidden channels are still checked every run.

### Safety net

If most of a run's failures look like trouble on your side (network errors, timeouts, HTTP 401/403/429 on more
than half of the checks), the run's results are **not applied** and the Log tab explains why. Nothing gets hidden
because of a bad connection. Similarly, if the optional ffmpeg check fails on nearly every channel that passed
the other checks, its result is ignored.

## Icons and categories

- **Logos.** Pluto sometimes gives a placeholder address (`.../missing.png`) for channels without a logo. The plugin
  treats that as no logo and draws one: the channel name on one to three lines in white with a soft dark outline,
  as a 250x250 transparent PNG. The text is drawn by the plugin from an embedded font; there is no image library.
- **Categories.** Pluto's per-channel category field is unreliable, so the plugin uses Pluto's category lists
  instead, with your overrides on top.
- **Jellyfin's sections.** Jellyfin fills Movies, Sports, News and For Kids by looking for words among a programme's
  categories. `shared/common/ProgrammeKinds.cs` works out the section from the channel's name and group, the programme's
  genres, its length and Pluto's film marker, and adds `Movie`, `Sports`, `News` or `Kids` only where it belongs. The
  plugin sets its guide entry in Live TV to look for just those words, because Jellyfin's defaults count "documentary"
  as news. Lists you have changed yourself are left alone.

## Endpoints

All under `/PlutoTV/` on your Jellyfin server.

| Endpoint | Access | Purpose |
| --- | --- | --- |
| `playlist.m3u?key=` | access key | The M3U playlist for Jellyfin's tuner |
| `guide.xml?key=` | access key | The XMLTV guide |
| `live/<region>/<id>.ts?key=` | access key | A fresh Pluto stream, repackaged by ffmpeg into continuous MPEG-TS |
| `stream/<region>/<id>.m3u8?key=` | access key | Redirects to a fresh Pluto stream (used when repackaging is off) |
| `icon/<channelKey>.png` | none | Generated logo for a channel |
| `Status`, `Refresh`, `Select`, `Urls`, `Defaults`, `TestSources`, `Register` | Jellyfin administrator | Used by the settings page |

## Security

Jellyfin's Live TV fetches the playlist, guide and streams without logging in, so those three endpoints are
protected by a random **access key** in the URL instead, checked in constant time. The key is created when the
plugin is first used and is part of the tuner and guide URLs the plugin writes into Live TV; treat those URLs as private. Everything
the settings page uses requires a Jellyfin administrator. The icon endpoint is open, but only serves pictures of
channel names. Apart from its own data folder, the only thing the plugin changes is Jellyfin's Live TV settings: at startup, after
a refresh and when its settings are saved, it adds or repairs its own tuner and guide entries. It contacts nothing except Pluto's services.

## Storage

Settings use Jellyfin's normal plugin configuration file. The channel list, health results and your tick choices
live in `state.json` in `plutotv` under Jellyfin's data directory (not the install folder, which changes with every update), written atomically. Guide data is kept only for included channels
to keep it small.

## Source layout

```
Jellyfin.Plugin.PlutoTV/
  Plugin.cs, PluginServiceRegistrator.cs
  Api/PlutoController.cs              endpoints
  ScheduledTasks/RefreshTask.cs       the scheduled task
  Services/PlutoClient.cs             talks to Pluto
  Services/PlutoService.cs            orchestrates a refresh
  Services/HealthChecker.cs           stream checks (HLS, AES-128, MPEG-TS)
  Services/ChannelStore.cs            state, selection, numbering
  Services/PlaylistBuilder.cs         M3U and XMLTV
  ../shared/streaming/                the streaming engine, shared with the Plex TV plugin (HlsFeeder, StreamRemuxer...)
  Services/IconGenerator.cs           generated logos (font in Services/font.bin)
  Configuration/                      settings class and the settings page (configPage.html)
```

## When a browser retries a channel

Browsers can't play MPEG-TS directly, so Jellyfin repackages the channel as HLS with the video copied, which costs very
little. After any playback error, Jellyfin's web player opens the stream again with video copying turned off, and
Jellyfin then re-encodes the video until the channel is closed.

For Pluto channels only, the plugin has the first retry copied again. If the player then fails within a minute, it
can't play the copy, and Jellyfin re-encodes as usual; if it played for longer, it is copied again. Each decision is in
the plugin's log. The code is in `shared/common/CopyOnRetry.cs`.
