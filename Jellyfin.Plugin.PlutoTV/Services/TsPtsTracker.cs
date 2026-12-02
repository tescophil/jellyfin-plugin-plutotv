namespace Jellyfin.Plugin.PlutoTV.Services;

/// <summary>
/// Watches an MPEG-TS byte stream as it passes through and records the first and last video PTS, so a restarted
/// ffmpeg can continue the timestamps exactly where the previous one stopped.
/// </summary>
public sealed class TsPtsTracker
{
    private const int PacketSize = 188;
    private readonly byte[] _carry = new byte[PacketSize];
    private int _carryLength;

    /// <summary>First video PTS seen, in seconds (null until one is seen).</summary>
    public double? FirstSeconds { get; private set; }

    /// <summary>Highest video PTS seen, in seconds (null until one is seen).</summary>
    public double? LastSeconds { get; private set; }

    /// <summary>Seconds of video between the first and last PTS seen.</summary>
    public double Duration => FirstSeconds is { } f && LastSeconds is { } l ? Math.Max(0, l - f) : 0;

    public void Feed(ReadOnlySpan<byte> data)
    {
        if (_carryLength > 0)
        {
            var need = PacketSize - _carryLength;
            if (data.Length < need)
            {
                data.CopyTo(_carry.AsSpan(_carryLength));
                _carryLength += data.Length;
                return;
            }

            data[..need].CopyTo(_carry.AsSpan(_carryLength));
            Packet(_carry);
            data = data[need..];
            _carryLength = 0;
        }

        while (data.Length >= PacketSize)
        {
            if (data[0] != 0x47)
            {
                // Lost sync: skip to the next sync byte.
                var next = data[1..].IndexOf((byte)0x47);
                if (next < 0)
                {
                    return;
                }

                data = data[(next + 1)..];
                continue;
            }

            Packet(data[..PacketSize]);
            data = data[PacketSize..];
        }

        data.CopyTo(_carry);
        _carryLength = data.Length;
    }

    private void Packet(ReadOnlySpan<byte> p)
    {
        if (p[0] != 0x47 || (p[1] & 0x40) == 0)
        {
            return; // not the start of a PES packet
        }

        var adaptation = (p[3] >> 4) & 0x3;
        var offset = 4;
        if (adaptation == 2)
        {
            return; // no payload
        }

        if (adaptation == 3)
        {
            offset += 1 + p[4];
        }

        if (offset + 14 > p.Length)
        {
            return;
        }

        var pes = p[offset..];
        if (pes[0] != 0 || pes[1] != 0 || pes[2] != 1 || pes[3] < 0xE0 || pes[3] > 0xEF)
        {
            return; // not a video PES header
        }

        if ((pes[7] & 0x80) == 0)
        {
            return; // no PTS
        }

        long pts = ((long)(pes[9] >> 1) & 0x07) << 30
                   | (long)pes[10] << 22
                   | ((long)pes[11] >> 1) << 15
                   | (long)pes[12] << 7
                   | (long)pes[13] >> 1;
        var seconds = pts / 90000.0;
        FirstSeconds ??= seconds;
        if (LastSeconds is null || seconds > LastSeconds)
        {
            LastSeconds = seconds;
        }
    }
}
