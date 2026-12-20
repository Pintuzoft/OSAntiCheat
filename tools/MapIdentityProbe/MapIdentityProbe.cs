using System.Globalization;
using System.Reflection;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Events;
using Microsoft.Extensions.Logging;

namespace OSMapProbe;

/// <summary>
/// A diagnostic plugin that only watches and writes log lines: which map the server says it
/// started, what the engine's server_spawn event carries (above all <c>addonname</c>, the
/// workshop item of a workshop map), in which order the two arrive, and every other map
/// identifier the API offers. It changes nothing — every hook returns Continue, no ConVar is
/// set — and it is independent of OSAntiCheat: its own plugin folder, no config, no bakes.
///
/// Every line is prefixed <c>[mapprobe]</c> with a running number, the wall clock to the
/// millisecond and the seconds since the plugin loaded, so the order of events can be read off
/// the log. Grep for <c>[mapprobe]</c>; the lines that answer the question start with
/// <c>VERDICT</c>.
/// </summary>
public sealed class MapIdentityProbe : BasePlugin
{
    public override string ModuleName => "OSMapProbe";
    public override string ModuleVersion => "0.1.2";
    public override string ModuleAuthor => "DreamHealer";
    public override string ModuleDescription => "Logs how the loaded map can be identified (read-only diagnostics)";

    /// <summary>Set to 1 to have the probe run `status` once per map (15 s after map start). Off by default.</summary>
    public FakeConVar<bool> RunStatus { get; } = new("mapprobe_run_status",
        "Run the built-in `status` command once per map so its spawngroup lines land in the console log", false);

    private static readonly string[] ConVarNames =
    [
        "host_workshop_map", "host_workshop_collection", "mapgroup", "nextlevel", "nextmap",
        "game_type", "game_mode", "sv_workshop_allow_other_maps", "tv_enable", "hostname",
    ];

    private static readonly string[] WatchedCommands =
        ["host_workshop_map", "host_workshop_collection", "ds_workshop_changelevel", "changelevel", "map"];

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private int _line;
    private int _spawnEventsTotal;       // server_spawn deliveries since the plugin loaded
    private int _spawnEventsThisMap;     // ... since the last map start
    private int _mapStarts;
    private string? _currentMap;         // from OnMapStart
    private string? _lastSpawnMap;       // from the last server_spawn, null = never delivered
    private string? _lastSpawnAddon;     // null = field was null, "" = field was empty
    private bool _spawnSinceMapEnd;      // a server_spawn arrived since the last OnMapEnd / OnMapStart
    private bool _countedOnPre;          // the pre hook already counted the delivery now in flight
    private bool _spawnSeenBeforeThisMapStart; // a server_spawn naming this map arrived before OnMapStart

    public override void Load(bool hotReload)
    {
        Say($"loaded v{ModuleVersion}, hotReload={hotReload}. Read-only: logs map identity, changes nothing.");
        if (hotReload)
            Say("NOTE: loaded while a map is running — no server_spawn can have been seen for it. Change map to test.");
        Say($"at load: Server.MapName={Quote(Try(() => Server.MapName))} GameDirectory={Quote(Try(() => Server.GameDirectory))}");

        RegisterListener<Listeners.OnMapStart>(OnMapStart);
        RegisterListener<Listeners.OnMapEnd>(() =>
        {
            Say($"OnMapEnd (map was {Quote(_currentMap)})");
            _spawnSinceMapEnd = false;
        });

        // server_spawn in both hook modes: if only one of them ever fires, the log shows which.
        RegisterEventHandler<EventServerSpawn>((e, _) => OnServerSpawn(e, "pre"), HookMode.Pre);
        RegisterEventHandler<EventServerSpawn>((e, _) => OnServerSpawn(e, "post"));

        // Every other event that names a map or marks a map change, with all its fields.
        Watch<EventGameNewmap>();
        Watch<EventGameInit>();
        Watch<EventMapTransition>();
        Watch<EventMapShutdown>();
        Watch<EventNextlevelChanged>();
        Watch<EventBeginNewMatch>();
        Watch<EventRoundAnnounceWarmup>();
        Watch<EventHltvStatus>();

        // What was ASKED for. A requested map is not proof of the map that loaded, but it shows
        // whether the request and the engine's report agree.
        foreach (string command in WatchedCommands)
        {
            AddCommandListener(command, (_, info) =>
            {
                Say($"command requested: {Quote(Try(() => info.GetCommandString))}");
                return HookResult.Continue;
            }, HookMode.Pre);
        }
    }

    private void OnMapStart(string mapName)
    {
        _mapStarts++;
        // "Before this map start" means after the previous map ended — the same map name twice
        // in a row (winter, then summer de_island) must not inherit the previous load's event.
        _spawnSeenBeforeThisMapStart = _spawnSinceMapEnd && _lastSpawnMap is not null && SameMap(mapName, _lastSpawnMap);
        _spawnSinceMapEnd = false;
        Say($"OnMapStart #{_mapStarts}: map={Quote(mapName)} Server.MapName={Quote(Try(() => Server.MapName))}");
        Say($"  server_spawn so far: total {_spawnEventsTotal}, since previous map start {_spawnEventsThisMap}; " +
            $"last one: map={Quote(_lastSpawnMap)} addonname={Quote(_lastSpawnAddon)}" +
            (_spawnSeenBeforeThisMapStart ? "  => server_spawn for this map arrived BEFORE OnMapStart" : ""));
        _currentMap = mapName;
        // Events from here on belong to this map; one that already named it is kept in the count.
        _spawnEventsThisMap = _spawnSeenBeforeThisMapStart ? 1 : 0;

        LogConVars();
        LogFiles(mapName);
        LogOpenPackages("at map start");

        // Verdicts after the dust has settled; a late server_spawn would show up between them.
        int start = _mapStarts;
        AddTimer(3f, () =>
        {
            Verdict(start, mapName, "3 s after map start");
            if (start == _mapStarts) LogOpenPackages("3 s after map start");
        });
        AddTimer(15f, () =>
        {
            Verdict(start, mapName, "15 s after map start");
            if (start == _mapStarts) LogOpenPackages("15 s after map start");
            if (start != _mapStarts || !RunStatus.Value) return;
            Say("running `status` — its output (spawngroup lines) follows in the server console log");
            Server.ExecuteCommand("status");
        });
    }

    private HookResult OnServerSpawn(EventServerSpawn e, string mode)
    {
        string? map = TryNull(() => e.Mapname);
        string? addon = TryNull(() => e.Addonname);
        // One delivery is counted once, whichever hook modes fire for it.
        if (mode == "pre") { _spawnEventsTotal++; _spawnEventsThisMap++; _countedOnPre = true; }
        else if (_countedOnPre) _countedOnPre = false;
        else { _spawnEventsTotal++; _spawnEventsThisMap++; }
        _spawnSinceMapEnd = true;
        _lastSpawnMap = map ?? "";
        _lastSpawnAddon = addon;
        Say($"server_spawn ({mode}): mapname={Quote(map)} addonname={Quote(addon)}" +
            (addon is null ? " [field NULL]" : addon.Length == 0 ? " [field EMPTY, length 0]" : $" [length {addon.Length}]") +
            $"  OnMapStart for it {(_currentMap is not null && map is not null && SameMap(_currentMap, map) ? "ALREADY happened" : "not yet")}");
        Say($"  all fields: {Dump(e)}");
        return HookResult.Continue;
    }

    private void Watch<T>() where T : GameEvent
    {
        RegisterEventHandler<T>((e, _) =>
        {
            Say($"event {Try(() => e.EventName)}: {Dump(e)}");
            return HookResult.Continue;
        });
    }

    private void Verdict(int mapStart, string mapName, string when)
    {
        if (mapStart != _mapStarts) return; // the map changed again in the meantime
        string verdict;
        if (_spawnEventsThisMap == 0 || _lastSpawnMap is null || !SameMap(mapName, _lastSpawnMap))
            verdict = _spawnEventsTotal == 0
                ? "NO server_spawn event has been delivered to plugins at all"
                : $"NO server_spawn event delivered for this map (last one named {Quote(_lastSpawnMap)})";
        else if (_lastSpawnAddon is null)
            verdict = "server_spawn delivered, addonname field is NULL";
        else if (_lastSpawnAddon.Length == 0)
            verdict = "server_spawn delivered, addonname field is EMPTY";
        else
        {
            var ids = _lastSpawnAddon.Split([',', ';', ' ', '|'], StringSplitOptions.RemoveEmptyEntries)
                .Where(token => token.All(char.IsAsciiDigit)).ToArray();
            verdict = $"server_spawn delivered, addonname={Quote(_lastSpawnAddon)} => workshop id(s): " +
                      (ids.Length > 0 ? string.Join(", ", ids) : "none recognisable");
        }
        Say($"VERDICT [{when}] map={Quote(mapName)}: {verdict}" +
            $" (order: {(_spawnSeenBeforeThisMapStart ? "server_spawn first, then OnMapStart" : _spawnEventsThisMap > 0 ? "OnMapStart first, then server_spawn" : "n/a")})");
    }

    private void LogConVars()
    {
        foreach (string name in ConVarNames)
        {
            string value = Try(() =>
            {
                var convar = ConVar.Find(name);
                if (convar is null) return "(no such convar)";
                return convar.Type switch
                {
                    ConVarType.Bool => convar.GetPrimitiveValue<bool>().ToString(),
                    ConVarType.Int16 or ConVarType.Int32 => convar.GetPrimitiveValue<int>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.UInt16 or ConVarType.UInt32 => convar.GetPrimitiveValue<uint>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.Int64 => convar.GetPrimitiveValue<long>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.UInt64 => convar.GetPrimitiveValue<ulong>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.Float32 => convar.GetPrimitiveValue<float>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.Float64 => convar.GetPrimitiveValue<double>().ToString(CultureInfo.InvariantCulture),
                    ConVarType.String => Quote(convar.StringValue),
                    _ => $"(type {convar.Type})",
                };
            });
            Say($"  convar {name} = {value}");
        }
    }

    /// <summary>Which copies of this map name the server has on disk — the reason the name alone is not enough.</summary>
    private void LogFiles(string mapName)
    {
        string game = Try(() => Server.GameDirectory);
        if (string.IsNullOrEmpty(game) || game.StartsWith("(error", StringComparison.Ordinal)) return;
        Say("  " + Try(() =>
        {
            string maps = Path.Combine(game, "csgo", "maps");
            bool standard = File.Exists(Path.Combine(maps, mapName + ".vpk")) || File.Exists(Path.Combine(maps, mapName + "_dir.vpk"));
            string workshop = Path.Combine(game, "bin", "linuxsteamrt64", "steamapps", "workshop", "content", "730");
            int items = Directory.Exists(workshop) ? Directory.GetDirectories(workshop).Length : -1;
            return $"on disk: standard copy of {Quote(mapName)} in csgo/maps: {(standard ? "YES" : "no")}; " +
                   $"workshop items installed: {(items < 0 ? "(folder not found at " + workshop + ")" : items.ToString(CultureInfo.InvariantCulture))}";
        }));
    }

    /// <summary>
    /// Which .vpk files the server process itself holds open or mapped, read from /proc (Linux).
    /// The engine reported nothing to plugins on the test server (no server_spawn at all), but a
    /// mounted workshop item is a file the process has open — that is what is loaded, not what
    /// was asked for. Managed file reads only; no engine call.
    /// </summary>
    private void LogOpenPackages(string when)
    {
        Say($"  open packages [{when}]: " + Try(() =>
        {
            if (!Directory.Exists("/proc/self/fd")) return "(no /proc/self/fd — not Linux?)";
            var paths = new SortedSet<string>(StringComparer.Ordinal);
            int descriptors = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                descriptors++;
                string? target = null;
                try { target = new FileInfo(entry).LinkTarget; } catch { /* closed meanwhile */ }
                if (target is not null && target.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) paths.Add("fd " + target);
            }
            try
            {
                foreach (string line in File.ReadLines("/proc/self/maps"))
                {
                    int slash = line.IndexOf('/');
                    if (slash < 0) continue;
                    string mapped = line[slash..].Trim();
                    if (mapped.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) paths.Add("mmap " + mapped);
                }
            }
            catch { /* the fd list alone is still an answer */ }

            var ids = new SortedSet<string>(StringComparer.Ordinal);
            var shown = new List<string>();
            int core = 0;
            foreach (string path in paths)
            {
                var match = System.Text.RegularExpressions.Regex.Match(path, @"/workshop/content/\d+/(\d+)/");
                if (match.Success) ids.Add(match.Groups[1].Value);
                // The game's own pak01/shaders packages say nothing about the map: count, don't list.
                if (match.Success || path.Contains("/maps/", StringComparison.Ordinal)) shown.Add(path);
                else core++;
            }
            return $"{descriptors} descriptors, {paths.Count} .vpk open; workshop ids: " +
                   (ids.Count > 0 ? string.Join(", ", ids) : "NONE") +
                   $"; map/workshop packages: {(shown.Count > 0 ? string.Join(" ; ", shown) : "none")}; other packages: {core}";
        }));
    }

    // ---- helpers --------------------------------------------------------------------------

    private void Say(string text)
    {
        // No engine reads here. Server.TickCount dereferences the engine's global variables
        // without a null check, and they are gone between OnMapEnd and the next map: v0.1.0
        // read the tick for every line and took the server down on its first map change.
        // The running number and the process clock give the order just as well.
        Logger.LogInformation("[mapprobe] #{Line:D4} {Clock} up={Up} | {Text}",
            ++_line, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            _clock.Elapsed.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture), text);
    }

    /// <summary>Every public property of the event with its value, so no field is missed.</summary>
    private static string Dump(GameEvent e)
    {
        var parts = new List<string>();
        foreach (PropertyInfo property in e.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            string value;
            try
            {
                object? raw = property.GetValue(e);
                value = raw is string text ? Quote(text) : raw?.ToString() ?? "null";
            }
            catch (Exception exception)
            {
                value = $"(error: {(exception.InnerException ?? exception).GetType().Name})";
            }
            parts.Add($"{property.Name}={value}");
        }
        return parts.Count == 0 ? "(no fields)" : string.Join(" ", parts);
    }

    // The event may carry a path-like name ("workshop/<id>/de_x"); only the last part is the map.
    private static bool SameMap(string mapName, string reported) =>
        string.Equals(mapName, reported[(reported.LastIndexOfAny(['/', '\\']) + 1)..], StringComparison.OrdinalIgnoreCase);

    private static string Quote(string? text) => text is null ? "null" : $"'{text}'";

    private static string Try(Func<string> read)
    {
        try { return read(); }
        catch (Exception exception) { return $"(error: {exception.GetType().Name})"; }
    }

    private static string? TryNull(Func<string?> read)
    {
        try { return read(); }
        catch { return null; }
    }
}
