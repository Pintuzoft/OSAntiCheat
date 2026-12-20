namespace OSAntiCheat.Visibility;

/// <summary>
/// Reads <c>bake-manifest.tsv</c>, written by <c>bake-maps.sh</c>, and answers two questions for
/// the live geo gate.
///
/// <b>Which bake is this map?</b> A map name does not identify a map: the game's own
/// <c>de_nuke</c> and a workshop item's <c>de_nuke</c> are different geometry, and two workshop
/// items ship a summer and a winter <c>de_island</c> under one name. Bakes are therefore kept per
/// identity — <c>standard/&lt;map&gt;.bvh8</c> and <c>workshop/&lt;id&gt;/&lt;map&gt;.bvh8</c> — and
/// <see cref="Select"/> picks the one for the map that is loaded, from the workshop item the
/// server reports. When that cannot be decided, nothing is selected.
///
/// <b>Does it still describe the files on disk?</b> The manifest records the source files a
/// bake was built from (container VPK plus every multipart segment, as
/// <c>name|size|mtime</c>) and the source CRC inside the bake. <see cref="Verify"/> passes only
/// when the row is healthy, its CRC is the loaded bake's CRC, and every recorded source file is
/// still there with the same size and modification time. <c>bake-maps.sh</c> never removes the
/// last valid bake when a rebake fails, and geometry of a map that has since changed is not
/// evidence of anything.
/// </summary>
public static class BakeManifest
{
    public const string FileName = "bake-manifest.tsv";
    private const string Header = "#osac-bake-manifest v3";
    private const string StandardIdentity = "standard";
    private const string WorkshopPrefix = "workshop/";

    /// <summary>Size in bytes and modification time in whole Unix seconds, or null when the file is missing.</summary>
    public delegate (long Size, long MtimeUnix)? FileStat(string path);

    public readonly record struct Verdict(bool Verified, string Reason);

    /// <summary>One identity+map row. <c>Good*</c> and <see cref="BakePath"/> describe the published bake.</summary>
    public sealed record Row(string Identity, string Map, string Status, string Failure,
        string GoodSources, string GoodCrc, string GoodDate, string GoodContainer, string BakePath);

    /// <summary>The row to use, or null with the reason nothing could be chosen.</summary>
    public readonly record struct Selection(Row? Row, string Reason, bool MapKnown);

    /// <summary>Stat a real file the way <c>stat -c '%s|%Y'</c> does.</summary>
    public static (long Size, long MtimeUnix)? StatFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        return (info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
    }

    /// <summary>Rows of the manifest in <paramref name="bakesDir"/>, or null (with why) when there is none to read.</summary>
    public static IReadOnlyList<Row>? Read(string bakesDir, out string error)
    {
        string path = Path.Combine(bakesDir, FileName);
        try
        {
            if (!File.Exists(path))
            {
                error = $"no {FileName} in the bakes directory";
                return null;
            }
            return Parse(File.ReadAllLines(path), out error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"{FileName} could not be read: {exception.Message}";
            return null;
        }
    }

    public static IReadOnlyList<Row>? Parse(IReadOnlyList<string> lines, out string error)
    {
        error = "";
        if (lines.Count == 0 || lines[0].TrimEnd() != Header)
        {
            error = "the bake manifest has an unknown format";
            return null;
        }
        var rows = new List<Row>();
        foreach (string line in lines)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] cells = line.Split('\t');
            if (cells.Length < 13) continue;
            rows.Add(new Row(cells[0], cells[1], cells[2], cells[3], cells[7], cells[8], cells[10], cells[11], cells[12]));
        }
        return rows;
    }

    /// <summary>
    /// Workshop item ids out of what the server reported as the active addon(s): every run of
    /// digits, since several mounted addons arrive as one separated string. Empty for a blank
    /// or non-numeric name — which means "not known", never "a standard map".
    /// </summary>
    public static IReadOnlyList<string> WorkshopIds(string? addonName)
    {
        var ids = new List<string>();
        if (string.IsNullOrWhiteSpace(addonName)) return ids;
        foreach (string token in addonName.Split([',', ';', ' ', '|'], StringSplitOptions.RemoveEmptyEntries))
            if (token.All(char.IsAsciiDigit) && !ids.Contains(token))
                ids.Add(token);
        return ids;
    }

    /// <summary>
    /// Picks the bake for <paramref name="mapName"/>. With active workshop ids the bake must
    /// belong to one of them — a standard bake of the same name is not a substitute. Without,
    /// the name must exist under exactly one identity. Anything else selects nothing.
    /// </summary>
    /// <param name="noAddonMeansStandard">True when "no workshop item" is itself evidence of the
    /// standard map: a recorded demo's header is the full story, and a live server whose open
    /// files show the standard map's own package (<see cref="MountedPackages"/>). A live server
    /// that merely found nothing knows nothing — leave false.</param>
    public static Selection Select(IReadOnlyList<Row> rows, string mapName, IReadOnlyList<string> activeWorkshopIds,
        bool noAddonMeansStandard = false)
    {
        // Every identity the name has on the server counts — baked, failed, never attempted or
        // skipped alike: a variant without a bake is still a map this name could be. Only an
        // "orphan" (its container is gone from the server) cannot be the loaded map.
        var candidates = rows.Where(row => string.Equals(row.Map, mapName, StringComparison.OrdinalIgnoreCase)
            && row.Status != "orphan").ToList();
        if (candidates.Count == 0)
            return new(null, "the map has no entry in the bake manifest", MapKnown: false);
        string all = string.Join(", ", candidates.Select(row => row.Identity));

        if (activeWorkshopIds.Count > 0)
        {
            var mounted = candidates.Where(row => row.Identity.StartsWith(WorkshopPrefix, StringComparison.Ordinal)
                && activeWorkshopIds.Contains(row.Identity[WorkshopPrefix.Length..])).ToList();
            string ids = string.Join(", ", activeWorkshopIds);
            return mounted.Count switch
            {
                1 => new(mounted[0], $"workshop item {mounted[0].Identity[WorkshopPrefix.Length..]} is the one mounted", true),
                0 => new(null, $"workshop item {ids} is mounted, which has no bake of this map (bakes exist for: {all})", true),
                _ => new(null, $"several mounted workshop items hold this map name ({string.Join(", ", mounted.Select(row => row.Identity))})", true),
            };
        }
        if (noAddonMeansStandard)
        {
            var standard = candidates.FirstOrDefault(row => row.Identity == StandardIdentity);
            return standard is not null
                ? new(standard, "no workshop item is mounted, so it is the standard map", true)
                : new(null, $"no workshop item is mounted and there is no standard bake of this map (bakes exist for: {all})", true);
        }
        if (candidates.Count == 1)
            return new(candidates[0], $"{candidates[0].Identity} is the only copy of this map name on the server", true);
        return new(null, $"the map name exists as {all} and which of them is loaded could not be established", true);
    }

    /// <summary>Whether <paramref name="row"/>'s published bake, with this source CRC, still describes the files on disk.</summary>
    public static Verdict Verify(Row row, uint bakeSourceCrc32, FileStat? stat = null)
    {
        stat ??= StatFile;
        switch (row.Status)
        {
            case "ambiguous": return new(false, "two containers of this identity hold different maps under the name");
            case "orphan": return new(false, "the map is no longer in the server's map cache");
            case "unbaked": return new(false, $"this map has not been baked ({row.Failure})");
            // "unlisted": the container is there but did not list its maps this run. The
            // published bake is judged like any other, by whether its sources are unchanged.
        }
        if (row.Status is not ("ok" or "failed" or "unlisted"))
            return new(false, $"unknown manifest status '{row.Status}'");
        if (row.GoodSources == "-" || row.GoodContainer == "-" || row.GoodCrc == "-")
            return new(false, row.Status == "failed"
                ? $"no bake was ever verified for this map (last attempt failed: {row.Failure})"
                : "the manifest entry records no source files");

        if (!TryParseCrc(row.GoodCrc, out uint manifestCrc) || manifestCrc != bakeSourceCrc32)
            return new(false, $"the bake on disk (source crc 0x{bakeSourceCrc32:x8}) is not the one the manifest " +
                              $"describes ({row.GoodCrc})");

        string sourceDir = Path.GetDirectoryName(row.GoodContainer) ?? "";
        foreach (string entry in row.GoodSources.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = entry.Split('|');
            if (parts.Length != 3 || !long.TryParse(parts[1], out long size) || !long.TryParse(parts[2], out long mtime)
                || parts[0].Length == 0 || parts[0] != Path.GetFileName(parts[0]))
                return new(false, "the manifest entry's source list is malformed");
            var now = stat(Path.Combine(sourceDir, parts[0]));
            if (now is null)
                return new(false, $"source file {parts[0]} is gone — the map changed since the bake of {row.GoodDate}");
            if (now.Value.Size != size || now.Value.MtimeUnix != mtime)
                return new(false, $"source file {parts[0]} changed since the bake of {row.GoodDate}" +
                                  (row.Status == "failed" ? $" and the rebake failed ({row.Failure})" : " and no rebake has run"));
        }
        return new(true, $"sources unchanged since the bake of {row.GoodDate}");
    }

    /// <summary>The bake file for <paramref name="row"/> inside <paramref name="bakesDir"/>, or null when the recorded path is not a plain relative path.</summary>
    public static string? BakeFile(string bakesDir, Row row)
    {
        string relative = row.BakePath;
        if (relative == "-" || relative.Length == 0 || Path.IsPathRooted(relative)
            || relative.Split('/', '\\').Any(part => part is ".." or ""))
            return null;
        return Path.Combine(bakesDir, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// The bake for a RECORDED demo, from the map name and workshop ids in its header. Uses the
    /// manifest when the directory has one, else the folders themselves
    /// (<c>workshop/&lt;id&gt;/</c>, <c>standard/</c>), else a flat <c>&lt;map&gt;.bvh8</c> from the old
    /// layout — the last without any identity check, which <paramref name="note"/> says. Source
    /// files are not verified: a demo is analysed away from the server that recorded it.
    /// </summary>
    public static string? FindForDemo(string bakesDir, string mapName, IReadOnlyList<string> workshopIds, out string note)
    {
        var rows = Read(bakesDir, out _);
        if (rows is not null)
        {
            var selection = Select(rows, mapName, workshopIds, noAddonMeansStandard: true);
            if (selection.Row is not null && BakeFile(bakesDir, selection.Row) is { } file && File.Exists(file))
            {
                note = $"{selection.Row.Identity}: {selection.Reason}";
                return file;
            }
            if (selection.MapKnown)
            {
                note = selection.Row is null ? selection.Reason : $"{selection.Row.Identity} has no published bake";
                return null;
            }
        }
        var inFolders = workshopIds
            .Select(id => (Id: id, File: Path.Combine(bakesDir, "workshop", id, mapName + ".bvh8")))
            .Where(candidate => File.Exists(candidate.File)).ToList();
        if (inFolders.Count == 1)
        {
            note = $"workshop/{inFolders[0].Id}: named by the demo header";
            return inFolders[0].File;
        }
        if (workshopIds.Count > 0 && Directory.Exists(Path.Combine(bakesDir, "workshop")))
        {
            note = inFolders.Count == 0
                ? $"the demo names workshop item {string.Join(", ", workshopIds)}, which has no bake of this map"
                : "several workshop items named by the demo hold this map name";
            return null;
        }
        string standard = Path.Combine(bakesDir, StandardIdentity, mapName + ".bvh8");
        if (workshopIds.Count == 0 && File.Exists(standard))
        {
            note = "standard: the demo names no workshop item";
            return standard;
        }
        string flat = Path.Combine(bakesDir, mapName + ".bvh8");
        if (File.Exists(flat))
        {
            note = "flat file from the old layout — identity NOT checked" +
                   (workshopIds.Count > 0 ? $" (the demo is of workshop item {string.Join(", ", workshopIds)})" : "");
            return flat;
        }
        note = "no bake found";
        return null;
    }

    private static bool TryParseCrc(string text, out uint crc)
    {
        crc = 0;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        return uint.TryParse(text, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out crc);
    }
}
