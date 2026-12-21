using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

namespace PvpStats.Services;

/// <summary>
/// After a Frontline match, waits for the results window ("FrontlineRecord"), sorts it by Damage Dealt
/// (by pressing that column header the same way a mouse click would), then saves a PNG of what is on screen.
/// Nothing here runs during a match: it is armed by the match-end packet and gives up after two minutes.
/// </summary>
internal unsafe class ScoreboardScreenshotService : IDisposable {
    private const string AddonName = "FrontlineRecord";
    // column header text per client language (the game's own strings)
    private static readonly string[] DamageHeader = ["Damage Dealt", "与ダメージ", "Verursachter Schaden", "Dégâts infligés", "Schaden verursacht"];

    private enum Step { Idle, WaitWindow, Settle, Sorting, Hiding, Capturing }

    private readonly Plugin _plugin;
    private Step _step = Step.Idle;
    private DateTime _deadline, _next;
    private int _sortTries;
    private bool _manual;

    /// <summary>True for the few frames around a capture so this plugin's own windows aren't in the picture.</summary>
    internal bool HidePluginWindows => _step is Step.Hiding or Step.Capturing;

    internal ScoreboardScreenshotService(Plugin plugin) {
        _plugin = plugin;
        _plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() {
        _plugin.Framework.Update -= OnUpdate;
    }

    private PvpStats.Types.Match.FrontlineMatch? _lastMatch;
    private DateTime _lastMatchEnd;

    /// <summary>Called when the Frontline results arrive: remembers which match the next screenshot belongs to.</summary>
    internal void MatchEnded(PvpStats.Types.Match.FrontlineMatch? match) {
        _lastMatch = match;
        _lastMatchEnd = DateTime.UtcNow;
        ArmAfterMatch();
    }

    internal void ArmAfterMatch() {
        if(!_plugin.Configuration.ScoreboardScreenshots || !(_plugin.Configuration.ScoreboardScreenshotFL ?? false)) return;
        Arm(false, TimeSpan.FromMinutes(2));
    }

    /// <summary>/flpshot: take one now if the results window is open.</summary>
    internal void ArmManual() {
        if(!_plugin.Configuration.ScoreboardScreenshots) {
            _plugin.ChatGui.PrintError("[FLStats Plus] Scoreboard screenshots are off. Turn them on in Settings → Frontline.");
            return;
        }
        Arm(true, TimeSpan.FromSeconds(3));
    }

    private void Arm(bool manual, TimeSpan wait) {
        _manual = manual;
        _sortTries = 0;
        _deadline = DateTime.UtcNow + wait;
        _next = DateTime.UtcNow;
        _step = Step.WaitWindow;
    }

    private AtkUnitBase* Window() {
        var addon = AtkStage.Instance()->RaptureAtkUnitManager->GetAddonByName(AddonName);
        return addon != null && addon->IsVisible && addon->IsReady && addon->RootNode != null ? addon : null;
    }

    private void OnUpdate(IFramework framework) {
        if(_step == Step.Idle || DateTime.UtcNow < _next) return;
        try {
            if(DateTime.UtcNow > _deadline && _step is Step.WaitWindow or Step.Settle or Step.Sorting) {
                if(_manual) _plugin.ChatGui.PrintError("[FLStats Plus] Open the Frontline results window first, then use the command again.");
                _step = Step.Idle;
                return;
            }
            var addon = Window();
            switch(_step) {
                case Step.WaitWindow:
                    if(addon == null) { _next = DateTime.UtcNow.AddMilliseconds(250); return; }
                    // let the opening animation and the list finish filling in
                    _step = Step.Settle;
                    _next = DateTime.UtcNow.AddMilliseconds(_manual ? 100 : 1500);
                    return;
                case Step.Settle:
                case Step.Sorting:
                    if(addon == null) { _step = Step.WaitWindow; return; }
                    if((_plugin.Configuration.ScoreboardScreenshotSort ?? true) && !IsSortedByDamage(addon) && _sortTries < 1) {
                        _sortTries++;
                        if(!ClickDamageHeader(addon)) {
                            _plugin.Log.Warning("scoreboard screenshot: Damage Dealt header not found, capturing as is");
                            _sortTries = 99;
                        }
                        _step = Step.Sorting;
                        _next = DateTime.UtcNow.AddMilliseconds(400);
                        return;
                    }
                    _step = Step.Hiding; // our windows stop drawing from the next frame
                    _next = DateTime.UtcNow.AddMilliseconds(120);
                    return;
                case Step.Hiding:
                    if(addon == null) { _step = Step.Idle; return; }
                    StartCapture(addon);
                    return;
            }
        } catch(Exception e) {
            _plugin.Log.Error(e, "scoreboard screenshot failed");
            _step = Step.Idle;
        }
    }

    /// <summary>True while a screenshot is being sorted/taken.</summary>
    internal bool Busy => _step != Step.Idle;
    private bool _buttonShown;
    private long _nextLook;

    /// <summary>
    /// The "Save Screenshot" button that sits just above the results window's top-right corner while it is open.
    /// Called every frame from the plugin's draw; does nothing unless the results window is on screen.
    /// </summary>
    internal void DrawButton() {
        if(!_plugin.Configuration.ScoreboardScreenshots || !(_plugin.Configuration.ScoreboardScreenshotButton ?? true)) return;
        // while the results window isn't open, only look for it 4 times a second instead of every frame
        if(!_buttonShown && Environment.TickCount64 < _nextLook) return;
        var addon = Window();
        _buttonShown = addon != null;
        if(addon == null) { _nextLook = Environment.TickCount64 + 250; return; }
        float scale = addon->Scale > 0 ? addon->Scale : 1f;
        var vp = ImGui.GetMainViewport().Pos;
        var (fl, ft, fr, fb) = Frame(addon, scale);
        float left = vp.X + fl, top = vp.Y + ft, right = vp.X + fr, bottom = vp.Y + fb;
        string label = Busy ? "Saving..." : "Save Screenshot";
        var pad = new Vector2(10, 4);
        var size = ImGui.CalcTextSize(label) + pad * 2;
        // sits on the top edge of the scoreboard frame, in from the corner ornament; just below it if there is no room above
        float inset = 34f * scale;
        // bottom of the button exactly on the frame's top edge; the offsets from the settings nudge it if it needs it
        var nudge = new Vector2(_plugin.Configuration.ScreenshotButtonOffsetX, _plugin.Configuration.ScreenshotButtonOffsetY) * ImGuiHelpersScale();
        var pos = (top - size.Y >= vp.Y ? new Vector2(right - inset - size.X, top - size.Y) : new Vector2(right - inset - size.X, bottom)) + nudge;
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, Vector2.One);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, pad);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4f);
        try {
            if(ImGui.Begin("##flpScoreboardShot", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings
                | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoMove)) {
                ImGui.BeginDisabled(Busy);
                if(ImGui.Button(label)) ArmManual();
                ImGui.EndDisabled();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip((_plugin.Configuration.ScoreboardScreenshotSort ?? true) ? "Sorts by Damage Dealt, then saves a PNG to your screenshot folder" : "Saves a PNG of the scoreboard to your screenshot folder");
            }
            ImGui.End();
        } finally {
            ImGui.PopStyleVar(5);
        }
    }

    /// <summary>
    /// The scoreboard's visible frame in screen pixels: the widest background/border piece of the window. The window's own box is
    /// taller because of the "… are victorious!" banner on top, so placing the button against it left a gap.
    /// Cheap (a few dozen nodes), so it's redone each frame and follows the window's opening animation.
    /// </summary>
    private (float L, float T, float R, float B) Frame(AtkUnitBase* addon, float scale) {
        var root = addon->RootNode;
        float rl = root->ScreenX, rt = root->ScreenY, rw = root->Width * scale, rh = root->Height * scale;
        float l = rl, t = rt, r = rl + rw, b = rt + rh; bool found = false;
        // the outer border: the topmost visible background/border piece that spans (nearly) the whole width,
        // looking inside the window's frame component too
        void Scan(AtkUldManager* uld, int depth) {
            for(int i = 0; i < uld->NodeListCount; i++) {
                var n = uld->NodeList[i];
                if(n == null || !n->IsVisible()) continue;
                if((ushort)n->Type >= 1000) {
                    var comp = ((AtkComponentNode*)n)->Component;
                    if(comp != null && depth < 1) Scan(&comp->UldManager, depth + 1);
                    continue;
                }
                if(n->Type != NodeType.NineGrid) continue;
                float w = n->Width * scale, h = n->Height * scale;
                if(w < rw * 0.9f || h < rh * 0.6f) continue;
                if(!found || n->ScreenY < t) { l = n->ScreenX; t = n->ScreenY; r = n->ScreenX + w; b = n->ScreenY + h; found = true; }
            }
        }
        Scan(&addon->UldManager, 0);
        return (l, t, r, b);
    }

    private static float ImGuiHelpersScale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

    // ---------- reading and pressing the column header ----------

    private static string TextOf(AtkResNode* node) {
        if(node == null || node->Type != NodeType.Text) return "";
        try { return ((AtkTextNode*)node)->NodeText.ToString().Trim(); } catch { return ""; }
    }

    private static bool IsHeaderText(string t) {
        foreach(var h in DamageHeader) if(t.Equals(h, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The "Sorted by Damage Dealt" line under the tabs: any text that contains the header text but isn't the header itself.</summary>
    private static bool IsSortedByDamage(AtkUnitBase* addon) => FindSortLabel(&addon->UldManager, 0);

    private static bool FindSortLabel(AtkUldManager* uld, int depth) {
        for(int i = 0; i < uld->NodeListCount; i++) {
            var node = uld->NodeList[i];
            if(node == null) continue;
            if(node->Type == NodeType.Text) {
                var t = TextOf(node);
                if(t.Length > 0 && !IsHeaderText(t))
                    foreach(var h in DamageHeader) if(t.Contains(h, StringComparison.OrdinalIgnoreCase)) return true;
            } else if((ushort)node->Type >= 1000 && depth < 2) {
                var comp = ((AtkComponentNode*)node)->Component;
                if(comp != null && FindSortLabel(&comp->UldManager, depth + 1)) return true;
            }
        }
        return false;
    }

    private static AtkComponentNode* FindHeaderButton(AtkUldManager* uld, int depth) {
        for(int i = 0; i < uld->NodeListCount; i++) {
            var node = uld->NodeList[i];
            if(node == null || (ushort)node->Type < 1000) continue;
            var cn = (AtkComponentNode*)node;
            var comp = cn->Component;
            if(comp == null) continue;
            for(int j = 0; j < comp->UldManager.NodeListCount; j++)
                if(IsHeaderText(TextOf(comp->UldManager.NodeList[j]))) return cn;
            if(depth < 3) {
                var inner = FindHeaderButton(&comp->UldManager, depth + 1);
                if(inner != null) return inner;
            }
        }
        return null;
    }

    private bool ClickDamageHeader(AtkUnitBase* addon) {
        var button = FindHeaderButton(&addon->UldManager, 0);
        if(button == null) return false;
        // send the same event the game sends when the header is clicked
        AtkEvent* pick = null;
        for(var e = ((AtkResNode*)button)->AtkEventManager.Event; e != null; e = e->NextEvent) {
            if(e->State.EventType == AtkEventType.ButtonClick) { pick = e; break; }
            if(pick == null) pick = e;
        }
        if(pick == null) return false;
        var listener = pick->Listener != null ? pick->Listener : (AtkEventListener*)addon;
        listener->ReceiveEvent(pick->State.EventType, (int)pick->Param, pick);
        return true;
    }

    // ---------- capture ----------

    private void StartCapture(AtkUnitBase* addon) {
        _step = Step.Capturing;
        var hwnd = Framework.Instance()->GameWindow != null ? Framework.Instance()->GameWindow->WindowHandle : 0;
        if(hwnd == 0) hwnd = Process.GetCurrentProcess().MainWindowHandle;
        // window area in game (client) pixels
        var root = addon->RootNode;
        float scale = addon->Scale > 0 ? addon->Scale : 1f;
        int x = (int)root->ScreenX, y = (int)root->ScreenY;
        int w = (int)Math.Ceiling(root->Width * scale), h = (int)Math.Ceiling(root->Height * scale);
        bool crop = _plugin.Configuration.ScoreboardScreenshotCrop ?? true;
        string dir = _plugin.Exporter.ScreenshotDirectory;
        bool manual = _manual;
        // the results window belongs to the match that just ended (checked again before saving the link)
        var match = _lastMatch != null && DateTime.UtcNow - _lastMatchEnd < TimeSpan.FromMinutes(15) ? _lastMatch : null;
        System.Threading.Tasks.Task.Run(() => {
            try {
                var shot = Capture(hwnd, crop ? (x, y, w, h) : null);
                if(shot == null) {
                    _plugin.ChatGui.PrintError("[FLStats Plus] Couldn't capture the screen. If the game is in Full Screen mode, switch to Borderless Windowed.");
                    return;
                }
                Directory.CreateDirectory(dir);
                var name = match != null
                    ? $"FL_scoreboard_{match.DutyStartTime.ToLocalTime():yyyy-MM-dd_HHmm}_{DateTime.Now:HHmmss}.png"
                    : $"FL_scoreboard_{DateTime.Now:yyyy-MM-dd_HHmmss}.png";
                var path = Path.Combine(dir, name);
                File.WriteAllBytes(path, shot);
                _plugin.ChatGui.Print($"[FLStats Plus] Scoreboard screenshot saved: {path}");
                if(match != null) ScreenshotLinker.LinkToMatch(_plugin, match, path);
            } catch(Exception e) {
                _plugin.Log.Error(e, "scoreboard capture failed");
                if(manual) _plugin.ChatGui.PrintError("[FLStats Plus] Scoreboard screenshot failed, see /xllog.");
            } finally {
                _step = Step.Idle;
            }
        });
    }

    /// <summary>Copies the game window (or part of it) as you see it on screen and returns PNG bytes, or null if nothing usable was captured.</summary>
    private static byte[]? Capture(nint hwnd, (int x, int y, int w, int h)? part) {
        if(!GetClientRect(hwnd, out var rc)) return null;
        int cw = rc.Right - rc.Left, ch = rc.Bottom - rc.Top;
        if(cw <= 0 || ch <= 0) return null;
        int sx = 0, sy = 0, sw = cw, sh = ch;
        if(part is { } p) {
            sx = Math.Clamp(p.x, 0, cw - 1); sy = Math.Clamp(p.y, 0, ch - 1);
            sw = Math.Clamp(p.w, 1, cw - sx); sh = Math.Clamp(p.h, 1, ch - sy);
        }
        var origin = new POINT { X = 0, Y = 0 };
        ClientToScreen(hwnd, ref origin);

        // 1) what the desktop shows (works in windowed and borderless windowed)
        var px = Grab(sw, sh, (dst) => {
            var screen = GetDC(0);
            try { return BitBlt(dst, 0, 0, sw, sh, screen, origin.X + sx, origin.Y + sy, SRCCOPY | CAPTUREBLT); } finally { ReleaseDC(0, screen); }
        });
        // 2) if that came back black (another window on top, or exclusive full screen), ask the window to render itself
        if(px == null || IsBlank(px)) {
            px = Grab(cw, ch, dst => PrintWindow(hwnd, dst, PW_CLIENTONLY | PW_RENDERFULLCONTENT));
            if(px != null && !IsBlank(px)) px = CropBgra(px, cw, sx, sy, sw, sh);
            else return null;
        }
        return EncodePng(px, sw, sh);
    }

    private static byte[]? Grab(int w, int h, Func<nint, bool> draw) {
        var screen = GetDC(0);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        try {
            if(!draw(mem)) return null;
            var bi = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var buf = new byte[w * h * 4];
            fixed(byte* b = buf) {
                SelectObject(mem, old);
                if(GetDIBits(mem, bmp, 0, (uint)h, b, ref bi, 0) == 0) return null;
            }
            return buf;
        } finally {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            ReleaseDC(0, screen);
        }
    }

    private static bool IsBlank(byte[] bgra) {
        long lit = 0;
        for(int i = 0; i < bgra.Length; i += 4 * 97) if(bgra[i] > 8 || bgra[i + 1] > 8 || bgra[i + 2] > 8) lit++;
        return lit < 10;
    }

    private static byte[] CropBgra(byte[] src, int srcW, int x, int y, int w, int h) {
        var dst = new byte[w * h * 4];
        for(int r = 0; r < h; r++) Buffer.BlockCopy(src, ((y + r) * srcW + x) * 4, dst, r * w * 4, w * 4);
        return dst;
    }

    // ---------- tiny PNG writer (RGB, no extra libraries) ----------

    private static byte[] EncodePng(byte[] bgra, int w, int h) {
        using var raw = new MemoryStream();
        using(var z = new ZLibStream(raw, CompressionLevel.Fastest, true)) {
            var row = new byte[1 + w * 3];
            for(int y = 0; y < h; y++) {
                row[0] = 0;
                int s = y * w * 4;
                for(int x = 0, d = 1; x < w; x++, s += 4) { row[d++] = bgra[s + 2]; row[d++] = bgra[s + 1]; row[d++] = bgra[s]; }
                z.Write(row, 0, row.Length);
            }
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        WriteBE(ihdr, 0, (uint)w); WriteBE(ihdr, 4, (uint)h);
        ihdr[8] = 8; ihdr[9] = 2; // 8-bit RGB
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data) {
        var len = new byte[4]; WriteBE(len, 0, (uint)data.Length); s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type); s.Write(t); s.Write(data);
        uint crc = Crc(Crc(0xFFFFFFFF, t), data) ^ 0xFFFFFFFF;
        var c = new byte[4]; WriteBE(c, 0, crc); s.Write(c);
    }

    private static readonly uint[] CrcTable = BuildCrc();
    private static uint[] BuildCrc() {
        var t = new uint[256];
        for(uint n = 0; n < 256; n++) { uint c = n; for(int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[n] = c; }
        return t;
    }
    private static uint Crc(uint crc, byte[] data) { foreach(var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8); return crc; }
    private static void WriteBE(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    // ---------- Win32 ----------

    private const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000, PW_CLIENTONLY = 1, PW_RENDERFULLCONTENT = 2;
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
        private readonly uint pad0, pad1, pad2, pad3; // room for the colour table GetDIBits may write
    }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hWnd, ref POINT p);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hWnd, nint hdc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint bmp, uint start, uint lines, byte* bits, ref BITMAPINFOHEADER bi, uint usage);
}

/// <summary>Kept outside the unsafe screenshot class: async code isn't allowed in an unsafe context.</summary>
internal static class ScreenshotLinker {
    /// <summary>Remembers the screenshot on the match so HTML exports can show it, and refreshes the auto-exported report.</summary>
    internal static void LinkToMatch(Plugin _plugin, PvpStats.Types.Match.FrontlineMatch match, string path) {
        _plugin.DataQueue.QueueDataOperation(async () => {
            try {
                match.ScoreboardScreenshot = path;
                await _plugin.FLCache.UpdateMatch(match);
                // the match report was already written when the match ended; write it again with the picture
                if((_plugin.Configuration.AutoExportFLMatchHtml ?? false) && _plugin.Configuration.ScreenshotsInExport && match.IsCompleted) {
                    var report = await _plugin.Exporter.ExportFrontlineMatchHtml(match);
                    if(report != null) _plugin.ChatGui.Print($"[FLStats Plus] Match report updated with the screenshot: {report}");
                }
            } catch(Exception e) {
                _plugin.Log.Error(e, "linking scoreboard screenshot to match failed");
            }
        });
    }

}
