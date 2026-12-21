using LiteDB;
using Lumina.Excel.Sheets;
using PvpStats.Helpers;
using PvpStats.Types.Match;
using PvpStats.Types.Match.Timeline;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsonSerializer = System.Text.Json.JsonSerializer;
using System.Threading.Tasks;

namespace PvpStats.Services;

/// <summary>
/// FLStatsPlus: exports Frontline matches as a self-contained HTML report, JSON or CSV.
/// The HTML report is <c>Export/report_template.html</c> with the match data embedded as JSON.
/// </summary>
internal class ExportService {

    internal const int SchemaVersion = 1;
    private const string TemplateResource = "FLStatsPlus.report_template.html";
    private const string DataPlaceholder = "/*__FLSTATS_DATA__*/null";

    private readonly Plugin _plugin;
    private readonly Dictionary<uint, string> _jobAbbrCache = [];

    private static readonly JsonSerializerOptions JsonOptions = new() {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new ObjectIdConverter(), new JsonStringEnumConverter() },
    };

    private Dictionary<string, (string Dc, string Region)>? _worldDc;

    /// <summary>Home world name → data center and region, from the game's World sheet.</summary>
    internal (string? Dc, string? Region) WorldDc(string? world) {
        if(string.IsNullOrEmpty(world)) return (null, null);
        if(_worldDc == null) {
            var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            try {
                foreach(var w in _plugin.DataManager.GetExcelSheet<World>()) {
                    var name = w.Name.ToString();
                    if(string.IsNullOrEmpty(name) || w.DataCenter.RowId == 0) continue;
                    var dc = w.DataCenter.Value;
                    var dcName = dc.Name.ToString();
                    if(string.IsNullOrEmpty(dcName)) continue;
                    var region = dc.Region.RowId switch { 1 => "JP", 2 => "NA", 3 => "EU", 4 => "OCE", 5 => "CN", 6 => "KR", 7 => "TC", _ => "Other" };
                    map.TryAdd(name, (dcName, region));
                }
            } catch(Exception e) {
                _plugin.Log.Error(e, "Could not read world list");
            }
            _worldDc = map;
        }
        return _worldDc.TryGetValue(world, out var v) ? (v.Dc, v.Region) : (null, null);
    }

    internal ExportService(Plugin plugin) {
        _plugin = plugin;
    }

    internal string DefaultExportDirectory => Path.Combine(_plugin.PluginInterface.GetPluginConfigDirectory(), "exports");

    /// <summary>The chosen export folder, or the default if none is set or it can't be used.</summary>
    internal string ExportDirectory {
        get {
            var custom = _plugin.Configuration.ExportFolder?.Trim().Trim('"');
            if(!string.IsNullOrEmpty(custom)) {
                try {
                    custom = Environment.ExpandEnvironmentVariables(custom);
                    if(Path.IsPathFullyQualified(custom)) {
                        Directory.CreateDirectory(custom);
                        return custom;
                    }
                    _plugin.Log.Warning($"Export folder must be a full path, using the default: {custom}");
                } catch(Exception e) {
                    _plugin.Log.Error(e, $"Can't use export folder {custom}, using the default");
                }
            }
            var dir = DefaultExportDirectory;
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Where scoreboard screenshots go: the folder chosen in the settings, else the export folder.</summary>
    internal string ScreenshotDirectory {
        get {
            var custom = _plugin.Configuration.ScreenshotFolder?.Trim().Trim('"');
            if(!string.IsNullOrEmpty(custom)) {
                try {
                    custom = Environment.ExpandEnvironmentVariables(custom);
                    if(Path.IsPathFullyQualified(custom)) {
                        Directory.CreateDirectory(custom);
                        return custom;
                    }
                    _plugin.Log.Warning($"Screenshot folder must be a full path, using the export folder: {custom}");
                } catch(Exception e) {
                    _plugin.Log.Error(e, $"Can't use screenshot folder {custom}, using the export folder");
                }
            }
            return ExportDirectory;
        }
    }

    internal string? OpenScreenshotFolder() {
        OpenFile(ScreenshotDirectory);
        return ScreenshotDirectory;
    }

    private enum ShotMode { None, Embed, Link }
    private const long MaxEmbeddedShot = 12 * 1024 * 1024;

    /// <summary>The match's scoreboard screenshot for an HTML report: the picture itself (one-match reports, so it works anywhere)
    /// or a link to the file on this PC (history reports, which would get too big with every picture inside).</summary>
    private string? ShotFor(FrontlineMatch m, ShotMode mode) {
        if(mode == ShotMode.None || !_plugin.Configuration.ScreenshotsInExport) return null;
        var file = !string.IsNullOrEmpty(m.ScoreboardScreenshot) && File.Exists(m.ScoreboardScreenshot) ? m.ScoreboardScreenshot : GuessShot(m);
        if(file == null) return null;
        try {
            var fi = new FileInfo(file);
            if(!fi.Exists || !fi.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase)) return null;
            if(mode == ShotMode.Embed && fi.Length <= MaxEmbeddedShot)
                return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(fi.FullName));
            return new Uri(fi.FullName).AbsoluteUri;
        } catch(Exception e) {
            _plugin.Log.Warning(e, $"scoreboard screenshot not added to export: {file}");
            return null;
        }
    }

    private List<(string Path, DateTime Utc)>? _shotList;
    private DateTime _shotListAt;

    /// <summary>
    /// For screenshots that were never linked to a match (taken before v0.4.7, or the link got lost): the FL_scoreboard_*.png
    /// saved closest after the match ended, within 15 minutes. The folder is listed at most every 30 seconds.
    /// </summary>
    private string? GuessShot(FrontlineMatch m) {
        if(m.MatchEndTime is not { } end) return null;
        if(_shotList == null || DateTime.UtcNow - _shotListAt > TimeSpan.FromSeconds(30)) {
            var list = new List<(string, DateTime)>();
            foreach(var dir in new[] { ScreenshotDirectory, ExportDirectory }.Distinct(StringComparer.OrdinalIgnoreCase)) {
                try {
                    foreach(var f in Directory.EnumerateFiles(dir, "FL_scoreboard_*.png"))
                        list.Add((f, File.GetLastWriteTimeUtc(f)));
                } catch(Exception e) {
                    _plugin.Log.Warning(e, $"couldn't list screenshots in {dir}");
                }
            }
            _shotList = list;
            _shotListAt = DateTime.UtcNow;
        }
        var endUtc = end.Kind == DateTimeKind.Local ? end.ToUniversalTime() : end;
        string? best = null;
        var bestGap = TimeSpan.MaxValue;
        foreach(var (path, utc) in _shotList) {
            var gap = utc - endUtc;
            if(gap < TimeSpan.FromSeconds(-30) || gap > TimeSpan.FromMinutes(15)) continue;
            if(gap.Duration() < bestGap) { bestGap = gap.Duration(); best = path; }
        }
        return best;
    }

    internal List<FrontlineMatch> AllFrontlineMatches() =>
        _plugin.FLCache.Matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();

    internal List<RivalWingsMatch> AllRivalWingsMatches() =>
        _plugin.RWCache.Matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();

    private static bool IsExportable(FrontlineMatch m) => m.IsCompleted && !m.IsDeleted && !m.IsQuarantined;

    // ───────────────────────────── public export entry points ─────────────────────────────

    internal async Task<string?> ExportLastFrontlineMatchHtml() {
        var last = _plugin.FLCache.Matches.Where(IsExportable).OrderByDescending(x => x.DutyStartTime).FirstOrDefault();
        return last == null ? null : await ExportFrontlineMatchHtml(last);
    }

    /// <summary>One match, including the full combat log. Opens straight to the match view.</summary>
    internal Task<string?> ExportFrontlineMatchHtml(FrontlineMatch match, FrontlineMatchTimeline? timeline = null) {
        return Task.Run<string?>(() => {
            timeline ??= _plugin.FLCache.GetTimeline(match);
            var report = new ReportDto {
                Mode = "match",
                Matches = [BuildMatch(match, timeline, includeRawCombat: true, ShotMode.Embed)],
            };
            var name = $"FL_{Stamp(match.DutyStartTime)}_{Safe(MatchHelper.GetFrontlineArenaName(match.Arena))}.html";
            return WriteHtml(report, name);
        });
    }

    /// <summary>Many matches with every flstats tab (Matches, Summary, Records, Jobs, Players, Meta) plus per-match detail.</summary>
    internal Task<string?> ExportFrontlineHistoryHtml(IEnumerable<FrontlineMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            // every match keeps its full combat log, gzip-compressed (the report unpacks a match when you open it)
            var report = new ReportDto {
                Mode = "history",
                Matches = list.Select(m => PackCombat(BuildMatch(m, _plugin.FLCache.GetTimeline(m), true, ShotMode.Link))).ToList(),
            };
            return WriteHtml(report, $"FL_history_{Stamp(DateTime.UtcNow)}_{list.Count}matches.html");
        });
    }

    // ───────────────────────────── Rival Wings ─────────────────────────────

    private static bool IsExportable(RivalWingsMatch m) => m.IsCompleted && !m.IsDeleted && !m.IsQuarantined;

    private static string RwName(RivalWingsMatch m, string ext) =>
        $"RW_{Stamp(m.DutyStartTime)}_{Safe(MatchHelper.GetArenaName(m.Arena))}.{ext}";

    internal async Task<string?> ExportLastRivalWingsMatchHtml() {
        var last = _plugin.RWCache.Matches.Where(IsExportable).OrderByDescending(x => x.DutyStartTime).FirstOrDefault();
        return last == null ? null : await ExportRivalWingsMatchHtml(last);
    }

    internal Task<string?> ExportRivalWingsMatchHtml(RivalWingsMatch match, RivalWingsMatchTimeline? timeline = null) {
        return Task.Run<string?>(() => {
            timeline ??= _plugin.RWCache.GetTimeline(match);
            var report = new ReportDto { Mode = "match", Game = "rw", Matches = [BuildMatch(match, timeline, includeRawCombat: true)] };
            return WriteHtml(report, RwName(match, "html"));
        });
    }

    internal Task<string?> ExportRivalWingsHistoryHtml(IEnumerable<RivalWingsMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            var report = new ReportDto {
                Mode = "history", Game = "rw",
                Matches = list.Select(m => PackCombat(BuildMatch(m, _plugin.RWCache.GetTimeline(m), true))).ToList(),
            };
            return WriteHtml(report, $"RW_history_{Stamp(DateTime.UtcNow)}_{list.Count}matches.html");
        });
    }

    internal Task<string?> ExportRivalWingsJson(IEnumerable<RivalWingsMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            var report = new ReportDto {
                Mode = list.Count == 1 ? "match" : "history", Game = "rw",
                Matches = list.Select(m => BuildMatch(m, _plugin.RWCache.GetTimeline(m), true)).ToList(),
            };
            var path = Path.Combine(ExportDirectory, list.Count == 1 ? RwName(list[0], "json") : $"RW_history_{Stamp(DateTime.UtcNow)}_{list.Count}matches.json");
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }), Encoding.UTF8);
            return path;
        });
    }

    internal Task<string?> ExportRivalWingsCsv(IEnumerable<RivalWingsMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            var stamp = Stamp(DateTime.UtcNow);
            var sb = new StringBuilder();
            sb.AppendLine(Csv("match_id", "start_utc", "map", "duration_s", "team", "won", "player", "world", "job", "alliance", "is_you",
                "kills", "deaths", "assists", "damage_dealt", "damage_to_pcs", "damage_to_other", "damage_taken", "hp_restored", "ceruleum",
                "chaser_s", "oppressor_s", "justice_s"));
            var combat = new StringBuilder();
            combat.AppendLine(Csv("match_id", "start_utc", "map", "t_s", "direction", "kind", "skill", "other", "other_job", "other_team", "damage", "shield", "heal",
                "mp_drain", "crit", "direct_hit", "blocked", "parried", "missed", "invulnerable", "killing_blow", "pet"));
            foreach(var m in list) {
                var dto = BuildMatch(m, _plugin.RWCache.GetTimeline(m), true);
                foreach(var p in dto.Players) {
                    var mt = p.MechTimeSec;
                    sb.AppendLine(Csv(dto.Id, dto.Start, dto.MapName, dto.DurationSec, p.Team, dto.Winner == p.Team, p.Name, p.World, p.Job, p.Alliance, p.IsYou,
                        p.Kills, p.Deaths, p.Assists, p.DamageDealt, p.DamageToPCs, p.DamageToOther, p.DamageTaken, p.HpRestored, p.Ceruleum,
                        mt?.GetValueOrDefault("Chaser"), mt?.GetValueOrDefault("Oppressor"), mt?.GetValueOrDefault("Justice")));
                }
                foreach(var c in dto.Combat ?? []) {
                    combat.AppendLine(Csv(dto.Id, dto.Start, dto.MapName, c.T, c.Dir, c.Kind, c.Name, c.Other, c.OtherJob, c.OtherTeam, c.Dmg, c.Shield, c.Heal,
                        c.MpDrain, c.Crit, c.Dh, c.Blocked, c.Parried, c.Miss, c.Invuln, c.Kb, c.Pet));
                }
            }
            var path = Path.Combine(ExportDirectory, $"RW_scoreboards_{stamp}_{list.Count}matches.csv");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(ExportDirectory, $"RW_combatlog_{stamp}_{list.Count}matches.csv"), combat.ToString(), new UTF8Encoding(true));
            return path;
        });
    }

    private MatchDto BuildMatch(RivalWingsMatch m, RivalWingsMatchTimeline? tl, bool includeRawCombat) {
        var t0 = m.MatchStartTime ?? m.DutyStartTime;
        double Rel(DateTime t) => Math.Round((t - t0).TotalSeconds, 2);
        string Team(RivalWingsTeamName t) => MatchHelper.GetTeamName(t);

        var dto = new MatchDto {
            Id = m.Id.ToString(),
            DutyStart = m.DutyStartTime,
            Start = t0,
            DurationSec = (int)(m.MatchDuration?.TotalSeconds ?? 0),
            Map = m.Arena?.ToString(),
            MapName = MatchHelper.GetArenaName(m.Arena),
            MapType = "Rival Wings",
            DataCenter = m.DataCenter,
            GameVersion = m.GameVersion,
            PluginVersion = m.PluginVersion,
            LocalPlayer = m.LocalPlayer?.FullName,
            Favorite = m.IsBookmarked,
            Tags = m.Tags,
            Winner = m.MatchWinner is RivalWingsTeamName w && w != RivalWingsTeamName.Unknown ? Team(w) : null,
            FlyingHighSec = m.FlyingHighTime?.TotalSeconds,
            Flags = m.Flags == RWValidationFlag.None ? null
                : Enum.GetValues<RWValidationFlag>().Where(f => f != RWValidationFlag.None && m.Flags.HasFlag(f)).Select(f => f.ToString()).ToList(),
        };
        foreach(var team in new[] { RivalWingsTeamName.Falcons, RivalWingsTeamName.Ravens }) {
            var td = new TeamDto {
                Placement = m.MatchWinner is null or RivalWingsTeamName.Unknown ? null : (m.MatchWinner == team ? 0 : 1),
            };
            if(m.StructureHealth != null && m.StructureHealth.TryGetValue(team, out var sh)) {
                td.Core = sh.GetValueOrDefault(RivalWingsStructure.Core);
                td.Tower1 = sh.GetValueOrDefault(RivalWingsStructure.Tower1);
                td.Tower2 = sh.GetValueOrDefault(RivalWingsStructure.Tower2);
            }
            if(m.Mercs != null && m.Mercs.TryGetValue(team, out var mercs)) td.Mercs = mercs;
            if(m.Supplies != null && m.Supplies.TryGetValue(team, out var sup)) td.Supplies = sup.ToDictionary(x => x.Key.ToString(), x => x.Value);
            if(m.TeamMechTime != null && m.TeamMechTime.TryGetValue(team, out var mt)) td.MechTimeSec = mt.ToDictionary(x => x.Key.ToString(), x => Math.Round(x.Value, 1));
            dto.Teams[Team(team)] = td;
        }

        var lookup = new Dictionary<string, PlayerDto>();
        foreach(var p in m.Players ?? []) {
            RivalWingsScoreboard? sb = null;
            m.PlayerScoreboards?.TryGetValue(p.Name, out sb);
            Dictionary<RivalWingsMech, double>? pmt = null;
            m.PlayerMechTime?.TryGetValue(p.Name, out pmt);
            var pd = new PlayerDto {
                Name = p.Name.Name,
                World = p.Name.HomeWorld,
                Dc = WorldDc(p.Name.HomeWorld).Dc,
                Region = WorldDc(p.Name.HomeWorld).Region,
                Job = p.Job?.ToString() ?? JobAbbr(p.ClassJobId),
                Role = p.Job != null ? PlayerJobHelper.GetSubRoleFromJob(p.Job)?.ToString() : null,
                Team = Team(p.Team),
                Alliance = p.Alliance,
                IsYou = m.LocalPlayer != null && m.LocalPlayer.Equals(p.Name),
                Kills = sb?.Kills ?? 0,
                Deaths = sb?.Deaths ?? 0,
                Assists = sb?.Assists ?? 0,
                DamageDealt = sb?.DamageDealt ?? 0,
                DamageToPCs = sb?.DamageToPCs ?? 0,
                DamageToOther = sb?.DamageToOther ?? 0,
                DamageTaken = sb?.DamageTaken ?? 0,
                HpRestored = sb?.HPRestored ?? 0,
                Special = sb?.Special1 ?? 0,
                Ceruleum = sb?.Ceruleum,
                MechTimeSec = pmt?.ToDictionary(x => x.Key.ToString(), x => Math.Round(x.Value, 1)),
            };
            dto.Players.Add(pd);
            lookup[p.Name.FullName] = pd;
        }
        // only your own team's six alliances are visible in game
        if(m.AllianceStats != null && m.LocalPlayerTeam is RivalWingsTeamName myTeam) {
            dto.Alliances = m.AllianceStats.OrderBy(x => x.Key).Select(x => new RwAllianceDto {
                Team = Team(myTeam), Alliance = x.Key,
                Soaring = x.Value.SoaringStacks, CeruleumGenerated = x.Value.CeruleumGenerated, CeruleumConsumed = x.Value.CeruleumConsumed,
            }).ToList();
        }

        if(tl != null) {
            if(tl.StructureHealths != null) {
                dto.Structures = tl.StructureHealths.ToDictionary(t => Team(t.Key),
                    t => t.Value.ToDictionary(s => s.Key.ToString(), s => s.Value.Select(e => new[] { Rel(e.Timestamp), (double)e.Health }).ToList()));
            }
            if(tl.MechCounts != null) {
                dto.MechCounts = tl.MechCounts.ToDictionary(t => Team(t.Key),
                    t => t.Value.ToDictionary(s => s.Key.ToString(), s => s.Value.Select(e => new[] { Rel(e.Timestamp), (double)e.Count }).ToList()));
            }
            dto.MercClaims = tl.MercClaims?.Select(e => new RwClaimDto { T = Rel(e.Timestamp), Team = Team(e.Team) }).ToList();
            dto.MidClaims = tl.MidClaims?.Select(e => new RwClaimDto { T = Rel(e.Timestamp), Team = Team(e.Team), Kind = MatchHelper.GetSuppliesName(e.Kind) }).ToList();
            AttachCombat(dto, tl.GetCombatLog(), tl.SelfShield, Rel, lookup, includeRawCombat);
            if(tl.NearbyNpcDamage is { Count: > 0 } npcDmg) {
                List<NpcDamageBucket> buckets;
                lock(npcDmg) { buckets = npcDmg.ToList(); }
                var hpList = tl.NearbyNpcHp ?? [];
                List<NpcHpSample> hp;
                lock(hpList) { hp = hpList.ToList(); }
                var structureOf = MatchStructures(hp, tl.StructureHealths);
                dto.NearbyNpc = buckets.Select(b => new NpcHitDto {
                    Id = b.TargetId, Name = b.TargetName, MaxHp = b.TargetMaxHp, Structure = structureOf.GetValueOrDefault(b.TargetId),
                    Source = b.Source switch {
                        NpcDamageSource.PlayerInMech or NpcDamageSource.YouInMech => "mech",
                        NpcDamageSource.PlayerCannon or NpcDamageSource.YouCannon => "cannon",
                        NpcDamageSource.Npc => "npc", _ => "foot" },
                    Machina = b.Machina is "Chaser" or "Oppressor" or "Justice" ? b.Machina : null,
                    You = b.Source is NpcDamageSource.YouOnFoot or NpcDamageSource.YouInMech or NpcDamageSource.YouCannon ? true : null,
                    Minute = b.Minute, Damage = b.Damage, Hits = b.Hits,
                }).ToList();
            }
        }
        return dto;
    }

    /// <summary>
    /// Which tower/core each target was: the game reports each structure's integrity %, and the targets' HP % came with
    /// the hits. A target whose HP % follows a structure's integrity is that structure.
    /// </summary>
    private static Dictionary<uint, string> MatchStructures(List<NpcHpSample> hp,
        Dictionary<RivalWingsTeamName, Dictionary<RivalWingsStructure, List<Types.Event.RivalWings.StructureHealthEvent>>>? structures) {
        var result = new Dictionary<uint, string>();
        if(structures == null || hp.Count == 0) return result;
        var series = structures.SelectMany(t => t.Value.Select(s => (Label: $"{MatchHelper.GetTeamName(t.Key)} {(s.Key == RivalWingsStructure.Core ? "Core" : s.Key == RivalWingsStructure.Tower1 ? "Tower 1" : "Tower 2")}",
            Points: s.Value.OrderBy(e => e.Timestamp).ToList()))).Where(x => x.Points.Count > 0).ToList();
        static int At(List<Types.Event.RivalWings.StructureHealthEvent> pts, DateTime t) {
            int v = 100;
            foreach(var p in pts) { if(p.Timestamp <= t.AddSeconds(1.5)) v = p.Health; else break; }
            return v;
        }
        var used = new HashSet<string>();
        var candidates = new List<(uint Id, string Label, double Score)>();
        foreach(var g in hp.GroupBy(x => x.TargetId)) {
            var samples = g.Where(x => x.Percent < 100).ToList();
            if(samples.Count < 2) continue;
            foreach(var (label, pts) in series) {
                int ok = samples.Count(x => Math.Abs(At(pts, x.Timestamp) - x.Percent) <= 1);
                double score = (double)ok / samples.Count;
                if(ok >= 2 && score >= .6) candidates.Add((g.Key, label, score * Math.Min(1, samples.Count / 5.0)));
            }
        }
        foreach(var c in candidates.OrderByDescending(c => c.Score)) {
            if(result.ContainsKey(c.Id) || used.Contains(c.Label)) continue;
            result[c.Id] = c.Label;
            used.Add(c.Label);
        }
        return result;
    }

    /// <summary>Moves the raw combat log into <see cref="MatchDto.CombatGz"/> (gzip + base64) to keep HTML reports small.</summary>
    private static MatchDto PackCombat(MatchDto dto) {
        if(dto.Combat == null) return dto;
        using var ms = new MemoryStream();
        using(var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true)) {
            JsonSerializer.Serialize(gz, dto.Combat, JsonOptions);
        }
        dto.CombatGz = Convert.ToBase64String(ms.ToArray());
        dto.Combat = null;
        return dto;
    }

    internal Task<string?> ExportFrontlineJson(IEnumerable<FrontlineMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            var report = new ReportDto {
                Mode = list.Count == 1 ? "match" : "history",
                Matches = list.Select(m => BuildMatch(m, _plugin.FLCache.GetTimeline(m), true)).ToList(),
            };
            var path = Path.Combine(ExportDirectory, list.Count == 1
                ? $"FL_{Stamp(list[0].DutyStartTime)}_{Safe(MatchHelper.GetFrontlineArenaName(list[0].Arena))}.json"
                : $"FL_history_{Stamp(DateTime.UtcNow)}_{list.Count}matches.json");
            File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }), Encoding.UTF8);
            return path;
        });
    }

    /// <summary>One row per player per match (the full 72-player scoreboard), plus a second file with your combat log.</summary>
    internal Task<string?> ExportFrontlineCsv(IEnumerable<FrontlineMatch> matches) {
        return Task.Run<string?>(() => {
            var list = matches.Where(IsExportable).OrderBy(x => x.DutyStartTime).ToList();
            if(list.Count == 0) return null;
            var stamp = Stamp(DateTime.UtcNow);
            var sb = new StringBuilder();
            sb.AppendLine(Csv("match_id", "start_utc", "map", "mode", "duration_s", "team", "team_placement", "team_points", "player", "world", "job",
                "alliance", "is_you", "kills", "deaths", "assists", "damage_dealt", "damage_to_pcs", "damage_to_other", "damage_taken", "hp_restored",
                "special", "occupations", "claim_time_s", "max_battle_high"));
            var combat = new StringBuilder();
            combat.AppendLine(Csv("match_id", "start_utc", "map", "t_s", "direction", "kind", "skill", "other", "other_job", "other_team", "damage", "shield", "heal",
                "mp_drain", "crit", "direct_hit", "blocked", "parried", "missed", "invulnerable", "killing_blow", "pet"));
            foreach(var m in list) {
                var dto = BuildMatch(m, _plugin.FLCache.GetTimeline(m), true);
                foreach(var p in dto.Players) {
                    var team = dto.Teams.GetValueOrDefault(p.Team);
                    sb.AppendLine(Csv(dto.Id, dto.Start, dto.MapName, dto.MapType, dto.DurationSec, p.Team, (team?.Placement ?? -1) + 1, team?.TotalPoints,
                        p.Name, p.World, p.Job, p.Alliance, p.IsYou, p.Kills, p.Deaths, p.Assists, p.DamageDealt, p.DamageToPCs, p.DamageToOther,
                        p.DamageTaken, p.HpRestored, p.Special, p.Occupations, p.ClaimTimeSec, p.MaxBattleHigh));
                }
                foreach(var c in dto.Combat ?? []) {
                    combat.AppendLine(Csv(dto.Id, dto.Start, dto.MapName, c.T, c.Dir, c.Kind, c.Name, c.Other, c.OtherJob, c.OtherTeam, c.Dmg, c.Shield, c.Heal,
                        c.MpDrain, c.Crit, c.Dh, c.Blocked, c.Parried, c.Miss, c.Invuln, c.Kb, c.Pet));
                }
            }
            var path = Path.Combine(ExportDirectory, $"FL_scoreboards_{stamp}_{list.Count}matches.csv");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(ExportDirectory, $"FL_combatlog_{stamp}_{list.Count}matches.csv"), combat.ToString(), new UTF8Encoding(true));
            return path;
        });
    }

    /// <summary>Used by IPC: any match type as JSON. Frontline matches use the export schema.</summary>
    internal string SerializeMatch(PvpMatch match) {
        if(match is RivalWingsMatch rw) {
            return JsonSerializer.Serialize(new ReportDto {
                Mode = "match", Game = "rw",
                Matches = [BuildMatch(rw, _plugin.RWCache.GetTimeline(rw), true)],
            }, JsonOptions);
        }
        if(match is FrontlineMatch fl) {
            return JsonSerializer.Serialize(new ReportDto {
                Mode = "match",
                Matches = [BuildMatch(fl, _plugin.FLCache.GetTimeline(fl), true)],
            }, JsonOptions);
        }
        return JsonSerializer.Serialize(match, match.GetType(), JsonOptions);
    }

    internal string? OpenExportFolder() {
        OpenFile(ExportDirectory);
        return ExportDirectory;
    }

    internal void OpenFile(string path) {
        try {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        } catch(Exception e) {
            _plugin.Log.Warning(e, $"could not open {path}");
        }
    }

    // ───────────────────────────── building the export model ─────────────────────────────

    private MatchDto BuildMatch(FrontlineMatch m, FrontlineMatchTimeline? tl, bool includeRawCombat, ShotMode shot = ShotMode.None) {
        var t0 = m.MatchStartTime ?? m.DutyStartTime;
        double Rel(DateTime t) => Math.Round((t - t0).TotalSeconds, 2);

        var dto = new MatchDto {
            Id = m.Id.ToString(),
            DutyStart = m.DutyStartTime,
            Start = t0,
            DurationSec = (int)(m.MatchDuration?.TotalSeconds ?? 0),
            Map = m.Arena?.ToString(),
            MapName = MatchHelper.GetFrontlineArenaName(m.Arena),
            MapType = MatchHelper.GetFrontlineArenaType(m.Arena),
            Screenshot = ShotFor(m, shot),
            DataCenter = m.DataCenter,
            GameVersion = m.GameVersion,
            PluginVersion = m.PluginVersion,
            LocalPlayer = m.LocalPlayer?.FullName,
            Favorite = m.IsBookmarked,
            Tags = m.Tags,
            WolfMarks = m.WolfMarks,
            SeriesXP = m.SeriesXP,
            JobXP = m.JobXP,
            BattleHighVTimeSec = m.BattleHighVTime?.TotalSeconds,
            BattleHighSpike = m.BattleHighSpike,
            BattleHighSpikeTimeSec = m.BattleHighSpikeTime?.TotalSeconds,
            MomentaryPointAdvantage = m.MomentaryPointAdvantage,
            MomentaryPointDeficit = m.MomentaryPointDeficit,
            Teams = m.Teams.ToDictionary(x => x.Key.ToString(), x => new TeamDto {
                Placement = x.Value.Placement,
                TotalPoints = x.Value.TotalPoints,
                KillPoints = x.Value.KillPoints,
                DeathPointLosses = x.Value.DeathPointLosses,
                OccupationPoints = x.Value.OccupationPoints,
                TargetablePoints = x.Value.TargetablePoints,
                DronePoints = x.Value.DronePoints,
            }),
        };

        var lookup = new Dictionary<string, PlayerDto>();
        foreach(var p in m.Players) {
            m.PlayerScoreboards.TryGetValue(p.Name, out var sb);
            int? maxBh = null;
            if(m.MaxBattleHigh != null && m.MaxBattleHigh.TryGetValue(p.Name, out var bh)) maxBh = bh;
            var pd = new PlayerDto {
                Name = p.Name.Name,
                World = p.Name.HomeWorld,
                Dc = WorldDc(p.Name.HomeWorld).Dc,
                Region = WorldDc(p.Name.HomeWorld).Region,
                Job = p.Job?.ToString() ?? JobAbbr(p.ClassJobId),
                Role = p.Job != null ? PlayerJobHelper.GetSubRoleFromJob(p.Job)?.ToString() : null,
                Team = p.Team.ToString(),
                Alliance = p.Alliance,
                IsYou = m.LocalPlayer != null && m.LocalPlayer.Equals(p.Name),
                Kills = sb?.Kills ?? 0,
                Deaths = sb?.Deaths ?? 0,
                Assists = sb?.Assists ?? 0,
                DamageDealt = sb?.DamageDealt ?? 0,
                DamageToPCs = sb?.DamageToPCs ?? 0,
                DamageToOther = sb?.DamageToOther ?? 0,
                DamageTaken = sb?.DamageTaken ?? 0,
                HpRestored = sb?.HPRestored ?? 0,
                Special = sb?.Special1 ?? 0,
                Occupations = sb?.Occupations ?? 0,
                ClaimTimeSec = (int)(sb?.ClaimTime.TotalSeconds ?? 0),
                MaxBattleHigh = maxBh,
            };
            dto.Players.Add(pd);
            lookup[p.Name.FullName] = pd;
        }

        if(tl != null) {
            if(tl.TeamPoints != null) {
                dto.TeamPoints = tl.TeamPoints.ToDictionary(x => x.Key.ToString(),
                    x => x.Value.Select(e => new[] { Rel(e.Timestamp), e.Points }).ToList());
            }
            if(tl.SelfBattleHigh != null) {
                dto.BattleHigh = tl.SelfBattleHigh.Select(e => new[] { Rel(e.Timestamp), e.Count }).ToList();
            }
            AttachCombat(dto, tl.GetCombatLog(), tl.SelfShield, Rel, lookup, includeRawCombat);
        }
        return dto;
    }


    /// <summary>Adds your combat log (and shield samples) to a match. Shared by Frontline and Rival Wings.</summary>
    private void AttachCombat(MatchDto dto, List<CombatLogEntry>? combatLog, List<ShieldSample>? selfShield, Func<DateTime, double> Rel,
        Dictionary<string, PlayerDto> lookup, bool includeRawCombat) {
        if(combatLog != null) {
            List<CombatLogEntry> log;
            lock(combatLog) { log = combatLog.ToList(); }
            var rows = log.Select(e => {
                lookup.TryGetValue(e.Other, out var other);
                return new CombatDto {
                    T = Rel(e.Timestamp),
                    Dir = e.Direction switch { CombatDirection.Dealt => "out", CombatDirection.Taken => "in", _ => "self" },
                    Kind = e.Kind.ToString().ToLowerInvariant(),
                    Id = e.ActionId,
                    Name = e.ActionName,
                    Icon = e.Icon == 0 ? null : e.Icon,
                    Pet = e.FromPet ? true : null,
                    Other = e.Other,
                    OtherPlayer = e.OtherIsPlayer,
                    OtherJob = other?.Job ?? JobAbbr(e.OtherClassJobId),
                    OtherTeam = other?.Team,
                    OtherHp = e.OtherHpBefore,
                    OtherMaxHp = e.OtherMaxHp,
                    // total damage = HP damage + damage soaked by shields (matches the game's scoreboard)
                    Dmg = e.Damage + (e.ShieldAbsorbed ?? 0) == 0 ? null : e.Damage + (e.ShieldAbsorbed ?? 0),
                    Shield = e.ShieldAbsorbed is > 0 ? e.ShieldAbsorbed : null,
                    Heal = e.Heal == 0 ? null : e.Heal,
                    MpDrain = e.MpDrain == 0 ? null : e.MpDrain,
                    MpGain = e.MpGain == 0 ? null : e.MpGain,
                    Crit = e.Crit ? true : null,
                    Dh = e.DirectHit ? true : null,
                    Blocked = e.Blocked ? true : null,
                    Parried = e.Parried ? true : null,
                    Miss = e.Missed ? true : null,
                    Invuln = e.Invulnerable ? true : null,
                    StatusApplied = e.StatusesApplied == 0 ? null : e.StatusesApplied,
                    StatusResisted = e.StatusesResisted == 0 ? null : e.StatusesResisted,
                    Kb = e.KillingBlow ? true : null,
                    Mech = e.InMech ? true : null,
                    OtherMech = e.OtherMech,
                    Seq = e.GlobalSequence == 0 ? null : e.GlobalSequence,
                    Statuses = e.AppliedStatusIds is { Count: > 0 } ids ? new List<uint>(ids) : null,
                    Lifesteal = e.Lifesteal ? true : null,
                    Via = e.Via,
                    SelfHp = e.Heal > 0 ? e.SelfHp : null,
                    SelfMaxHp = e.Heal > 0 ? e.SelfMaxHp : null,
                    X = e.SelfX is float x ? MathF.Round(x, 1) : null,
                    Z = e.SelfZ is float z ? MathF.Round(z, 1) : null,
                };
            }).ToList();
            dto.Actions = rows.Where(r => r.Kind == "action" || r.Kind == "death").Select(r => r.Id).Distinct()
                .Select(id => (id, info: ActionMeta(id))).Where(x => x.info != null)
                .ToDictionary(x => x.id.ToString(), x => x.info!);
            // names of every status that shows up (crowd control, buffs...) so the report can tell what they are
            var statusSheet = _plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>();
            dto.Statuses = rows.SelectMany(r => r.Statuses ?? []).Distinct()
                .Select(id => (id, row: statusSheet.GetRowOrDefault(id)))
                .Where(x => x.row != null && !string.IsNullOrEmpty(x.row.Value.Name.ExtractText()))
                .ToDictionary(x => x.id.ToString(), x => x.row!.Value.Name.ExtractText());
            if(selfShield is { Count: > 0 } shield) {
                List<ShieldSample> samples;
                lock(shield) { samples = shield.ToList(); }
                dto.SelfShield = samples.Select(s => new[] { Rel(s.Timestamp), Math.Round(s.Percent * (double)s.MaxHp / 100), s.Percent }).ToList();
            }
            dto.CombatSummary = Summarize(rows, dto.SelfShield);
            if(includeRawCombat) dto.Combat = rows;
        }
    }

    /// <summary>
    /// Credits each increase of your shield to what caused it: your own action within 1.5 s before it (e.g. Ogi Namikiri),
    /// otherwise a teammate's action on you in that window ("Galvanize (from Name World)"), otherwise "Unknown".
    /// </summary>
    internal static List<(double T, double Amount, string Source)> ShieldGains(List<CombatDto> rows, List<double[]>? samples) {
        var gains = new List<(double, double, string)>();
        if(samples == null) return gains;
        double prev = 0;
        foreach(var s in samples) {
            double t = s[0], hp = s[1];
            if(hp > prev) {
                var mine = rows.LastOrDefault(r => r.Kind == "action" && (r.Dir == "out" || r.Dir == "self") && r.T >= t - 1.5 && r.T <= t + 0.3);
                var ally = mine == null ? rows.LastOrDefault(r => r.Kind == "action" && r.Dir == "in" && (r.Dmg ?? 0) == 0 && r.T >= t - 1.5 && r.T <= t + 0.3) : null;
                gains.Add((t, hp - prev, mine?.Name ?? (ally != null ? $"{ally.Name} (from {ally.Other})" : "Unknown")));
            }
            prev = hp;
        }
        return gains;
    }

    private static CombatSummaryDto Summarize(List<CombatDto> rows, List<double[]>? shieldSamples = null) {
        static List<SkillRowDto> Skills(IEnumerable<CombatDto> src) => src.Where(r => r.Kind != "death")
            .GroupBy(r => (r.Name, r.Kind)).Select(g => new SkillRowDto {
                Name = g.Key.Name, Kind = g.Key.Kind, Icon = g.First().Icon,
                Hits = g.Count(), Damage = g.Sum(r => r.Dmg ?? 0), ShieldDamage = g.Sum(r => r.Shield ?? 0), Heal = g.Sum(r => r.Heal ?? 0),
                Crits = g.Count(r => r.Crit == true), DirectHits = g.Count(r => r.Dh == true),
                MaxHit = g.Max(r => r.Dmg ?? 0), KillingBlows = g.Count(r => r.Kb == true),
            }).OrderByDescending(r => r.Damage + r.Heal).ToList();
        static List<OtherRowDto> Others(IEnumerable<CombatDto> src) => src.Where(r => r.Kind != "death")
            .GroupBy(r => r.Other).Select(g => new OtherRowDto {
                Name = g.Key, Job = g.First().OtherJob, Team = g.First().OtherTeam,
                Hits = g.Count(), Damage = g.Sum(r => r.Dmg ?? 0), Heal = g.Sum(r => r.Heal ?? 0),
                KillingBlows = g.Count(r => r.Kb == true),
            }).OrderByDescending(r => r.Damage).ToList();
        var outRows = rows.Where(r => r.Dir == "out").ToList();
        var inRows = rows.Where(r => r.Dir == "in").ToList();
        var casts = GroupCasts(outRows);
        var dealt = Skills(outRows);
        foreach(var s in dealt.Where(s => s.Kind is "action" or "reflect")) {
            var mine = casts.Where(c => c.Name == s.Name).ToList();
            s.Casts = mine.Count;
            s.MaxTargets = mine.Count > 0 ? mine.Max(c => c.Targets) : 0;
            s.BestCast = mine.Count > 0 ? mine.Max(c => c.Total) : 0;
            s.TickDamage = mine.Sum(c => c.TickDamage);
        }
        return new CombatSummaryDto {
            TopCasts = casts.OrderByDescending(c => c.Total).Take(15).ToList(),
            Dealt = dealt,
            Taken = Skills(inRows),
            SelfSkills = Skills(rows.Where(r => r.Dir == "self")),
            Targets = Others(outRows),
            Sources = Others(inRows),
            HealSelf = rows.Where(r => r.Dir == "self").Sum(r => r.Heal ?? 0),
            HealToOthers = outRows.Sum(r => r.Heal ?? 0),
            HealReceived = inRows.Sum(r => r.Heal ?? 0),
            Overheal = rows.Where(r => r.Dir is "self" or "out").Sum(r => OverhealOf(r)),
            HealSources = rows.Where(r => r.Dir == "self" && (r.Heal ?? 0) > 0).GroupBy(r => HealLabel(r))
                .Select(g => new HealSourceDto { Source = g.Key, Hits = g.Count(), Total = g.Sum(r => r.Heal ?? 0), Overheal = g.Sum(r => OverhealOf(r)), Crits = g.Count(r => r.Crit == true) })
                .OrderByDescending(x => x.Total).ToList(),
            ShieldGained = (long)ShieldGains(rows, shieldSamples).Sum(g => g.Amount),
            ShieldAbsorbedOnYou = inRows.Sum(r => r.Shield ?? 0),
            ShieldExpired = shieldSamples == null ? 0 : (long)Math.Max(0, ShieldDrops(shieldSamples) - inRows.Sum(r => r.Shield ?? 0)),
            ShieldSources = ShieldGains(rows, shieldSamples).GroupBy(g => g.Source)
                .Select(g => new ShieldSourceDto { Source = g.Key, Times = g.Count(), Total = (long)g.Sum(x => x.Amount), Biggest = (long)g.Max(x => x.Amount) })
                .OrderByDescending(x => x.Total).ToList(),
            Reflected = outRows.Where(r => r.Kind == "reflect").Sum(r => r.Dmg ?? 0),
            ReflectHits = outRows.Count(r => r.Kind == "reflect"),
            ReflectKills = outRows.Count(r => r.Kind == "reflect" && r.Kb == true),
            Kills = outRows.Count(r => r.Kind == "death"),
            Deaths = inRows.Count(r => r.Kind == "death"),
        };
    }

    /// <summary>
    /// Groups your outgoing action hits into casts. Hits from one cast share the server's effect
    /// sequence number; hits without one fall back to same action within 0.5 s.
    /// </summary>
    internal static List<CastDto> GroupCasts(IEnumerable<CombatDto> outRows) {
        var casts = new List<CastDto>();
        CastDto? last = null;
        var rows = outRows.ToList();
        foreach(var r in rows.Where(r => r.Kind is "action" or "reflect").OrderBy(r => r.Kind == "reflect").ThenBy(r => r.T)) {
            bool same;
            if(r.Kind == "reflect") {
                // everything one reflect status (e.g. a Chiten) sends back within 15 s counts as one "cast"
                same = last != null && last.Reflect == true && last.Name == r.Name && r.T - last.T <= 15;
            } else {
                same = last != null && last.Id == r.Id &&
                    (r.Seq != null ? r.Seq == last.SeqKey : Math.Abs(r.T - last.T) <= 0.5);
            }
            if(!same) {
                last = new CastDto { T = r.T, Id = r.Id, Name = r.Name, X = r.X, Z = r.Z, SeqKey = r.Seq, Reflect = r.Kind == "reflect" ? true : null };
                casts.Add(last);
            }
            var hit = last!.Hits.FirstOrDefault(h => h.Other == r.Other);
            if(hit == null) {
                hit = new CastHitDto { Other = r.Other, Job = r.OtherJob, Team = r.OtherTeam };
                last.Hits.Add(hit);
            }
            hit.Dmg += r.Dmg ?? 0;
            hit.Shield += r.Shield ?? 0;
            hit.Heal += r.Heal ?? 0;
            if(r.Crit == true) hit.Crit = true;
            if(r.Dh == true) hit.Dh = true;
            if(r.Kb == true) hit.Kb = true;
            foreach(var s in r.Statuses ?? []) last.AppliedStatuses.Add(s);
            last.Damage += r.Dmg ?? 0;
            last.ShieldDamage += r.Shield ?? 0;
            last.Heal += r.Heal ?? 0;
            if(r.Crit == true) last.Crits++;
            if(r.Kb == true) last.Kills++;
            last.Targets = last.Hits.Count;
        }
        casts.Sort((a, b) => a.T.CompareTo(b.T));
        AttachTicks(casts.Where(c => c.Reflect != true).ToList(), rows.Where(r => r.Kind is "dot" or "hot"));
        return casts;
    }

    /// <summary>
    /// Credits each of your DoT/HoT ticks to the cast that applied it: the latest earlier cast (within 60 s) that
    /// hit the same player and either applied that status id, shares the status's name, or applied some status.
    /// Ticks with no matching cast are left unattributed (shown as their own lane in the report).
    /// </summary>
    internal static void AttachTicks(List<CastDto> casts, IEnumerable<CombatDto> ticks) {
        foreach(var tick in ticks.OrderBy(t => t.T)) {
            CastDto? best = null;
            int bestScore = 0;
            for(int i = casts.Count - 1; i >= 0; i--) {
                var c = casts[i];
                if(c.T > tick.T) continue;
                if(tick.T - c.T > 60) break;
                if(!c.Hits.Any(h => h.Other == tick.Other)) continue;
                int score = c.AppliedStatuses.Contains(tick.Id) ? 3
                    : string.Equals(c.Name, tick.Name, StringComparison.OrdinalIgnoreCase) ? 2
                    : c.AppliedStatuses.Count > 0 ? 1 : 0;
                if(score > bestScore) {
                    best = c;
                    bestScore = score;
                    if(score == 3) break;
                }
            }
            if(best == null) continue;
            tick.CastT = best.T;
            best.Ticks++;
            best.TickDamage += tick.Dmg ?? 0;
            best.TickHeal += tick.Heal ?? 0;
            best.LastTickT = tick.T;
            var hit = best.Hits.First(h => h.Other == tick.Other);
            hit.Ticks++;
            hit.TickDmg += tick.Dmg ?? 0;
            hit.TickHeal += tick.Heal ?? 0;
            if(tick.Kb == true) {
                hit.Kb = true;
                best.Kills++;
            }
        }
    }

    private readonly Dictionary<uint, ActionMetaDto?> _actionMetaCache = [];

    private ActionMetaDto? ActionMeta(uint id) {
        if(!_actionMetaCache.TryGetValue(id, out var meta)) {
            var row = _plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id);
            meta = row is null ? null : new ActionMetaDto {
                Name = row.Value.Name.ExtractText(),
                RecastSec = row.Value.Recast100ms / 10.0,
                MaxCharges = row.Value.MaxCharges,
                Icon = row.Value.Icon,
            };
            _actionMetaCache[id] = meta;
        }
        return meta;
    }

    /// <summary>How a heal on you is listed: "Bloodbath + Chiten (when hit)", "Bloodbath (lifesteal on Hyosetsu)", "Recuperate", "Regen (HoT)".</summary>
    internal static string HealLabel(CombatDto r) {
        if(r.Lifesteal == true) {
            if(r.Name.EndsWith("(when hit)")) return r.Name;
            return $"{r.Via ?? "Lifesteal"} (lifesteal on {r.Name})";
        }
        return r.Kind == "hot" ? $"{r.Name} (HoT)" : r.Name;
    }

    /// <summary>Part of a heal that went past full HP (estimate from HP before the heal).</summary>
    internal static long OverhealOf(CombatDto r) {
        long heal = r.Heal ?? 0;
        if(heal <= 0) return 0;
        uint? hp = r.Dir == "out" ? r.OtherHp : r.SelfHp, max = r.Dir == "out" ? r.OtherMaxHp : r.SelfMaxHp;
        if(hp == null || max == null || max == 0) return 0;
        return Math.Max(0, heal - Math.Max(0, (long)max.Value - hp.Value));
    }

    private static double ShieldDrops(List<double[]> samples) {
        double prev = 0, drops = 0;
        foreach(var s in samples) {
            if(s[1] < prev) drops += prev - s[1];
            prev = s[1];
        }
        return drops;
    }

    private string? JobAbbr(uint? classJobId) {
        if(classJobId is null or 0) return null;
        if(!_jobAbbrCache.TryGetValue(classJobId.Value, out var abbr)) {
            abbr = _plugin.DataManager.GetExcelSheet<ClassJob>().GetRowOrDefault(classJobId.Value)?.Abbreviation.ExtractText() ?? "";
            _jobAbbrCache[classJobId.Value] = abbr;
        }
        return abbr.Length == 0 ? null : abbr;
    }

    private string WriteHtml(ReportDto report, string fileName) {
        string template;
        using(var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(TemplateResource)
            ?? throw new InvalidOperationException($"missing embedded resource {TemplateResource}"))
        using(var reader = new StreamReader(stream)) {
            template = reader.ReadToEnd();
        }
        // default encoder escapes <, >, & so the JSON is safe inside a <script> block
        var json = JsonSerializer.Serialize(report, JsonOptions);
        var path = Path.Combine(ExportDirectory, fileName);
        File.WriteAllText(path, template.Replace(DataPlaceholder, json), Encoding.UTF8);
        return path;
    }

    private static string Stamp(DateTime t) => t.ToLocalTime().ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture);
    private static string Safe(string s) => string.Concat(s.Where(c => char.IsLetterOrDigit(c) || c == '-')).Trim();

    private static string Csv(params object?[] values) => string.Join(",", values.Select(v => {
        var s = v switch {
            null => "",
            DateTime d => d.ToString("o", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? "",
        };
        // a text cell starting with = + - @ would run as a formula in Excel: make it plain text
        if(v is string && s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }));

    // ───────────────────────────── export schema (see docs/EXPORT_SCHEMA.md) ─────────────────────────────

    internal class ReportDto {
        public int Schema { get; set; } = SchemaVersion;
        public string Plugin { get; set; } = $"FLStats Plus {Assembly.GetExecutingAssembly().GetName().Version}";
        public DateTime Generated { get; set; } = DateTime.UtcNow;
        public string Mode { get; set; } = "history";
        /// <summary>"fl" = Frontline, "rw" = Rival Wings</summary>
        public string Game { get; set; } = "fl";
        /// <summary>accent colour the report opens with (#rrggbb), null = the default blue; viewers can change it in the report</summary>
        public string? Accent { get; set; } = ReportAccent;
        public List<MatchDto> Matches { get; set; } = [];
    }

    /// <summary>Set from the settings: the accent colour new exports are written with.</summary>
    internal static string? ReportAccent { get; set; }

    internal class MatchDto {
        public string Id { get; set; } = "";
        public DateTime DutyStart { get; set; }
        public DateTime Start { get; set; }
        public int DurationSec { get; set; }
        public string? Map { get; set; }
        public string MapName { get; set; } = "";
        public string MapType { get; set; } = "";
        public string? DataCenter { get; set; }
        public string? GameVersion { get; set; }
        public string? PluginVersion { get; set; }
        public string? LocalPlayer { get; set; }
        public bool Favorite { get; set; }
        public string? Tags { get; set; }
        public int? WolfMarks { get; set; }
        public int? SeriesXP { get; set; }
        public long? JobXP { get; set; }
        public double? BattleHighVTimeSec { get; set; }
        public int? BattleHighSpike { get; set; }
        public double? BattleHighSpikeTimeSec { get; set; }
        public int? MomentaryPointAdvantage { get; set; }
        public int? MomentaryPointDeficit { get; set; }
        public Dictionary<string, TeamDto> Teams { get; set; } = [];
        public List<PlayerDto> Players { get; set; } = [];
        /// <summary>results-scoreboard screenshot: data:image/png;base64,… or file:///… on the PC that exported it</summary>
        public string? Screenshot { get; set; }
        /// <summary>team → [[seconds, points], ...]</summary>
        public Dictionary<string, List<double[]>>? TeamPoints { get; set; }
        /// <summary>Your shield whenever it changed: [[seconds, shield HP, % of max HP], ...]</summary>
        public List<double[]>? SelfShield { get; set; }
        /// <summary>[[seconds, battle high level], ...]</summary>
        public List<double[]>? BattleHigh { get; set; }
        public CombatSummaryDto? CombatSummary { get; set; }
        public List<CombatDto>? Combat { get; set; }
        /// <summary>HTML history reports: <see cref="Combat"/> as gzip-compressed JSON, base64. Unpacked when the match is opened.</summary>
        public string? CombatGz { get; set; }
        /// <summary>action id → recast / charges, for the cooldown lanes in the ability timeline</summary>
        public Dictionary<string, ActionMetaDto>? Actions { get; set; }
        /// <summary>status id → name, for statuses in the combat log</summary>
        public Dictionary<string, string>? Statuses { get; set; }

        // ── Rival Wings only ──
        public string? Winner { get; set; }
        public double? FlyingHighSec { get; set; }
        public List<string>? Flags { get; set; }
        /// <summary>your team's alliances A-F → soaring stacks / ceruleum</summary>
        public List<RwAllianceDto>? Alliances { get; set; }
        /// <summary>team → structure → [[seconds, integrity %], ...]</summary>
        public Dictionary<string, Dictionary<string, List<double[]>>>? Structures { get; set; }
        /// <summary>team → mech → [[seconds, how many are out], ...]</summary>
        public Dictionary<string, Dictionary<string, List<double[]>>>? MechCounts { get; set; }
        /// <summary>[[seconds, team]] when the mercenaries were claimed</summary>
        public List<RwClaimDto>? MercClaims { get; set; }
        /// <summary>mid supplies claims</summary>
        public List<RwClaimDto>? MidClaims { get; set; }
        /// <summary>damage to towers, cores and other non-players that your client saw, per target / source / minute</summary>
        public List<NpcHitDto>? NearbyNpc { get; set; }
    }

    internal class NpcHitDto {
        /// <summary>the game's id for this target during the match</summary>
        public uint Id { get; set; }
        public string Name { get; set; } = "";
        public uint MaxHp { get; set; }
        /// <summary>e.g. "Ravens Tower 1" when the target was matched to a structure by its HP</summary>
        public string? Structure { get; set; }
        /// <summary>foot, mech, cannon or npc</summary>
        public string Source { get; set; } = "";
        /// <summary>Chaser / Oppressor / Justice for mech hits recognised by their action</summary>
        public string? Machina { get; set; }
        public bool? You { get; set; }
        public int Minute { get; set; }
        public long Damage { get; set; }
        public int Hits { get; set; }
    }

    internal class RwAllianceDto {
        public string Team { get; set; } = "";
        public int Alliance { get; set; }
        public int Soaring { get; set; }
        public int CeruleumGenerated { get; set; }
        public int CeruleumConsumed { get; set; }
    }

    internal class RwClaimDto {
        public double T { get; set; }
        public string Team { get; set; } = "";
        public string? Kind { get; set; }
    }

    internal class ActionMetaDto {
        public string Name { get; set; } = "";
        public double RecastSec { get; set; }
        public int MaxCharges { get; set; }
        public uint? Icon { get; set; }
    }

    /// <summary>One use of an ability: every target its effect packet hit, added together.</summary>
    internal class CastDto {
        public double T { get; set; }
        public uint Id { get; set; }
        public string Name { get; set; } = "";
        public int Targets { get; set; }
        /// <summary>Direct damage incl. shields.</summary>
        public long Damage { get; set; }
        /// <summary>Part of <see cref="Damage"/> that hit shields.</summary>
        public long ShieldDamage { get; set; }
        public long Heal { get; set; }
        public int Crits { get; set; }
        public int Kills { get; set; }
        public float? X { get; set; }
        public float? Z { get; set; }
        /// <summary>DoT/HoT ticks from statuses this cast applied.</summary>
        public int Ticks { get; set; }
        public long TickDamage { get; set; }
        public long TickHeal { get; set; }
        public double? LastTickT { get; set; }
        /// <summary>True for damage reflected by one of your statuses (e.g. Chiten): one "cast" per activation window.</summary>
        public bool? Reflect { get; set; }
        /// <summary>Direct damage + tick damage.</summary>
        public long Total => Damage + TickDamage;
        public List<CastHitDto> Hits { get; set; } = [];
        internal uint? SeqKey;
        internal HashSet<uint> AppliedStatuses = [];
    }

    internal class CastHitDto {
        public string Other { get; set; } = "";
        public string? Job { get; set; }
        public string? Team { get; set; }
        public long Dmg { get; set; }
        public long Shield { get; set; }
        public long Heal { get; set; }
        public bool? Crit { get; set; }
        public bool? Dh { get; set; }
        public bool? Kb { get; set; }
        public int Ticks { get; set; }
        public long TickDmg { get; set; }
        public long TickHeal { get; set; }
    }

    internal class TeamDto {
        public int? Placement { get; set; }
        public int TotalPoints { get; set; }
        public int KillPoints { get; set; }
        public int DeathPointLosses { get; set; }
        public int OccupationPoints { get; set; }
        public int TargetablePoints { get; set; }
        public int DronePoints { get; set; }
        // ── Rival Wings only ──
        public int? Core { get; set; }
        public int? Tower1 { get; set; }
        public int? Tower2 { get; set; }
        public int? Mercs { get; set; }
        public Dictionary<string, int>? Supplies { get; set; }
        /// <summary>mech → seconds the team spent in it</summary>
        public Dictionary<string, double>? MechTimeSec { get; set; }
    }

    internal class PlayerDto {
        public string Name { get; set; } = "";
        public string World { get; set; } = "";
        /// <summary>Data center of the player's home world</summary>
        public string? Dc { get; set; }
        public string? Region { get; set; }
        public string? Job { get; set; }
        public string? Role { get; set; }
        public string Team { get; set; } = "";
        public int Alliance { get; set; }
        public bool IsYou { get; set; }
        public long Kills { get; set; }
        public long Deaths { get; set; }
        public long Assists { get; set; }
        public long DamageDealt { get; set; }
        public long DamageToPCs { get; set; }
        public long DamageToOther { get; set; }
        public long DamageTaken { get; set; }
        public long HpRestored { get; set; }
        public long Special { get; set; }
        public long Occupations { get; set; }
        public int ClaimTimeSec { get; set; }
        public int? MaxBattleHigh { get; set; }
        // ── Rival Wings only ──
        public long? Ceruleum { get; set; }
        /// <summary>mech → seconds this player piloted it</summary>
        public Dictionary<string, double>? MechTimeSec { get; set; }
    }

    internal class CombatDto {
        public double T { get; set; }
        public string Dir { get; set; } = "";
        public string Kind { get; set; } = "";
        public uint Id { get; set; }
        public string Name { get; set; } = "";
        public uint? Icon { get; set; }
        public bool? Pet { get; set; }
        public string Other { get; set; } = "";
        public bool OtherPlayer { get; set; }
        public string? OtherJob { get; set; }
        public string? OtherTeam { get; set; }
        public uint? OtherHp { get; set; }
        public uint? OtherMaxHp { get; set; }
        /// <summary>Total damage: HP damage + <see cref="Shield"/>.</summary>
        public long? Dmg { get; set; }
        /// <summary>Part of <see cref="Dmg"/> that hit a shield.</summary>
        public long? Shield { get; set; }
        public long? Heal { get; set; }
        public long? MpDrain { get; set; }
        public long? MpGain { get; set; }
        public bool? Crit { get; set; }
        public bool? Dh { get; set; }
        public bool? Blocked { get; set; }
        public bool? Parried { get; set; }
        public bool? Miss { get; set; }
        public bool? Invuln { get; set; }
        public int? StatusApplied { get; set; }
        public int? StatusResisted { get; set; }
        public bool? Kb { get; set; }
        public uint? Seq { get; set; }
        /// <summary>Heal produced by your own status (lifesteal / heal when hit).</summary>
        public bool? Lifesteal { get; set; }
        /// <summary>Your heal-producing statuses at the time, e.g. "Bloodbath + Chiten".</summary>
        public string? Via { get; set; }
        /// <summary>Your HP / max HP before a heal on you (overheal).</summary>
        public uint? SelfHp { get; set; }
        public uint? SelfMaxHp { get; set; }
        public List<uint>? Statuses { get; set; }
        /// <summary>For DoT/HoT ticks: time of the cast this tick was attributed to.</summary>
        public double? CastT { get; set; }
        /// <summary>Rival Wings: you were piloting a mech</summary>
        public bool? Mech { get; set; }
        /// <summary>Rival Wings: the player you hit / who hit you was piloting this machina</summary>
        public string? OtherMech { get; set; }
        public float? X { get; set; }
        public float? Z { get; set; }
    }

    internal class CombatSummaryDto {
        public List<SkillRowDto> Dealt { get; set; } = [];
        public List<SkillRowDto> Taken { get; set; } = [];
        public List<SkillRowDto> SelfSkills { get; set; } = [];
        public List<OtherRowDto> Targets { get; set; } = [];
        public List<OtherRowDto> Sources { get; set; } = [];
        public int Kills { get; set; }
        public int Deaths { get; set; }
        /// <summary>Healing you did on yourself (skills, potions, lifesteal, heals when hit, HoTs).</summary>
        public long HealSelf { get; set; }
        public long HealToOthers { get; set; }
        /// <summary>Healing teammates did on you.</summary>
        public long HealReceived { get; set; }
        /// <summary>Estimated overheal on your own heals (self + teammates).</summary>
        public long Overheal { get; set; }
        public List<HealSourceDto> HealSources { get; set; } = [];
        /// <summary>Shield you received (sum of every increase of your shield).</summary>
        public long ShieldGained { get; set; }
        /// <summary>Damage your shields soaked up.</summary>
        public long ShieldAbsorbedOnYou { get; set; }
        /// <summary>Shield that went away without absorbing damage (expired / replaced).</summary>
        public long ShieldExpired { get; set; }
        public List<ShieldSourceDto> ShieldSources { get; set; } = [];
        /// <summary>Damage your statuses (e.g. Chiten) reflected onto attackers.</summary>
        public long Reflected { get; set; }
        public int ReflectHits { get; set; }
        public int ReflectKills { get; set; }
        /// <summary>Your 15 biggest casts by total damage.</summary>
        public List<CastDto> TopCasts { get; set; } = [];
    }

    internal class HealSourceDto {
        public string Source { get; set; } = "";
        public int Hits { get; set; }
        public long Total { get; set; }
        public long Overheal { get; set; }
        public int Crits { get; set; }
    }

    internal class ShieldSourceDto {
        public string Source { get; set; } = "";
        public int Times { get; set; }
        public long Total { get; set; }
        public long Biggest { get; set; }
    }

    internal class SkillRowDto {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public uint? Icon { get; set; }
        public int Hits { get; set; }
        public long Damage { get; set; }
        public long ShieldDamage { get; set; }
        public long Heal { get; set; }
        public int Crits { get; set; }
        public int DirectHits { get; set; }
        public long MaxHit { get; set; }
        public int KillingBlows { get; set; }
        public int Casts { get; set; }
        public int MaxTargets { get; set; }
        public long BestCast { get; set; }
        /// <summary>Damage from DoT ticks credited to this skill's casts.</summary>
        public long TickDamage { get; set; }
    }

    internal class OtherRowDto {
        public string Name { get; set; } = "";
        public string? Job { get; set; }
        public string? Team { get; set; }
        public int Hits { get; set; }
        public long Damage { get; set; }
        public long Heal { get; set; }
        public int KillingBlows { get; set; }
    }

    private class ObjectIdConverter : JsonConverter<ObjectId> {
        public override ObjectId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetString());
        public override void Write(Utf8JsonWriter writer, ObjectId value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }
}
