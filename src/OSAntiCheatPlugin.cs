using System.Numerics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using OSAntiCheat.Config;
using OSAntiCheat.Detection;
using OSAntiCheat.Detection.Detectors;
using OSAntiCheat.Model;
using OSAntiCheat.Tracking;
using OSAntiCheat.Visibility;

namespace OSAntiCheat;

/// <summary>
/// Entry point for the OSAntiCheat CounterStrikeSharp plugin.
///
/// Server-side, heuristic anticheat: we only observe what the server sees (positions,
/// view angles, shots, timing). Detectors measure independent axes; the fusion engine
/// triangulates them into a per-player suspicion score, split into two response tiers:
/// LOGIC-BREACH (beyond-human: spinbot, bone-lock, anti-recoil — auto-action-eligible) and
/// REVIEW (improbable: human-judged, never auto). Auto-action (default: kick + announce) fires
/// ONLY on signals carrying a deterministic edge — spin-hs-kill, fake-pitch, name-churn and
/// blind-hs-burst, each measured-zero for honest players on 321k archive kills + the live
/// deployment — never the probabilistic axes. Every signal logs tick + map + wall-clock so a
/// reviewer can find the demo and the moment. See TODO.md for the roadmap.
/// </summary>
public sealed class OSAntiCheatPlugin : BasePlugin, IPluginConfig<OSAntiCheatConfig>
{
    public override string ModuleName => "OSAntiCheat";
    // Read from the assembly (which gets it from <Version> in the csproj) so the announced version
    // can never drift from the released one again — a hardcoded "0.7.0" here survived two releases
    // and made a correctly deployed 0.9.2 introduce itself as 0.7.0.
    public override string ModuleVersion =>
        typeof(OSAntiCheatPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public override string ModuleAuthor => "DreamHealer";
    public override string ModuleDescription => "Server-side heuristic anticheat for CS2";

    public OSAntiCheatConfig Config { get; set; } = new();

    private readonly TrackingService _tracking = new();
    private AimbotSweepDetector _aimbot = new();
    private TriggerbotDetector _triggerbot = new();
    private SpinbotDetector _spinbot = new();
    private BoneLockDetector _boneLock = new();
    private RecoilDetector _recoil = new();
    private SilentAimDetector _silent = new();
    private AntiAimDetector _antiAim = new();
    private MovementAirGainDetector _airGain = new();
    private SnapDetector _snap = new();
    private NameChangeDetector _nameChange = new();
    private WallhackDetector _wallhack = new();
    private WallhackGazeDetector _wallhackGaze = new();
    private NullTestDetector _nullTest = new();
    private KillBurstDetector _killBurst = new();
    private AimDriftDetector _aimDrift = new();

    private SuspicionEngine _engine = new();
    private AlertSink? _alerts;
    // Chat-only throttle: the engine re-raises tiers on every re-crossing of a decaying score,
    // and admins must not be spammed off the regular chat. The log receives everything.
    private AdminChatThrottle _chatThrottle = new();

    // Geometric LOS gate: current map's CS2FOW bake + per-(observer, enemy) blocking-packet
    // cache so near-stationary pairs skip the BVH descent (see docs/visibility-oracle.md).
    private readonly MapBakeService _bake = new();
    private int _bakeAttempt;        // one identification run per map start; a newer one cancels the older
    private readonly Dictionary<(int Observer, int Enemy), uint> _geoCache = new();

    private readonly Dictionary<int, float> _lastFire = new();
    private readonly Dictionary<string, DetectorKind> _detectorKinds = new(); // detector id -> response class
    private const float BurstWindowSeconds = 0.25f; // shots closer than this count as one burst
    private float _roundStartTime; // server time of the latest round start

    // Config-overlay log lines buffered until Load — OnConfigParsed runs during plugin init and
    // the Logger is not guaranteed to be wired yet.
    private readonly List<(string Message, bool Warn)> _overlayNotes = new();

    /// <summary>
    /// Apply the server-local overlay (<c>OSAntiCheat.local.json</c> next to the generated
    /// config) on top of the parsed config. Schema-bump regeneration rewrites the generated file
    /// with defaults — the owner had to restart, re-pin BakesDir/GeoGate, and restart again every
    /// release. The overlay file is never written by anything, so pinned keys survive: one
    /// deploy, one restart. Any failure falls back to the generated config alone, loudly.
    /// </summary>
    private OSAntiCheatConfig ApplyLocalOverlay(OSAntiCheatConfig config)
    {
        try
        {
            string path = Path.GetFullPath(Path.Combine(
                ModuleDirectory, "..", "..", "configs", "plugins", ModuleName, $"{ModuleName}.local.json"));
            if (!File.Exists(path))
            {
                // Seed from the package: the release zip may carry the server's local.json inside
                // the plugin folder. First load plants it in configs/ — install, restart, done.
                // Copy-once only: an existing configs-side file always wins (it may be hand-edited),
                // and later package updates replacing the plugin-folder seed never touch it again.
                string seed = Path.Combine(ModuleDirectory, $"{ModuleName}.local.json");
                if (!File.Exists(seed)) return config;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(seed, path);
                _overlayNotes.Add(($"config overlay seeded from package: {seed} -> {path}", false));
            }
            config = ConfigOverlay.Apply(config, File.ReadAllText(path), out var applied, out var unknown);
            _overlayNotes.Add(($"config overlay {path}: applied [{string.Join(", ", applied)}]", false));
            if (unknown.Length > 0)
                _overlayNotes.Add(($"config overlay: UNKNOWN keys ignored [{string.Join(", ", unknown)}] — typo?", true));
        }
        catch (Exception ex)
        {
            _overlayNotes.Add(($"config overlay FAILED, running on the generated config alone: {ex.Message}", true));
        }
        return config;
    }

    public void OnConfigParsed(OSAntiCheatConfig config)
    {
        config = ApplyLocalOverlay(config);
        Config = config;
        _engine = new SuspicionEngine(new SuspicionConfig
        {
            WatchThreshold = config.WatchThreshold,
            ReviewThreshold = config.ReviewThreshold,
            DecayTau = config.DecayTau,
            CorroborationWindow = config.CorroborationWindow,
            CorroborationBonus = config.CorroborationBonus,
            CorroborateOnly = config.AimDriftCorroborateOnly
                ? new HashSet<string> { "aim.drift" }
                : new HashSet<string>(),
        });

        // Build detectors with the configured sensitivity so thresholds are tunable per server.
        _aimbot = new AimbotSweepDetector(
            config.AimbotMinViewRateDegPerSec, config.AimbotMinSweepShots, config.AimbotMinSweepHitRate);
        _triggerbot = new TriggerbotDetector(config.TriggerbotHumanFloorMs, config.TriggerbotMinShots);
        _spinbot = new SpinbotDetector(config.SpinbotMinRateDegPerSec, config.SpinbotMinSpinHsKills);
        // (SpinbotMinRateDegPerSec is the per-tick spin floor; the continuous-turn gate is internal.)
        _boneLock = new BoneLockDetector(config.BoneLockSpikeDeg, config.BoneLockMinSpikes, config.BoneLockReacquireDeg);
        _recoil = new RecoilDetector(config.RecoilMaxRatio, config.RecoilMinSprays);
        _silent = new SilentAimDetector(config.SilentAimOffDeg, config.SilentAimMinHits,
            farOffDeg: config.SilentAimFarOffDeg, farMinVictims: config.SilentAimFarMinVictims);
        _antiAim = new AntiAimDetector(config.AntiAimPitchDeg, config.AntiAimJitterDeg, config.AntiAimJitterFlips);
        _airGain = new MovementAirGainDetector(
            config.AirGainMinArcs, config.AirGainSignalMedianGain, config.AirGainSignalMinPeakSpeed,
            config.AirGainEdgeMinArcs, config.AirGainEdgeMedianGain, config.AirGainEdgeMinPeakSpeed);
        _snap = new SnapDetector(config.SnapExactDeg, config.SnapOffFloorDeg, config.SnapMinSnaps);
        _nameChange = new NameChangeDetector(config.NameChangeMinChanges, config.NameChangeWindowSeconds);
        _wallhack = new WallhackDetector(
            config.WallhackMinTrackSeconds, config.WallhackMinEnemyMoveUnits,
            config.WallhackMinBearingChangeDeg, config.WallhackFollowFraction,
            config.WallhackMinBearingRateDegPerSec);
        _wallhackGaze = new WallhackGazeDetector(
            config.WallhackGazeConeDeg, config.WallhackGazeTriggerScore,
            config.WallhackGazeRoundStartMultiplier);
        _nullTest = new NullTestDetector(
            config.NullTestMinObservations, config.NullTestMinZ,
            weight: config.NullTestWeight,
            minPopObservations: config.NullTestMinPopObservations);
        _killBurst = new KillBurstDetector(
            config.KillBurstMinKills, config.KillBurstWindowSeconds, config.KillBurstBlindAfterSeconds);
        _aimDrift = new AimDriftDetector(
            config.AimDriftMinSteps, config.AimDriftMinZ,
            config.AimDriftMinPopSteps, config.AimDriftWeight);
        _chatThrottle = new AdminChatThrottle(config.AdminChatWatchQuietSeconds);
    }

    public override void Load(bool hotReload)
    {
        // A relative LogPath used to resolve against the SERVER's cwd (bin/linuxsteamrt64/) and
        // quietly build an addons/ tree there — the v0.7.0 deploy found the log by accident. A
        // relative path now lands in counterstrikesharp/logs/ next to this plugin, wherever the
        // server was started from; absolute paths are honoured as-is.
        string logPath = Config.LogPath;
        if (!Path.IsPathRooted(logPath))
            logPath = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "logs", Path.GetFileName(logPath)));
        _alerts = new AlertSink(Logger, logPath);
        foreach (var (message, warn) in _overlayNotes)
        {
            if (warn) Logger.LogWarning("{Message}", message);
            else Logger.LogInformation("{Message}", message);
        }
        _overlayNotes.Clear();

        // A generated config keeps the AutoActionEdges it was written with: edges added by later
        // releases stay unarmed until someone edits the file. Say so at every load.
        string[] unarmed = new OSAntiCheatConfig().AutoActionEdges.Except(Config.AutoActionEdges).ToArray();
        if (unarmed.Length > 0)
            Logger.LogWarning("[OSAC] AutoActionEdges in the config lacks default edge(s) [{Edges}] — they will " +
                "be logged as NOT ARMED and never act. Add them to OSAntiCheat.json (or the .local.json overlay) " +
                "unless this is deliberate.", string.Join(", ", unarmed));
        _engine.TierRaised += OnTierRaised;

        // Map each detector to its response class so an alert can be labelled by the highest tier
        // that contributed (a LogicBreach signal makes the whole alert "beyond human").
        foreach (IDetector d in new IDetector[]
                 { _aimbot, _triggerbot, _spinbot, _boneLock, _recoil, _silent, _antiAim, _airGain, _snap, _nameChange, _wallhack, _wallhackGaze, _nullTest, _killBurst, _aimDrift })
            _detectorKinds[d.Id] = d.Kind;

        Logger.LogInformation(
            "OSAntiCheat {Version} loaded (hotReload={HotReload})", ModuleVersion, hotReload);

        // Sample every player's state once per server tick — the data source for all detectors.
        RegisterListener<Listeners.OnTick>(_tracking.OnTick);

        // Shot-triggered detectors: aimbot sweep + triggerbot + bone-lock.
        RegisterEventHandler<EventWeaponFire>(OnWeaponFire);

        // Kill-triggered: the spin+HS signature (a headshot landed mid-spin). Spinbots get banned
        // fast and rarely leave a readable demo, so the LIVE module is the only place to catch them.
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);

        // Hurt-triggered: silent aim (a bullet registered while the view pointed away). Hurt-anchored
        // rather than kill-anchored — a cheater lands many more hurts than kills, so the repetition
        // gate closes in a fraction of the time.
        RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);

        // Spinbot is time-windowed, not shot-triggered; poll it a few times a second.
        AddTimer(0.2f, PollSpinbot, TimerFlags.REPEAT);

        // Wallhack tracking needs finer resolution to follow a moving enemy through geometry.
        AddTimer(0.05f, PollWallhack, TimerFlags.REPEAT);

        // Nick-changer: renaming every round defeats kick-by-name (live capture 2026-08-04) —
        // repeated renames inside the window are a population-measured-zero edge.
        RegisterEventHandler<EventPlayerChangename>((@event, _) =>
        {
            var player = @event.Userid;
            if (!Config.EnableNameChange || player is null || !player.IsValid) return HookResult.Continue;
            if (player.IsBot && !Config.IncludeBots) return HookResult.Continue;
            Report(_nameChange, _nameChange.OnNameChange(player.Slot, Server.CurrentTime));
            return HookResult.Continue;
        });

        // Track round start so the gaze detector can weight the "no legit info yet" window.
        RegisterEventHandler<EventRoundStart>((_, _) =>
        {
            _roundStartTime = Server.CurrentTime;
            return HookResult.Continue;
        });

        // Geometric gate: load the current map's bake in the background at every map change.
        // Missing/invalid bake => no bake loaded; wallhack.track is then silent (WallhackRequireBake).
        RegisterListener<Listeners.OnMapStart>(LoadBakeForMap);
        if (hotReload) LoadBakeForMap(Server.MapName);

        // Diagnostic: confirms on a live server that the sampler reads correct engine data.
        AddCommand("css_osac_debug", "Dump the caller's latest tracked sample", OnDebugCommand);

        // Diagnostic: validates the spotted-system approach for the future wallhack detector.
        // Aim at an enemy (through a wall in an sv_cheats test) and run it to see if the server
        // considers that enemy "spotted" by you.
        AddCommand("css_osac_los", "Report aim error + spotted state to the nearest enemy", OnLosCommand);

        // Drop a player's history when they leave so slots don't leak or get reused stale.
        RegisterEventHandler<EventPlayerDisconnect>((@event, _) =>
        {
            var player = @event.Userid;
            if (player is not null && player.IsValid)
            {
                _tracking.Remove(player.Slot);
                _engine.Remove(player.Slot);
                _aimbot.Remove(player.Slot);
                _triggerbot.Remove(player.Slot);
                _spinbot.Remove(player.Slot);
                _boneLock.Remove(player.Slot);
                _recoil.Remove(player.Slot);
                _silent.Remove(player.Slot);
                _antiAim.Remove(player.Slot);
                _airGain.Remove(player.Slot);
                _snap.Remove(player.Slot);
                _nameChange.Remove(player.Slot);
                _wallhack.Remove(player.Slot);
                _wallhackGaze.Remove(player.Slot);
                _nullTest.Remove(player.Slot);
                _killBurst.Remove(player.Slot);
                _aimDrift.Remove(player.Slot);
                _chatThrottle.Remove(player.Slot);
                _lastFire.Remove(player.Slot);
                int gone = player.Slot;
                foreach (var pair in _geoCache.Keys.Where(k => k.Observer == gone || k.Enemy == gone).ToList())
                    _geoCache.Remove(pair);
            }
            return HookResult.Continue;
        });
    }

    public override void Unload(bool hotReload)
    {
        _engine.TierRaised -= OnTierRaised;
        _tracking.Reset();
        _engine.Reset();
        Logger.LogInformation("OSAntiCheat {Version} unloaded", ModuleVersion);
    }

    private HookResult OnWeaponFire(EventWeaponFire @event, GameEventInfo info)
    {
        var shooter = @event.Userid;
        // Skip bots: they aren't cheaters and their instant server-driven aim trips these constantly.
        // (IncludeBots can re-enable them as subjects for quick pipeline testing.)
        if (shooter is null || !shooter.IsValid) return HookResult.Continue;
        if (shooter.IsBot && !Config.IncludeBots) return HookResult.Continue;

        var shooterTracker = _tracking.For(shooter.Slot);
        if (shooterTracker is null) return HookResult.Continue;

        var enemies = EnemyTrackersOf(shooter);
        if (enemies.Count == 0) return HookResult.Continue;

        float now = Server.CurrentTime;

        // Spray gating: only the first shot of a burst has a meaningful "reaction". Later shots
        // in continuous fire coincide with crossings by chance and look like triggerbots.
        bool burstContinuation =
            _lastFire.TryGetValue(shooter.Slot, out float last) && now - last < BurstWindowSeconds;
        _lastFire[shooter.Slot] = now;

        // Both want the burst's first shot only. The sweep detector needs it because a spray's
        // later bullets aren't fresh decisions - the trigger was already held when the crosshair
        // crossed someone - and counting each one would read a single pull as many.
        if (Config.EnableAimbot && !burstContinuation)
            Report(_aimbot, _aimbot.OnFire(shooterTracker, enemies, now));

        if (Config.EnableTriggerbot && !burstContinuation)
            Report(_triggerbot, _triggerbot.OnFire(shooterTracker, enemies, now));

        // Bone-lock: head-centre precision at the shot. First-of-burst + on-target, same as the
        // others; the detector applies its own degenerate-range guard and repetition gate.
        if (Config.EnableBoneLock && !burstContinuation)
            Report(_boneLock, _boneLock.OnFire(shooterTracker, enemies, now));

        // Anti-recoil: fold EVERY shot into the spray (not first-of-burst — the whole curve matters).
        if (Config.EnableRecoil)
            Report(_recoil, _recoil.OnFire(shooterTracker, @event.Weapon ?? "", now));

        // Snap runs on EVERY shot, mid-burst included — the spray-aimbot pulls only one shot in
        // the spray onto the head, which lives exactly where the burst-gated detectors never look.
        if (Config.EnableSnap)
            Report(_snap, _snap.OnFire(shooterTracker, enemies, now));

        // Silent-aim burst bookkeeping: every fire, so its hurt handler can tell burst openers
        // (recoil-free, admissible) from spray continuations (recoil-confounded, skipped).
        _silent.NoteFire(shooter.Slot, now);

        return HookResult.Continue;
    }

    private HookResult OnPlayerHurt(EventPlayerHurt @event, GameEventInfo info)
    {
        if (!Config.EnableSilentAim) return HookResult.Continue;

        var attacker = @event.Attacker;
        var victim = @event.Userid;
        if (attacker is null || !attacker.IsValid || victim is null || !victim.IsValid) return HookResult.Continue;
        if (attacker.Slot == victim.Slot || attacker.Team == victim.Team) return HookResult.Continue;
        if (attacker.IsBot && !Config.IncludeBots) return HookResult.Continue;

        // Bullet damage only: grenades/fire/knife/taser hit legitimately without the view on the
        // victim, and world/fall damage has no aim at all. (Shotguns are excluded in the detector.)
        string weapon = (@event.Weapon ?? "").ToLowerInvariant();
        if (weapon.Length == 0 || weapon.Contains("grenade") || weapon.Contains("molotov") ||
            weapon.Contains("inferno") || weapon.Contains("knife") || weapon.Contains("bayonet") ||
            weapon.Contains("taser") || weapon.Contains("world") || weapon.Contains("flash") ||
            weapon.Contains("decoy") || weapon.Contains("c4")) return HookResult.Continue;

        var attackerTracker = _tracking.For(attacker.Slot);
        var victimTracker = _tracking.For(victim.Slot);
        if (attackerTracker is null || victimTracker is null) return HookResult.Continue;

        Report(_silent, _silent.OnHurt(attackerTracker, victimTracker, weapon, @event.DmgHealth, Server.CurrentTime,
            hitgroup: @event.Hitgroup));
        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        var attacker = @event.Attacker;
        if (attacker is null || !attacker.IsValid) return HookResult.Continue;
        if (attacker.IsBot && !Config.IncludeBots) return HookResult.Continue;

        if (Config.EnableSpinbot)
        {
            var tracker = _tracking.For(attacker.Slot);
            if (tracker is not null)
                Report(_spinbot, _spinbot.OnKill(tracker, @event.Headshot, Server.CurrentTime));
        }

        // Blind-HS burst: enemy bullet headshots only. Same weapon exclusions as the offline
        // validation (a nade/knife/taser "headshot" carries no aim claim); teamkills are excluded
        // outright — the spotted mask tracks enemy sight, so a teammate is never "blind".
        if (Config.EnableKillBurst && @event.Headshot)
        {
            var victim = @event.Userid;
            string weapon = (@event.Weapon ?? "").ToLowerInvariant();
            bool bullet = weapon.Length > 0 &&
                !weapon.Contains("grenade") && !weapon.Contains("molotov") &&
                !weapon.Contains("inferno") && !weapon.Contains("knife") &&
                !weapon.Contains("bayonet") && !weapon.Contains("taser");
            if (bullet && victim is not null && victim.IsValid &&
                victim.Slot != attacker.Slot && victim.Team != attacker.Team)
            {
                float now = Server.CurrentTime;
                // Sight at the kill tick is sight. The 20 Hz poll is the sight memory's only other
                // feed, and a victim who steps into view under 50 ms before the shot — the
                // point-blank corner meeting — never reaches it: R18, 2026-09-24 foroglio, was
                // spotted by the killer two ticks (31 ms) before the kill, the archive instrument
                // (mask read at the kill) calls that seen, live counted it blind and raised a
                // Watch on a regular. Read the mask here, the way the calibration did.
                if (victim.PlayerPawn.Value is { } victimPawn &&
                    SpottedMask.IsSetFor(victimPawn.EntitySpottedState.SpottedByMask, attacker.Slot))
                    _killBurst.NoteSeen(attacker.Slot, victim.Slot, now);
                Report(_killBurst, _killBurst.OnKill(
                    attacker.Slot, victim.Slot, victim.PlayerName ?? "?",
                    headshot: true, now));
            }
        }
        return HookResult.Continue;
    }

    /// <summary>
    /// Response to a signal carrying a deterministic logic-breach edge (spin-hs-kill, fake-pitch).
    /// Runs <see cref="OSAntiCheatConfig.AutoActionCommand"/> when armed (<see cref="OSAntiCheatConfig.AutoActionEnabled"/>);
    /// otherwise logs what it WOULD have run (dry-run). Either way the action decision is durably
    /// logged, so the audit trail exists whether or not anything executed.
    /// </summary>
    private void Enforce(Signal signal, string edge)
    {
        // The airgain edge has a dedicated response (freeze in place) that needs no edge-list entry;
        // every other edge must be explicitly armed in AutoActionEdges.
        bool airgainFreeze = edge == "airgain-chain" && Config.AirGainFreezeSeconds != 0f;
        var suspect = Utilities.GetPlayerFromSlot(signal.PlayerSlot);
        // Never act on bots (test subjects under IncludeBots) or a player already gone.
        if (suspect is null || !suspect.IsValid || suspect.IsBot) return;

        if (!airgainFreeze && Array.IndexOf(Config.AutoActionEdges, edge) < 0)
        {
            // An edge that fired and was not armed must leave a trace. 2026-12-10 de_kaya:
            // "silent-far-hs" fired twice on a rage silent-aimer and nothing happened, nothing
            // was logged — the server's generated config still carried the edge list from before
            // the edge existed, and an existing key never picks up a new default.
            _alerts?.LogAction(signal, edge, "NOT ARMED: edge missing from AutoActionEdges",
                suspect.PlayerName, suspect.SteamID.ToString(), Server.MapName);
            Logger.LogWarning("[OSAC] edge [{Edge}] fired on {Name} ({SteamId}) but is not in AutoActionEdges — " +
                "no action taken :: {Reason}", edge, suspect.PlayerName, suspect.SteamID, signal.Reason);
            return;
        }

        string Fill(string template) => template
            .Replace("{slot}", suspect.Slot.ToString())
            .Replace("{userid}", suspect.UserId?.ToString() ?? "")
            .Replace("{steamid}", suspect.SteamID.ToString())
            .Replace("{name}", suspect.PlayerName ?? "?")
            .Replace("{detector}", signal.Detector)
            .Replace("{edge}", edge);

        if (airgainFreeze)
        {
            // Poetic justice for a bunnyhop script: the pawn freezes exactly where it is — mid-air
            // when the chain is still going. Negative seconds = REST OF THE ROUND: no thaw timer at
            // all, the next round's respawn hands out a fresh pawn with a normal movetype (and until
            // then the frozen cheat is a free target). Audited like any other auto-action.
            string span = Config.AirGainFreezeSeconds < 0f
                ? "rest of round" : $"{Config.AirGainFreezeSeconds:F0}s";
            bool froze = Config.AutoActionEnabled && Config.AirGainFreezeArmed
                && TryFreeze(suspect, Config.AirGainFreezeSeconds);
            _alerts?.LogAction(signal, edge,
                froze ? $"freeze-in-place ({span})" : $"DRY-RUN: freeze-in-place ({span})",
                suspect.PlayerName, suspect.SteamID.ToString(), Server.MapName);
            NotifyAdminsOfAction(suspect, signal, froze, verb: "FROZEN");
            if (froze)
            {
                Logger.LogWarning("[OSAC] AUTO-ACTION [{Edge}] — froze {Name} ({SteamId}) in place ({Span}) :: {Reason}",
                    edge, suspect.PlayerName, suspect.SteamID, span, signal.Reason);
                if (!string.IsNullOrEmpty(Config.AirGainFreezeAnnounce))
                    Server.PrintToChatAll(Fill(Config.AirGainFreezeAnnounce));
            }
            else
            {
                Logger.LogWarning("[OSAC] AUTO-ACTION [{Edge}] confirmed (DRY-RUN, no freeze) — {Name} ({SteamId}) :: {Reason}",
                    edge, suspect.PlayerName, suspect.SteamID, signal.Reason);
            }
            return;
        }

        string cmd = string.IsNullOrWhiteSpace(Config.AutoActionCommand) ? "" : Fill(Config.AutoActionCommand);

        bool executed = Config.AutoActionEnabled && cmd.Length > 0;
        _alerts?.LogAction(signal, edge, executed ? cmd : $"DRY-RUN: {cmd}",
            suspect.PlayerName, suspect.SteamID.ToString(), Server.MapName);

        // Admins always get the full, unambiguous picture in chat — who, which cheat, the exact
        // evidence, and the SteamID they need to escalate to a ban. This bypasses NotifyAdminsInChat
        // (that flag gates fusion *suspicions*; an action the plugin took on their server is never
        // something admins should have to discover in a log file).
        NotifyAdminsOfAction(suspect, signal, executed);

        if (executed)
        {
            Logger.LogWarning("[OSAC] AUTO-ACTION [{Edge}] — {Name} ({SteamId}) running '{Cmd}' :: {Reason}",
                edge, suspect.PlayerName, suspect.SteamID, cmd, signal.Reason);
            if (!string.IsNullOrEmpty(Config.AutoActionAnnounce))
                Server.PrintToChatAll(Fill(Config.AutoActionAnnounce));
            Server.ExecuteCommand(cmd);
        }
        else
        {
            Logger.LogWarning("[OSAC] AUTO-ACTION [{Edge}] confirmed (DRY-RUN, no action taken) — {Name} " +
                "({SteamId}) would run '{Cmd}' :: {Reason}",
                edge, suspect.PlayerName, suspect.SteamID, cmd.Length > 0 ? cmd : "(no command configured)",
                signal.Reason);
        }
    }

    /// <summary>
    /// Freeze the pawn exactly where it is (MOVETYPE_NONE stops all simulation — including gravity,
    /// so a mid-air freeze hangs in the air). Positive <paramref name="seconds"/> thaws back to
    /// MOVETYPE_WALK on a timer; negative = rest of the round (no timer — the next respawn's fresh
    /// pawn carries a normal movetype, so the thaw is the engine's own). The thaw timer checks the
    /// pawn is still frozen first: death, respawn or a map change must not be overridden.
    /// </summary>
    private bool TryFreeze(CCSPlayerController player, float seconds)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn is null || !pawn.IsValid || pawn.LifeState != (byte)LifeState_t.LIFE_ALIVE) return false;

        pawn.MoveType = MoveType_t.MOVETYPE_NONE;
        Schema.SetSchemaValue(pawn.Handle, "CBaseEntity", "m_nActualMoveType", (int)MoveType_t.MOVETYPE_NONE);
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_MoveType");

        // MOVETYPE_NONE stops movement, not weapons — a frozen wall+aim package could keep
        // shooting from the air (owner froze himself and shot a bot to prove it). Disarm too:
        // the statue is harmless, and the next respawn re-equips as normal.
        player.RemoveWeapons();

        if (seconds < 0f) return true;   // rest of round: the respawn thaws, nothing to schedule

        int slot = player.Slot;
        AddTimer(seconds, () =>
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            var pw = p?.PlayerPawn.Value;
            if (pw is null || !pw.IsValid || pw.MoveType != MoveType_t.MOVETYPE_NONE) return;
            pw.MoveType = MoveType_t.MOVETYPE_WALK;
            Schema.SetSchemaValue(pw.Handle, "CBaseEntity", "m_nActualMoveType", (int)MoveType_t.MOVETYPE_WALK);
            Utilities.SetStateChanged(pw, "CBaseEntity", "m_MoveType");
        });
        return true;
    }

    /// <summary>
    /// Two-line admin chat notice for an auto-action: no jargon in line one (CHEAT KICKED/FROZEN + name +
    /// cheat type + SteamID, everything needed to permaban), raw detector evidence in line two.
    /// </summary>
    private void NotifyAdminsOfAction(CCSPlayerController suspect, Signal signal, bool executed,
        string verb = "KICKED")
    {
        string what = signal.Detector switch
        {
            "spinbot" => "SPINBOT",
            "antiaim" => "ANTI-AIM",
            "namechanger" => "NICK-CHANGER",
            "wallhack.killburst" => "WALLHACK (blind headshot burst)",
            "movement.airgain" => "BUNNYHOP SCRIPT (air-strafe beyond human)",
            "aimbot.silent" => "SILENT AIM (bullets land where the crosshair is not)",
            _ => signal.Detector.ToUpperInvariant(),
        };
        // The verb must match what actually happened — "KICKED" while the frozen cheat is still
        // visibly on the server would make the notice lie, and the first wrong line costs the
        // system its credibility (the owner's messaging rule).
        string verdict = executed ? $"CHEAT {verb}" : $"CHEAT CONFIRMED (dry-run, NOT {verb.ToLowerInvariant()})";
        string line1 =
            $" {ChatColors.Red}[OSAC] {verdict}{ChatColors.Default}: " +
            $"{ChatColors.Green}{suspect.PlayerName ?? "?"}{ChatColors.Default} — {what} " +
            $"(steamid {suspect.SteamID})";
        string line2 =
            $" {ChatColors.Red}[OSAC]{ChatColors.Default} evidence: {signal.Reason}";

        var recipients = DeliverToAdmins(line1, line2);
        _alerts?.LogNotify("action", [StripChatColors(line1), StripChatColors(line2)], recipients,
            suspect.PlayerName, suspect.SteamID.ToString(), Server.MapName);
    }

    private void PollSpinbot()
    {
        if (!Config.EnableSpinbot && !Config.EnableAntiAim && !Config.EnableAirGain) return;
        float now = Server.CurrentTime;
        foreach (var tracker in _tracking.Trackers.Values)
        {
            var player = Utilities.GetPlayerFromSlot(tracker.Slot);
            if (player is null) continue;
            if (player.IsBot && !Config.IncludeBots) continue; // skip bots unless testing
            if (Config.EnableSpinbot) Report(_spinbot, _spinbot.Inspect(tracker));
            // Anti-aim and air-gain ride the same cadence: OnPoll consumes each buffered tick
            // exactly once (sequence-tracked), so a 0.2 s poll over the ~2 s ring buffer misses nothing.
            if (Config.EnableAntiAim) Report(_antiAim, _antiAim.OnPoll(tracker, now));
            if (Config.EnableAirGain) Report(_airGain, _airGain.OnPoll(tracker, now));
        }
    }

    private void LoadBakeForMap(string mapName)
    {
        _geoCache.Clear();
        // Null-test evidence is per-map by design: the population baseline that gates emissions
        // measures THIS map's spotted-system behaviour, and per-player counts contaminated by a
        // map artifact (night maps) must not follow players to the next map.
        _nullTest.Reset();
        // Kill-burst sight memory is whole-map by the same token: "never seen" restarts with the
        // map, exactly like the offline validation (one demo = one map session).
        _killBurst.Reset();
        // Aim-drift baseline is the CURRENT map's lobby — per-map evidence like the null test.
        _aimDrift.Reset();
        // Air-gain hop evidence is per-map for the same reason (and hop windows never span maps).
        _airGain.Reset();
        // Silent aim's far-precision pair is counted per map, like the archive sessions it was read from.
        _silent.Reset();
        _chatThrottle.Reset(); // fresh map, fresh notice budget per player
        IdentifyThenLoadBake(mapName);
    }

    // The map's packages are opened during the first seconds of the map: look after 2 s, then
    // every second, and act on the first identity two readings in a row agree on. Past the last
    // attempt the map is loaded as "identity unknown" — a bake only if its name is unique.
    private const float IdentifyFirstSeconds = 2f, IdentifyStepSeconds = 1f;
    private const int IdentifyMaxReadings = 20;

    /// <summary>
    /// Finds out WHICH map of this name is loaded before any bake is used: the game's de_nuke
    /// or a workshop de_nuke, the summer de_island or the winter one. The engine tells plugins
    /// nothing (server_spawn never arrives), so the answer is read off the packages the server
    /// process holds open — see <see cref="MountedPackages"/>. Until it is known no bake is
    /// loaded and the geo gate is inactive.
    /// </summary>
    private void IdentifyThenLoadBake(string mapName)
    {
        int attempt = ++_bakeAttempt;
        _bake.Clear();
        if (string.IsNullOrWhiteSpace(Config.BakesDir))
        {
            if (Config.EnableWallhack && Config.WallhackGeoGate && Config.WallhackRequireBake)
                Logger.LogInformation("[geo] BakesDir is empty: no bakes, wallhack.track silent (WallhackRequireBake)");
            return;
        }

        MountedPackages.Identity? previous = null;
        int readings = 0;
        void Look()
        {
            if (attempt != _bakeAttempt) return; // the map changed again
            var open = MountedPackages.ReadOpenPackages();
            var identity = MountedPackages.Identify(open, mapName);
            readings++;
            bool settled = identity.Origin != MountedPackages.Origin.Unknown && identity.SameAs(previous);
            // No list at all (not Linux) will not appear by waiting.
            if (settled || open is null || readings >= IdentifyMaxReadings)
            {
                if (!settled)
                    identity = new(MountedPackages.Origin.Unknown, [], identity.Reason);
                Logger.LogInformation("[geo] map '{Map}' identity: {Origin} — {Reason} ({Readings} reading(s))",
                    mapName, identity.Origin, identity.Reason, readings);
                StartBakeLoad(mapName, identity);
                return;
            }
            previous = identity;
            AddTimer(IdentifyStepSeconds, Look);
        }
        AddTimer(IdentifyFirstSeconds, Look);
    }

    private void StartBakeLoad(string mapName, MountedPackages.Identity identity)
    {
        _geoCache.Clear();
        string dir = Path.IsPathRooted(Config.BakesDir)
            ? Config.BakesDir
            : Path.GetFullPath(Path.Combine(ModuleDirectory, Config.BakesDir));
        // Every outcome but "loaded" ends "geo gate inactive"; say what that means for findings.
        string consequence = Config.WallhackGeoGate && Config.WallhackRequireBake
            ? "geo gate inactive, wallhack.track silent" : "geo gate inactive";
        _bake.LoadFor(mapName, dir, line => Logger.LogInformation("[geo] {Line}", line.Replace("geo gate inactive", consequence)),
            Config.RequireVerifiedBakes, identity.WorkshopIds,
            standardProven: identity.Origin == MountedPackages.Origin.Standard);
    }

    private void PollWallhack()
    {
        // Kill-burst rides this poll too: it only needs the spotted-mask reads the loop already
        // does, to feed its whole-map "has attacker ever seen victim" memory. Aim-drift likewise
        // consumes the ring buffers here (tick-exact, so poll cadence doesn't coarsen it).
        if (!Config.EnableWallhack && !Config.EnableWallhackGaze && !Config.EnableNullTest &&
            !Config.EnableKillBurst && !Config.EnableAimDrift) return;

        float now = Server.CurrentTime;
        float aimThreshold = Config.WallhackAimThresholdDeg;
        float gazeCone = Config.WallhackGazeConeDeg;
        float nullLag = Config.NullTestLagSeconds;
        float nullAimDeg = Config.NullTestAimDeg;
        bool roundStart = now - _roundStartTime < Config.WallhackRoundStartSeconds;

        // Small-lobby gate for the information axes (nulltest, aim.drift): with one or two enemies
        // pre-aim knowledge is near-perfect and the peer baseline is a couple of players, so both
        // the player's own present-bias and the population-relative control are structurally
        // biased. Below the line we don't sample at all — muting alone would let small-lobby
        // evidence pollute the per-map totals for the rest of the map.
        int lobbyPlayers = 0;
        foreach (var p in Utilities.GetPlayers())
        {
            if (!p.IsValid || (p.IsBot && !Config.IncludeBots)) continue;
            if (p.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist) lobbyPlayers++;
        }
        bool infoAxes = lobbyPlayers >= Config.InfoAxesMinPlayers;

        foreach (var observer in Utilities.GetPlayers())
        {
            if (!observer.IsValid || !observer.PawnIsAlive) continue;
            if (observer.IsBot && !Config.IncludeBots) continue;

            var team = observer.Team;
            if (team != CsTeam.Terrorist && team != CsTeam.CounterTerrorist) continue;

            var pawn = observer.PlayerPawn.Value;
            if (pawn is null || pawn.AbsOrigin is null) continue;

            var eye = new Vector3(pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z + 64f);
            var angles = new ViewAngles(pawn.EyeAngles.X, pawn.EyeAngles.Y, pawn.EyeAngles.Z);
            int slot = observer.Slot;

            // Nearest unspotted enemy by crosshair (hard lock) and by gaze cone (soft follow).
            WallhackDetector.WallTarget? bestAim = null;
            float bestAimErr = aimThreshold;
            bool bestTeamUnspotted = false;
            float bestEnemySpeed = 0f;
            WallhackGazeDetector.GazeSample? bestGaze = null;
            float bestGazeErr = gazeCone;
            // Null test: McNemar discordant tally over ALL unspotted enemies this poll. Only the
            // samples where present and past DISAGREE carry information — present-hit-not-past (b)
            // vs past-hit-not-present (c). Concordant samples (both/neither) are skipped.
            int ntNowOnly = 0, ntPastOnly = 0;

            foreach (var enemy in Utilities.GetPlayers())
            {
                if (!enemy.IsValid || enemy.Slot == slot || !enemy.PawnIsAlive) continue;
                if (enemy.Team == team) continue;
                if (enemy.Team != CsTeam.Terrorist && enemy.Team != CsTeam.CounterTerrorist) continue;

                var ep = enemy.PlayerPawn.Value;
                if (ep is null || ep.AbsOrigin is null) continue;

                var mask = ep.EntitySpottedState.SpottedByMask;
                if (SpottedMask.IsSetFor(mask, slot))
                {
                    // Sight memory for the blind-HS-burst edge: a recent sighting disqualifies this
                    // victim for this attacker; one older than KillBurstBlindAfterSeconds goes stale.
                    if (Config.EnableKillBurst) _killBurst.NoteSeen(slot, enemy.Slot, now);
                    continue; // legitimately seen — not a wallhack candidate
                }

                var feet = new Vector3(ep.AbsOrigin.X, ep.AbsOrigin.Y, ep.AbsOrigin.Z);
                float err = Geometry.NearestBodyAimError(eye, angles, feet);
                float bearingYaw = MathF.Atan2(feet.Y - eye.Y, feet.X - eye.X) * (180f / MathF.PI);

                if (err < bestAimErr)
                {
                    bestAimErr = err;
                    bestAim = new WallhackDetector.WallTarget(enemy.Slot, feet, err, angles.Yaw, bearingYaw);
                    // Unspotted by EVERYONE => no teammate radar dot to legitimately follow.
                    bestTeamUnspotted = true;
                    for (int i = 0; i < mask.Length; i++)
                        if (mask[i] != 0) { bestTeamUnspotted = false; break; }
                    var v = ep.AbsVelocity;
                    bestEnemySpeed = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
                }
                if (err < bestGazeErr)
                {
                    bestGazeErr = err;
                    bestGaze = new WallhackGazeDetector.GazeSample(
                        enemy.Slot, err, angles.Yaw, bearingYaw, roundStart);
                }

                // Null test: only when we can place where this enemy was ~1.5s ago.
                if (Config.EnableNullTest && infoAxes &&
                    _tracking.For(enemy.Slot) is { } enemyTracker &&
                    TryPastOrigin(enemyTracker, now, nullLag, out var pastFeet))
                {
                    bool onNow = err <= nullAimDeg;
                    bool onPast = Geometry.NearestBodyAimError(eye, angles, pastFeet) <= nullAimDeg;
                    if (onNow && !onPast) ntNowOnly++;
                    else if (onPast && !onNow) ntPastOnly++;
                }
            }

            if (Config.EnableWallhack)
            {
                var target = bestAim;
                bool quiet = false;
                // No usable bake for this map: no finding. Feeding the detector "no target"
                // also drops any streak it was building.
                if (!MapBakeService.WallFindingsAllowed(Config.WallhackGeoGate, Config.WallhackRequireBake,
                        _bake.Current is not null))
                    target = null;
                // Geometric gate (measured stack, TODO.md "GEO-GATE-EXPERIMENTET"): the candidate
                // must be provably occluded by static geometry AND unseen by the observer's whole
                // team. Applies only when a bake is loaded — otherwise behaviour is unchanged.
                if (target is { } t && Config.WallhackGeoGate && _bake.Current is { } bake)
                {
                    var pairKey = (slot, t.EnemyId);
                    uint cached = _geoCache.GetValueOrDefault(pairKey, Bvh8Map.InvalidRef);
                    bool occluded = BodyOcclusion.AllSamplesBlocked(bake, eye, t.EnemyPos, ref cached);
                    _geoCache[pairKey] = cached;
                    if (!occluded || !bestTeamUnspotted)
                        target = null;
                    else
                        // No footsteps either => no legitimate information channel at all
                        // (~1% of legit sessions in the A/B sweep) — boost, never gate.
                        quiet = bestEnemySpeed <= Config.WallhackGeoQuietSpeedUnits;
                }
                var signal = _wallhack.Observe(slot, now, target);
                if (signal is { } s && Config.WallhackGeoGate && _bake.Current is not null)
                    signal = s with
                    {
                        Confidence = quiet ? MathF.Min(1f, s.Confidence * Config.WallhackGeoQuietBoost) : s.Confidence,
                        Reason = s.Reason + (quiet ? " [geo: occluded+team-unseen+silent]" : " [geo: occluded+team-unseen]"),
                    };
                Report(_wallhack, signal);
            }
            if (Config.EnableWallhackGaze)
                Report(_wallhackGaze, _wallhackGaze.Observe(slot, now, bestGaze));
            if (Config.EnableNullTest && infoAxes)
                Report(_nullTest, _nullTest.Accumulate(slot, now, ntNowOnly, ntPastOnly));
            if (Config.EnableAimDrift && infoAxes && _tracking.For(slot) is { } obsTracker)
                Report(_aimDrift, _aimDrift.Observe(obsTracker, EnemyTrackersOf(observer), now));
        }
    }

    private void Report(IDetector detector, Signal? signal)
    {
        if (signal is not { } s) return;

        // Stamp the server tick centrally so every logged signal carries a demo_gototick target — the
        // reviewer parses the recorded demo and jumps straight to the moment. Approx = time × tickrate
        // (seconds since map start ≈ demo tick when the server records from map start); refine to the
        // exact engine tick if it drifts against a real demo.
        s = s with { Tick = (int)MathF.Round(Server.CurrentTime * 64f) };

        // Shadow detectors run + LOG (we collect what they'd fire on) but never fuse — so a falsified
        // axis gathers data without polluting the score or raising an alert.
        bool shadow = Config.ShadowDetectors is { } sh && Array.IndexOf(sh, detector.Id) >= 0;

        // Log every raw signal (always for shadow detectors; otherwise when LogAllSignals is on).
        if (shadow || Config.LogAllSignals)
        {
            var p = Utilities.GetPlayerFromSlot(s.PlayerSlot);
            _alerts?.LogSignal(s, p?.PlayerName, p?.SteamID.ToString(), Server.MapName);
        }

        if (shadow) return;              // observe-only: never fuse, alert, or act
        _engine.Report(s, detector.Weight);

        // Deterministic edges (spin-hs-kill, fake-pitch) are the only signals that can trigger the
        // auto-action; everything else fuses toward human review and nothing more.
        if (s.Edge is { } edge) Enforce(s, edge);
    }

    /// <summary>
    /// The player's feet position ~<paramref name="lag"/> seconds ago, for the null test's control.
    /// Picks the buffered sample closest to that time; rejects it if none is within 0.5s or the
    /// player was dead then. The tracker holds ~2s, so a 1.5s lag sits inside the window.
    /// </summary>
    private static bool TryPastOrigin(PlayerTracker tracker, float now, float lag, out Vector3 origin)
    {
        origin = default;
        float target = now - lag;
        bool found = false;
        float bestDelta = float.MaxValue;
        TickSample best = default;
        for (int i = 0; i < tracker.Count; i++)
        {
            var s = tracker[i];
            float d = MathF.Abs(s.Time - target);
            if (d < bestDelta) { bestDelta = d; best = s; found = true; }
        }
        if (!found || !best.Alive || bestDelta > 0.5f) return false;
        origin = best.Origin;
        return true;
    }

    /// <summary>Live trackers of players on the opposing team to <paramref name="shooter"/>.</summary>
    private List<PlayerTracker> EnemyTrackersOf(CCSPlayerController shooter)
    {
        var result = new List<PlayerTracker>();
        var team = shooter.Team;
        if (team != CsTeam.Terrorist && team != CsTeam.CounterTerrorist) return result;

        foreach (var other in Utilities.GetPlayers())
        {
            if (!other.IsValid || other.Slot == shooter.Slot) continue;
            if (other.Team == team) continue;
            if (other.Team != CsTeam.Terrorist && other.Team != CsTeam.CounterTerrorist) continue;

            var tracker = _tracking.For(other.Slot);
            if (tracker is not null) result.Add(tracker);
        }
        return result;
    }

    private void OnLosCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player is null || !player.IsValid)
        {
            command.ReplyToCommand("[OSAC] Run this in-game while aiming at an enemy.");
            return;
        }

        var pawn = player.PlayerPawn.Value;
        if (pawn is null || pawn.AbsOrigin is null)
        {
            command.ReplyToCommand("[OSAC] No pawn.");
            return;
        }

        var eye = new System.Numerics.Vector3(
            pawn.AbsOrigin.X, pawn.AbsOrigin.Y, pawn.AbsOrigin.Z + 64f);
        var angles = new Model.ViewAngles(pawn.EyeAngles.X, pawn.EyeAngles.Y, pawn.EyeAngles.Z);

        CCSPlayerController? best = null;
        float bestErr = float.MaxValue;
        var team = player.Team;
        foreach (var enemy in Utilities.GetPlayers())
        {
            if (!enemy.IsValid || enemy.Slot == player.Slot) continue;
            if (enemy.Team == team) continue;
            if (enemy.Team != CsTeam.Terrorist && enemy.Team != CsTeam.CounterTerrorist) continue;

            var ep = enemy.PlayerPawn.Value;
            if (ep is null || ep.AbsOrigin is null) continue;

            var feet = new System.Numerics.Vector3(ep.AbsOrigin.X, ep.AbsOrigin.Y, ep.AbsOrigin.Z);
            float err = Detection.Geometry.NearestBodyAimError(eye, angles, feet);
            if (err < bestErr) { bestErr = err; best = enemy; }
        }

        if (best?.PlayerPawn.Value is not { } bestPawn)
        {
            command.ReplyToCommand("[OSAC] No enemy found.");
            return;
        }

        var spottedState = bestPawn.EntitySpottedState;
        bool spottedByAnyone = spottedState.Spotted;
        int slot = player.Slot;
        bool spottedByYou = SpottedMask.IsSetFor(spottedState.SpottedByMask, slot);

        string report =
            $"nearest enemy {best!.PlayerName}: aimErr={bestErr:F1}° " +
            $"spottedByYou={spottedByYou} spottedByAnyone={spottedByAnyone}";
        command.ReplyToCommand($"[OSAC] {report}");
        // Also log so it lands in the file (handy for pasting the result back).
        Logger.LogInformation("[OSAC] los ({Caller}): {Report}", player.PlayerName, report);
    }

    private void OnDebugCommand(CCSPlayerController? player, CommandInfo command)
    {
        if (player is null || !player.IsValid)
        {
            command.ReplyToCommand("[OSAC] Run this in-game — it reports your own tracked sample.");
            return;
        }

        var tracker = _tracking.For(player.Slot);
        if (tracker is null || !tracker.TryLatest(out var s))
        {
            command.ReplyToCommand("[OSAC] No samples yet for you.");
            return;
        }

        float score = _engine.ScoreOf(player.Slot, Server.CurrentTime);
        string report =
            $"buffer={tracker.Count}/{tracker.Capacity} seq={s.Sequence} " +
            $"alive={s.Alive} onGround={s.OnGround} score={score:F2} " +
            $"pos=({s.Origin.X:F0},{s.Origin.Y:F0},{s.Origin.Z:F0}) " +
            $"ang=(p{s.Angles.Pitch:F1},y{s.Angles.Yaw:F1}) vel={s.Velocity.Length():F0}u/s";
        command.ReplyToCommand($"[OSAC] {report}");
        // Also log so it lands in the file (handy for pasting the result back).
        Logger.LogInformation("[OSAC] debug ({Caller}): {Report}", player.PlayerName, report);
    }

    private void OnTierRaised(SuspicionAlert alert)
    {
        var player = Utilities.GetPlayerFromSlot(alert.PlayerSlot);
        if (player is not null && player.IsBot && !Config.IncludeBots) return; // no bot alerts in production

        // Response class = the highest-tier detector that contributed. One LogicBreach signal
        // (beyond-human) makes the whole alert auto-eligible; otherwise it's a review flag.
        var responseClass = alert.RecentSignals.Any(
            s => _detectorKinds.GetValueOrDefault(s.Detector) == DetectorKind.LogicBreach)
            ? DetectorKind.LogicBreach : DetectorKind.Behavioural;

        // Always log (JSON-lines + console) — the durable record.
        _alerts?.Handle(alert, player?.PlayerName, player?.SteamID.ToString(), responseClass,
            Server.MapName);

        // Additionally ping online admins in chat so they don't have to read logs — throttled so
        // a hovering score or a broadly-firing axis can never drown the chat (once per player per
        // tier per map; global quiet window between Watch notices; Review always delivered).
        if (Config.NotifyAdminsInChat &&
            _chatThrottle.ShouldNotify(alert.PlayerSlot, alert.Tier, Server.CurrentTime))
            NotifyAdmins(alert, player, responseClass);
    }

    /// <summary>Plain-language hint per detector id for admin chat. Owner's requirement: admins
    /// get a hint of WHAT looked odd, in words — never raw numbers, never detector jargon — and
    /// the framing must say "worth watching", not "cheater".</summary>
    private static string DetectorHint(string id) => id switch
    {
        "aim.drift" => "aim pulls toward enemies unusually often",
        "wallhack.nulltest" => "aims where hidden players ARE, not where they were",
        "wallhack.killburst" => "several quick headshots on players they never saw",
        "wallhack.track" => "follows hidden players through walls",
        "wallhack.gaze" => "watches hidden players through walls",
        "aimbot.snap" => "aim jumps straight onto heads",
        "aimbot.bonelock" => "aim locks dead-centre on heads",
        "aimbot.sweep" => "hits mid-swing more than usual",
        "aimbot.silent" => "hits without looking at the target",
        "anti-recoil" => "recoil control looks mechanical",
        "movement.airgain" => "gains speed mid-air hop after hop, like a script",
        "triggerbot" => "fires the instant a target crosses the crosshair",
        "spinbot" => "impossible spinning",
        "antiaim" => "impossible view angles",
        "namechanger" => "rapid name changes",
        _ => id,
    };

    private void NotifyAdmins(SuspicionAlert alert, CCSPlayerController? subject,
        DetectorKind responseClass = DetectorKind.Behavioural)
    {
        string name = subject?.PlayerName ?? $"slot {alert.PlayerSlot}";
        string hints = string.Join("; ", alert.RecentSignals
            .Select(s => s.Detector)
            .Distinct()
            .Select(DetectorHint));

        // Beyond-human breaches scream (red); improbable review flags whisper "could be luck"
        // (yellow). No numbers in chat — the z-scores and rates live in the log for calibration;
        // the admin gets the behaviour in words and a "not proof" framing (owner's requirement).
        bool breach = responseClass == DetectorKind.LogicBreach;
        string label = breach ? "LOOKS BEYOND HUMAN" : "keep an eye on";
        char labelColor = breach ? ChatColors.Red : ChatColors.Yellow;
        string caveat = breach ? "" : " — could be luck, not proof";

        string message =
            $" {ChatColors.Red}[OSAC]{ChatColors.Default} {labelColor}{label}{ChatColors.Default} " +
            $"{ChatColors.Green}{name}{ChatColors.Default}: {hints}{caveat}";

        var recipients = DeliverToAdmins(message);
        _alerts?.LogNotify("suspicion", [StripChatColors(message)], recipients,
            subject?.PlayerName, subject?.SteamID.ToString(), Server.MapName);
    }

    /// <summary>Send chat lines to every online admin holding AdminChatFlag; returns who got them.</summary>
    private List<(string Name, string SteamId)> DeliverToAdmins(params string[] lines)
    {
        var recipients = new List<(string Name, string SteamId)>();
        foreach (var admin in Utilities.GetPlayers())
        {
            if (!admin.IsValid || admin.IsBot) continue;
            if (!AdminManager.PlayerHasPermissions(admin, Config.AdminChatFlag)) continue;
            foreach (var line in lines) admin.PrintToChat(line);
            recipients.Add((admin.PlayerName ?? "?", admin.SteamID.ToString()));
        }
        return recipients;
    }

    /// <summary>Chat colour codes are control characters — strip them so logged payloads read clean.</summary>
    private static string StripChatColors(string s) => new(s.Where(c => c >= ' ').ToArray());
}
