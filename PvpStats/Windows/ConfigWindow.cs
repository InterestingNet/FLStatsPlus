using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using PvpStats.Helpers;
using PvpStats.Settings;
using PvpStats.Types.Player;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace PvpStats.Windows;
internal class ConfigWindow : Window {

    private Plugin _plugin;
    private readonly FileDialogManager _folderDialog = new();
    private string? _exportFolderEdit;
    private string? _checkedFolder, _usedFolder;
    private string? _shotFolderEdit;
    private PlayerAliasLink _newManualLink;
    private string[] _linksVerbCombo = new[] { "IS", "IS NOT" };
    private List<PlayerAliasLink> ManualLinks { get; set; } = new();
    private List<PlayerAliasLink> AutoLinks { get; set; } = new();
    protected SemaphoreSlim RefreshLock { get; init; } = new SemaphoreSlim(1);

    private float _saveOpacity = 0f;
    private bool _ipcUpdateInProgress = false;

    public ConfigWindow(Plugin plugin) : base("PvP Tracker Settings" + BuildFlavor.TitleSuffix) {
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new Vector2(525, 500),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        _plugin = plugin;
        _newManualLink = new();
        //_plugin.DataQueue.QueueDataOperation(Refresh);
    }

    internal async Task Refresh() {
        _newManualLink = new();
        List<PlayerAliasLink> flattenedList = new();
        foreach(var playerLink in _plugin.PlayerLinksService.ManualPlayerLinksCache) {
            foreach(var linkedAlias in playerLink.LinkedAliases) {
                flattenedList.Add(new() {
                    CurrentAlias = playerLink.CurrentAlias,
                    IsUnlink = playerLink.IsUnlink,
                    LinkedAliases = [linkedAlias]
                });
            }
        }
        try {
            await RefreshLock.WaitAsync();
            ManualLinks = flattenedList;
            AutoLinks = _plugin.PlayerLinksService.AutoPlayerLinksCache.OrderBy(x => x.CurrentAlias).ToList();
        } finally {
            RefreshLock.Release();
        }
        //ManualLinks = _plugin.Storage.GetManualLinks().Query().ToList();
    }

    public override void OnOpen() {
        _plugin.DataQueue.QueueDataOperation(Refresh);
        base.OnOpen();
    }

    public override void OnClose() {
        _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        base.OnClose();
    }

    public override void Draw() {
        //_plugin.Log.Verbose("draw config");
        _folderDialog.Draw();
        using(var tabBar = ImRaii.TabBar("SettingsTabBar")) {
            using(var tab = ImRaii.TabItem("Interface")) {
                if(tab) {
                    DrawInterfaceSettings();
                }
            }
            using(var tab = ImRaii.TabItem("Player Links")) {
                if(tab) {
                    DrawPlayerLinkSettings();
                }
            }
            using(var tab = ImRaii.TabItem("Performance")) {
                if(tab) {
                    DrawPerformanceSettings();
                }
            }
            using(var tab = ImRaii.TabItem("Misc")) {
                if(tab) {
                    DrawMiscSettings();
                }
            }
        }
    }

    private void DrawInterfaceSettings() {

        ImGui.TextColored(_plugin.Configuration.Colors.Header, "General");

        int stretchColumns = _plugin.Configuration.StretchScoreboardColumns ?? false ? 1 : 0;
        string[] columnStyles = ["Fixed", "Stretch"];
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X / 4f);
        if(ImGui.Combo("Column styles", ref stretchColumns, columnStyles, columnStyles.Length)) {
            bool isStretch = Convert.ToBoolean(stretchColumns);
            _plugin.Configuration.StretchScoreboardColumns = isStretch;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.Separator();
        DrawAccentSettings();
        ImGui.Separator();

        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Tracker Window");

        var filterHeight = (int)_plugin.Configuration.CCWindowConfig.FilterHeight;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X / 2f);
        if(ImGui.SliderInt("Filter child height", ref filterHeight, 100, 500)) {
            _plugin.Configuration.CCWindowConfig.FilterHeight = (uint)filterHeight;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool filterHeightAdjust = _plugin.Configuration.AdjustWindowHeightOnFilterCollapse;
        if(ImGui.Checkbox("Offset window size when filters hidden", ref filterHeightAdjust)) {
            _plugin.Configuration.AdjustWindowHeightOnFilterCollapse = filterHeightAdjust;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGuiHelper.HelpMarker("The height of the window will be offset by the height of the filter child whenever filters are shown or hidden.", true, true);
        bool minimize = _plugin.Configuration.MinimizeWindow;
        if(ImGui.Checkbox("Shrink window on collapse", ref minimize)) {
            _plugin.Configuration.MinimizeWindow = minimize;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool minimizeDir = _plugin.Configuration.MinimizeDirectionLeft;
        if(ImGui.Checkbox("Anchor left-side of window on shrink", ref minimizeDir)) {
            _plugin.Configuration.MinimizeDirectionLeft = minimizeDir;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGuiHelper.HelpMarker("Only applies to previous setting. Otherwise anchors on the right-side.", true, true);
        bool saveTabSize = _plugin.Configuration.PersistWindowSizePerTab;
        if(ImGui.Checkbox("Save window size per tab", ref saveTabSize)) {
            _plugin.Configuration.PersistWindowSizePerTab = saveTabSize;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool resizeLeft = _plugin.Configuration.ResizeWindowLeft;
        if(ImGui.Checkbox("Resize window leftwards on tab switch", ref resizeLeft)) {
            _plugin.Configuration.ResizeWindowLeft = resizeLeft;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool colorScale = _plugin.Configuration.ColorScaleStats;
        if(ImGui.Checkbox("Color scale stat values", ref colorScale)) {
            _plugin.Configuration.ColorScaleStats = colorScale;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.Separator();

        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Match Details Window");

        //bool resizeableWindow = _plugin.Configuration.ResizeableMatchWindow;
        //if(ImGui.Checkbox("Make window resizeable", ref resizeableWindow)) {
        //    _plugin.Configuration.ResizeableMatchWindow = resizeableWindow;
        //    _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        //}
        //ImGuiHelper.HelpMarker("Only affects Crystalline Conflict currently. Reopen windows to reflect changes.", true, true);

        bool showBackgroundImage = _plugin.Configuration.ShowBackgroundImage;
        if(ImGui.Checkbox("Show background image", ref showBackgroundImage)) {
            _plugin.Configuration.ShowBackgroundImage = showBackgroundImage;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool playerTeamLeft = _plugin.Configuration.LeftPlayerTeam;
        if(ImGui.Checkbox("Always show player team on left", ref playerTeamLeft)) {
            _plugin.Configuration.LeftPlayerTeam = playerTeamLeft;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        bool orderFLTeams = _plugin.Configuration.OrderFrontlineTeamsByPlacement ?? false;
        if(ImGui.Checkbox("Order Frontline teams by placement", ref orderFLTeams)) {
            _plugin.Configuration.OrderFrontlineTeamsByPlacement = orderFLTeams;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGuiHelper.HelpMarker("This will override the preceding setting.", true, true);
        bool anchorTeamNames = _plugin.Configuration.AnchorTeamNames;
        if(ImGui.Checkbox("Anchor team stats", ref anchorTeamNames)) {
            _plugin.Configuration.AnchorTeamNames = anchorTeamNames;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGuiHelper.HelpMarker("Team stat rows will not be affected by sorting.", true, true);

        //bool jobIconCells = _plugin.Configuration.JobIconCells ?? false;
        //if(ImGui.Checkbox("Show job icons in scoreboard", ref jobIconCells)) {
        //    _plugin.Configuration.JobIconCells = jobIconCells;
        //    _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        //}
        //ImGuiHelper.HelpMarker("Recommend increasing row height factor with this.", true, true);

        //var scoreboardRowPadding = _plugin.Configuration.ScoreboardRowPaddingFactor;
        //ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X / 2f);
        //if(ImGui.SliderFloat("Scoreboard row height factor", ref scoreboardRowPadding, 1f, 5f)) {
        //    _plugin.Configuration.ScoreboardRowPaddingFactor = scoreboardRowPadding;
        //    _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        //}

        var teamRowAlpha = _plugin.Configuration.TeamRowAlpha;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X / 2f);
        if(ImGui.SliderFloat("Team row alpha", ref teamRowAlpha, 0f, 1f)) {
            _plugin.Configuration.TeamRowAlpha = teamRowAlpha;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.SameLine();
        using(var font = ImRaii.PushFont(UiBuilder.IconFont)) {
            if(ImGui.Button($"{FontAwesomeIcon.Undo.ToIconString()}###teamAlphaReset")) {
                _plugin.Configuration.TeamRowAlpha = new Configuration().TeamRowAlpha;
                _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
            }
        }
        ImGuiHelper.WrappedTooltip("Reset");
        var playerRowAlpha = _plugin.Configuration.PlayerRowAlpha;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X / 2f);
        if(ImGui.SliderFloat("Player row alpha", ref playerRowAlpha, 0f, 1f)) {
            _plugin.Configuration.PlayerRowAlpha = playerRowAlpha;
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.SameLine();
        using(var font = ImRaii.PushFont(UiBuilder.IconFont)) {
            if(ImGui.Button($"{FontAwesomeIcon.Undo.ToIconString()}###playerAlphaReset")) {
                _plugin.Configuration.PlayerRowAlpha = new Configuration().PlayerRowAlpha;
                _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
            }
        }
        ImGuiHelper.WrappedTooltip("Reset");

        ImGui.Separator();
        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Colors");
        DrawColorSettings();
    }

    private static readonly (string Name, uint Rgb)[] AccentPresets = [
        ("Blue", 0x4F8FD9), ("Teal", 0x3FB5B0), ("Green", 0x4FB87A), ("Gold", 0xD9A84F),
        ("Orange", 0xE2774A), ("Red", 0xD9534F), ("Pink", 0xD96AA7), ("Purple", 0x8F6AD9),
    ];

    private void SaveAccent(Vector3 acc) {
        _plugin.Configuration.UiAccentColor = Theme.ToHex(acc);
        _plugin.ApplyAccent();
        _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
    }

    private float _wheelValue = -1f;
    private float _wheelHue, _wheelSat;

    // h, s, v and r, g, b all 0..1
    private static Vector3 HsvToRgb(float h, float s, float v) {
        float F(float n) { float k = (n + h * 6f) % 6f; return v - v * s * Math.Clamp(Math.Min(k, 4f - k), 0f, 1f); }
        return new(F(5), F(3), F(1));
    }
    private static (float H, float S, float V) RgbToHsv(Vector3 c) {
        float mx = Math.Max(c.X, Math.Max(c.Y, c.Z)), mn = Math.Min(c.X, Math.Min(c.Y, c.Z)), d = mx - mn, h = 0f;
        if(d > 0f) {
            h = mx == c.X ? ((c.Y - c.Z) / d) % 6f : mx == c.Y ? (c.Z - c.X) / d + 2f : (c.X - c.Y) / d + 4f;
            h /= 6f; if(h < 0f) h += 1f;
        }
        return (h, mx > 0f ? d / mx : 0f, mx);
    }

    /// <summary>Disc colour wheel with a draggable dropper and a brightness slider. Returns true while the colour changes.</summary>
    private bool DrawAccentWheel(ref Vector3 color) {
        float scale = ImGuiHelpers.GlobalScale, radius = 90f * scale;
        var (h, s, v) = RgbToHsv(color);
        if(_wheelValue < 0f || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) { _wheelHue = h; _wheelSat = s; _wheelValue = v; }
        var origin = ImGui.GetCursorScreenPos();
        var center = origin + new Vector2(radius, radius);
        var draw = ImGui.GetWindowDrawList();
        // the disc: rings × slices of flat-coloured quads
        const int slices = 90, rings = 14;
        for(int ri = 0; ri < rings; ri++) {
            float r0 = radius * ri / rings, r1 = radius * (ri + 1) / rings;
            float sat = (ri + 0.5f) / rings;
            for(int si = 0; si < slices; si++) {
                float a0 = MathF.Tau * si / slices, a1 = MathF.Tau * (si + 1) / slices + 0.004f;
                var c = HsvToRgb((si + 0.5f) / slices, sat, _wheelValue);
                uint col = ImGui.GetColorU32(new Vector4(c, 1f));
                var d0 = new Vector2(MathF.Cos(a0), MathF.Sin(a0)); var d1 = new Vector2(MathF.Cos(a1), MathF.Sin(a1));
                draw.AddQuadFilled(center + d0 * r0, center + d0 * r1, center + d1 * r1, center + d1 * r0, col);
            }
        }
        draw.AddCircle(center, radius, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.6f)), 96, 1.5f);
        ImGui.InvisibleButton("##flpWheel", new Vector2(radius * 2, radius * 2));
        bool changed = false;
        if(ImGui.IsItemActive()) {
            var d = ImGui.GetIO().MousePos - center;
            float ang = MathF.Atan2(d.Y, d.X); if(ang < 0) ang += MathF.Tau;
            _wheelHue = ang / MathF.Tau; _wheelSat = Math.Clamp(d.Length() / radius, 0f, 1f);
            color = HsvToRgb(_wheelHue, _wheelSat, _wheelValue); changed = true;
        }
        if(ImGui.IsItemDeactivated()) SaveAccent(Theme.CurrentAccent);
        // the dropper
        var at = center + new Vector2(MathF.Cos(_wheelHue * MathF.Tau), MathF.Sin(_wheelHue * MathF.Tau)) * (_wheelSat * radius);
        float kr = 8f * scale;
        draw.AddCircleFilled(at, kr, ImGui.GetColorU32(new Vector4(HsvToRgb(_wheelHue, _wheelSat, _wheelValue), 1f)), 24);
        draw.AddCircle(at, kr + 1f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.7f)), 24, 1f);
        draw.AddCircle(at, kr, 0xFFFFFFFF, 24, 2f * scale);
        draw.AddLine(at + new Vector2(0, kr), at + new Vector2(0, kr + 6f * scale), 0xFFFFFFFF, 2f * scale);
        // brightness
        ImGui.SetNextItemWidth(radius * 2);
        float pct = _wheelValue * 100f;
        if(ImGui.SliderFloat("Brightness##flpWheelV", ref pct, 25f, 100f, "%.0f%%")) {
            _wheelValue = pct / 100f; color = HsvToRgb(_wheelHue, _wheelSat, _wheelValue); changed = true;
        }
        if(ImGui.IsItemDeactivatedAfterEdit()) SaveAccent(Theme.CurrentAccent);
        return changed;
    }

    private void DrawAccentSettings() {
        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Theme Colour");
        var acc = Theme.CurrentAccent;
        // colour wheel like the one in the reports: drag the dropper (angle = colour, distance from the middle = strength),
        // slider = brightness; windows recolour live and the choice is saved when you let go
        if(DrawAccentWheel(ref acc)) Theme.SetAccent(acc);
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        if(ImGui.ColorEdit3("Accent colour##flpAccent", ref acc, ImGuiColorEditFlags.DisplayHex | ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.NoPicker)) {
            Theme.SetAccent(acc);
        }
        if(ImGui.IsItemDeactivatedAfterEdit()) SaveAccent(Theme.CurrentAccent);
        ImGui.SameLine();
        if(ImGui.Button("Reset##flpAccentReset")) {
            _plugin.Configuration.UiAccentColor = null;
            _plugin.ApplyAccent();
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.TextDisabled("Presets:");
        foreach(var (name, rgb) in AccentPresets) {
            ImGui.SameLine();
            var c = new Vector3(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f);
            if(ImGui.ColorButton($"{name}##flpPreset{name}", new Vector4(c, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(20, 20))) SaveAccent(c);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(name);
        }
        bool exportToo = _plugin.Configuration.ExportUsesUiColor;
        if(ImGui.Checkbox("Use this colour in HTML exports too", ref exportToo)) {
            _plugin.Configuration.ExportUsesUiColor = exportToo;
            _plugin.ApplyAccent();
            _plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGuiHelper.HelpMarker("New exports open in this colour. Anyone viewing a report can still change it with the colour picker at the top of the report.");
    }

    private void DrawColorSettings() {
        if(ImGui.Button("Reset to Defaults")) {
            _plugin.Configuration.Colors = new();
            //_plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }

        ImGui.SameLine();

        if(ImGui.Button("Revert Changes")) {
            _plugin.DataQueue.QueueDataOperation(() => {
                var cfgSaved = _plugin.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
                _plugin.Configuration.Colors = cfgSaved.Colors;
            });
        }
        ImGuiHelper.HelpMarker("Colors will lock in after this window is closed or a non-color setting is changed.");

        using var table = ImRaii.Table("ColorSettingsTable", 3);
        if(!table) {
            return;
        }
        ImGui.TableSetupColumn("c1");
        ImGui.TableSetupColumn("c2");
        ImGui.TableSetupColumn("c3");

        ImGui.TableNextColumn();
        var headerColor = _plugin.Configuration.Colors.Header;
        if(ImGui.ColorEdit4("Headers", ref headerColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Header = headerColor;
        }
        ImGui.TableNextColumn();
        var favoriteColor = _plugin.Configuration.Colors.Favorite;
        if(ImGui.ColorEdit4("Favorites", ref favoriteColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Favorite = favoriteColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var winColor = _plugin.Configuration.Colors.Win;
        if(ImGui.ColorEdit4("Wins", ref winColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Win = winColor;
        }
        ImGui.TableNextColumn();
        var lossColor = _plugin.Configuration.Colors.Loss;
        if(ImGui.ColorEdit4("Losses", ref lossColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Loss = lossColor;
        }
        ImGui.TableNextColumn();
        var otherColor = _plugin.Configuration.Colors.Other;
        if(ImGui.ColorEdit4("Draws", ref otherColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Other = otherColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var localPlayerColor = _plugin.Configuration.Colors.CCLocalPlayer;
        if(ImGui.ColorEdit4("Local Player", ref localPlayerColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.CCLocalPlayer = localPlayerColor;
        }
        ImGui.TableNextColumn();
        var playerTeamColor = _plugin.Configuration.Colors.CCPlayerTeam;
        if(ImGui.ColorEdit4("Player Team", ref playerTeamColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.CCPlayerTeam = playerTeamColor;
        }
        ImGui.TableNextColumn();
        var enemyTeamColor = _plugin.Configuration.Colors.CCEnemyTeam;
        if(ImGui.ColorEdit4("Enemy Team", ref enemyTeamColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.CCEnemyTeam = enemyTeamColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var maelstromColor = _plugin.Configuration.Colors.Maelstrom;
        if(ImGui.ColorEdit4("Maelstrom", ref maelstromColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Maelstrom = maelstromColor;
        }
        ImGui.TableNextColumn();
        var addersColor = _plugin.Configuration.Colors.Adders;
        if(ImGui.ColorEdit4("Adders", ref addersColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Adders = addersColor;
        }
        ImGui.TableNextColumn();
        var flamesColor = _plugin.Configuration.Colors.Flames;
        if(ImGui.ColorEdit4("Immortal Flames", ref flamesColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Flames = flamesColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var falconsColor = _plugin.Configuration.Colors.Falcons;
        if(ImGui.ColorEdit4("Falcons", ref falconsColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Falcons = falconsColor;
        }
        ImGui.TableNextColumn();
        var ravensColor = _plugin.Configuration.Colors.Ravens;
        if(ImGui.ColorEdit4("Ravens", ref ravensColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Ravens = ravensColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var tankColor = _plugin.Configuration.Colors.Tank;
        if(ImGui.ColorEdit4("Tank", ref tankColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Tank = tankColor;
        }
        ImGui.TableNextColumn();
        var healerColor = _plugin.Configuration.Colors.Healer;
        if(ImGui.ColorEdit4("Healer", ref healerColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Healer = healerColor;
        }
        ImGui.TableNextColumn();
        var meleeColor = _plugin.Configuration.Colors.Melee;
        if(ImGui.ColorEdit4("Melee", ref meleeColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Melee = meleeColor;
        }
        ImGui.TableNextColumn();
        var rangedColor = _plugin.Configuration.Colors.Ranged;
        if(ImGui.ColorEdit4("Ranged", ref rangedColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Ranged = rangedColor;
        }
        ImGui.TableNextColumn();
        var casterColor = _plugin.Configuration.Colors.Caster;
        if(ImGui.ColorEdit4("Caster", ref casterColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.Caster = casterColor;
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var statHighColor = _plugin.Configuration.Colors.StatHigh;
        if(ImGui.ColorEdit4("High stat", ref statHighColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.StatHigh = statHighColor;
            //_plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.TableNextColumn();
        var statLowColor = _plugin.Configuration.Colors.StatLow;
        if(ImGui.ColorEdit4("Low stat", ref statLowColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.StatLow = statLowColor;
            //_plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.TableNextRow();
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var playerRowColor = _plugin.Configuration.Colors.PlayerRowText;
        if(ImGui.ColorEdit4("Player row text", ref playerRowColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.PlayerRowText = playerRowColor;
            //_plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
        ImGui.TableNextColumn();
        var teamRowColor = _plugin.Configuration.Colors.TeamRowText;
        if(ImGui.ColorEdit4("Team row text", ref teamRowColor, ImGuiColorEditFlags.NoInputs)) {
            _plugin.Configuration.Colors.TeamRowText = teamRowColor;
            //_plugin.DataQueue.QueueDataOperation(_plugin.Configuration.Save);
        }
    }

    private void ColorPicker(string name, ref Vector4 prop) {
        var color = prop;
        if(ImGui.ColorEdit4("Headers", ref color, ImGuiColorEditFlags.NoInputs)) {
            prop = color;
        }
    }

    private void DrawPlayerLinkSettings() {
        bool playerLinking = _plugin.Configuration.EnablePlayerLinking;
        if(ImGui.Checkbox("Enable player linking", ref playerLinking)) {
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.EnablePlayerLinking = playerLinking;
                _plugin.Configuration.Save();
                _plugin.PlayerLinksService.BuildLinkedAliases();
                _ = _plugin.WindowManager.RefreshAll(true);
            });
        }
        ImGuiHelper.HelpMarker("Enable combining of player stats with different aliases linked with the same unique character or player.");
        bool autoLinking = _plugin.Configuration.EnableAutoPlayerLinking;
        if(ImGui.Checkbox("Enable auto linking (requires PlayerTrack)", ref autoLinking)) {
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.EnableAutoPlayerLinking = autoLinking;
                _plugin.Configuration.Save();
                _plugin.PlayerLinksService.BuildLinkedAliases();
                _ = _plugin.WindowManager.RefreshAll(true);
            });
        }
        ImGuiHelper.HelpMarker("Use name change data from PlayerTrack to create player links.\n\n" +
            "Does not work on your own character (for now).");
        bool manualLinking = _plugin.Configuration.EnableManualPlayerLinking;
        if(ImGui.Checkbox("Enable manual linking", ref manualLinking)) {
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.EnableManualPlayerLinking = manualLinking;
                _plugin.Configuration.Save();
                _plugin.PlayerLinksService.BuildLinkedAliases();
                _ = _plugin.WindowManager.RefreshAll(true);
            });
        }
        ImGuiHelper.HelpMarker("Use the manual tab to create player links by hand or to track" +
            " un-covered auto link scenarios such as personal character alias changes, track known alt characters or to override mistakes.\n\nEnter format as <player name> <home world>");
        using(var tabBar = ImRaii.TabBar("LinksTabBar")) {
            using(var tab = ImRaii.TabItem("Auto")) {
                if(tab) {
                    using var disabledButton = ImRaii.Disabled();
                    if(!_ipcUpdateInProgress) {
                        disabledButton.Dispose();
                    }
                    if(ImGui.Button("Update Now")) {
                        Task.Run(async () => {
                            _ipcUpdateInProgress = true;
                            await _plugin.PlayerLinksService.BuildAutoLinksCache();
                            _ipcUpdateInProgress = false;
                            _ = _plugin.WindowManager.RefreshAll(true);
                        });
                    }
                    if(_ipcUpdateInProgress) {
                        disabledButton.Dispose();
                    }
                    DrawAutoPlayerLinkSettings();
                }
            }
            using(var tab = ImRaii.TabItem("Manual")) {
                if(tab) {
                    DrawManualPlayerLinkSettings();
                }
            }
        }
    }

    private void DrawAutoPlayerLinkSettings() {
        ImGui.Text("Players with auto-linked aliases: ");

        using(var child = ImRaii.Child("AutoPlayerLinks", ImGui.GetContentRegionAvail(), true)) {
            if(child) {
                foreach(var playerLink in AutoLinks) {
                    DrawAutoPlayerLink(playerLink);
                }
            }
        }
    }

    private void DrawManualPlayerLinkSettings() {
        using(var child = ImRaii.Child("ManualLinksChild", new Vector2(0, -(25 + ImGui.GetStyle().ItemSpacing.Y) * ImGuiHelpers.GlobalScale), true)) {
            if(child) {
                using(var table = ImRaii.Table("ManualLinksTable", 4, ImGuiTableFlags.NoSavedSettings)) {
                    if(table) {
                        ImGui.TableSetupColumn("LinkedAlias", ImGuiTableColumnFlags.WidthStretch, 180f * ImGuiHelpers.GlobalScale);
                        ImGui.TableSetupColumn("Verb", ImGuiTableColumnFlags.WidthFixed, 75f * ImGuiHelpers.GlobalScale);
                        ImGui.TableSetupColumn("SourceAlias", ImGuiTableColumnFlags.WidthStretch, 180f * ImGuiHelpers.GlobalScale);
                        ImGui.TableSetupColumn("Button", ImGuiTableColumnFlags.WidthFixed, 25f * ImGuiHelpers.GlobalScale);
                        try {
                            foreach(var link in ManualLinks) {
                                DrawManualPlayerLink(link);
                            }
                            DrawManualPlayerLink(_newManualLink, true);
                        } catch {
                            //suppress remove elements
                        }
                    }
                }
            }
        }
        if(ImGui.Button("Save")) {
            _plugin.DataQueue.QueueDataOperation(async () => {
                //_plugin.Storage.SetManualLinks(ManualLinks, false);

                //add current manual link
                if(_newManualLink.CurrentAlias != null) {
                    ManualLinks.Add(_newManualLink);
                }

                await _plugin.PlayerLinksService.SaveManualLinksCache(ManualLinks);
                if(_plugin.Configuration.EnablePlayerLinking && _plugin.Configuration.EnableManualPlayerLinking) {
                    _ = _plugin.WindowManager.RefreshAll(true);
                }
            }).ContinueWith((t) => {
                _saveOpacity = 1f;
            });
        }
        if(_saveOpacity > 0f) {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 1f, 1f, _saveOpacity), "Saved!");
            _saveOpacity -= 0.002f;
        }

        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetContentRegionMax().X - 60f * ImGuiHelpers.GlobalScale);
        if(ImGui.Button("Cancel")) {
            _plugin.DataQueue.QueueDataOperation(async () => {
                await Refresh();
            });
        }
    }

    private void DrawAutoPlayerLink(PlayerAliasLink playerLink) {
        ImGuiHelper.FormattedCollapsibleHeader(new[] { (playerLink.CurrentAlias.Name, 200f), (playerLink.CurrentAlias.HomeWorld, 200f), }, () => {
            foreach(var prevAlias in playerLink.LinkedAliases) {
                using(var table = ImRaii.Table($"{playerLink.Id}--AliasTable", 2)) {
                    if(!table) {
                        return;
                    }
                    ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthFixed, 200f * ImGuiHelpers.GlobalScale);
                    ImGui.TableSetupColumn("homeworld");
                    ImGui.TableNextColumn();
                    ImGui.Text(prevAlias.Name);
                    ImGui.TableNextColumn();
                    ImGui.Text(prevAlias.HomeWorld);
                }
            }
        });
    }

    private void DrawManualPlayerLink(PlayerAliasLink playerLink, bool isNew = false) {
        string inputText1 = "";
        string inputText2 = "";
        if(playerLink.LinkedAliases.Count > 0) {
            inputText2 = playerLink.LinkedAliases[0];
        }

        if(playerLink.CurrentAlias != null) {
            inputText1 = playerLink.CurrentAlias;
        }

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if(ImGui.InputTextWithHint($"###{playerLink.GetHashCode()}--CurrentAlias", "Enter main player", ref inputText1, 60)) {
            try {
                playerLink.CurrentAlias = (PlayerAlias)inputText1;
            } catch {
                playerLink.CurrentAlias = null;
            }
        }

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        int verbIndex = playerLink.IsUnlink ? 1 : 0;
        if(ImGui.Combo($"###{playerLink.GetHashCode()}--IsUnlink", ref verbIndex, _linksVerbCombo, _linksVerbCombo.Length)) {
            playerLink.IsUnlink = verbIndex == 1;
        }

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if(ImGui.InputTextWithHint($"###{playerLink.GetHashCode()}--LinkedAlias", "Enter linked player", ref inputText2, 60)) {
            try {
                if(playerLink.LinkedAliases.Count <= 0) {
                    playerLink.LinkedAliases.Add((PlayerAlias)inputText2);
                } else {
                    playerLink.LinkedAliases[0] = (PlayerAlias)inputText2;
                }
            } catch {
                playerLink.LinkedAliases = new();
            }
        }
        ImGui.TableNextColumn();
        using(var font = ImRaii.PushFont(UiBuilder.IconFont)) {
            if(isNew) {
                if(ImGui.Button($"{FontAwesomeIcon.Plus.ToIconString()}###{playerLink.GetHashCode()}--Button")) {
                    ManualLinks.Add(playerLink);
                    _newManualLink = new();
                }

            } else {
                if(ImGui.Button($"{FontAwesomeIcon.Trash.ToIconString()}###{playerLink.GetHashCode()}--Button")) {
                    ManualLinks.Remove(playerLink);
                }

            }
        }
        ImGuiHelper.WrappedTooltip(isNew ? "Add Link" : "Remove");
    }

    private void DrawPerformanceSettings() {
        bool memorySaver = _plugin.Configuration.MemorySaver ?? false;
        if(ImGui.Checkbox("Memory saver", ref memorySaver)) {
            _plugin.Configuration.MemorySaver = memorySaver;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.ApplyCachingSettings();
                _plugin.Configuration.Save();
            });
        }
        ImGuiHelper.WrappedTooltip("Memory saver (off by default)\n\n"
            + "Keeps your match history on disk instead of loading all of it into memory. "
            + "Turn this on if you have a very large history (thousands of matches) and want the plugin to use less RAM.\n\n"
            + "Trade-off: the tracker windows read matches from disk every time you change a filter or refresh, so they update more slowly. "
            + "Recording matches, match details and exports work the same.\n\n"
            + "While on, it overrides the Match Caching options below.", 420f);
        ImGui.Separator();

        var cachingDisabled = ImRaii.Disabled(memorySaver);
        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Match Caching");
        if(memorySaver) {
            ImGui.SameLine();
            ImGui.TextDisabled("(off while Memory saver is on)");
        }
        ImGuiHelper.HelpMarker("Enabling these options will cache your entire match history in memory. Can help with refresh performance at the cost of increased memory usage.", true);

        bool enableCachingCC = _plugin.Configuration.EnableDBCachingCC ?? true;
        if(ImGui.Checkbox("Crystalline Conflict", ref enableCachingCC)) {
            _plugin.Configuration.EnableDBCachingCC = enableCachingCC;
            _plugin.DataQueue.QueueDataOperation(() => {
                if(enableCachingCC) {
                    _plugin.CCCache.EnableCaching();
                } else {
                    _plugin.CCCache.DisableCaching();
                }
                _plugin.Configuration.Save();
            });
        }
        bool enableCachingFL = _plugin.Configuration.EnableDBCachingFL ?? true;
        if(ImGui.Checkbox("Frontline", ref enableCachingFL)) {
            _plugin.Configuration.EnableDBCachingFL = enableCachingFL;
            _plugin.DataQueue.QueueDataOperation(() => {
                if(enableCachingFL) {
                    _plugin.FLCache.EnableCaching();
                } else {
                    _plugin.FLCache.DisableCaching();
                }
                _plugin.Configuration.Save();
            });
        }
        bool enableCachingRW = _plugin.Configuration.EnableDBCachingRW ?? true;
        if(ImGui.Checkbox("Rival Wings", ref enableCachingRW)) {
            _plugin.Configuration.EnableDBCachingRW = enableCachingRW;
            _plugin.DataQueue.QueueDataOperation(() => {
                if(enableCachingRW) {
                    _plugin.RWCache.EnableCaching();
                } else {
                    _plugin.RWCache.DisableCaching();
                }
                _plugin.Configuration.Save();
            });
        }

        cachingDisabled.Dispose();

        ImGui.Separator();
        ImGui.TextColored(_plugin.Configuration.Colors.Header, "Enhanced Tracking Features");
        ImGuiHelper.HelpMarker("Disabling these features can help save disk space.");

        bool enableTimelineCC = _plugin.Configuration.EnableTimelineCC ?? true;
        if(ImGui.Checkbox("Crystalline Conflict Timeline Tracking", ref enableTimelineCC)) {
            _plugin.Configuration.EnableTimelineCC = enableTimelineCC;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        bool enableActionAnalyticsCC = _plugin.Configuration.EnableActionAnalyticsCC ?? true;
        if(ImGui.Checkbox("Crystalline Conflict Action Tracking", ref enableActionAnalyticsCC)) {
            _plugin.Configuration.EnableActionAnalyticsCC = enableActionAnalyticsCC;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        bool enableCombatLogFL = _plugin.Configuration.EnableCombatLogFL ?? true;
        if(ImGui.Checkbox("Frontline Personal Combat Log (requires timeline tracking)", ref enableCombatLogFL)) {
            _plugin.Configuration.EnableCombatLogFL = enableCombatLogFL;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        if(enableCombatLogFL && _plugin.FLMatchManager != null) {
            ImGui.Indent();
            ImGui.TextDisabled(_plugin.FLMatchManager.CombatLogOverhead);
            ImGui.Unindent();
        }
        bool autoExportFL = _plugin.Configuration.AutoExportFLMatchHtml ?? false;
        if(ImGui.Checkbox("Auto-export Frontline match report (HTML) after each match", ref autoExportFL)) {
            _plugin.Configuration.AutoExportFLMatchHtml = autoExportFL;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        bool shots = _plugin.Configuration.ScoreboardScreenshots;
        if(ImGui.Checkbox("Frontline scoreboard screenshots", ref shots)) {
            _plugin.Configuration.ScoreboardScreenshots = shots;
            _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
        }
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("Saves a PNG of the results scoreboard, sorted by Damage Dealt, to your screenshot folder.");
        if(shots) {
            ImGui.Indent();
            bool shotBtn = _plugin.Configuration.ScoreboardScreenshotButton ?? true;
            if(ImGui.Checkbox("Show a \"Save Screenshot\" button on the results window", ref shotBtn)) {
                _plugin.Configuration.ScoreboardScreenshotButton = shotBtn;
                _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
            }
            if(shotBtn) {
                ImGui.Indent();
                var off = new Vector2(_plugin.Configuration.ScreenshotButtonOffsetX, _plugin.Configuration.ScreenshotButtonOffsetY);
                ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
                if(ImGui.DragFloat2("Button position (left/right, up/down)##shotOff", ref off, 0.5f, -300f, 300f, "%.0f")) {
                    _plugin.Configuration.ScreenshotButtonOffsetX = off.X;
                    _plugin.Configuration.ScreenshotButtonOffsetY = off.Y;
                }
                if(ImGui.IsItemDeactivatedAfterEdit()) _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
                ImGui.SameLine();
                if(ImGui.Button("Reset##shotOff")) {
                    _plugin.Configuration.ScreenshotButtonOffsetX = _plugin.Configuration.ScreenshotButtonOffsetY = 0f;
                    _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
                }
                ImGuiHelper.HelpMarker("Drag to move the button if it doesn't sit right on your screen; open the results window to see it move live.");
                ImGui.Unindent();
            }
            bool shotFL = _plugin.Configuration.ScoreboardScreenshotFL ?? false;
            if(ImGui.Checkbox("Also take one automatically after each match", ref shotFL)) {
                _plugin.Configuration.ScoreboardScreenshotFL = shotFL;
                _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
            }
            bool shotSort = _plugin.Configuration.ScoreboardScreenshotSort ?? true;
            if(ImGui.Checkbox("Sort by Damage Dealt first", ref shotSort)) {
                _plugin.Configuration.ScoreboardScreenshotSort = shotSort;
                _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
            }
            bool shotCrop = _plugin.Configuration.ScoreboardScreenshotCrop ?? true;
            if(ImGui.Checkbox("Only the scoreboard window (off = whole game screen)", ref shotCrop)) {
                _plugin.Configuration.ScoreboardScreenshotCrop = shotCrop;
                _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
            }
            DrawScreenshotFolder();
            bool inExport = _plugin.Configuration.ScreenshotsInExport;
            if(ImGui.Checkbox("Show the screenshot in that match's HTML export", ref inExport)) {
                _plugin.Configuration.ScreenshotsInExport = inExport;
                _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
            }
            ImGuiHelper.HelpMarker("One-match reports carry the picture inside them, so it shows anywhere. History reports link to the file on this PC instead (they'd get too big otherwise), so the pictures show while the file is still in your screenshot folder.");
            ImGui.TextDisabled($"Saved as FL_scoreboard_<date>.png. You can also type {BuildFlavor.CommandPrefix}shot while the results are open.");
            ImGui.Unindent();
        }
        bool enableCombatLogRW = _plugin.Configuration.EnableCombatLogRW ?? true;
        if(ImGui.Checkbox("Rival Wings Personal Combat Log (requires timeline tracking)", ref enableCombatLogRW)) {
            _plugin.Configuration.EnableCombatLogRW = enableCombatLogRW;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        bool autoExportRW = _plugin.Configuration.AutoExportRWMatchHtml ?? false;
        if(ImGui.Checkbox("Auto-export Rival Wings match report (HTML) after each match", ref autoExportRW)) {
            _plugin.Configuration.AutoExportRWMatchHtml = autoExportRW;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        DrawExportFolder();
        ImGui.TextDisabled("Frontline files start with FL_ and Rival Wings files with RW_, so they never mix.");
        bool enableTimelineFL = _plugin.Configuration.EnableTimelineFL ?? true;
        if(ImGui.Checkbox("Frontline Timeline Tracking", ref enableTimelineFL)) {
            _plugin.Configuration.EnableTimelineFL = enableTimelineFL;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        bool enableTimelineRW = _plugin.Configuration.EnableTimelineRW ?? true;
        if(ImGui.Checkbox("Rival Wings Timeline Tracking", ref enableTimelineRW)) {
            _plugin.Configuration.EnableTimelineRW = enableTimelineRW;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
    }

    private void SetExportFolder(string? folder) {
        folder = folder?.Trim().Trim('"');
        _plugin.Configuration.ExportFolder = string.IsNullOrEmpty(folder) ? null : folder;
        _exportFolderEdit = null;
        _plugin.DataQueue.QueueDataOperation(() => {
            _plugin.Configuration.Save();
        });
    }

    private void DrawScreenshotFolder() {
        var exporter = _plugin.Exporter;
        ImGui.TextUnformatted("Screenshot folder:");
        _shotFolderEdit ??= _plugin.Configuration.ScreenshotFolder ?? "";
        var edit = _shotFolderEdit;
        ImGui.SetNextItemWidth(Math.Max(200f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 250f * ImGuiHelpers.GlobalScale));
        if(ImGui.InputTextWithHint("##shotFolder", "same as the export folder", ref edit, 512)) {
            _shotFolderEdit = edit;
        }
        if(ImGui.IsItemDeactivatedAfterEdit()) SetScreenshotFolder(_shotFolderEdit);
        ImGuiHelper.WrappedTooltip("Paste a folder path, or use Browse. Leave empty to save screenshots in the export folder.");
        ImGui.SameLine();
        if(ImGui.Button("Browse…##shotFolder")) {
            _folderDialog.OpenFolderDialog("Choose screenshot folder", (ok, path) => {
                if(ok && !string.IsNullOrEmpty(path)) SetScreenshotFolder(path);
            }, exporter.ScreenshotDirectory, true);
        }
        ImGui.SameLine();
        if(ImGui.Button("Open##shotFolder")) exporter.OpenScreenshotFolder();
        ImGui.SameLine();
        using(ImRaii.Disabled(string.IsNullOrEmpty(_plugin.Configuration.ScreenshotFolder))) {
            if(ImGui.Button("Default##shotFolder")) SetScreenshotFolder(null);
        }
        var custom = _plugin.Configuration.ScreenshotFolder?.Trim().Trim('"');
        if(!string.IsNullOrEmpty(custom) && !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(custom)))
            ImGui.TextColored(new Vector4(1f, 0.55f, 0.45f, 1f), "That folder can't be used (it must be a full path like C:\\Users\\you\\Pictures\\FL). Saving to the export folder instead.");
    }

    private void SetScreenshotFolder(string? folder) {
        folder = folder?.Trim().Trim('"');
        _plugin.Configuration.ScreenshotFolder = string.IsNullOrEmpty(folder) ? null : folder;
        _shotFolderEdit = null;
        _plugin.DataQueue.QueueDataOperation(() => _plugin.Configuration.Save());
    }

    private void DrawExportFolder() {
        var exporter = _plugin.Exporter;
        ImGui.TextUnformatted("Export folder (HTML, JSON and CSV):");
        _exportFolderEdit ??= _plugin.Configuration.ExportFolder ?? "";
        var edit = _exportFolderEdit;
        ImGui.SetNextItemWidth(Math.Max(200f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 250f * ImGuiHelpers.GlobalScale));
        if(ImGui.InputTextWithHint("##exportFolder", exporter.DefaultExportDirectory, ref edit, 512)) {
            _exportFolderEdit = edit;
        }
        if(ImGui.IsItemDeactivatedAfterEdit()) {
            SetExportFolder(_exportFolderEdit);
        }
        ImGuiHelper.WrappedTooltip("Paste a folder path, or use Browse. Leave empty to use the default folder shown in grey.");
        ImGui.SameLine();
        if(ImGui.Button("Browse…##exportFolder")) {
            var start = exporter.ExportDirectory;
            _folderDialog.OpenFolderDialog("Choose export folder", (ok, path) => {
                if(ok && !string.IsNullOrEmpty(path)) SetExportFolder(path);
            }, start, true);
        }
        ImGui.SameLine();
        if(ImGui.Button("Open##exportFolder")) {
            exporter.OpenExportFolder();
        }
        ImGui.SameLine();
        using(ImRaii.Disabled(string.IsNullOrEmpty(_plugin.Configuration.ExportFolder))) {
            if(ImGui.Button("Default##exportFolder")) {
                SetExportFolder(null);
            }
        }
        var custom = _plugin.Configuration.ExportFolder;
        if(!string.IsNullOrEmpty(custom)) {
            // checking the folder touches the disk, so only re-check when the setting changes
            if(_checkedFolder != custom) {
                _checkedFolder = custom;
                _usedFolder = exporter.ExportDirectory;
            }
            var used = _usedFolder!;
            if(used != exporter.DefaultExportDirectory || string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom.Trim().Trim('"'))).TrimEnd('\\', '/'), Path.GetFullPath(used).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) {
                ImGui.TextDisabled($"Saving to: {used}");
            } else {
                ImGui.TextColored(new Vector4(1f, 0.55f, 0.45f, 1f), "That folder can't be used (it must be a full path like C:\\Users\\you\\Documents\\FL). Saving to the default folder instead.");
            }
        }
    }

    private void DrawMiscSettings() {
        bool disableMatchGuardRW = _plugin.Configuration.DisableMatchGuardsRW ?? false;
        if(ImGui.Checkbox("Disable Rival Wings match guards", ref disableMatchGuardRW)) {
            _plugin.Configuration.DisableMatchGuardsRW = disableMatchGuardRW;
            _plugin.DataQueue.QueueDataOperation(() => {
                _plugin.Configuration.Save();
            });
        }
        ImGuiHelper.HelpMarker("Unlike Crystalline Conflict and Frontline, the Rival Wings scoreboard is not typically received by the game client until ~9 seconds after the match has ended." +
            " To prevent players from prematurely leaving the duty and missing the scoreboard, the leave duty button is disabled during this brief window.\n\nYou may disable this feature here but be warned: " +
            "Matches will not be recorded if the scoreboard payload is not received!", true);
    }
}
