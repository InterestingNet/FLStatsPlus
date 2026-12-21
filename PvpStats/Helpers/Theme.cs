using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace PvpStats.Helpers;

/// <summary>
/// The blue theme from the HTML reports, applied to every plugin window. Wrap the window system's draw call in
/// <see cref="Push"/> / <see cref="Pop"/>. Job, team and placement colours are drawn explicitly by the windows and
/// are not affected. Colour slots are looked up by name at runtime because some were renamed between ImGui versions
/// (e.g. TabActive → TabSelected), so a renamed slot is skipped instead of breaking the build.
/// </summary>
internal static class Theme {
    private static Vector4 Hex(uint rgb, float a = 1f) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, a);

    // report palette; the blue parts are worked out from one accent colour so players can pick their own
    internal static readonly Vector3 DefaultAccent = new(0x4F / 255f, 0x8F / 255f, 0xD9 / 255f);
    internal static Vector3 CurrentAccent { get; private set; } = DefaultAccent;
    private static readonly Vector4 Bg = Hex(0x15171F, 0.96f);
    private static readonly Vector4 Panel = Hex(0x14161D);
    private static readonly Vector4 Text = Hex(0xE4E9F1);
    private static readonly Vector4 Dim = Hex(0x8D97A8);
    private static readonly Vector3 Dark = new(0x14 / 255f, 0x16 / 255f, 0x1D / 255f);

    /// <summary>accent mixed into the dark background: t = 0 → background, 1 → accent</summary>
    private static Vector4 Tint(Vector3 accent, float t, float a = 1f) { var c = Vector3.Lerp(Dark, accent, t); return new(c, a); }
    private static Vector4 Light(Vector3 accent) => new(Vector3.Lerp(accent, Vector3.One, 0.55f), 1f);

    private static (string[] Names, Vector4 Color)[] BuildSpec(Vector3 acc) {
        var accent = new Vector4(acc, 1f);
        var accent2 = Light(acc);
        var line = Tint(acc, 0.16f);
        return [
        (["Text"], Text),
        (["TextDisabled"], Dim),
        (["WindowBg"], Bg),
        (["ChildBg"], new Vector4(0, 0, 0, 0)),
        (["PopupBg"], Hex(0x0E1118, 0.98f)),
        (["Border"], line),
        (["FrameBg"], Panel),
        (["FrameBgHovered"], Tint(acc, 0.12f)),
        (["FrameBgActive"], Tint(acc, 0.22f)),
        (["TitleBg"], Hex(0x0F131B)),
        (["TitleBgActive"], Tint(acc, 0.24f)),
        (["TitleBgCollapsed"], Hex(0x0F131B, 0.8f)),
        (["MenuBarBg"], Hex(0x11151D)),
        (["ScrollbarBg"], Hex(0x0F1117)),
        (["ScrollbarGrab"], line),
        (["ScrollbarGrabHovered"], Tint(acc, 0.4f)),
        (["ScrollbarGrabActive"], accent),
        (["CheckMark"], accent2),
        (["SliderGrab"], accent),
        (["SliderGrabActive"], accent2),
        (["Button"], Tint(acc, 0.18f)),
        (["ButtonHovered"], Tint(acc, 0.45f)),
        (["ButtonActive"], accent),
        (["Header"], Tint(acc, 0.28f, 0.85f)),
        (["HeaderHovered"], Tint(acc, 0.45f, 0.9f)),
        (["HeaderActive"], accent),
        (["Separator"], line),
        (["SeparatorHovered"], Tint(acc, 0.4f)),
        (["SeparatorActive"], accent),
        (["ResizeGrip"], new Vector4(acc, 0.25f)),
        (["ResizeGripHovered"], new Vector4(acc, 0.6f)),
        (["ResizeGripActive"], accent),
        (["Tab"], Tint(acc, 0.08f)),
        (["TabHovered"], Tint(acc, 0.45f)),
        (["TabSelected", "TabActive"], accent),
        (["TabSelectedOverline"], accent2),
        (["TabDimmed", "TabUnfocused"], Tint(acc, 0.04f)),
        (["TabDimmedSelected", "TabUnfocusedActive"], Tint(acc, 0.45f)),
        (["PlotLines"], accent),
        (["PlotLinesHovered"], accent2),
        (["PlotHistogram"], accent),
        (["PlotHistogramHovered"], accent2),
        (["TableHeaderBg"], Tint(acc, 0.08f)),
        (["TableBorderStrong"], line),
        (["TableBorderLight"], Tint(acc, 0.08f)),
        (["TableRowBg"], new Vector4(0, 0, 0, 0)),
        (["TableRowBgAlt"], new Vector4(1, 1, 1, 0.025f)),
        (["TextSelectedBg"], new Vector4(acc, 0.35f)),
        (["DragDropTarget"], accent2),
        (["NavCursor", "NavHighlight"], accent),
        ];
    }

    /// <summary>Use a new accent colour for every plugin window (takes effect on the next frame).</summary>
    public static void SetAccent(Vector3 accent) {
        CurrentAccent = accent;
        Colors.Clear();
        foreach(var (names, color) in BuildSpec(accent)) {
            foreach(var name in names) {
                if(Enum.TryParse<ImGuiCol>(name, out var col)) {
                    Colors.Add((col, color));
                    break;
                }
            }
        }
    }

    internal static string ToHex(Vector3 c) => $"#{(int)Math.Round(c.X * 255):x2}{(int)Math.Round(c.Y * 255):x2}{(int)Math.Round(c.Z * 255):x2}";
    internal static Vector3? FromHex(string? hex) {
        if(string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#') return null;
        if(!uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var v)) return null;
        return new(((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);
    }

    private static readonly (string Name, float Value)[] VarSpec = [
        ("WindowRounding", 6f), ("ChildRounding", 4f), ("FrameRounding", 3f), ("PopupRounding", 4f),
        ("ScrollbarRounding", 6f), ("GrabRounding", 3f), ("TabRounding", 3f),
    ];

    private static readonly List<(ImGuiCol Col, Vector4 Color)> Colors = [];
    private static readonly List<(ImGuiStyleVar Var, float Value)> Vars = [];
    private static int _pushedColors, _pushedVars;

    static Theme() {
        SetAccent(DefaultAccent);
        foreach(var (name, value) in VarSpec) {
            if(Enum.TryParse<ImGuiStyleVar>(name, out var v)) {
                Vars.Add((v, value));
            }
        }
    }

    public static void Push() {
        _pushedColors = _pushedVars = 0;
        foreach(var (col, color) in Colors) {
            ImGui.PushStyleColor(col, color);
            _pushedColors++;
        }
        foreach(var (v, value) in Vars) {
            ImGui.PushStyleVar(v, value);
            _pushedVars++;
        }
    }

    public static void Pop() {
        if(_pushedVars > 0) ImGui.PopStyleVar(_pushedVars);
        if(_pushedColors > 0) ImGui.PopStyleColor(_pushedColors);
        _pushedColors = _pushedVars = 0;
    }
}
