namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Rewrites MPEG-TS so every segment, programme or ad, uses the same two track ids (PIDs).
/// </summary>
/// <remarks>
/// Pluto's ad clips are packaged separately from the programmes and use different PIDs. ffmpeg treats a new PID as
/// a brand-new stream that its output does not follow, so at the first ad the output stops. Here the first video
/// and first audio track of every segment are renamed to fixed PIDs (0x100 and 0x101) under one fixed programme
/// table, and everything else (ID3 metadata, the source tables) is dropped. ffmpeg then sees one steady stream.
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

    /// <summary>Call before each new segment: its tables are read afresh, and ours are repeated at its start.</summary>
    public void BeginSegment()
    {
        _srcPmtPid = -1;
        _srcVideoPid = -1;
        _srcAudioPid = -1;
        _tablesDue = true;
    }

    /// <summary>Remaps one whole (decrypted) segment and writes the result to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<byte> input, Stream output)
    {
        var start = input.IndexOf((byte)0x47);
        if (start < 0)
        {
            return;
        }

        input = input[start..];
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
                newPid = VideoPid;
            }
            else if (pid == _srcAudioPid)
            {
                newPid = AudioPid;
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

    private static uint Crc32Mpeg(ReadOnlySpan<byte> data)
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
