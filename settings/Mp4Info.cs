// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;

namespace WrenClip.Settings;

/// <summary>
/// Reads the duration of a video file from its header without decoding it:
/// for MP4 from the mvhd box in moov, for MKV from the Info element (Duration × TimecodeScale).
/// Only header data is read and large blocks are skipped; even with several GB this is done in
/// milliseconds. Fragmented MP4 recordings (duration 0 in the header) return null.
/// </summary>
internal static class Mp4Info
{
    public static TimeSpan? TryGetDuration(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[16];
            long pos = 0, length = fs.Length;

            // Matroska/WebM starts with the EBML marker 1A 45 DF A3
            fs.ReadExactly(head, 0, 4);
            if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3) return ReadMkvDuration(fs);

            while (pos + 8 <= length)
            {
                fs.Position = pos;
                fs.ReadExactly(head, 0, 8);
                ulong size = U32(head, 0);
                string type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
                long headerSize = 8;
                if (size == 1)  // 64-bit size follows
                {
                    fs.ReadExactly(head, 8, 8);
                    size = U64(head, 8);
                    headerSize = 16;
                }
                else if (size == 0)  // Box extends to the end of the file
                {
                    size = (ulong)(length - pos);
                }
                if (size < (ulong)headerSize || size > long.MaxValue) return null;
                if (type == "moov") return ReadMvhd(fs, pos + headerSize, pos + (long)size);
                pos += (long)size;
            }
        }
        catch
        {
            // unreadable or damaged: show no duration
        }
        return null;
    }

    private static TimeSpan? ReadMvhd(FileStream fs, long start, long end)
    {
        var buf = new byte[32];
        long pos = start;
        while (pos + 8 <= end)
        {
            fs.Position = pos;
            fs.ReadExactly(buf, 0, 8);
            ulong size = U32(buf, 0);
            string type = System.Text.Encoding.ASCII.GetString(buf, 4, 4);
            if (size < 8) return null;
            if (type == "mvhd")
            {
                fs.ReadExactly(buf, 0, 32);  // Version/flags + timestamps + timescale + duration
                int version = buf[0];
                ulong timescale, duration;
                if (version == 1)
                {
                    timescale = U32(buf, 20);
                    duration = U64(buf, 24);
                }
                else
                {
                    timescale = U32(buf, 12);
                    duration = U32(buf, 16);
                }
                if (timescale == 0 || duration == 0 || duration == ulong.MaxValue) return null;
                double seconds = (double)duration / timescale;
                return seconds > 0 && seconds < 7 * 24 * 3600 ? TimeSpan.FromSeconds(seconds) : null;
            }
            pos += (long)size;
        }
        return null;
    }

    // ---- Matroska (EBML): Segment → Info → TimecodeScale/Duration

    private const ulong IdSegment = 0x18538067, IdInfo = 0x1549A966, IdTimecodeScale = 0x2AD7B1, IdDuration = 0x4489;

    private static TimeSpan? ReadMkvDuration(FileStream fs)
    {
        long length = fs.Length, pos = 0;
        while (pos < length)  // Skip the EBML header until the segment comes
        {
            if (!ReadElementHeader(fs, pos, out ulong id, out long dataStart, out long dataSize)) return null;
            long end = dataSize < 0 ? length : Math.Min(length, dataStart + dataSize);
            if (id == IdSegment) return ReadMkvSegment(fs, dataStart, end);
            pos = end;
        }
        return null;
    }

    private static TimeSpan? ReadMkvSegment(FileStream fs, long start, long end)
    {
        long pos = start;
        for (int visited = 0; pos < end && visited < 64; visited++)  // Info is right at the start
        {
            if (!ReadElementHeader(fs, pos, out ulong id, out long dataStart, out long dataSize)) return null;
            long elementEnd = dataSize < 0 ? end : Math.Min(end, dataStart + dataSize);
            if (id == IdInfo) return ReadMkvInfo(fs, dataStart, elementEnd);
            pos = elementEnd;
        }
        return null;
    }

    private static TimeSpan? ReadMkvInfo(FileStream fs, long start, long end)
    {
        double scale = 1_000_000;  // Nanoseconds per time unit (default according to the Matroska specification)
        double? duration = null;
        long pos = start;
        while (pos < end)
        {
            if (!ReadElementHeader(fs, pos, out ulong id, out long dataStart, out long dataSize) || dataSize < 0) break;
            // Read only the two required values, skip everything else (title, UID, checksum …)
            if ((id == IdTimecodeScale || id == IdDuration) && dataSize is > 0 and <= 8)
            {
                var data = new byte[dataSize];
                fs.Position = dataStart;
                fs.ReadExactly(data, 0, data.Length);
                if (id == IdTimecodeScale)
                {
                    ulong value = 0;
                    foreach (byte b in data) value = (value << 8) | b;
                    scale = value;
                }
                else if (data.Length == 4 || data.Length == 8)
                {
                    Array.Reverse(data);  // Big endian → little endian
                    duration = data.Length == 4 ? BitConverter.ToSingle(data, 0) : BitConverter.ToDouble(data, 0);
                }
            }
            pos = dataStart + dataSize;
        }
        if (duration is not { } d || d <= 0 || double.IsNaN(d) || double.IsInfinity(d)) return null;
        double seconds = d * scale / 1e9;
        return seconds > 0 && seconds < 7 * 24 * 3600 ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>Reads ID and size of an EBML element; dataSize = -1 means "unknown size".</summary>
    private static bool ReadElementHeader(FileStream fs, long pos, out ulong id, out long dataStart, out long dataSize)
    {
        id = 0;
        dataStart = 0;
        dataSize = 0;
        fs.Position = pos;
        int first = fs.ReadByte();
        if (first <= 0) return false;  // End of file or invalid
        int idLength = LeadingLength(first);
        if (idLength > 4) return false;
        id = (ulong)first;  // the ID keeps its length bit
        for (int i = 1; i < idLength; i++)
        {
            int b = fs.ReadByte();
            if (b < 0) return false;
            id = (id << 8) | (uint)b;
        }

        int sizeByte = fs.ReadByte();
        if (sizeByte <= 0) return false;
        int sizeLength = LeadingLength(sizeByte);
        int mask = 0xFF >> sizeLength;  // Remove the bits of the length marker
        ulong value = (ulong)(sizeByte & mask);
        bool allOnes = value == (ulong)mask;  // all ones = size unknown
        for (int i = 1; i < sizeLength; i++)
        {
            int b = fs.ReadByte();
            if (b < 0) return false;
            value = (value << 8) | (uint)b;
            if (b != 0xFF) allOnes = false;
        }
        dataStart = fs.Position;
        dataSize = allOnes || value > long.MaxValue ? -1 : (long)value;
        return true;
    }

    /// <summary>Length of an EBML number in bytes: position of the first set bit (1…8).</summary>
    private static int LeadingLength(int firstByte)
    {
        int length = 1, mask = 0x80;
        while ((firstByte & mask) == 0 && length <= 8)
        {
            mask >>= 1;
            length++;
        }
        return length;
    }

    private static ulong U32(byte[] b, int o) =>
        ((ulong)b[o] << 24) | ((ulong)b[o + 1] << 16) | ((ulong)b[o + 2] << 8) | b[o + 3];

    private static ulong U64(byte[] b, int o) => (U32(b, o) << 32) | U32(b, o + 4);
}
