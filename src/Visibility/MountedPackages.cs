using System.Text.RegularExpressions;

namespace OSAntiCheat.Visibility;

/// <summary>
/// Which map packages the server process itself holds open — the only place a plugin can see
/// which copy of a map name is loaded. The engine mounts exactly one workshop item for a
/// workshop map and none for a standard one, and tells plugins neither: server_spawn never
/// reaches them and no ConVar carries the item (observed on the live server, 2026-12-20, five
/// maps). But a mounted package is an open file, and Linux lists a process's open files:
/// <c>.../workshop/content/730/&lt;id&gt;/&lt;id&gt;[_NNN].vpk</c> for a workshop map,
/// <c>.../csgo/maps/&lt;map&gt;.vpk</c> for a standard one. That is what IS loaded, not what was
/// asked for. Plain file reads; no engine call.
///
/// The packages are opened during the first seconds of a map, not before OnMapStart (a
/// standard map's file, and one workshop item of four, were not yet open at map start and
/// were at +3 s), so the caller reads again until two readings agree.
/// </summary>
public static partial class MountedPackages
{
    public const string ProcDescriptors = "/proc/self/fd";

    public enum Origin { Unknown, Standard, Workshop }

    /// <summary>What the open packages say about one map name.</summary>
    /// <param name="WorkshopIds">Mounted workshop items (for <see cref="Origin.Workshop"/>).</param>
    public sealed record Identity(Origin Origin, IReadOnlyList<string> WorkshopIds, string Reason)
    {
        /// <summary>Two readings agree when they name the same origin and the same items.</summary>
        public bool SameAs(Identity? other) =>
            other is not null && Origin == other.Origin && WorkshopIds.SequenceEqual(other.WorkshopIds);
    }

    /// <summary>The open .vpk paths of this process, or null where the list cannot be read (not Linux).</summary>
    public static IReadOnlyList<string>? ReadOpenPackages(string descriptorDir = ProcDescriptors)
    {
        try
        {
            if (!Directory.Exists(descriptorDir)) return null;
            var paths = new List<string>();
            foreach (string entry in Directory.EnumerateFileSystemEntries(descriptorDir))
            {
                string? target;
                try { target = new FileInfo(entry).LinkTarget; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; } // closed meanwhile
                if (target is not null && target.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) paths.Add(target);
            }
            return paths;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the identity of <paramref name="mapName"/> off the open packages. Workshop: at
    /// least one workshop item is open and the standard file of this name is not. Standard: no
    /// workshop item is open and <c>maps/&lt;map&gt;.vpk</c> outside the workshop tree is.
    /// Everything else — nothing open yet, both at once, no list — is Unknown, with the reason.
    /// </summary>
    public static Identity Identify(IReadOnlyList<string>? openPackages, string mapName)
    {
        if (openPackages is null)
            return new(Origin.Unknown, [], "the process's open files cannot be listed on this system");

        var ids = new SortedSet<string>(StringComparer.Ordinal);
        bool standardOpen = false;
        foreach (string path in openPackages)
        {
            string unified = path.Replace('\\', '/');
            var workshop = WorkshopItem().Match(unified);
            if (workshop.Success)
            {
                ids.Add(workshop.Groups[1].Value);
                continue;
            }
            // Only the map's own package, directly in a maps folder — not maps/prefabs/...
            var standard = StandardMap().Match(unified);
            if (standard.Success && string.Equals(standard.Groups[1].Value, mapName, StringComparison.OrdinalIgnoreCase))
                standardOpen = true;
        }

        if (ids.Count > 0 && standardOpen)
            return new(Origin.Unknown, [.. ids],
                $"both workshop item {string.Join(", ", ids)} and the standard maps/{mapName}.vpk are open");
        if (ids.Count > 0)
            return new(Origin.Workshop, [.. ids], $"workshop item {string.Join(", ", ids)} is mounted");
        if (standardOpen)
            return new(Origin.Standard, [], $"the standard maps/{mapName}.vpk is open and no workshop item is mounted");
        return new(Origin.Unknown, [], $"neither a workshop item nor maps/{mapName}.vpk is open");
    }

    [GeneratedRegex(@"/workshop/content/\d+/(\d+)/[^/]+\.vpk$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkshopItem();

    [GeneratedRegex(@"/maps/([^/]+?)(?:_dir|_\d{3})?\.vpk$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StandardMap();
}
