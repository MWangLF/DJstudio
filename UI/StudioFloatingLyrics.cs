using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Windowing;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private readonly record struct FloatingFontOption(string Key, string LabelKey, string? RegularPath, string? BoldPath);

    private readonly record struct FloatingFontRequest(string Key, int Size, bool Bold);

    private static string[] FloatingWeightLabels() => [T("floating.weight_regular"), T("floating.weight_bold")];
    private static string[] FloatingOutlineLabels() => [T("floating.outline_none"), T("floating.outline_on")];
    private static string[] FloatingLineModeLabels() => [T("floating.line_single"), T("floating.line_dual")];
    private static string[] FloatingOrientationLabels() => [T("floating.orient_h"), T("floating.orient_v")];
    private static string[] FloatingHorizontalAlignLabels() => [T("floating.align_center"), T("floating.align_left"), T("floating.align_right")];
    private static string[] FloatingVerticalAlignLabels() => [T("floating.align_center"), T("floating.align_top"), T("floating.align_bottom")];
    private static readonly string[] FloatingFontSizeLabels = FloatingLyricPalette.AllowedFontSizes.Select(s => s.ToString()).ToArray();

    private static readonly ushort[] FloatingGlyphRanges = new FluentGlyphRangeBuilder()
        .With('\u0020', '\u024F')
        .With('\u1100', '\u11FF')
        .With('\u2000', '\u206F')
        .With('\u2669', '\u266F')
        .With('\u3000', '\u30FF')
        .With('\u3130', '\u318F')
        .With('\u4E00', '\u9FFF')
        .With('\uAC00', '\uD7AF')
        .With('\uFF00', '\uFFEF')
        .Build();

    private IUiBuilder? floatingUiBuilder;
    private FloatingFontOption[] floatingFontOptions = [];
    private string[] floatingFontLabels = [];
    private string floatingFontLabelsLang = "";

    // Ping-pong isolated font atlases: each atlas holds only 1 font (2x faster background build),
    // while activeFont stays alive and immediately scales to targetPx for zero-latency visual feedback.
    private IFontAtlas? floatingActiveAtlas;
    private IFontHandle? floatingActiveFont;
    private FloatingFontRequest? floatingActiveSpec;
    private bool floatingActiveUsesSyntheticBold;
    private IFontAtlas? floatingPendingAtlas;
    private IFontHandle? floatingPendingFont;
    private FloatingFontRequest? floatingPendingSpec;
    private bool floatingPendingUsesSyntheticBold;
    private bool floatingFontNeededThisFrame;

    private bool showFloatingSettings;
    private bool floatingApplyNextRect;
    private bool floatingEditingGeometry;
    private int floatingLastActiveLine = int.MinValue;
    private BezierTween floatingHoverAnim;
    private BezierTween floatingLockBtnAnim;
    private BezierTween floatingLineTransitionAnim;

    public Window FloatingLyrics { get; private set; } = null!;

    private sealed class FloatingLyricsWindow : Window
    {
        private readonly StudioWindow owner;

        public FloatingLyricsWindow(StudioWindow owner) : base($"{T("window.floating_lyrics")}###DJstudioFloatingLyrics")
        {
            this.owner = owner;
            RespectCloseHotkey = false;
            DisableFadeInFadeOut = true;
            DisableWindowSounds = true;
            AllowPinning = false;
            AllowBackgroundBlur = false;
        }

        public override void PreDraw()
        {
            WindowName = $"{T("window.floating_lyrics")}###DJstudioFloatingLyrics";
            owner.PrepareFloatingLyricsWindow(this);
        }

        public override void PostDraw() => owner.PostDrawFloatingLyricsWindow();

        public override void Draw() => owner.DrawFloatingLyricsInteractiveWindow();
    }

    private void RefreshFloatingFontLabels()
    {
        floatingFontLabels = floatingFontOptions.Select(o => T(o.LabelKey)).ToArray();
        floatingFontLabelsLang = CurrentLanguage;
    }

    private void InitFloatingLyrics(IUiBuilder uiBuilder)
    {
        floatingUiBuilder = uiBuilder;
        floatingFontOptions = DiscoverFloatingFontOptions();
        RefreshFloatingFontLabels();
        if (!floatingFontOptions.Any(o => string.Equals(o.Key, config.FloatingLyricsFont, StringComparison.OrdinalIgnoreCase)))
            config.FloatingLyricsFont = floatingFontOptions[0].Key;
        config.FloatingLyricsFontSize = FloatingLyricPalette.ClampFontSize(config.FloatingLyricsFontSize);
        if (config.FloatingLyricsColorPreset != FloatingLyricColorPreset.Custom)
        {
            var (played, unplayed) = FloatingLyricPalette.GetPresetColors(config.FloatingLyricsColorPreset);
            config.FloatingLyricsPlayedRgba = played;
            config.FloatingLyricsUnplayedRgba = unplayed;
        }
        floatingHoverAnim.Snap(0f);
        floatingLockBtnAnim.Snap(0f);
        floatingLineTransitionAnim.Snap(1f);
        floatingApplyNextRect = true;
        FloatingLyrics = new FloatingLyricsWindow(this);
        FloatingLyrics.IsOpen = config.FloatingLyricsEnabled && !config.FloatingLyricsLocked;
    }

    private void DisposeFloatingLyrics()
    {
        floatingPendingFont?.Dispose();
        floatingPendingFont = null;
        floatingPendingSpec = null;
        floatingPendingAtlas?.Dispose();
        floatingPendingAtlas = null;

        floatingActiveFont?.Dispose();
        floatingActiveFont = null;
        floatingActiveSpec = null;
        floatingActiveAtlas?.Dispose();
        floatingActiveAtlas = null;
        floatingUiBuilder = null;
    }

    private static FloatingFontOption[] DiscoverFloatingFontOptions()
    {
        var list = new List<FloatingFontOption>();
        var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string? Find(string fileName)
        {
            if (string.IsNullOrEmpty(fontsDir)) return null;
            var full = Path.Combine(fontsDir, fileName);
            return File.Exists(full) ? full : null;
        }

        void TryAdd(string key, string labelKey, string regularFile, string? boldFile = null, string? altRegularFile = null)
        {
            var reg = Find(regularFile) ?? (altRegularFile != null ? Find(altRegularFile) : null);
            if (reg == null) return;
            var bold = boldFile != null ? Find(boldFile) : null;
            list.Add(new(key, labelKey, reg, bold));
        }

        TryAdd("msyh", "floating.font_msyh", "msyh.ttc", "msyhbd.ttc");
        TryAdd("deng", "floating.font_deng", "Deng.ttf", "Dengb.ttf");
        TryAdd("simhei", "floating.font_simhei", "simhei.ttf");
        TryAdd("simkai", "floating.font_simkai", "simkai.ttf");
        TryAdd("simsun", "floating.font_simsun", "simsun.ttc");
        TryAdd("simfang", "floating.font_simfang", "simfang.ttf");
        TryAdd("msjh", "floating.font_msjh", "msjh.ttc", "msjhbd.ttc");
        TryAdd("yugothic", "floating.font_yugothic", "YuGothM.ttc", "YuGothB.ttc", "YuGothR.ttc");
        TryAdd("meiryo", "floating.font_meiryo", "meiryo.ttc", "meiryob.ttc");
        TryAdd("malgun", "floating.font_malgun", "malgun.ttf", "malgunbd.ttf");
        TryAdd("segoe", "floating.font_segoe", "segoeui.ttf", "segoeuib.ttf");
        list.Add(new("default", "floating.font_default", null, null));
        return list.ToArray();
    }

    private FloatingFontOption CurrentFloatingFontOption()
    {
        for (var i = 0; i < floatingFontOptions.Length; i++)
            if (string.Equals(floatingFontOptions[i].Key, config.FloatingLyricsFont, StringComparison.OrdinalIgnoreCase))
                return floatingFontOptions[i];
        return floatingFontOptions.Length > 0
            ? floatingFontOptions[0]
            : new("default", "floating.font_default", null, null);
    }

    private void UpdateFloatingLyricsFont()
    {
        if (floatingUiBuilder == null) return;

        // 1. Atomically promote the pending single-font atlas once its background build is ready.
        if (floatingPendingFont is { Available: true } && floatingPendingAtlas != null)
        {
            var oldFont = floatingActiveFont;
            var oldAtlas = floatingActiveAtlas;
            floatingActiveAtlas = floatingPendingAtlas;
            floatingActiveFont = floatingPendingFont;
            floatingActiveSpec = floatingPendingSpec;
            floatingActiveUsesSyntheticBold = floatingPendingUsesSyntheticBold;
            floatingPendingAtlas = null;
            floatingPendingFont = null;
            floatingPendingSpec = null;
            oldFont?.Dispose();
            oldAtlas?.Dispose();
        }

        var opt = CurrentFloatingFontOption();
        var size = FloatingLyricPalette.ClampFontSize(config.FloatingLyricsFontSize);
        var bold = config.FloatingLyricsWeight == FloatingLyricWeight.Bold;
        var desired = new FloatingFontRequest(opt.Key, size, bold);

        if (floatingActiveSpec == desired || floatingPendingSpec == desired)
            return;

        // Wait if a background build is currently running; the next frame immediately picks up the latest choice.
        if (floatingPendingAtlas?.BuildTask is { IsCompleted: false })
            return;

        floatingPendingFont?.Dispose();
        floatingPendingFont = null;
        floatingPendingAtlas?.Dispose();
        floatingPendingAtlas = null;
        floatingPendingSpec = desired;

        var selectedPath = bold && opt.BoldPath != null ? opt.BoldPath : opt.RegularPath;
        floatingPendingUsesSyntheticBold = bold && (selectedPath == null || opt.BoldPath == null);

        floatingPendingAtlas = floatingUiBuilder.CreateFontAtlas(FontAtlasAutoRebuildMode.Disable, isGlobalScaled: true, "DJstudio Floating Lyrics");
        floatingPendingFont = floatingPendingAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var px = MathF.Max(12f, size);
            if (selectedPath != null && File.Exists(selectedPath))
            {
                tk.Font = tk.AddFontFromFile(selectedPath, new SafeFontConfig
                {
                    SizePx = px,
                    GlyphRanges = FloatingGlyphRanges,
                });
            }
            else
            {
                tk.Font = tk.AddDalamudDefaultFont(px);
            }
        }));

        _ = floatingPendingAtlas.BuildFontsAsync();
    }

    public void ToggleFloatingLyrics()
    {
        config.FloatingLyricsEnabled = !config.FloatingLyricsEnabled;
        FloatingLyrics.IsOpen = config.FloatingLyricsEnabled && !config.FloatingLyricsLocked;
        if (config.FloatingLyricsEnabled) floatingApplyNextRect = true;
        Save();
    }

    public void SetFloatingLyricsLocked(bool locked)
    {
        if (config.FloatingLyricsLocked == locked) return;
        config.FloatingLyricsLocked = locked;
        floatingLockBtnAnim.Snap(0f);
        if (locked)
        {
            floatingHoverAnim.Snap(0f);
            floatingEditingGeometry = false;
            FloatingLyrics.IsOpen = false;
        }
        else
        {
            floatingApplyNextRect = true;
            FloatingLyrics.IsOpen = config.FloatingLyricsEnabled;
        }
        Save();
    }

    private void OpenFloatingLyricsSettings()
    {
        currentPage = Page.Lyrics;
        showFloatingSettings = true;
        CloseLyricPreview(immediate: false);
        RequestOpen();
    }

    private RectF ComputeLockedUnlockButtonRect(RectF winRect)
    {
        var vp = ImGui.GetMainViewport();
        var vpSize = vp.Size.X > 1f && vp.Size.Y > 1f ? vp.Size : ImGui.GetIO().DisplaySize;
        return FloatingLyricGeometry.ComputeUnlockButtonRect(winRect, vp.Pos, vpSize, G);
    }

    private static float DistanceToRect(Vector2 p, RectF r)
    {
        var dx = p.X < r.Min.X ? r.Min.X - p.X : p.X > r.Max.X ? p.X - r.Max.X : 0f;
        var dy = p.Y < r.Min.Y ? r.Min.Y - p.Y : p.Y > r.Max.Y ? p.Y - r.Max.Y : 0f;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private void PollFloatingLyrics(float dt)
    {
        if (config.FloatingLyricsEnabled || floatingFontNeededThisFrame || floatingPendingFont != null)
            UpdateFloatingLyricsFont();
        floatingFontNeededThisFrame = false;

        if (!config.FloatingLyricsEnabled)
        {
            FloatingLyrics.IsOpen = false;
            floatingHoverAnim.Snap(0f);
            floatingLockBtnAnim.Snap(0f);
            floatingLineTransitionAnim.Snap(1f);
            return;
        }

        floatingLineTransitionAnim.Step(1f, dt, 0.22f, CurveMode.EaseOut);
        if (config.FloatingLyricsLocked)
        {
            floatingHoverAnim.Snap(0f);
            var (pos, size) = ResolveFloatingLyricsRect();
            var lockRect = ComputeLockedUnlockButtonRect(new RectF(pos, pos + size));
            var mouse = ImGui.GetMousePos();
            var dist = DistanceToRect(mouse, lockRect);
            var mouseHeldOutside = (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right)) && dist > 0.5f;
            var near = !mouseHeldOutside && !AnyComboVisible && !IsContextMenuOpen && dist <= 64 * G;
            floatingLockBtnAnim.Step(near ? 1f : 0f, dt, 0.15f, CurveMode.EaseOut);
            // Open only a tiny button-sized hit window when the cursor approaches the lock spot;
            // everywhere else remains 100% click-through.
            FloatingLyrics.IsOpen = floatingLockBtnAnim.Current > 0.02f;
        }
        else
        {
            floatingLockBtnAnim.Snap(0f);
            FloatingLyrics.IsOpen = true;
        }
    }

    private (Vector2 Pos, Vector2 Size) ResolveFloatingLyricsRect()
    {
        var vp = ImGui.GetMainViewport();
        var vpPos = vp.Pos;
        var vpSize = vp.Size.X > 1f && vp.Size.Y > 1f ? vp.Size : ImGui.GetIO().DisplaySize;

        var vertical = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical;
        var defaultSize = vertical ? new Vector2(148f, 520f) * G : new Vector2(700f, 148f) * G;
        var minSize = vertical ? new Vector2(96f, 260f) * G : new Vector2(280f, 96f) * G;
        var maxSize = vertical ? new Vector2(440f, 1100f) * G : new Vector2(1800f, 440f) * G;

        var w = config.FloatingLyricsWidth is float cw && float.IsFinite(cw) && cw > 10f ? cw : defaultSize.X;
        var h = config.FloatingLyricsHeight is float ch && float.IsFinite(ch) && ch > 10f ? ch : defaultSize.Y;
        var size = new Vector2(Math.Clamp(w, minSize.X, maxSize.X), Math.Clamp(h, minSize.Y, maxSize.Y));
        if (vpSize.X > 0f && vpSize.Y > 0f)
            size = new Vector2(MathF.Min(size.X, MathF.Max(minSize.X, vpSize.X - 24f)), MathF.Min(size.Y, MathF.Max(minSize.Y, vpSize.Y - 24f)));

        var defaultPos = vertical
            ? new Vector2(vpPos.X + (vpSize.X > 0f ? vpSize.X - size.X - 48f * G : 64f), vpPos.Y + (vpSize.Y > 0f ? (vpSize.Y - size.Y) * 0.42f : 120f))
            : new Vector2(vpPos.X + (vpSize.X > 0f ? (vpSize.X - size.X) * 0.5f : 200f), vpPos.Y + (vpSize.Y > 0f ? vpSize.Y * 0.78f - size.Y * 0.5f : 600f));

        var hasSavedX = config.FloatingLyricsPosX is float cx && float.IsFinite(cx);
        var hasSavedY = config.FloatingLyricsPosY is float cy && float.IsFinite(cy);
        var clampedDefault = FloatingLyricGeometry.ClampDefaultPosition(defaultPos, size, vpPos, vpSize);
        var raw = new Vector2(
            hasSavedX ? config.FloatingLyricsPosX!.Value : clampedDefault.X,
            hasSavedY ? config.FloatingLyricsPosY!.Value : clampedDefault.Y);
        var clampedSaved = FloatingLyricGeometry.ClampSavedPosition(raw, size, vpPos, vpSize, G);
        var x = hasSavedX ? clampedSaved.X : clampedDefault.X;
        var y = hasSavedY ? clampedSaved.Y : clampedDefault.Y;
        return (new Vector2(MathF.Round(x), MathF.Round(y)), new Vector2(MathF.Round(size.X), MathF.Round(size.Y)));
    }

    private void ResetFloatingLyricsPosition()
    {
        config.FloatingLyricsPosX = null;
        config.FloatingLyricsPosY = null;
        config.FloatingLyricsWidth = null;
        config.FloatingLyricsHeight = null;
        floatingApplyNextRect = true;
        Save();
    }

    // Constant lyric content rect: reserves a fixed top toolbar strip in BOTH hovered/unhovered and locked/unlocked
    // states so hovering or locking NEVER shifts the lyrics by even a single pixel.
    private RectF ComputeFloatingContentRect(RectF winRect)
    {
        var vertical = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical;
        var topReserve = MathF.Round(34 * G);
        var padX = vertical ? MathF.Round(10 * G) : MathF.Round(14 * G);
        var padBot = MathF.Round(10 * G);
        return new RectF(
            new Vector2(winRect.Min.X + padX, winRect.Min.Y + topReserve),
            new Vector2(winRect.Max.X - padX, winRect.Max.Y - padBot));
    }

    private void PrepareFloatingLyricsWindow(FloatingLyricsWindow win)
    {
        var locked = config.FloatingLyricsLocked;
        var vertical = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical;
        win.IsTopMost = config.FloatingLyricsAlwaysOnTop;
        win.AllowClickthrough = false;
        win.IsClickthrough = false;
        win.InhibitAtkCollision = false;

        if (locked)
        {
            var (pos, size) = ResolveFloatingLyricsRect();
            var lockRect = ComputeLockedUnlockButtonRect(new RectF(pos, pos + size));
            win.SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(16f, 16f), MaximumSize = new Vector2(128f, 128f) };
            win.Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                        ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings |
                        ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoFocusOnAppearing |
                        ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
            Push();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 4 * G);
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGrip, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, Vector4.Zero);
            ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, Vector4.Zero);
            ImGui.SetNextWindowPos(lockRect.Min, ImGuiCond.Always);
            ImGui.SetNextWindowSize(lockRect.Size, ImGuiCond.Always);
            return;
        }

        win.SizeConstraints = vertical
            ? new WindowSizeConstraints { MinimumSize = new Vector2(96f, 260f), MaximumSize = new Vector2(440f, 1100f) }
            : new WindowSizeConstraints { MinimumSize = new Vector2(280f, 96f), MaximumSize = new Vector2(1800f, 440f) };

        win.Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoFocusOnAppearing;

        Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8 * G);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero);
        // Resize grip is drawn manually on the target draw list so it also stays on top when AlwaysOnTop is enabled.
        ImGui.PushStyleColor(ImGuiCol.ResizeGrip, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, Vector4.Zero);

        if (floatingApplyNextRect)
        {
            var (pos, size) = ResolveFloatingLyricsRect();
            ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
            ImGui.SetNextWindowSize(size, ImGuiCond.Always);
            floatingApplyNextRect = false;
        }
    }

    private void PostDrawFloatingLyricsWindow()
    {
        ImGui.PopStyleColor(5);
        ImGui.PopStyleVar(3);
        Pop();
    }

    private void DrawLockedFloatingLyrics()
    {
        floatingFontNeededThisFrame = true;
        var (pos, size) = ResolveFloatingLyricsRect();
        var winRect = new RectF(pos, pos + size);
        // True Always-On-Top via ForegroundDrawList (above every ImGui window); BackgroundDrawList when off.
        var draw = config.FloatingLyricsAlwaysOnTop ? ImGui.GetForegroundDrawList() : ImGui.GetBackgroundDrawList();
        DrawFloatingLyricsFrame(draw, winRect, locked: true);
    }

    private void DrawFloatingLyricsInteractiveWindow()
    {
        if (config.FloatingLyricsLocked)
        {
            DrawLockedProximityUnlockButton();
            return;
        }
        DrawUnlockedFloatingLyricsOverlay();
    }

    private void DrawLockedProximityUnlockButton()
    {
        var alpha = floatingLockBtnAnim.Current;
        if (alpha <= 0.01f) return;

        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var draw = config.FloatingLyricsAlwaysOnTop ? ImGui.GetForegroundDrawList() : ImGui.GetWindowDrawList();

        ImGui.SetCursorScreenPos(pos);
        var clicked = ImGui.InvisibleButton("##flt_unlock_only", size);
        var hov = ImGui.IsItemHovered();
        var bg = hov ? Tint : WithAlpha(MiniWindowBg, 0.86f);
        var border = hov ? Highlight : WithAlpha(Highlight, 0.55f);
        draw.AddRectFilled(pos, pos + size, ImGui.GetColorU32(WithAlpha(bg, bg.W * alpha)), 5 * G);
        draw.AddRect(pos, pos + size, ImGui.GetColorU32(WithAlpha(border, border.W * alpha)), 5 * G);
        Icon(draw, hov ? FontAwesomeIcon.Unlock : FontAwesomeIcon.Lock,
            pos + size * 0.5f, WithAlpha(hov ? Highlight : Ink, alpha));
        Hint(T("floating.unlock_hint"));

        if (clicked)
            SetFloatingLyricsLocked(false);
    }

    private void DrawUnlockedFloatingLyricsOverlay()
    {
        floatingFontNeededThisFrame = true;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var winRect = new RectF(winPos, winPos + winSize);

        // When AlwaysOnTop is enabled, draw visuals on ForegroundDrawList so other ImGui windows NEVER cover it,
        // while this invisible Window continues to handle drag, resize and toolbar clicks.
        var draw = config.FloatingLyricsAlwaysOnTop ? ImGui.GetForegroundDrawList() : ImGui.GetWindowDrawList();

        var hovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var interacting = ImGui.IsWindowFocused() && ImGui.IsMouseDown(ImGuiMouseButton.Left);
        floatingHoverAnim.Step(hovered || interacting ? 1f : 0f, dt, 0.16f, CurveMode.EaseOut);

        var movedOrResized =
            !config.FloatingLyricsPosX.HasValue || MathF.Abs(config.FloatingLyricsPosX.Value - winPos.X) > 0.5f ||
            !config.FloatingLyricsPosY.HasValue || MathF.Abs(config.FloatingLyricsPosY.Value - winPos.Y) > 0.5f ||
            !config.FloatingLyricsWidth.HasValue || MathF.Abs(config.FloatingLyricsWidth.Value - winSize.X) > 0.5f ||
            !config.FloatingLyricsHeight.HasValue || MathF.Abs(config.FloatingLyricsHeight.Value - winSize.Y) > 0.5f;
        if (movedOrResized)
        {
            config.FloatingLyricsPosX = winPos.X;
            config.FloatingLyricsPosY = winPos.Y;
            config.FloatingLyricsWidth = winSize.X;
            config.FloatingLyricsHeight = winSize.Y;
            floatingEditingGeometry = true;
        }
        if (floatingEditingGeometry && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            floatingEditingGeometry = false;
            Save();
        }

        var hoverAlpha = floatingHoverAnim.Current;
        if (hoverAlpha > 0.01f)
        {
            var radius = 8 * G;
            draw.AddRectFilled(winRect.Min, winRect.Max, ImGui.GetColorU32(WithAlpha(MiniWindowBg, 0.76f * hoverAlpha)), radius);
            draw.AddRect(winRect.Min, winRect.Max, ImGui.GetColorU32(WithAlpha(Highlight, 0.42f * hoverAlpha)), radius);
            // Subtle bottom-right resize corner cue.
            var grip = 11 * G;
            draw.AddTriangleFilled(
                new Vector2(winRect.Max.X - grip, winRect.Max.Y - 2 * G),
                new Vector2(winRect.Max.X - 2 * G, winRect.Max.Y - grip),
                new Vector2(winRect.Max.X - 2 * G, winRect.Max.Y - 2 * G),
                ImGui.GetColorU32(WithAlpha(Highlight, 0.45f * hoverAlpha)));
        }

        DrawFloatingLyricsFrame(draw, winRect, locked: false);

        if (hoverAlpha > 0.02f)
            DrawFloatingLyricsHoverToolbar(draw, winRect, hoverAlpha);
    }

    private void DrawFloatingLyricsFrame(ImDrawListPtr draw, RectF winRect, bool locked)
    {
        var ctx = GetLyricPlaybackContext();
        var lyrics = GetActivePreviewLyrics(out _);
        var fallbackTitle = ctx.Track != null ? DownloadSuffixRegex.Replace(ctx.Title, "") : "";
        var dualLine = config.FloatingLyricsLineMode == FloatingLyricLineMode.DualLine;
        var displayLines = FloatingLyricSync.ComputeDisplayLines(lyrics, ctx.Position, config.LyricAdvanceMs, fallbackTitle, dualLine);

        if (displayLines.ActiveIndex != floatingLastActiveLine)
        {
            floatingLastActiveLine = displayLines.ActiveIndex;
            floatingLineTransitionAnim.ResetFrom(0f, 1f, 0.22f);
        }

        var contentRect = ComputeFloatingContentRect(winRect);
        var vertical = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical;

        if (!string.IsNullOrEmpty(displayLines.Primary))
        {
            var lineEase = floatingLineTransitionAnim.Current;
            var slideOffset = (1f - lineEase) * 6 * G;
            var alphaBoost = float.Lerp(0.35f, 1f, lineEase);
            var shiftedRect = vertical
                ? new RectF(contentRect.Min - new Vector2(slideOffset, 0), contentRect.Max - new Vector2(slideOffset, 0))
                : new RectF(contentRect.Min + new Vector2(0, slideOffset), contentRect.Max + new Vector2(0, slideOffset));
            DrawFloatingLyricsContent(draw, shiftedRect, displayLines, alphaBoost);
        }
        else
        {
            // Keep idle preview visible and honor single/dual line mode in both locked and unlocked states.
            var placeholder = FloatingLyricSync.ComputeIdlePreviewLines(dualLine, locked);
            DrawFloatingLyricsContent(draw, contentRect, placeholder, locked ? 0.85f : 0.78f);
        }
    }

    private void DrawFloatingLyricsHoverToolbar(ImDrawListPtr draw, RectF winRect, float alpha)
    {
        var btnH = MathF.Round(22 * G);
        var btnW = MathF.Round(26 * G);
        var gap = MathF.Round(4 * G);
        const int btnCount = 6;
        var totalW = btnCount * btnW + (btnCount - 1) * gap;
        var startX = MathF.Round(winRect.Min.X + (winRect.Size.X - totalW) * 0.5f);
        var startY = MathF.Round(winRect.Min.Y + 6 * G);
        var x = MathF.Max(winRect.Min.X + 6 * G, startX);

        bool ToolBtn(string id, FontAwesomeIcon icon, string tip, bool active = false)
        {
            ImGui.SetCursorScreenPos(new Vector2(x, startY));
            x += btnW + gap;
            var pos = ImGui.GetCursorScreenPos();
            var pressed = ImGui.InvisibleButton($"##flt_{id}", new Vector2(btnW, btnH));
            var hov = ImGui.IsItemHovered();
            var bg = active ? Tint : hov ? Hover : WithAlpha(Raised, 0.86f);
            draw.AddRectFilled(pos, pos + new Vector2(btnW, btnH), ImGui.GetColorU32(WithAlpha(bg, bg.W * alpha)), 4 * G);
            if (active || hov)
                draw.AddRect(pos, pos + new Vector2(btnW, btnH), ImGui.GetColorU32(WithAlpha(active ? Highlight : Edge, alpha)), 4 * G);
            Icon(draw, icon, pos + new Vector2(btnW * 0.5f, btnH * 0.5f), WithAlpha(active ? Highlight : hov ? Ink : Muted, alpha));
            Hint(tip);
            return pressed;
        }

        if (ToolBtn("lock", FontAwesomeIcon.Lock, T("floating.btn_lock")))
            SetFloatingLyricsLocked(true);

        if (ToolBtn("top", FontAwesomeIcon.Thumbtack, T(config.FloatingLyricsAlwaysOnTop ? "floating.btn_top_on" : "floating.btn_top_off"),
            active: config.FloatingLyricsAlwaysOnTop))
        {
            config.FloatingLyricsAlwaysOnTop = !config.FloatingLyricsAlwaysOnTop;
            Save();
        }

        if (ToolBtn("smaller", FontAwesomeIcon.Minus, T("floating.btn_smaller", config.FloatingLyricsFontSize)))
        {
            var next = FloatingLyricPalette.StepFontSize(config.FloatingLyricsFontSize, -1);
            if (next != config.FloatingLyricsFontSize) { config.FloatingLyricsFontSize = next; Save(); }
        }

        if (ToolBtn("larger", FontAwesomeIcon.Plus, T("floating.btn_larger", config.FloatingLyricsFontSize)))
        {
            var next = FloatingLyricPalette.StepFontSize(config.FloatingLyricsFontSize, +1);
            if (next != config.FloatingLyricsFontSize) { config.FloatingLyricsFontSize = next; Save(); }
        }

        if (ToolBtn("settings", FontAwesomeIcon.Cog, T("floating.btn_settings")))
            OpenFloatingLyricsSettings();

        if (ToolBtn("close", FontAwesomeIcon.Times, T("floating.btn_close")))
            ToggleFloatingLyrics();
    }

    private void DrawFloatingLyricsContent(ImDrawListPtr draw, RectF box, FloatingLyricLines lines, float opacity)
    {
        if (box.Size.X <= 8f || box.Size.Y <= 8f || opacity <= 0.005f || string.IsNullOrEmpty(lines.Primary))
            return;

        var playedCol = WithAlpha(FloatingLyricPalette.ToVector4(config.FloatingLyricsPlayedRgba), opacity);
        var unplayedCol = WithAlpha(FloatingLyricPalette.ToVector4(config.FloatingLyricsUnplayedRgba), opacity);
        var secondaryCol = WithAlpha(FloatingLyricPalette.ToVector4(config.FloatingLyricsUnplayedRgba), opacity * 0.84f);
        var outlined = config.FloatingLyricsOutline == FloatingLyricOutline.Outlined;
        var vertical = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical;
        var alignment = config.FloatingLyricsAlignment;
        var dualLine = config.FloatingLyricsLineMode == FloatingLyricLineMode.DualLine && !string.IsNullOrEmpty(lines.Secondary);

        void RenderWithFont(ImFontPtr font, float fontSize, bool syntheticBold)
        {
            draw.PushClipRect(box.Min, box.Max, true);
            if (vertical)
                DrawFloatingVertical(draw, box, font, fontSize, lines, dualLine, alignment, playedCol, unplayedCol, secondaryCol, outlined, syntheticBold, opacity);
            else
                DrawFloatingHorizontal(draw, box, font, fontSize, lines, dualLine, alignment, playedCol, unplayedCol, secondaryCol, outlined, syntheticBold, opacity);
            draw.PopClipRect();
        }

        var targetPx = FloatingLyricPalette.ClampFontSize(config.FloatingLyricsFontSize) * G;

        // Immediately reflect the chosen font size (scaling activeFont temporarily while the 1:1 native atlas builds),
        // then seamlessly swap to exact 1:1 native pixels once floatingPendingFont finishes.
        if (floatingActiveFont is { Available: true })
        {
            using (floatingActiveFont.Push())
            {
                var nativeSize = ImGui.GetFontSize();
                var drawSize = MathF.Abs(targetPx - nativeSize) <= 0.6f ? nativeSize : targetPx;
                RenderWithFont(ImGui.GetFont(), drawSize, floatingActiveUsesSyntheticBold);
            }
            return;
        }

        RenderWithFont(ImGui.GetFont(), targetPx, config.FloatingLyricsWeight == FloatingLyricWeight.Bold);
    }

    private static void DrawFloatingHorizontal(
        ImDrawListPtr draw,
        RectF box,
        ImFontPtr font,
        float fontSize,
        FloatingLyricLines lines,
        bool dualLine,
        FloatingLyricAlignment alignment,
        Vector4 playedCol,
        Vector4 unplayedCol,
        Vector4 secondaryCol,
        bool outlined,
        bool syntheticBold,
        float opacity)
    {
        var scale = ImGui.GetFontSize() > 0.1f ? fontSize / ImGui.GetFontSize() : 1f;
        var line1W = ImGui.CalcTextSize(lines.Primary).X * scale;
        var line2W = dualLine ? ImGui.CalcTextSize(lines.Secondary).X * scale : 0f;
        var lineGap = MathF.Round(fontSize * 0.28f);
        var totalH = dualLine ? fontSize * 2f + lineGap : fontSize;
        var topY = MathF.Round(box.Min.Y + (box.Size.Y - totalH) * 0.5f);

        float AlignX(float textW, float progress)
        {
            var avail = box.Size.X;
            if (textW > avail)
            {
                var overflow = textW - avail;
                var pan = Math.Clamp((progress - 0.35f) / 0.55f, 0f, 1f);
                return MathF.Round(box.Min.X - overflow * pan);
            }
            return alignment switch
            {
                FloatingLyricAlignment.Near => MathF.Round(box.Min.X),
                FloatingLyricAlignment.Far => MathF.Round(box.Max.X - textW),
                _ => MathF.Round(box.Min.X + (avail - textW) * 0.5f),
            };
        }

        var x1 = AlignX(line1W, lines.PrimaryProgress);
        var pos1 = new Vector2(x1, topY);
        DrawStyledTextBase(draw, font, fontSize, pos1, lines.Primary, unplayedCol, outlined, syntheticBold, opacity);
        var prog = Math.Clamp(lines.PrimaryProgress, 0f, 1f);
        if (prog > 0.001f)
        {
            var splitX = x1 + line1W * prog;
            var pad = MathF.Ceiling(MathF.Max(2f, fontSize * 0.14f));
            draw.PushClipRect(new Vector2(x1 - pad, topY - pad), new Vector2(splitX, topY + fontSize + pad), true);
            DrawStyledTextFillOnly(draw, font, fontSize, pos1, lines.Primary, playedCol, syntheticBold);
            draw.PopClipRect();
        }

        if (dualLine)
        {
            var x2 = AlignX(line2W, 0f);
            var pos2 = new Vector2(x2, topY + fontSize + lineGap);
            DrawStyledTextBase(draw, font, fontSize, pos2, lines.Secondary, secondaryCol, outlined, syntheticBold, opacity * 0.90f);
        }
    }

    private static void DrawFloatingVertical(
        ImDrawListPtr draw,
        RectF box,
        ImFontPtr font,
        float fontSize,
        FloatingLyricLines lines,
        bool dualLine,
        FloatingLyricAlignment alignment,
        Vector4 playedCol,
        Vector4 unplayedCol,
        Vector4 secondaryCol,
        bool outlined,
        bool syntheticBold,
        float opacity)
    {
        var scale = ImGui.GetFontSize() > 0.1f ? fontSize / ImGui.GetFontSize() : 1f;
        var colW = MathF.Round(fontSize * 1.15f);
        var colGap = MathF.Round(fontSize * 0.42f);
        var stepY = MathF.Round(fontSize * 1.06f);
        var totalColsW = dualLine ? colW * 2f + colGap : colW;
        var leftColX = MathF.Round(box.Min.X + (box.Size.X - totalColsW) * 0.5f);

        var primaryColX = dualLine ? leftColX + colW + colGap : leftColX;
        var secondaryColX = leftColX;

        void DrawColumn(string text, float colX, Vector4 baseCol, Vector4? sweepCol, float progress, float colOpacity)
        {
            var glyphs = SplitTextElements(text);
            if (glyphs.Count == 0) return;
            var colH = glyphs.Count * stepY;
            var startY = alignment switch
            {
                FloatingLyricAlignment.Near => MathF.Round(box.Min.Y),
                FloatingLyricAlignment.Far => MathF.Round(box.Max.Y - colH),
                _ => MathF.Round(box.Min.Y + (box.Size.Y - colH) * 0.5f),
            };
            if (colH > box.Size.Y)
            {
                var overflow = colH - box.Size.Y;
                var pan = Math.Clamp((progress - 0.35f) / 0.55f, 0f, 1f);
                startY = MathF.Round(box.Min.Y - overflow * pan);
            }

            for (var i = 0; i < glyphs.Count; i++)
            {
                var g = glyphs[i];
                var gw = ImGui.CalcTextSize(g).X * scale;
                var pos = new Vector2(MathF.Round(colX + (colW - gw) * 0.5f), startY + i * stepY);
                DrawStyledTextBase(draw, font, fontSize, pos, g, baseCol, outlined, syntheticBold, colOpacity);
            }

            if (sweepCol is { } played && progress > 0.001f)
            {
                var splitY = startY + colH * Math.Clamp(progress, 0f, 1f);
                var pad = MathF.Ceiling(MathF.Max(2f, fontSize * 0.14f));
                draw.PushClipRect(new Vector2(colX - pad, startY - pad), new Vector2(colX + colW + pad, splitY), true);
                for (var i = 0; i < glyphs.Count; i++)
                {
                    var g = glyphs[i];
                    var gw = ImGui.CalcTextSize(g).X * scale;
                    var pos = new Vector2(MathF.Round(colX + (colW - gw) * 0.5f), startY + i * stepY);
                    DrawStyledTextFillOnly(draw, font, fontSize, pos, g, played, syntheticBold);
                }
                draw.PopClipRect();
            }
        }

        DrawColumn(lines.Primary, primaryColX, unplayedCol, playedCol, lines.PrimaryProgress, opacity);
        if (dualLine)
            DrawColumn(lines.Secondary, secondaryColX, secondaryCol, null, 0f, opacity * 0.90f);
    }

    private static List<string> SplitTextElements(string text)
    {
        var result = new List<string>(text.Length);
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
            result.Add(e.GetTextElement());
        return result;
    }

    private static void DrawStyledTextBase(
        ImDrawListPtr draw,
        ImFontPtr font,
        float fontSize,
        Vector2 pos,
        string text,
        Vector4 color,
        bool outlined,
        bool syntheticBold,
        float opacity)
    {
        if (outlined)
        {
            var r = MathF.Max(1.1f, MathF.Min(2.4f, fontSize * 0.068f));
            var d = r * 0.72f;
            var outlineCol = ImGui.GetColorU32(WithAlpha(FloatingLyricPalette.ToVector4(FloatingLyricPalette.OutlineRgba), 0.92f * opacity));
            var shadowCol = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.36f * opacity));
            draw.AddText(font, fontSize, pos + new Vector2(0f, r + 1.2f), shadowCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(-r, 0f), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(r, 0f), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(0f, -r), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(0f, r), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(-d, -d), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(d, -d), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(-d, d), outlineCol, text);
            draw.AddText(font, fontSize, pos + new Vector2(d, d), outlineCol, text);
        }
        else
        {
            var shadowCol = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.45f * opacity));
            draw.AddText(font, fontSize, pos + new Vector2(0f, MathF.Max(1.2f, fontSize * 0.055f)), shadowCol, text);
        }

        DrawStyledTextFillOnly(draw, font, fontSize, pos, text, color, syntheticBold);
    }

    private static void DrawStyledTextFillOnly(
        ImDrawListPtr draw,
        ImFontPtr font,
        float fontSize,
        Vector2 pos,
        string text,
        Vector4 color,
        bool syntheticBold)
    {
        var col = ImGui.GetColorU32(color);
        if (syntheticBold)
        {
            var boldOff = MathF.Max(0.75f, fontSize * 0.030f);
            draw.AddText(font, fontSize, pos + new Vector2(boldOff, 0f), col, text);
        }
        draw.AddText(font, fontSize, pos, col, text);
    }

    private void DrawFloatingLyricsSettings()
    {
        if (floatingFontLabelsLang != CurrentLanguage) RefreshFloatingFontLabels();
        floatingFontNeededThisFrame = true;
        var availW = MathF.Max(220f * G, ImGui.GetContentRegionAvail().X);
        var gap = 8 * G;

        // Row 1: Top toggle checkboxes (enable, always on top, lock).
        var enabled = config.FloatingLyricsEnabled;
        if (ImGui.Checkbox($"{T("floating.chk_enable")}##flt_enable", ref enabled))
        {
            config.FloatingLyricsEnabled = enabled;
            FloatingLyrics.IsOpen = enabled && !config.FloatingLyricsLocked;
            if (enabled) floatingApplyNextRect = true;
            Save();
        }
        ImGui.SameLine(0, 14 * G);
        var topMost = config.FloatingLyricsAlwaysOnTop;
        if (ImGui.Checkbox($"{T("floating.chk_top")}##flt_top", ref topMost))
        {
            config.FloatingLyricsAlwaysOnTop = topMost;
            Save();
        }
        Hint(T("floating.chk_top_hint"));
        ImGui.SameLine(0, 14 * G);
        var locked = config.FloatingLyricsLocked;
        if (ImGui.Checkbox($"{T("floating.chk_lock")}##flt_lock", ref locked))
            SetFloatingLyricsLocked(locked);
        Hint(T("floating.chk_lock_hint"));

        ImGui.Spacing();

        // Row 2: 字体 / 字号 / 字粗 / 描边 (4 columns matching NetEase layout).
        var col4W = MathF.Max(68 * G, MathF.Floor((availW - gap * 3f) * 0.25f));
        var row2Start = ImGui.GetCursorPos();
        var fontIdx = 0;
        for (var i = 0; i < floatingFontOptions.Length; i++)
            if (string.Equals(floatingFontOptions[i].Key, config.FloatingLyricsFont, StringComparison.OrdinalIgnoreCase))
            {
                fontIdx = i;
                break;
            }
        var sizeIdx = FloatingLyricPalette.FontSizeIndex(config.FloatingLyricsFontSize);
        var weightIdx = (int)config.FloatingLyricsWeight;
        var outlineIdx = (int)config.FloatingLyricsOutline;

        void DrawLabeledCombo(int col, float colW, string caption, string id, ref int idx, string[] items, Action<int> onChanged)
        {
            var x = row2Start.X + col * (colW + gap);
            ImGui.SetCursorPos(new Vector2(x, row2Start.Y));
            ImGui.TextDisabled(caption);
            ImGui.SetCursorPos(new Vector2(x, row2Start.Y + ImGui.GetTextLineHeightWithSpacing()));
            if (Combo(id, ref idx, items, colW)) onChanged(idx);
        }

        DrawLabeledCombo(0, col4W, T("floating.lbl_font"), "##flt_font", ref fontIdx, floatingFontLabels, i =>
        {
            config.FloatingLyricsFont = floatingFontOptions[i].Key;
            Save();
        });
        DrawLabeledCombo(1, col4W, T("floating.lbl_size"), "##flt_size", ref sizeIdx, FloatingFontSizeLabels, i =>
        {
            config.FloatingLyricsFontSize = FloatingLyricPalette.AllowedFontSizes[i];
            Save();
        });
        DrawLabeledCombo(2, col4W, T("floating.lbl_weight"), "##flt_weight", ref weightIdx, FloatingWeightLabels(), i =>
        {
            config.FloatingLyricsWeight = (FloatingLyricWeight)i;
            Save();
        });
        DrawLabeledCombo(3, col4W, T("floating.lbl_outline"), "##flt_outline", ref outlineIdx, FloatingOutlineLabels(), i =>
        {
            config.FloatingLyricsOutline = (FloatingLyricOutline)i;
            Save();
        });

        ImGui.SetCursorPos(new Vector2(row2Start.X, row2Start.Y + ImGui.GetTextLineHeightWithSpacing() + ImGui.GetFrameHeight() + 8 * G));

        // Row 3: 调整排版样式 (单/双行, 横/竖排, 对齐).
        ImGui.TextDisabled(T("floating.lbl_layout"));
        var col3W = MathF.Max(82 * G, MathF.Floor((availW - gap * 2f) / 3f));
        var lineModeIdx = (int)config.FloatingLyricsLineMode;
        if (Combo("##flt_linemode", ref lineModeIdx, FloatingLineModeLabels(), col3W))
        {
            config.FloatingLyricsLineMode = (FloatingLyricLineMode)lineModeIdx;
            Save();
        }
        ImGui.SameLine(0, gap);
        var orientIdx = (int)config.FloatingLyricsOrientation;
        if (Combo("##flt_orient", ref orientIdx, FloatingOrientationLabels(), col3W))
        {
            var nextOrient = (FloatingLyricOrientation)orientIdx;
            if (nextOrient != config.FloatingLyricsOrientation)
            {
                config.FloatingLyricsOrientation = nextOrient;
                config.FloatingLyricsWidth = null;
                config.FloatingLyricsHeight = null;
                floatingApplyNextRect = true;
                Save();
            }
        }
        ImGui.SameLine(0, gap);
        var alignIdx = (int)config.FloatingLyricsAlignment;
        var alignLabels = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical
            ? FloatingVerticalAlignLabels()
            : FloatingHorizontalAlignLabels();
        if (Combo("##flt_align", ref alignIdx, alignLabels, col3W))
        {
            config.FloatingLyricsAlignment = (FloatingLyricAlignment)alignIdx;
            Save();
        }

        ImGui.Spacing();

        // Row 4: 更改配色方案 (预设下拉 + 已播放色块 + 未播放色块).
        ImGui.TextDisabled(T("floating.lbl_colors"));
        var presetIdx = (int)config.FloatingLyricsColorPreset;
        if (Combo("##flt_preset", ref presetIdx, FloatingLyricPalette.PresetNames(), col3W))
        {
            var preset = (FloatingLyricColorPreset)presetIdx;
            config.FloatingLyricsColorPreset = preset;
            if (preset != FloatingLyricColorPreset.Custom)
            {
                var (played, unplayed) = FloatingLyricPalette.GetPresetColors(preset);
                config.FloatingLyricsPlayedRgba = played;
                config.FloatingLyricsUnplayedRgba = unplayed;
            }
            Save();
        }
        ImGui.SameLine(0, gap);
        var playedColor = FloatingLyricPalette.ToVector4(config.FloatingLyricsPlayedRgba);
        if (DrawColorSwatchButton(T("floating.col_played"), "##flt_col_played", ref playedColor, col3W))
        {
            config.FloatingLyricsPlayedRgba = FloatingLyricPalette.FromVector4(WithAlpha(playedColor, 1f));
            config.FloatingLyricsColorPreset = FloatingLyricColorPreset.Custom;
            Save();
        }
        ImGui.SameLine(0, gap);
        var unplayedColor = FloatingLyricPalette.ToVector4(config.FloatingLyricsUnplayedRgba);
        if (DrawColorSwatchButton(T("floating.col_unplayed"), "##flt_col_unplayed", ref unplayedColor, col3W))
        {
            config.FloatingLyricsUnplayedRgba = FloatingLyricPalette.FromVector4(WithAlpha(unplayedColor, 1f));
            config.FloatingLyricsColorPreset = FloatingLyricColorPreset.Custom;
            Save();
        }

        ImGui.Spacing();

        // Row 5: Live preview box + reset position button.
        var previewH = config.FloatingLyricsOrientation == FloatingLyricOrientation.Vertical ? 168 * G : 96 * G;
        var previewMin = ImGui.GetCursorScreenPos();
        var previewMax = previewMin + new Vector2(availW, previewH);
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(previewMin, previewMax, ImGui.GetColorU32(Panel), CardRadius);
        dl.AddRect(previewMin, previewMax, ImGui.GetColorU32(Edge), CardRadius);
        var sampleLines = new FloatingLyricLines(
            T("floating.idle_title"),
            config.FloatingLyricsLineMode == FloatingLyricLineMode.DualLine ? T("floating.idle_sub_locked") : "",
            0.52f, 0, HasSyncedLyrics: true);
        DrawFloatingLyricsContent(dl, new RectF(previewMin + new Vector2(12 * G, 8 * G), previewMax - new Vector2(12 * G, 8 * G)), sampleLines, 1f);
        ImGui.Dummy(new Vector2(availW, previewH));

        if (ImGui.SmallButton($"{T("floating.reset_pos")}##flt_reset_pos"))
            ResetFloatingLyricsPosition();
        Hint(T("floating.reset_pos_hint"));
        ImGui.SameLine();
        ImGui.TextDisabled(T("floating.cmd_hint"));
    }

    private static bool DrawColorSwatchButton(string label, string id, ref Vector4 color, float width)
    {
        var pos = ImGui.GetCursorScreenPos();
        var h = ImGui.GetFrameHeight();
        var size = new Vector2(width, h);
        var clicked = ImGui.InvisibleButton(id, size);
        var hov = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();
        var bg = hov ? Hover : new Vector4(0x2E / 255f, 0x2E / 255f, 0x36 / 255f, 1f);
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), 4 * G);
        if (hov) dl.AddRect(pos, pos + size, ImGui.GetColorU32(WithAlpha(Highlight, 0.55f)), 4 * G);

        var swatchSize = MathF.Round(h - 10 * G);
        var swatchMin = pos + new Vector2(9 * G, MathF.Round((h - swatchSize) * 0.5f));
        var swatchMax = swatchMin + new Vector2(swatchSize, swatchSize);
        dl.AddRectFilled(swatchMin, swatchMax, ImGui.GetColorU32(WithAlpha(color, 1f)), 3 * G);
        dl.AddRect(swatchMin, swatchMax, ImGui.GetColorU32(WithAlpha(Ink, 0.35f)), 3 * G);
        Label(dl, new Vector2(swatchMax.X + 7 * G, pos.Y + h * 0.5f), MathF.Max(0f, width - swatchSize - 22 * G), label, Ink);

        var popupId = id + "_picker";
        if (clicked) ImGui.OpenPopup(popupId);
        var changed = false;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 10) * G);
        if (ImGui.BeginPopup(popupId))
        {
            var rgb = new Vector3(color.X, color.Y, color.Z);
            if (ImGui.ColorPicker3($"##{popupId}_c", ref rgb, ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview))
            {
                color = new Vector4(rgb.X, rgb.Y, rgb.Z, 1f);
                changed = true;
            }
            ImGui.EndPopup();
        }
        ImGui.PopStyleVar();
        return changed;
    }
}
