using Dalamud.Configuration;
using Dalamud.Interface.Colors;
using PvpStats.Helpers;
using PvpStats.Types.Display;
using PvpStats.Types.Match;
using PvpStats.Types.Player;
using System;
using System.Numerics;
using System.Threading;

namespace PvpStats.Settings;

[Serializable]
public class Configuration : IPluginConfiguration {
    public static readonly int CurrentVersion = 0;
    public int Version { get; set; } = CurrentVersion;
    public string LastPluginVersion { get; set; } = "0.0.0.0";
    /// <summary>Keep match history on disk instead of in memory, for all modes (overrides the per-mode caching options).</summary>
    public bool? MemorySaver { get; set; }
    public bool? EnableDBCachingCC { get; set; }
    public bool? EnableDBCachingFL { get; set; }
    public bool? EnableDBCachingRW { get; set; }

    public bool? EnableTimelineCC { get; set; }
    public bool? EnableActionAnalyticsCC { get; set; }
    public bool? EnableTimelineFL { get; set; }
    public bool? EnableCombatLogFL { get; set; }
    public bool? AutoExportFLMatchHtml { get; set; }
    /// <summary>Master switch for Frontline scoreboard screenshots (off until the player turns it on).</summary>
    public bool ScoreboardScreenshots { get; set; } = false;
    /// <summary>Where scoreboard screenshots are saved. Empty = the export folder.</summary>
    public string? ScreenshotFolder { get; set; }
    /// <summary>Nudges the Save Screenshot button from where it sits on the scoreboard (pixels; + = right / down).</summary>
    public float ScreenshotButtonOffsetX { get; set; }
    public float ScreenshotButtonOffsetY { get; set; }
    /// <summary>Show a match's scoreboard screenshot in its HTML export.</summary>
    public bool ScreenshotsInExport { get; set; } = true;
    /// <summary>Accent colour of the plugin windows as #rrggbb (null = the default blue).</summary>
    public string? UiAccentColor { get; set; }
    /// <summary>Exports open in the same accent colour as the plugin windows.</summary>
    public bool ExportUsesUiColor { get; set; } = true;
    /// <summary>Save a PNG of the Frontline results scoreboard when it opens.</summary>
    public bool? ScoreboardScreenshotFL { get; set; }
    /// <summary>Show a "Save Screenshot" button on the Frontline results window.</summary>
    public bool? ScoreboardScreenshotButton { get; set; }
    /// <summary>Sort the scoreboard by Damage Dealt before taking it.</summary>
    public bool? ScoreboardScreenshotSort { get; set; }
    /// <summary>Only the scoreboard window instead of the whole game window.</summary>
    public bool? ScoreboardScreenshotCrop { get; set; }
    /// <summary>Where HTML/JSON/CSV exports are saved. Empty = the plugin's config folder\exports.</summary>
    public string? ExportFolder { get; set; }
    public bool? EnableTimelineRW { get; set; }
    public bool? EnableCombatLogRW { get; set; }
    public bool? AutoExportRWMatchHtml { get; set; }

    public bool? DisableMatchGuardsRW { get; set; }
    public bool EnablePlayerLinking { get; set; } = true;
    public bool EnableAutoPlayerLinking { get; set; } = true;
    public bool EnableManualPlayerLinking { get; set; } = true;
    public bool LeftPlayerTeam { get; set; } = false;
    public bool? OrderFrontlineTeamsByPlacement { get; set; }
    public bool AnchorTeamNames { get; set; } = true;
    //public bool? JobIconCells { get; set; }
    public bool ResizeableMatchWindow { get; set; } = true;
    public bool ShowBackgroundImage { get; set; } = true;
    public bool? StretchScoreboardColumns { get; set; }
    public bool SizeFiltersToFit { get; set; } = false;
    public bool PersistWindowSizePerTab { get; set; } = true;
    public bool MinimizeWindow { get; set; } = true;
    public bool MinimizeDirectionLeft { get; set; } = false;
    public bool ResizeWindowLeft { get; set; } = false;
    public bool AdjustWindowHeightOnFilterCollapse { get; set; } = false;
    public bool ColorScaleStats { get; set; } = true;

    public float TeamRowAlpha { get; set; } = 0.6f;
    public float PlayerRowAlpha { get; set; } = 0.3f;
    //public float ScoreboardRowPaddingFactor { get; set; } = 1f;
    public WindowConfiguration CCWindowConfig { get; set; } = new();
    public WindowConfiguration FLWindowConfig { get; set; } = new();
    public WindowConfiguration RWWindowConfig { get; set; } = new();
    public ColorConfiguration Colors { get; set; } = new();

    [NonSerialized]
    private Plugin? _plugin;
    [NonSerialized]
    private SemaphoreSlim _fileLock = new SemaphoreSlim(1, 1);

    public Configuration() {
    }

    public void Initialize(Plugin plugin) {
        _plugin = plugin;
    }

    public void Save() {
        //try {
        //    await _fileLock.WaitAsync();
        //    _plugin!.PluginInterface.SavePluginConfig(this);
        //} finally {
        //    _fileLock.Release();
        //}
        _plugin!.PluginInterface.SavePluginConfig(this);
    }

    public Vector4 GetJobColor(Job? job) {
        return PlayerJobHelper.GetSubRoleFromJob(job) switch {
            JobSubRole.TANK => Colors.Tank,
            JobSubRole.HEALER => Colors.Healer,
            JobSubRole.MELEE => Colors.Melee,
            JobSubRole.RANGED => Colors.Ranged,
            JobSubRole.CASTER => Colors.Caster,
            _ => ImGuiColors.DalamudWhite,
        };
    }

    public Vector4 GetFrontlineTeamColor(FrontlineTeamName? team) {
        return team switch {
            FrontlineTeamName.Maelstrom => Colors.Maelstrom,
            FrontlineTeamName.Adders => Colors.Adders,
            FrontlineTeamName.Flames => Colors.Flames,
            _ => ImGuiColors.DalamudWhite,
        };
    }

    public Vector4 GetRivalWingsTeamColor(RivalWingsTeamName? team) {
        return team switch {
            RivalWingsTeamName.Falcons => Colors.Falcons,
            RivalWingsTeamName.Ravens => Colors.Ravens,
            _ => ImGuiColors.DalamudWhite,
        };
    }

    public Vector4 GetFrontlineWinRateColor(FLAggregateStats stats) {
        return stats.FirstPlaces * 2 > stats.SecondPlaces + stats.ThirdPlaces ? Colors.Win : stats.FirstPlaces * 2 < stats.SecondPlaces + stats.ThirdPlaces ? Colors.Loss : ImGuiColors.DalamudWhite;
    }
}
