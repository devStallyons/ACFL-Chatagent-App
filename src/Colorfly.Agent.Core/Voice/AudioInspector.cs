using System.Buffers.Binary;

namespace Colorfly.Agent.Core.Voice;

/// <summary>What the bytes of a clip say about it.</summary>
public sealed record AudioInfo(AudioFormat Format, TimeSpan Duration);

/// <summary>
/// Detects the container by its magic bytes and reads the duration from its header (BR-VOX-E12-02), with managed header
/// parsers and no native binary [DR-0140]. The file name and the declared content type are never looked at. Null when
/// the bytes are none of the five containers or the duration cannot be read: both are <c>unsupported_format</c>.
/// </summary>
public static class AudioInspector
{
    public static AudioInfo? Inspect(ReadOnlySpan<byte> audio)
    {
        try
        {
            if (audio.Length >= 12 && audio[..4].SequenceEqual("RIFF"u8) && audio.Slice(8, 4).SequenceEqual("WAVE"u8))
            {
                return Of(AudioFormat.Wav, Wav(audio));
            }

            if (audio.Length >= 4 && audio[..4].SequenceEqual("OggS"u8))
            {
                return Of(AudioFormat.Ogg, Ogg(audio));
            }

            if (audio.Length >= 4 && audio[..4].SequenceEqual((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
            {
                return Of(AudioFormat.Webm, Webm(audio));
            }

            if (audio.Length >= 8 && audio.Slice(4, 4).SequenceEqual("ftyp"u8))
            {
                return Of(AudioFormat.M4a, Mp4(audio));
            }

            if (audio.Length >= 3 && (audio[..3].SequenceEqual("ID3"u8) || (audio[0] == 0xFF && (audio[1] & 0xE0) == 0xE0)))
            {
                return Of(AudioFormat.Mp3, Mp3(audio));
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // A header that points past the end: a broken file.
        }

        return null;
    }

    private static AudioInfo? Of(AudioFormat format, double? seconds) =>
        seconds is { } value && double.IsFinite(value) && value > 0 && value < 24 * 3600 ? new(format, TimeSpan.FromSeconds(value)) : null;

    // RIFF chunks: "fmt " gives the bytes per second, "data" the length. Other chunks (LIST, JUNK, ...) are skipped.
    private static double? Wav(ReadOnlySpan<byte> audio)
    {
        long byteRate = 0;
        long? dataBytes = null;
        var position = 12;
        while (position + 8 <= audio.Length)
        {
            var id = audio.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(audio.Slice(position + 4, 4));
            var body = position + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > audio.Length)
                {
                    return null;
                }

                var tag = BinaryPrimitives.ReadUInt16LittleEndian(audio.Slice(body, 2));
                if (tag is not (1 or 3 or 0xFFFE))
                {
                    return null; // compressed WAV: not the PCM of DR-0087
                }

                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(audio.Slice(body + 8, 4));
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataBytes = Math.Min(size, audio.Length - body); // a recorder that never finished writes 0 or 0xFFFFFFFF
                if (size == 0 || size == uint.MaxValue)
                {
                    dataBytes = audio.Length - body;
                }

                if (byteRate > 0)
                {
                    break;
                }
            }

            var next = body + (long)size + (size & 1);
            if (next > audio.Length)
            {
                break;
            }

            position = (int)next;
        }

        return byteRate > 0 && dataBytes is { } bytes ? (double)bytes / byteRate : null;
    }

    // Pages: the granule position of the last page of the first stream, in samples of 48 kHz for Opus (less the
    // pre-skip) or of the sample rate for Vorbis.
    private static double? Ogg(ReadOnlySpan<byte> audio)
    {
        int? serial = null;
        double? rate = null;
        long preSkip = 0;
        long lastGranule = -1;
        var position = 0;
        while (position + 27 <= audio.Length && audio.Slice(position, 4).SequenceEqual("OggS"u8))
        {
            var granule = BinaryPrimitives.ReadInt64LittleEndian(audio.Slice(position + 6, 8));
            var pageSerial = BinaryPrimitives.ReadInt32LittleEndian(audio.Slice(position + 14, 4));
            int segments = audio[position + 26];
            if (position + 27 + segments > audio.Length)
            {
                break;
            }

            var payloadLength = 0;
            foreach (var lacing in audio.Slice(position + 27, segments))
            {
                payloadLength += lacing;
            }

            var payload = position + 27 + segments;
            if (serial is null)
            {
                serial = pageSerial;
                var packet = audio[payload..Math.Min(audio.Length, payload + payloadLength)];
                if (packet.Length >= 19 && packet[..8].SequenceEqual("OpusHead"u8))
                {
                    rate = 48_000;
                    preSkip = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10, 2));
                }
                else if (packet.Length >= 16 && packet[0] == 1 && packet.Slice(1, 6).SequenceEqual("vorbis"u8))
                {
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(12, 4));
                }
                else
                {
                    return null;
                }
            }
            else if (pageSerial == serial && granule >= 0)
            {
                lastGranule = granule;
            }

            position = payload + payloadLength;
        }

        return rate is > 0 && lastGranule > preSkip ? (lastGranule - preSkip) / rate.Value : null;
    }

    // EBML read in one pass: the masters Segment, Info, Cluster and BlockGroup are entered, every other element is
    // skipped. Info/Duration when it is there; else the time of the last block, as MediaRecorder writes no duration.
    private static double? Webm(ReadOnlySpan<byte> audio)
    {
        const uint Segment = 0x18538067, Info = 0x1549A966, Cluster = 0x1F43B675, BlockGroup = 0xA0;
        const uint TimecodeScale = 0x2AD7B1, Duration = 0x4489, Timecode = 0xE7, SimpleBlock = 0xA3, Block = 0xA1;
        double scale = 1_000_000; // ns per tick
        double? duration = null;
        long cluster = 0;
        long lastBlock = -1;
        var position = 0;
        while (position < audio.Length)
        {
            if (!TryReadId(audio, ref position, out var id) || !TryReadSize(audio, ref position, out var size, out var unknown))
            {
                break;
            }

            if (id is Segment or Info or Cluster or BlockGroup)
            {
                continue; // the children follow at once
            }

            if (unknown || position + size > audio.Length)
            {
                break;
            }

            var body = audio.Slice(position, (int)size);
            switch (id)
            {
                case TimecodeScale:
                    scale = ReadUnsigned(body);
                    break;
                case Duration when size is 4:
                    duration = BinaryPrimitives.ReadSingleBigEndian(body);
                    break;
                case Duration when size is 8:
                    duration = BinaryPrimitives.ReadDoubleBigEndian(body);
                    break;
                case Timecode:
                    cluster = (long)ReadUnsigned(body);
                    break;
                case SimpleBlock or Block:
                    var inner = 0;
                    if (TryReadSize(body, ref inner, out _, out _) && inner + 2 <= body.Length)
                    {
                        lastBlock = Math.Max(lastBlock, cluster + BinaryPrimitives.ReadInt16BigEndian(body.Slice(inner, 2)));
                    }

                    break;
            }

            position += (int)size;
        }

        if (duration is > 0)
        {
            return duration.Value * scale / 1e9;
        }

        return lastBlock > 0 ? lastBlock * scale / 1e9 : null;
    }

    private static bool TryReadId(ReadOnlySpan<byte> data, ref int position, out uint id)
    {
        id = 0;
        if (position >= data.Length || data[position] == 0)
        {
            return false;
        }

        var length = System.Numerics.BitOperations.LeadingZeroCount((uint)data[position]) - 24 + 1;
        if (length > 4 || position + length > data.Length)
        {
            return false;
        }

        for (var i = 0; i < length; i++)
        {
            id = (id << 8) | data[position + i];
        }

        position += length;
        return true;
    }

    private static bool TryReadSize(ReadOnlySpan<byte> data, ref int position, out long size, out bool unknown)
    {
        size = 0;
        unknown = false;
        if (position >= data.Length || data[position] == 0)
        {
            return false;
        }

        var length = System.Numerics.BitOperations.LeadingZeroCount((uint)data[position]) - 24 + 1;
        if (position + length > data.Length)
        {
            return false;
        }

        size = data[position] & (0xFF >> length);
        var allOnes = size == (0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            size = (size << 8) | data[position + i];
            allOnes &= data[position + i] == 0xFF;
        }

        unknown = allOnes;
        position += length;
        return true;
    }

    private static double ReadUnsigned(ReadOnlySpan<byte> body)
    {
        ulong value = 0;
        foreach (var b in body[..Math.Min(8, body.Length)])
        {
            value = (value << 8) | b;
        }

        return value;
    }

    // ISO BMFF: moov/mvhd has the time scale and the duration.
    private static double? Mp4(ReadOnlySpan<byte> audio)
    {
        var moov = FindBox(audio, "moov"u8);
        if (moov.IsEmpty)
        {
            return null;
        }

        var mvhd = FindBox(moov, "mvhd"u8);
        if (mvhd.Length < 20)
        {
            return null;
        }

        if (mvhd[0] == 1)
        {
            return mvhd.Length < 32 ? null
                : (double)BinaryPrimitives.ReadUInt64BigEndian(mvhd.Slice(24, 8)) / Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(20, 4)));
        }

        var timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(12, 4));
        return timescale == 0 ? null : (double)BinaryPrimitives.ReadUInt32BigEndian(mvhd.Slice(16, 4)) / timescale;
    }

    private static ReadOnlySpan<byte> FindBox(ReadOnlySpan<byte> data, ReadOnlySpan<byte> type)
    {
        var position = 0;
        while (position + 8 <= data.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(position, 4));
            var header = 8;
            if (size == 1)
            {
                if (position + 16 > data.Length)
                {
                    break;
                }

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(position + 8, 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = data.Length - position;
            }

            if (size < header || position + size > data.Length)
            {
                break;
            }

            if (data.Slice(position + 4, 4).SequenceEqual(type))
            {
                return data.Slice(position + header, (int)size - header);
            }

            position += (int)size;
        }

        return [];
    }

    private static readonly int[] Mpeg1Layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Layer3 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    // MPEG audio layer III: after an ID3v2 tag the first frame; a Xing, Info or VBRI header gives the frame count,
    // else the bit rate of the first frame (CBR).
    private static double? Mp3(ReadOnlySpan<byte> audio)
    {
        var position = 0;
        if (audio[..3].SequenceEqual("ID3"u8))
        {
            if (audio.Length < 10)
            {
                return null;
            }

            position = 10 + ((audio[6] & 0x7F) << 21 | (audio[7] & 0x7F) << 14 | (audio[8] & 0x7F) << 7 | (audio[9] & 0x7F)) + ((audio[5] & 0x10) != 0 ? 10 : 0);
        }

        // Some encoders leave a few zero bytes before the first frame.
        var limit = Math.Min(audio.Length - 4, position + 4_096);
        while (position < limit && !(audio[position] == 0xFF && (audio[position + 1] & 0xE0) == 0xE0))
        {
            position++;
        }

        if (position >= limit)
        {
            return null;
        }

        var version = (audio[position + 1] >> 3) & 3; // 0: 2.5, 2: 2, 3: 1
        var layer = (audio[position + 1] >> 1) & 3; // 1: layer III
        var bitrateIndex = audio[position + 2] >> 4;
        var rateIndex = (audio[position + 2] >> 2) & 3;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return null;
        }

        int[] rates = version switch { 3 => [44_100, 48_000, 32_000], 2 => [22_050, 24_000, 16_000], _ => [11_025, 12_000, 8_000] };
        var sampleRate = rates[rateIndex];
        var samplesPerFrame = version == 3 ? 1_152 : 576;
        var mono = audio[position + 3] >> 6 == 3;
        var sideInfo = version == 3 ? (mono ? 17 : 32) : (mono ? 9 : 17);

        var xing = position + 4 + sideInfo;
        if (xing + 12 <= audio.Length && (audio.Slice(xing, 4).SequenceEqual("Xing"u8) || audio.Slice(xing, 4).SequenceEqual("Info"u8))
            && (BinaryPrimitives.ReadUInt32BigEndian(audio.Slice(xing + 4, 4)) & 1) != 0)
        {
            return (double)BinaryPrimitives.ReadUInt32BigEndian(audio.Slice(xing + 8, 4)) * samplesPerFrame / sampleRate;
        }

        var vbri = position + 4 + 32;
        if (vbri + 18 <= audio.Length && audio.Slice(vbri, 4).SequenceEqual("VBRI"u8))
        {
            return (double)BinaryPrimitives.ReadUInt32BigEndian(audio.Slice(vbri + 14, 4)) * samplesPerFrame / sampleRate;
        }

        var bitrate = (version == 3 ? Mpeg1Layer3 : Mpeg2Layer3)[bitrateIndex] * 1_000;
        var end = audio.Length >= 128 && audio[^128..^125].SequenceEqual("TAG"u8) ? audio.Length - 128 : audio.Length;
        return (end - position) * 8.0 / bitrate;
    }
}
