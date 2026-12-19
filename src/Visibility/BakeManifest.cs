namespace OSAntiCheat.Visibility;

/// <summary>
/// Answers one question for the live geo gate: does the bake in the bakes directory still
/// describe the map files on disk? The evidence is <c>manifest.v2.tsv</c>, written by
/// <c>bake-maps.sh</c>: per map, the source files the published bake was built from
/// (container VPK plus every multipart segment, as <c>name|size|mtime</c>) and the source
/// CRC inside that bake. A bake is verified only when the manifest row is healthy, its CRC is
/// the loaded bake's CRC, and every recorded source file is still there with the same size
/// and modification time.
///
/// This matters because <c>bake-maps.sh</c> never removes the last valid bake when a rebake
/// fails: after a map update the old <c>.bvh8</c> stays on disk, and geometry of a map that
/// has since changed is not evidence of anything.
/// </summary>
public static class BakeManifest
{
    public const string FileName = "manifest.v2.tsv";
    private const string Header = "#osac-bake-manifest v2";

    /// <summary>Size in bytes and modification time in whole Unix seconds, or null when the file is missing.</summary>
    public delegate (long Size, long MtimeUnix)? FileStat(string path);

    public readonly record struct Verdict(bool Verified, string Reason);

    /// <summary>Stat a real file the way <c>stat -c '%s|%Y'</c> does.</summary>
    public static (long Size, long MtimeUnix)? StatFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
    }

    public static Verdict Verify(string bakesDir, string mapName, uint bakeSourceCrc32, FileStat? stat = null)
    {
        string path = Path.Combine(bakesDir, FileName);
        string[] lines;
        try
        {
            if (!File.Exists(path))
                return new(false, $"no {FileName} in the bakes directory");
            lines = File.ReadAllLines(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"{FileName} could not be read: {exception.Message}");
        }
        return Verify(lines, mapName, bakeSourceCrc32, stat ?? StatFile);
    }

    public static Verdict Verify(IReadOnlyList<string> manifestLines, string mapName, uint bakeSourceCrc32, FileStat stat)
    {
        if (manifestLines.Count == 0 || manifestLines[0].TrimEnd() != Header)
            return new(false, "manifest has an unknown format");

        string[]? row = null;
        foreach (string line in manifestLines)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] cells = line.Split('\t');
            if (cells.Length >= 12 && string.Equals(cells[0], mapName, StringComparison.OrdinalIgnoreCase))
            {
                row = cells;
                break;
            }
        }
        if (row is null)
            return new(false, "the map has no manifest entry");

        string status = row[1], failure = row[2];
        string goodSources = row[7], goodCrc = row[8], goodDate = row[10], goodContainer = row[11];
        if (status is "ambiguous" or "orphan")
            return new(false, status == "ambiguous"
                ? "the map name exists in several containers with different content and none is pinned"
                : "the map is no longer in the server's map cache");
        if (status is not ("ok" or "failed"))
            return new(false, $"unknown manifest status '{status}'");
        if (goodSources == "-" || goodContainer == "-" || goodCrc == "-")
            return new(false, status == "failed"
                ? $"no bake was ever verified for this map (last attempt failed: {failure})"
                : "the manifest entry records no source files");

        if (!TryParseCrc(goodCrc, out uint manifestCrc) || manifestCrc != bakeSourceCrc32)
            return new(false, $"the bake on disk (source crc 0x{bakeSourceCrc32:x8}) is not the one the manifest " +
                              $"describes ({goodCrc})");

        string sourceDir = Path.GetDirectoryName(goodContainer) ?? "";
        foreach (string entry in goodSources.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = entry.Split('|');
            if (parts.Length != 3 || !long.TryParse(parts[1], out long size) || !long.TryParse(parts[2], out long mtime)
                || parts[0].Length == 0 || parts[0] != Path.GetFileName(parts[0]))
                return new(false, "the manifest entry's source list is malformed");
            var now = stat(Path.Combine(sourceDir, parts[0]));
            if (now is null)
                return new(false, $"source file {parts[0]} is gone — the map changed since the bake of {goodDate}");
            if (now.Value.Size != size || now.Value.MtimeUnix != mtime)
                return new(false, $"source file {parts[0]} changed since the bake of {goodDate}" +
                                  (status == "failed" ? $" and the rebake failed ({failure})" : " and no rebake has run"));
        }
        return new(true, $"sources unchanged since the bake of {goodDate}");
    }

    private static bool TryParseCrc(string text, out uint crc)
    {
        crc = 0;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return uint.TryParse(text, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out crc);
    }
}
