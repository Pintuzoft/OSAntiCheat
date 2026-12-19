using System.IO.Compression;
using System.Text;

namespace OSAntiCheat.Visibility;

/// <summary>
/// Which map a recorded demo is of: the map name and the mounted addons, straight from the
/// demo's own file header (<c>CDemoFileHeader.map_name</c> / <c>.addons</c>). For a workshop
/// map <c>addons</c> carries the workshop item id, which is what tells two maps with one name
/// apart — the file name of a demo only has the name.
///
/// Reads just the first command of the file (plain or gzip), no demo parser needed.
/// </summary>
public sealed record DemoMapIdentity(string MapName, string Addons)
{
    /// <summary>Workshop item ids named by the header; empty for a standard map.</summary>
    public IReadOnlyList<string> WorkshopIds => BakeManifest.WorkshopIds(Addons);

    public static DemoMapIdentity? TryRead(string demoPath)
    {
        try
        {
            using var file = File.OpenRead(demoPath);
            using Stream stream = demoPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                ? new GZipStream(file, CompressionMode.Decompress)
                : file;
            return TryRead(stream);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static DemoMapIdentity? TryRead(Stream stream)
    {
        // "PBDEMS2\0", two int32 offsets, then commands: varint kind, varint tick, varint size, payload.
        Span<byte> prefix = stackalloc byte[16];
        if (!ReadExactly(stream, prefix) || !prefix[..8].SequenceEqual("PBDEMS2\0"u8))
            return null;
        if (!TryVarint(stream, out ulong kind) || !TryVarint(stream, out _) || !TryVarint(stream, out ulong size))
            return null;
        const ulong fileHeader = 1, compressedFlag = 64;
        if ((kind & ~compressedFlag) != fileHeader || (kind & compressedFlag) != 0 || size > 1 << 20)
            return null; // the header is the first command and is never compressed
        var payload = new byte[size];
        if (!ReadExactly(stream, payload)) return null;

        // CDemoFileHeader: map_name = 5, addons = 10, both length-delimited strings.
        string? map = null;
        string addons = "";
        int position = 0;
        while (position < payload.Length)
        {
            if (!TryVarint(payload, ref position, out ulong tag)) return null;
            int field = (int)(tag >> 3), wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    if (!TryVarint(payload, ref position, out _)) return null;
                    break;
                case 1: position += 8; break;
                case 5: position += 4; break;
                case 2:
                    if (!TryVarint(payload, ref position, out ulong length) || length > (ulong)(payload.Length - position))
                        return null;
                    if (field == 5) map = Encoding.UTF8.GetString(payload, position, (int)length);
                    else if (field == 10) addons = Encoding.UTF8.GetString(payload, position, (int)length);
                    position += (int)length;
                    break;
                default: return null;
            }
        }
        return map is null ? null : new DemoMapIdentity(map, addons);
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static bool TryVarint(Stream stream, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            int b = stream.ReadByte();
            if (b < 0) return false;
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static bool TryVarint(byte[] data, ref int position, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64 && position < data.Length; shift += 7)
        {
            byte b = data[position++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }
}
