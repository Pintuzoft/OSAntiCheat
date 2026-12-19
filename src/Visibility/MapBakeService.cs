namespace OSAntiCheat.Visibility;

/// <summary>
/// Owns the current map's bake for live detection. Loading runs on a background task at
/// map start (a large bake validates in ~100 ms, but the game thread never waits); until
/// it completes — or if no valid bake exists — <see cref="Current"/> stays null and geo
/// gating simply doesn't apply (detectors fall back to spotted-only behaviour, never off).
///
/// The bake's embedded map name must match, and — unless verification is switched off — the
/// bake must also be shown by <see cref="BakeManifest"/> to describe the map files currently on
/// disk. A bake that fails either check is not loaded: stale geometry is not evidence.
/// </summary>
public sealed class MapBakeService
{
    private volatile Bvh8Map? _current;
    private int _generation;

    /// <summary>The validated bake for the active map, or null (missing/invalid/still loading).</summary>
    public Bvh8Map? Current => _current;

    /// <summary>
    /// Kicks off a background load of <c>{bakesDir}/{mapName}.bvh8</c>, replacing whatever was
    /// loaded before. <paramref name="log"/> receives one line describing the outcome.
    /// With <paramref name="requireVerified"/> the bake is used only when the bake manifest in
    /// the same directory confirms its source files are unchanged.
    /// </summary>
    public void LoadFor(string mapName, string bakesDir, Action<string> log, bool requireVerified = true,
        BakeManifest.FileStat? stat = null)
    {
        int generation = Interlocked.Increment(ref _generation);
        _current = null;
        var path = Path.Combine(bakesDir, mapName + ".bvh8");

        Task.Run(() =>
        {
            try
            {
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
                string trust = "unverified: RequireVerifiedBakes is off";
                if (requireVerified)
                {
                    var verdict = BakeManifest.Verify(bakesDir, mapName, bake.SourceCrc32, stat);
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
                        $"source crc 0x{bake.SourceCrc32:x8} ({trust}) — geo gate active");
                }
            }
            catch (Exception exception) when (exception is Bvh8FormatException or IOException)
            {
                log($"bake load failed for '{mapName}': {exception.Message} — geo gate inactive");
            }
        });
    }

    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _current = null;
    }
}
