namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Rewrites MPEG-TS so every segment, programme or ad, uses the same two track ids (PIDs).
/// </summary>
/// <remarks>
/// Pluto's ad clips are packaged separately from the programmes and use different PIDs. ffmpeg treats a new PID as
/// a brand-new stream that its output does not follow, so at the first ad the output stops. Here the first video
/// and first audio track of every segment are renamed to fixed PIDs (0x100 and 0x101) under one fixed programme
/// table, and everything else (ID3 metadata, the source tables) is dropped. ffmpeg then sees one steady stream.
/// <para>
/// Timestamps are rewritten too. Each ad clip has its own clock (some start near the 33-bit wrap point, some
/// have audio and video tens of seconds apart), and leaving those for ffmpeg to sort out froze it. Here, whenever
/// a track's timestamps jump by more than a second, that track is re-anchored to carry on one frame after its
/// previous frame. When audio and video jump together they share one shift, so lip sync is kept.
/// </para>
/// </remarks>
public sealed class TsRemapper
{
    public const int VideoPid = 0x100;
    public const int AudioPid = 0x101;
    private const int PmtPid = 0x1000;
    private const int PacketSize = 188;

    private static readonly byte[] VideoTypes = { 0x1B, 0x24, 0x02, 0x10, 0x01 };
    private static readonly byte[] AudioTypes = { 0x0F, 0x11, 0x03, 0x04, 0x81, 0x87 };

    private int _srcPmtPid = -1;
    private int _srcVideoPid = -1;
    private int _srcAudioPid = -1;
    private byte _videoType = 0x1B;
    private byte _audioType = 0x0F;
    private bool _typesKnown;
    private byte _ccVideo = 0x0F;
    private byte _ccAudio = 0x0F;
    private byte _ccPat = 0x0F;
    private byte _ccPmt = 0x0F;
    private bool _tablesDue = true;
    private bool _discontinuity;
    private int _audioPackets;

    // After a join whose sound starts before its picture: sound earlier than this is dropped, so the picture never
    // has to wait (a gap in the picture throws sound and picture apart when Jellyfin copies the video).
    private long? _audioDropBefore;
    private bool _droppingAudio;
    private readonly Clock _videoClock = new(3003, false);
    private readonly Clock _audioClock = new(1920, true);

    public TsRemapper()
    {
        _videoClock.Other = _audioClock;
        _audioClock.Other = _videoClock;
    }

    /// <summary>Number of times a track was re-anchored because its timestamps jumped.</summary>
    public int Realignments => _videoClock.Realignments + _audioClock.Realignments;

    /// <summary>A one-line description of the last segment (source track ids and first timestamps), for logs.</summary>
    public string Describe() =>
        $"source pids v=0x{_srcVideoPid:x} a=0x{_srcAudioPid:x}, "
        + $"video {_videoClock.Describe()}, audio {_audioClock.Describe()}, realignments {Realignments}";

    /// <summary>
    /// Describes the last join (the start of a new piece, such as an ad) if the most recent segment began one,
    /// otherwise null. Used for logs.
    /// </summary>
    public string? LastJoin { get; private set; }

    /// <summary>
    /// How far apart the audio and video tracks had drifted at the last join, in seconds (positive when audio had
    /// run on past video). The join closes the gap, so this is what would have become lasting drift.
    /// </summary>
    public double LastJoinSkew { get; private set; }

    /// <summary>Number of joins (new pieces) seen so far.</summary>
    public int Joins { get; private set; }

    /// <summary>Call before each new segment: its tables are read afresh, and ours are repeated at its start.</summary>
    /// <param name="discontinuity">True when the playlist marks a discontinuity (a new piece, such as an ad) or a
    /// segment was skipped, so both tracks are re-anchored together whatever their timestamps say.</param>
    public void BeginSegment(bool discontinuity = false)
    {
        _discontinuity = discontinuity;
        LastJoin = null;
        _srcPmtPid = -1;
        _srcVideoPid = -1;
        _srcAudioPid = -1;
        _tablesDue = true;
        _videoClock.NewSegment();
        _audioClock.NewSegment();
    }

    /// <summary>Remaps one whole (decrypted) segment and writes the result to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<byte> input, Stream output) => Process(input, ReadOnlySpan<byte>.Empty, output);

    /// <summary>
    /// Remaps one segment whose sound comes as a separate segment (channels with a separate audio rendition):
    /// <paramref name="video"/> and <paramref name="audio"/> cover the same stretch of time and are merged.
    /// </summary>
    /// <param name="audioOnly">True when <paramref name="audio"/> is a whole segment of another quality level (picture
    /// and sound) used only for its sound, because <paramref name="video"/> has none: its picture is ignored.</param>
    public void Process(ReadOnlySpan<byte> video, ReadOnlySpan<byte> audio, Stream output, bool audioOnly = false)
    {
        video = FromSync(video);
        audio = FromSync(audio);
        AnchorIfJoin(video, audio, audioOnly);
        _audioPackets = 0;
        ProcessPackets(video, output, false);

        // Ads on these channels often carry their own sound inside the video segment as well; use only one copy.
        var separate = !audio.IsEmpty && _audioPackets == 0;
        if (separate)
        {
            // The audio segment has its own tables, read afresh.
            _srcPmtPid = -1;
            ProcessPackets(audio, output, audioOnly);
        }

        // A separate sound segment doesn't end exactly where its picture segment does, so only a long shortfall
        // there means sound is really missing.
        FillAudio(output, separate && _audioPackets > 0 ? SeparateSyncLimit : FillThreshold);
    }

    private static ReadOnlySpan<byte> FromSync(ReadOnlySpan<byte> input)
    {
        var start = input.IndexOf((byte)0x47);
        return start < 0 ? ReadOnlySpan<byte>.Empty : input[start..];
    }

    /// <summary>
    /// True when the segment really carries sound: its programme table lists a sound track and that track has at
    /// least one timestamped packet. Some Pluto ads come with picture only, either with no sound track at all (the
    /// ones packaged on the fly from MP4, marked <c>id3(p=clik...)</c>) or with a sound track that holds nothing.
    /// </summary>
    public static bool HasAudioTrack(ReadOnlySpan<byte> segment)
    {
        var probe = new TsRemapper();
        var packet = new byte[PacketSize];
        segment = FromSync(segment);
        var tableRead = false;
        for (var at = 0; at + PacketSize <= segment.Length; at += PacketSize)
        {
            if (segment[at] != 0x47)
            {
                continue;
            }

            segment.Slice(at, PacketSize).CopyTo(packet);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (pid == 0)
            {
                probe.ReadPat(packet);
            }
            else if (pid == probe._srcPmtPid)
            {
                probe.ReadPmt(packet);
                if (!tableRead && (probe._srcVideoPid >= 0 || probe._srcAudioPid >= 0))
                {
                    tableRead = true;
                    if (probe._srcAudioPid < 0)
                    {
                        return false;
                    }
                }
            }
            else if (pid == probe._srcAudioPid && (packet[1] & 0x40) != 0 && TryReadPts(packet, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The segment's earliest video timestamp among its first few frames (90 kHz), or null.</summary>
    public static long? FirstVideoPts(ReadOnlySpan<byte> segment)
    {
        var probe = new TsRemapper();
        var packet = new byte[PacketSize];
        segment = FromSync(segment);
        long? v0 = null;
        var seen = 0;
        for (var at = 0; at + PacketSize <= segment.Length && seen < 8; at += PacketSize)
        {
            if (segment[at] != 0x47)
            {
                continue;
            }

            segment.Slice(at, PacketSize).CopyTo(packet);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (pid == 0)
            {
                probe.ReadPat(packet);
            }
            else if (pid == probe._srcPmtPid)
            {
                probe.ReadPmt(packet);
            }
            else if (pid == probe._srcVideoPid && TryReadPts(packet, out var vp))
            {
                v0 = v0 == null || Clock.Signed(vp - v0.Value) < 0 ? vp : v0;
                seen++;
            }
        }

        return v0;
    }

    private void ProcessPackets(ReadOnlySpan<byte> input, Stream output, bool skipVideo)
    {
        var packet = new byte[PacketSize];
        while (input.Length >= PacketSize)
        {
            if (input[0] != 0x47)
            {
                var next = input[1..].IndexOf((byte)0x47);
                if (next < 0)
                {
                    return;
                }

                input = input[(next + 1)..];
                continue;
            }

            input[..PacketSize].CopyTo(packet);
            input = input[PacketSize..];

            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (pid == 0)
            {
                ReadPat(packet);
                continue;
            }

            if (pid == _srcPmtPid)
            {
                ReadPmt(packet);
                continue;
            }

            int newPid;
            if (pid == _srcVideoPid)
            {
                if (skipVideo)
                {
                    continue;
                }

                newPid = VideoPid;
            }
            else if (pid == _srcAudioPid)
            {
                newPid = AudioPid;
                _audioPackets++;
            }
            else
            {
                continue;
            }

            if (_tablesDue)
            {
                WriteTables(output);
                _tablesDue = false;
            }

            if (newPid == AudioPid && _audioDropBefore is { } dropBefore)
            {
                if ((packet[1] & 0x40) != 0 && TryReadPts(packet, out var rawPts))
                {
                    _droppingAudio = _audioClock.MapRelated(rawPts) < dropBefore;
                    if (_droppingAudio)
                    {
                        _audioClock.Skip(rawPts);
                    }
                    else
                    {
                        _audioDropBefore = null;
                    }
                }

                if (_droppingAudio)
                {
                    continue;
                }
            }

            if (newPid == AudioPid)
            {
                ReadAdtsHeader(packet);
            }

            Retime(packet, newPid == VideoPid ? _videoClock : _audioClock);
            packet[1] = (byte)((packet[1] & 0xE0) | (newPid >> 8));
            packet[2] = (byte)(newPid & 0xFF);
            if ((packet[3] & 0x10) != 0)
            {
                ref var cc = ref newPid == VideoPid ? ref _ccVideo : ref _ccAudio;
                cc = (byte)((cc + 1) & 0x0F);
                packet[3] = (byte)((packet[3] & 0xF0) | cc);
            }

            output.Write(packet);
        }
    }

    /// <summary>
    /// Looks at the segment's first timestamps before rewriting it. When this segment starts a new piece (marked
    /// by the playlist, or because a track's clock jumped), audio and video are re-anchored together: both start
    /// where the later of the two tracks ended, keeping the new piece's own small audio/video offset. Anchoring the
    /// tracks separately would let a piece whose audio is shorter (or missing) than its video push the two tracks
    /// apart for good, which is what put video seconds behind audio after ad breaks.
    /// </summary>
    private void AnchorIfJoin(ReadOnlySpan<byte> input, ReadOnlySpan<byte> extra, bool extraAudioOnly)
    {
        long? v0 = null, a0 = null, vFirst = null;
        var videoPes = 0;
        var separateAudio = false;
        var packet = new byte[PacketSize];
        for (var at = 0; ; at += PacketSize)
        {
            if (at + PacketSize > input.Length || input[at] != 0x47 || (videoPes >= 8 && a0 != null))
            {
                if (extra.IsEmpty || a0 != null)
                {
                    break;
                }

                // Carry on into the separate audio segment, which has its own tables.
                input = extra;
                extra = ReadOnlySpan<byte>.Empty;
                _srcPmtPid = -1;
                separateAudio = true;
                at = -PacketSize;
                continue;
            }

            input.Slice(at, PacketSize).CopyTo(packet);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (pid == 0)
            {
                ReadPat(packet);
            }
            else if (pid == _srcPmtPid)
            {
                ReadPmt(packet);
            }
            else if (pid == _srcVideoPid && !(separateAudio && extraAudioOnly) && TryReadPts(packet, out var vp))
            {
                vFirst ??= vp;
                // B-frames come out of order: the piece starts at the lowest of its first few timestamps.
                v0 = v0 == null || Clock.Signed(vp - v0.Value) < 0 ? vp : v0;
                videoPes++;
            }
            else if (pid == _srcAudioPid && a0 == null && TryReadPts(packet, out var ap))
            {
                a0 = ap;
            }
        }

        // Leave the tables to be read again by the main pass.
        _srcPmtPid = -1;
        _srcVideoPid = -1;
        _srcAudioPid = -1;
        if (v0 == null && a0 == null)
        {
            return;
        }

        var started = _videoClock.Started || _audioClock.Started;
        var join = !started || _discontinuity || (a0 != null && _audioFilled)
                   || (v0 != null && _videoClock.Started && _videoClock.Jumps(vFirst!.Value))
                   || (a0 != null && _audioClock.Started && _audioClock.Jumps(a0.Value))
                   || (v0 != null && !_videoClock.Started)
                   || (a0 != null && !_audioClock.Started);
        if (!join)
        {
            return;
        }

        long target;
        double skew = 0;
        if (!started)
        {
            target = 10 * 90000;
        }
        else
        {
            var vEnd = _videoClock.Started ? _videoClock.End : long.MinValue;
            var aEnd = _audioClock.Started ? _audioClock.End : long.MinValue;
            target = Math.Max(vEnd, aEnd);
            if (_videoClock.Started && _audioClock.Started)
            {
                skew = (aEnd - vEnd) / 90000.0;
            }
        }

        _audioDropBefore = null;
        long vOut = target, aOut = target;
        string offset = "-";
        if (v0 != null && a0 != null)
        {
            var d = Clock.Signed(a0.Value - v0.Value);
            // A separate sound track shares the picture's clock, but its segments don't start exactly with the picture's,
            // so a bigger offset there is real and must be kept, or the sound ends up behind the picture.
            if (Math.Abs(d) <= (separateAudio ? SeparateSyncLimit : SyncLimit))
            {
                // Keep the piece's own offset between its audio and video. When the sound starts first, its lead-in
                // is dropped rather than making the picture wait.
                vOut = target;
                aOut = target + d;
                if (d < 0)
                {
                    _audioDropBefore = target;
                    _droppingAudio = false;
                }
                offset = FormattableString.Invariant($"{d / 90000.0:+0.000;-0.000}s");
            }
            else
            {
                offset = FormattableString.Invariant($"{d / 90000.0:+0.0;-0.0}s, ignored");
            }
        }

        if (a0 != null)
        {
            _audioFilled = false;
        }

        if (v0 != null)
        {
            _videoClock.Anchor(v0.Value, vOut);
        }

        if (a0 != null)
        {
            _audioClock.Anchor(a0.Value, aOut);
        }

        if (started)
        {
            Joins++;
            LastJoinSkew = skew;
            LastJoin = FormattableString.Invariant(
                $"join {Joins}{(_discontinuity ? string.Empty : " (unmarked)")}: tracks had drifted {skew:+0.000;-0.000}s apart, now both resume at {target / 90000.0:0.000}s; new piece {(v0 == null ? "has no video" : a0 == null ? "has no audio" : "audio-video offset " + offset)}");
        }
    }

    private const long SyncLimit = 2 * 90000;

    private const long SeparateSyncLimit = 12 * 90000;

    /// <summary>Audio gaps longer than this are filled with silence.</summary>
    private const long FillThreshold = 90000;

    // Silent AAC-LC frames (1024 samples of digital silence): one channel, and two channels.
    private static readonly byte[] SilentMono = { 0x01, 0x18, 0x20, 0x07 };
    private static readonly byte[] SilentStereo = { 0x21, 0x10, 0x04, 0x60, 0x8C, 0x1C };
    private static readonly int[] AdtsRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

    private int _adtsRateIndex = 3; // 48 kHz until the stream says otherwise
    private int _adtsChannels = 2;
    private bool _audioFilled;

    /// <summary>Seconds of silence written so far in place of missing audio.</summary>
    public double SilenceFilled { get; private set; }

    /// <summary>Remembers the stream's AAC sample rate and channel count, so silence can be made to match it.</summary>
    private void ReadAdtsHeader(byte[] p)
    {
        if ((p[1] & 0x40) == 0)
        {
            return;
        }

        var adaptation = (p[3] >> 4) & 0x3;
        var offset = adaptation == 3 ? 5 + p[4] : 4;
        if (adaptation == 2 || offset + 9 >= PacketSize || p[offset] != 0 || p[offset + 1] != 0 || p[offset + 2] != 1)
        {
            return;
        }

        var at = offset + 9 + p[offset + 8];
        if (at + 4 > PacketSize || p[at] != 0xFF || (p[at + 1] & 0xF0) != 0xF0)
        {
            return;
        }

        var rate = (p[at + 2] >> 2) & 0x0F;
        if (rate < AdtsRates.Length)
        {
            _adtsRateIndex = rate;
        }

        _adtsChannels = ((p[at + 2] & 0x01) << 2) | (p[at + 3] >> 6);
    }

    /// <summary>
    /// Some Pluto pieces (station bumpers, "static" utility clips) have pictures but no sound track at all. A long
    /// stretch of video with no audio makes Jellyfin's side wait for audio and stall, so audio that has fallen
    /// more than a second behind the video is topped up with silent AAC frames.
    /// </summary>
    private void FillAudio(Stream output, long threshold = FillThreshold)
    {
        if (!_videoClock.Started)
        {
            return;
        }

        var videoEnd = _videoClock.End;
        var from = _audioClock.Started ? _audioClock.End : _videoClock.SegmentFirstOut;
        if (videoEnd - from < threshold)
        {
            return;
        }

        var frameTicks = 1024L * 90000 / AdtsRates[_adtsRateIndex];
        var payload = _adtsChannels == 1 ? SilentMono : SilentStereo;
        var channels = _adtsChannels == 1 ? 1 : 2;
        var frameLength = 7 + payload.Length;
        var adts = new byte[frameLength];
        adts[0] = 0xFF;
        adts[1] = 0xF1;
        adts[2] = (byte)((1 << 6) | (_adtsRateIndex << 2) | (channels >> 2)); // AAC-LC
        adts[3] = (byte)(((channels & 3) << 6) | (frameLength >> 11));
        adts[4] = (byte)((frameLength >> 3) & 0xFF);
        adts[5] = (byte)(((frameLength & 7) << 5) | 0x1F);
        adts[6] = 0xFC;
        payload.CopyTo(adts, 7);

        if (_tablesDue)
        {
            WriteTables(output);
            _tablesDue = false;
        }

        var pts = from;
        var packet = new byte[PacketSize];
        var pesLength = 9 + 5 + frameLength;
        while (pts + frameTicks <= videoEnd)
        {
            Array.Fill(packet, (byte)0xFF);
            _ccAudio = (byte)((_ccAudio + 1) & 0x0F);
            packet[0] = 0x47;
            packet[1] = (byte)(0x40 | (AudioPid >> 8));
            packet[2] = (byte)(AudioPid & 0xFF);
            packet[3] = (byte)(0x30 | _ccAudio);
            var afLength = PacketSize - 5 - pesLength;
            packet[4] = (byte)afLength;
            packet[5] = 0x00;
            var at = 5 + afLength;
            packet[at] = 0x00;
            packet[at + 1] = 0x00;
            packet[at + 2] = 0x01;
            packet[at + 3] = 0xC0;
            var len = pesLength - 6;
            packet[at + 4] = (byte)(len >> 8);
            packet[at + 5] = (byte)len;
            packet[at + 6] = 0x80;
            packet[at + 7] = 0x80; // PTS only
            packet[at + 8] = 0x05;
            packet[at + 9] = 0x20;
            WriteTs(packet, at + 9, pts);
            adts.CopyTo(packet, at + 14);
            output.Write(packet);
            pts += frameTicks;
        }

        _audioClock.Filled(pts - frameTicks, frameTicks);
        SilenceFilled += (pts - from) / 90000.0;
        _audioFilled = true;
    }

    private static bool TryReadPts(byte[] p, out long pts)
    {
        pts = 0;
        var adaptation = (p[3] >> 4) & 0x3;
        var offset = 4;
        if ((p[1] & 0x40) == 0 || adaptation == 2)
        {
            return false;
        }

        if (adaptation == 3)
        {
            offset += 1 + p[4];
        }

        if (offset + 14 > PacketSize || p[offset] != 0 || p[offset + 1] != 0 || p[offset + 2] != 1
            || (p[offset + 7] & 0x80) == 0)
        {
            return false;
        }

        pts = ReadTs(p, offset + 9);
        return true;
    }

    private static ReadOnlySpan<byte> Section(byte[] p)
    {
        if ((p[1] & 0x40) == 0)
        {
            return ReadOnlySpan<byte>.Empty; // only single-packet sections are read; Pluto's tables fit in one
        }

        var offset = 4;
        var adaptation = (p[3] >> 4) & 0x3;
        if (adaptation == 2)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (adaptation == 3)
        {
            offset += 1 + p[4];
        }

        if (offset >= PacketSize)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        offset += 1 + p[offset]; // pointer field
        if (offset + 3 > PacketSize)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        var length = ((p[offset + 1] & 0x0F) << 8) | p[offset + 2];
        var end = Math.Min(PacketSize, offset + 3 + length);
        return p.AsSpan(offset, end - offset);
    }

    private void ReadPat(byte[] p)
    {
        var s = Section(p);
        if (s.Length < 12 || s[0] != 0x00)
        {
            return;
        }

        var end = s.Length - 4;
        for (var i = 8; i + 4 <= end; i += 4)
        {
            var program = (s[i] << 8) | s[i + 1];
            if (program != 0)
            {
                _srcPmtPid = ((s[i + 2] & 0x1F) << 8) | s[i + 3];
                return;
            }
        }
    }

    private void ReadPmt(byte[] p)
    {
        var s = Section(p);
        if (s.Length < 16 || s[0] != 0x02)
        {
            return;
        }

        var end = s.Length - 4;
        var i = 12 + (((s[10] & 0x0F) << 8) | s[11]);
        int video = -1, audio = -1;
        byte vType = 0, aType = 0;
        while (i + 5 <= end)
        {
            var type = s[i];
            var pid = ((s[i + 1] & 0x1F) << 8) | s[i + 2];
            var infoLength = ((s[i + 3] & 0x0F) << 8) | s[i + 4];
            if (video < 0 && Array.IndexOf(VideoTypes, type) >= 0)
            {
                video = pid;
                vType = type;
            }
            else if (audio < 0 && Array.IndexOf(AudioTypes, type) >= 0)
            {
                audio = pid;
                aType = type;
            }

            i += 5 + infoLength;
        }

        _srcVideoPid = video;
        _srcAudioPid = audio;
        if (!_typesKnown && video >= 0)
        {
            // The first programme decides the declared stream types; Pluto's ads use the same codecs.
            _videoType = vType;
            if (audio >= 0)
            {
                _audioType = aType;
            }

            _typesKnown = true;
        }
    }

    private void WriteTables(Stream output)
    {
        // PAT: programme 1 -> our PMT.
        var pat = new byte[]
        {
            0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00,
            0x00, 0x01, (byte)(0xE0 | (PmtPid >> 8)), (byte)(PmtPid & 0xFF)
        };
        output.Write(TablePacket(0, pat, ref _ccPat));

        // PMT: programme 1, PCR on the video track, one video and one audio track.
        var pmt = new byte[]
        {
            0x02, 0xB0, 0x17, 0x00, 0x01, 0xC1, 0x00, 0x00,
            (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
            _videoType, (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
            _audioType, (byte)(0xE0 | (AudioPid >> 8)), (byte)(AudioPid & 0xFF), 0xF0, 0x00
        };
        output.Write(TablePacket(PmtPid, pmt, ref _ccPmt));
    }

    private static byte[] TablePacket(int pid, byte[] section, ref byte cc)
    {
        var packet = new byte[PacketSize];
        Array.Fill(packet, (byte)0xFF);
        cc = (byte)((cc + 1) & 0x0F);
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | (pid >> 8));
        packet[2] = (byte)(pid & 0xFF);
        packet[3] = (byte)(0x10 | cc);
        packet[4] = 0x00; // pointer field
        section.CopyTo(packet, 5);
        var crc = Crc32Mpeg(section);
        var at = 5 + section.Length;
        packet[at] = (byte)(crc >> 24);
        packet[at + 1] = (byte)(crc >> 16);
        packet[at + 2] = (byte)(crc >> 8);
        packet[at + 3] = (byte)crc;
        return packet;
    }

    private static void Retime(byte[] p, Clock clock)
    {
        var adaptation = (p[3] >> 4) & 0x3;
        var offset = 4;
        if (adaptation >= 2)
        {
            var afLength = p[4];
            if (afLength >= 7 && (p[5] & 0x10) != 0 && clock.Started)
            {
                // PCR: 33-bit base at 90 kHz, then 6 reserved bits and a 9-bit extension.
                long pcr = ((long)p[6] << 25) | ((long)p[7] << 17) | ((long)p[8] << 9) | ((long)p[9] << 1) | ((long)p[10] >> 7);
                var outPcr = clock.MapRelated(pcr);
                p[6] = (byte)(outPcr >> 25);
                p[7] = (byte)(outPcr >> 17);
                p[8] = (byte)(outPcr >> 9);
                p[9] = (byte)(outPcr >> 1);
                p[10] = (byte)((p[10] & 0x7F) | (int)((outPcr & 1) << 7));
            }

            offset += 1 + afLength;
            if (adaptation == 2)
            {
                return;
            }
        }

        if ((p[1] & 0x40) == 0 || offset + 14 > PacketSize)
        {
            return;
        }

        if (p[offset] != 0 || p[offset + 1] != 0 || p[offset + 2] != 1)
        {
            return;
        }

        var flags = p[offset + 7];
        if ((flags & 0x80) == 0)
        {
            return;
        }

        var ptsAt = offset + 9;
        var pts = ReadTs(p, ptsAt);
        var (outPts, shiftForDts) = clock.Map(pts);
        WriteTs(p, ptsAt, outPts);
        if ((flags & 0x40) != 0 && ptsAt + 10 <= PacketSize)
        {
            var dts = ReadTs(p, ptsAt + 5);
            WriteTs(p, ptsAt + 5, shiftForDts(dts));
        }
    }

    private static long ReadTs(byte[] p, int at) =>
        (((long)p[at] >> 1) & 0x07) << 30
        | (long)p[at + 1] << 22
        | ((long)p[at + 2] >> 1) << 15
        | (long)p[at + 3] << 7
        | (long)p[at + 4] >> 1;

    private static void WriteTs(byte[] p, int at, long value)
    {
        value &= Clock.Wrap - 1;
        p[at] = (byte)((p[at] & 0xF0) | (int)(((value >> 29) & 0x0E) | 0x01));
        p[at + 1] = (byte)(value >> 22);
        p[at + 2] = (byte)(((value >> 14) & 0xFE) | 0x01);
        p[at + 3] = (byte)(value >> 7);
        p[at + 4] = (byte)(((value << 1) & 0xFE) | 0x01);
    }

    /// <summary>One track's timestamp mapping: source (33-bit, may wrap or jump) to a smooth output clock.</summary>
    private sealed class Clock
    {
        public const long Wrap = 1L << 33;
        private const long JumpLimit = 90000; // a jump over one second is a join, not real time passing
        private const long SyncLimit = 2 * 90000;
        private readonly long _frame;
        private long _step;
        private readonly bool _isAudio;
        private long _lastRaw;
        private long _lastUnwrapped;
        private long _shift;
        private long _maxOut = long.MinValue;
        private bool _realignedThisSegment;

        public Clock(long frameTicks, bool isAudio)
        {
            _frame = frameTicks;
            _isAudio = isAudio;
        }

        public Clock Other { get; set; } = null!;

        public bool Started { get; private set; }

        public int Realignments { get; private set; }

        private long? _segFirstRaw;
        private long _segFirstOut;

        public void NewSegment()
        {
            _realignedThisSegment = false;
            _segFirstRaw = null;
        }

        public string Describe() => _segFirstRaw is { } r
            ? FormattableString.Invariant($"{r / 90000.0:0.000}s->{_segFirstOut / 90000.0:0.000}s")
            : "none";

        /// <summary>Where this track's output ends: its last timestamp plus one frame (or packet) length.</summary>
        public long End => _maxOut + (_isAudio && _step > 0 ? _step : _frame);

        /// <summary>Output time of this track's first timestamp in the current segment.</summary>
        public long SegmentFirstOut => _segFirstRaw == null ? _maxOut : _segFirstOut;

        /// <summary>Records that silence was written up to <paramref name="lastOut"/> on this track.</summary>
        public void Filled(long lastOut, long step)
        {
            if (!Started)
            {
                _lastRaw = 0;
                _lastUnwrapped = 0;
                _shift = lastOut;
                Started = true;
            }

            _maxOut = Math.Max(_maxOut, lastOut);
            _step = step;
        }

        /// <summary>True when <paramref name="raw"/> is too far from this track's last timestamp to be a continuation.</summary>
        public bool Jumps(long raw) => Math.Abs(Signed(raw - _lastRaw)) > JumpLimit;

        /// <summary>Starts a new piece: <paramref name="raw"/> maps to <paramref name="output"/>.</summary>
        public void Anchor(long raw, long output)
        {
            _lastRaw = raw;
            _lastUnwrapped = raw;
            _shift = output - raw;
            _realignedThisSegment = true;
            Started = true;
        }

        public static long Signed(long d)
        {
            d %= Wrap;
            if (d >= Wrap / 2)
            {
                d -= Wrap;
            }
            else if (d < -Wrap / 2)
            {
                d += Wrap;
            }

            return d;
        }

        /// <summary>Maps a PTS; also returns the mapping to apply to the same packet's DTS.</summary>
        public (long Out, Func<long, long> Dts) Map(long raw)
        {
            long unwrapped;
            if (!Started)
            {
                unwrapped = raw;
                // Start the output clock at 10 seconds, or in step with the other track if it is already running.
                _shift = (10 * 90000) - raw;
                if (Other.Started)
                {
                    var candidate = Other.MapRelated(raw);
                    if (Math.Abs(candidate - (10 * 90000)) <= 10 * 90000)
                    {
                        _shift = candidate - raw;
                    }
                }

                Started = true;
            }
            else
            {
                var delta = Signed(raw - _lastRaw);
                unwrapped = _lastUnwrapped + delta;
                if (Math.Abs(delta) > JumpLimit)
                {
                    Realign(raw, unwrapped);
                }
                else if (delta > 0 && delta < 45000)
                {
                    _step = delta;
                }
            }

            _lastRaw = raw;
            _lastUnwrapped = unwrapped;
            var output = unwrapped + _shift;
            if (_segFirstRaw == null)
            {
                _segFirstRaw = raw;
                _segFirstOut = output;
            }
            if (output > _maxOut)
            {
                _maxOut = output;
            }

            var ptsUnwrapped = unwrapped;
            var shift = _shift;
            return (output, dts => ptsUnwrapped + Signed(dts - raw) + shift);
        }

        /// <summary>Moves the clock past a timestamp that is dropped rather than written.</summary>
        public void Skip(long raw)
        {
            _lastUnwrapped += Signed(raw - _lastRaw);
            _lastRaw = raw;
        }

        /// <summary>Maps a value on this track's clock (a PCR) without moving the clock.</summary>
        public long MapRelated(long raw) => _lastUnwrapped + Signed(raw - _lastRaw) + _shift;

        private void Realign(long raw, long unwrapped)
        {
            Realignments++;
            var target = _maxOut + _frame;

            // If the other track already jumped in this segment, try its shift: when it lands this track close to
            // where it should be, both moved together and keeping one shift preserves lip sync.
            if (Other._realignedThisSegment && Other.Started)
            {
                var candidate = Other.MapRelated(raw);
                if (Math.Abs(candidate - target) <= SyncLimit)
                {
                    _shift = candidate - unwrapped;
                    _realignedThisSegment = true;
                    return;
                }
            }

            _shift = target - unwrapped;
            _realignedThisSegment = true;
        }
    }

    internal static uint Crc32Mpeg(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }

        return crc;
    }
}
