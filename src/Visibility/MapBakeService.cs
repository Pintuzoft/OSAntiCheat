namespace OSAntiCheat.Visibility;

/// <summary>
/// Owns the current map's bake for live detection. Loading runs on a background task at
/// map start (a large bake validates in ~100 ms, but the game thread never waits); until
/// it completes — or if no usable bake exists — <see cref="Current"/> stays null and geo
/// gating has nothing to work with; wallhack.track is then silent unless WallhackRequireBake is off.
///
/// A bake is used only when three things hold: <see cref="BakeManifest"/> can say WHICH bake
/// belongs to the loaded map (a name shared by a standard map and a workshop item, or by two
/// workshop items, is not enough on its own), the file's embedded map name matches, and —
/// unless verification is switched off — the manifest shows its source files unchanged. Any
/// doubt leaves the gate inactive and says why: geometry of the wrong map, or of the map's
/// previous version, is not evidence.
/// </summary>
public sealed class MapBakeService
{
    private volatile Bvh8Map? _current;
    private int _generation;

    /// <summary>The validated bake for the active map, or null (missing/unusable/still loading).</summary>
    public Bvh8Map? Current => _current;

    /// <summary>
    /// Kicks off a background load of the bake for <paramref name="mapName"/>, replacing
    /// whatever was loaded before. <paramref name="log"/> receives one line describing the
    /// outcome. <paramref name="activeWorkshopIds"/> are the workshop items found mounted
    /// (empty = not known, unless <paramref name="standardProven"/> says the standard map's own
    /// package is the one that is open). With <paramref name="requireVerified"/> off, source
    /// files are not checked, and a directory without a manifest falls back to the flat
    /// <c>{bakesDir}/{mapName}.bvh8</c> of hand-placed bakes.
    /// </summary>
    public void LoadFor(string mapName, string bakesDir, Action<string> log, bool requireVerified = true,
        IReadOnlyList<string>? activeWorkshopIds = null, BakeManifest.FileStat? stat = null,
        bool standardProven = false)
    {
        int generation = Interlocked.Increment(ref _generation);
        _current = null;
        activeWorkshopIds ??= [];

        Task.Run(() =>
        {
            try
            {
                string path, identity, trust;
                BakeManifest.Row? row = null;
                var rows = BakeManifest.Read(bakesDir, out string manifestError);
                var selection = rows is null ? default : BakeManifest.Select(rows, mapName, activeWorkshopIds, standardProven);
                if (rows is not null && selection.Row is not null)
                {
                    row = selection.Row;
                    identity = $"{row.Identity}: {selection.Reason}";
                    if (BakeManifest.BakeFile(bakesDir, row) is not { } file)
                    {
                        log($"bake for '{mapName}' not used: {row.Identity} ({selection.Reason}) has no published bake" +
                            (row.Status == "failed" ? $" (last attempt failed: {row.Failure})"
                                : row.Status == "unbaked" ? $" ({row.Failure})" : "") +
                            " — geo gate inactive this map");
                        return;
                    }
                    path = file;
                }
                else if (rows is not null && selection.MapKnown)
                {
                    // The manifest knows this map name and still cannot say which bake it is.
                    log($"bake for '{mapName}' not used: {selection.Reason} — geo gate inactive this map");
                    return;
                }
                else if (requireVerified)
                {
                    log($"bake for '{mapName}' NOT TRUSTED: {(rows is null ? manifestError : selection.Reason)}" +
                        " — geo gate inactive this map");
                    return;
                }
                else
                {
                    // Hand-placed bakes: no manifest (or no entry) and verification switched off.
                    path = Path.Combine(bakesDir, mapName + ".bvh8");
                    identity = "flat file, identity not checked";
                }

                if (!File.Exists(path))
                {
                    log($"bake missing for '{mapName}' ({path}) — geo gate inactive this map");
                    return;
                }
                var bake = Bvh8Format.Load(path);
                if (!string.Equals(bake.MapName, mapName, StringComparison.OrdinalIgnoreCase))
                {
                    log($"bake at {path} is for '{bake.MapName}', not '{mapName}' — geo gate inactive");
                    return;
                }
                if (!requireVerified)
                {
                    trust = "unverified: RequireVerifiedBakes is off";
                }
                else
                {
                    var verdict = BakeManifest.Verify(row!, bake.SourceCrc32, stat);
                    if (!verdict.Verified)
                    {
                        log($"bake for '{mapName}' NOT TRUSTED: {verdict.Reason} — geo gate inactive this map");
                        return;
                    }
                    trust = "verified: " + verdict.Reason;
                }
                // A later map change must not let a slow older load overwrite the newer state.
                if (Volatile.Read(ref _generation) == generation)
                {
                    _current = bake;
                    log($"bake loaded for '{mapName}': {bake.TriangleCount:N0} triangles, " +
                        $"source crc 0x{bake.SourceCrc32:x8} ({identity}; {trust}) — geo gate active");
                }
            }
            catch (Exception exception) when (exception is Bvh8FormatException or IOException)
            {
                log($"bake load failed for '{mapName}': {exception.Message} — geo gate inactive");
            }
        });
    }

    /// <summary>
    /// Whether wallhack.track may raise findings right now. With the gate on and a bake
    /// required, only while a bake is loaded: no bake means no wall to have looked through.
    /// </summary>
    public static bool WallFindingsAllowed(bool geoGate, bool requireBake, bool bakeLoaded) =>
        !geoGate || !requireBake || bakeLoaded;

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _current = null;
    }
}
