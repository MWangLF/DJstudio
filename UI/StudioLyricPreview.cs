using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using DJstudio.Core.Lyrics;
using DJstudio.Core.Playback;
using DJstudio.Core.Sources;
using static DJstudio.Core.I18n;
using static DJstudio.UI.StudioStyle;

namespace DJstudio.UI;

internal sealed partial class StudioWindow
{
    private const float LyricLargeFontScale = 1.26f;
    private static readonly Regex DownloadSuffixRegex = new(@"\s*\[\d+-[0-9A-Fa-f]{12,}\]", RegexOptions.Compiled);

    private LyricSource? previewLyrics;
    private Track? previewLyricsTrack;
    private string? previewLyricsBinding;
    private string? previewLyricsEffectiveFile;
    private string? previewObservedFile;
    private DateTime? previewObservedWriteUtc;
    private int previewSeenFileVersion;
    private int previewSeenCacheLyricsVersion;
    private long nextPreviewFileCheck;
    private bool previewLyricsUsingLive;
    private bool previewWasPlaying;
    private bool previewHadLyrics;

    private IFontHandle? lyricLargeFont;
    private IDalamudTextureWrap? softGlowTex;
    private IDalamudTextureWrap? vinylShadowHaloTex;
    private IDalamudTextureWrap? vinylDiscTex;
    private bool lyricAssetsInitialized;

    private bool lyricPreviewOpen;
    private bool lyricStylePopoverOpen;

    // Core expansion & mode animations (all cubic-Bezier eased, zero snaps).
    private BezierTween lyricExpandAnim;
    private BezierTween vinylXAnim;
    private BezierTween vinylYAnim;
    private BezierTween vinylScaleAnim;
    private BezierTween vinylAlphaAnim;
    private BezierTween tonearmAngleAnim;
    private BezierTween fullCoverAlphaAnim;
    private BezierTween fullCoverCenterXAnim;
    private BezierTween fullCoverWidthFracAnim;
    private BezierTween fullCoverFullBleedAnim;
    private BezierTween vinylCaptionAlphaAnim;
    private BezierTween vinylCaptionOffsetYAnim;
    private BezierTween lyricsColAlphaAnim;
    private BezierTween lyricsColSlideXAnim;
    private BezierTween lyricsCenterAlignAnim;
    private BezierTween ambientGlowXAnim;
    private BezierTween ambientGlowYAnim;
    private BezierTween ambientRAnim;
    private BezierTween ambientGAnim;
    private BezierTween ambientBAnim;
    private BezierTween blurredBackdropAlphaAnim;
    private BezierTween stylePopoverAnim;
    private BezierTween stylePopoverHeightAnim;

    private float vinylAngleRad;
    private float lyricScrollY;
    private float lyricScrollTargetY;
    private bool lyricScrollInitialized;
    private int lyricPreviewLastActiveLine = -1;
    private float lyricManualScrollCooldown;
    private readonly Dictionary<int, float> lyricRowFocus = [];
    private RectF lyricStyleBtnRect;
    private RectF lyricStylePopoverRect;

    private float LyricExpandProgress => lyricExpandAnim.Current;
    private bool LyricPreviewVisible => lyricPreviewOpen || lyricExpandAnim.Current > 0.002f;

    private void InitLyricPreview(IFontAtlas fontAtlas)
    {
        previewLyrics = new LyricSource(sources.GetLyricsAsync);
        lyricLargeFont = fontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
            tk.AddDalamudDefaultFont(-LyricLargeFontScale)));
        lyricExpandAnim.Snap(0f);
        stylePopoverAnim.Snap(0f);
        ambientRAnim.Snap(Accent.X);
        ambientGAnim.Snap(Accent.Y);
        ambientBAnim.Snap(Accent.Z);
        tonearmAngleAnim.Snap(-22f);
        SnapLyricModeAnimations();
    }

    private void SnapLyricModeAnimations()
    {
        var layout = config.LyricPreviewLayout;
        var style = config.LyricPreviewStyle;
        var showVinyl = layout != LyricPreviewLayout.Lyrics && style == LyricPreviewStyle.AmbientVinyl;
        var showFullCover = layout != LyricPreviewLayout.Lyrics && style == LyricPreviewStyle.FullCover;
        vinylXAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 0.50f : 0.25f);
        vinylYAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 0.40f : 0.52f);
        vinylScaleAnim.Snap(showVinyl ? (layout == LyricPreviewLayout.Vinyl ? 1.02f : 0.98f) : (layout == LyricPreviewLayout.Lyrics ? 0.82f : 0.84f));
        vinylAlphaAnim.Snap(showVinyl ? 1f : 0f);
        fullCoverAlphaAnim.Snap(showFullCover ? 1f : 0f);
        fullCoverCenterXAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 0.50f : 0.31f);
        fullCoverWidthFracAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 1.00f : 0.62f);
        fullCoverFullBleedAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 1f : 0f);
        vinylCaptionAlphaAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 1f : 0f);
        vinylCaptionOffsetYAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 0f : 16f);
        lyricsColAlphaAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 0f : 1f);
        lyricsColSlideXAnim.Snap(layout == LyricPreviewLayout.Vinyl ? 28f : 0f);
        lyricsCenterAlignAnim.Snap(layout == LyricPreviewLayout.Lyrics ? 1f : 0f);
        ambientGlowXAnim.Snap(layout == LyricPreviewLayout.Standard ? 0.25f : 0.50f);
        ambientGlowYAnim.Snap(layout == LyricPreviewLayout.Lyrics ? 0.34f : layout == LyricPreviewLayout.Vinyl ? 0.45f : 0.48f);
        stylePopoverHeightAnim.Snap(layout == LyricPreviewLayout.Lyrics ? 212f : 228f);
    }

    private void ToggleLyricPreview()
    {
        lyricPreviewOpen = !lyricPreviewOpen;
        if (!lyricPreviewOpen) lyricStylePopoverOpen = false;
        else
        {
            pressedTrack = null;
            pressedTipRect = null;
            pressedTipText = "";
            draggingTrack = false;
            bubbleAnim.Cancel();
            CancelAllCombos();
            CancelFloatingOverlays();
            lyricScrollInitialized = false;
            lyricManualScrollCooldown = 0f;
        }
    }

    private void CloseLyricPreview(bool immediate = false)
    {
        lyricPreviewOpen = false;
        lyricStylePopoverOpen = false;
        if (immediate)
        {
            lyricExpandAnim.Snap(0f);
            stylePopoverAnim.Snap(0f);
        }
    }

    private void EnsureLyricPreviewAssets()
    {
        if (lyricAssetsInitialized) return;
        lyricAssetsInitialized = true;
        try
        {
            var texProv = cover.Textures;
            softGlowTex = texProv.CreateFromRaw(RawImageSpecification.Rgba32(128, 128),
                VinylProceduralArt.GenerateSoftGlowRgba(128), "DJstudio Soft Glow");
            vinylShadowHaloTex = texProv.CreateFromRaw(RawImageSpecification.Rgba32(384, 384),
                VinylProceduralArt.GenerateVinylShadowHaloRgba(384), "DJstudio Vinyl Halo");
            vinylDiscTex = texProv.CreateFromRaw(RawImageSpecification.Rgba32(512, 512),
                VinylProceduralArt.GenerateVinylDiscRgba(512), "DJstudio Vinyl Disc");
        }
        catch (Exception)
        {
            softGlowTex?.Dispose();
            vinylShadowHaloTex?.Dispose();
            vinylDiscTex?.Dispose();
            softGlowTex = vinylShadowHaloTex = vinylDiscTex = null;
        }
    }

    private void DisposeLyricPreview()
    {
        previewLyrics?.Dispose();
        previewLyrics = null;
        lyricLargeFont?.Dispose();
        lyricLargeFont = null;
        softGlowTex?.Dispose();
        vinylShadowHaloTex?.Dispose();
        vinylDiscTex?.Dispose();
        softGlowTex = vinylShadowHaloTex = vinylDiscTex = null;
        lyricAssetsInitialized = false;
    }

    private void ResetLyricPreviewSelection()
    {
        previewLyricsTrack = null;
        previewLyricsBinding = null;
        previewLyricsEffectiveFile = null;
        previewObservedFile = null;
        previewObservedWriteUtc = null;
        previewLyricsUsingLive = false;
        previewWasPlaying = false;
        previewHadLyrics = false;
        previewLyrics?.Select(null, null);
    }

    private static bool SameLyricTrack(Track? a, Track? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.LyricKey, b.LyricKey, StringComparison.Ordinal) &&
               string.Equals(a.Online?.LyricId, b.Online?.LyricId, StringComparison.Ordinal);
    }

    private void PollLyricPreview(float dt)
    {
        if (previewLyrics == null) return;
        if (!IsOpen && !config.FloatingLyricsEnabled)
        {
            lyricStylePopoverOpen = false;
            return;
        }

        if (IsOpen)
        {
            // Step expansion & mode transitions every frame while main window is open.
            lyricExpandAnim.Step(lyricPreviewOpen ? 1f : 0f, dt, 0.38f, CurveMode.EaseOut);
            stylePopoverAnim.Step(lyricStylePopoverOpen && lyricPreviewOpen ? 1f : 0f, dt, 0.18f, CurveMode.EaseOut);
        }
        else
        {
            lyricStylePopoverOpen = false;
        }

        var ctx = GetLyricPlaybackContext();
        var track = ctx.Track;
        if (track == null)
        {
            if (previewLyricsTrack != null)
                ResetLyricPreviewSelection();
            previewLyricsUsingLive = false;
            previewWasPlaying = false;
            previewHadLyrics = false;
        }
        else
        {
            var bindingKey = config.BindingKey(track);
            string? binding = null;
            if (!config.LyricFiles.TryGetValue(bindingKey, out binding) && config.CommonLyricFile.Length > 0)
                binding = config.CommonLyricFile;
            var effectiveFile = binding ?? (track.Online == null ? Path.ChangeExtension(track.Id, ".lrc") : null);
            previewLyricsEffectiveFile = effectiveFile;

            var now = Environment.TickCount64;
            var forceReload = titles.ConsumeLiveFileChanged(effectiveFile, ref previewSeenFileVersion);
            if (!forceReload && effectiveFile != null && now >= nextPreviewFileCheck)
            {
                nextPreviewFileCheck = now + 1000;
                forceReload = HasPreviewExternalFileChanged(effectiveFile);
            }

            var sameTrack = SameLyricTrack(track, previewLyricsTrack);
            var bindingChanged = !string.Equals(previewLyricsBinding, binding, StringComparison.OrdinalIgnoreCase);

            var cacheVersion = cache.LyricsVersion;
            var cacheUpdated = cacheVersion != previewSeenCacheLyricsVersion;
            if (cacheUpdated) previewSeenCacheLyricsVersion = cacheVersion;

            var startedPlaying = ctx.Playing && !previewWasPlaying;
            previewWasPlaying = ctx.Playing;

            // If an early online lyric request failed/missed before playback or cache fetch finished,
            // automatically retry once the cache saves lyrics or playback actually starts.
            if (!forceReload && sameTrack && !bindingChanged && track.Online != null && binding == null &&
                previewLyrics.Lyrics == null && !previewLyrics.Loading && (cacheUpdated || startedPlaying))
            {
                forceReload = true;
            }

            if (!sameTrack || bindingChanged || forceReload)
            {
                previewLyricsTrack = track;
                previewLyricsBinding = binding;
                previewLyrics.Select(null, binding, track, force: forceReload);
                RecordPreviewObservedWrite(effectiveFile);
                if (!sameTrack || bindingChanged)
                {
                    lyricScrollInitialized = false;
                    lyricPreviewLastActiveLine = -1;
                    lyricRowFocus.Clear();
                    previewHadLyrics = false;
                }
            }
            previewLyrics.Poll();

            var hasLyricsNow = GetActivePreviewLyrics(out _) is { Lines.Count: > 0 };
            if (hasLyricsNow && !previewHadLyrics)
            {
                lyricScrollInitialized = false;
                lyricPreviewLastActiveLine = -1;
            }
            previewHadLyrics = hasLyricsNow;
        }

        if (!IsOpen) return;

        // Advance vinyl rotation, tonearm swing, cover ambient color & layout transitions.
        if (ctx.Playing)
            vinylAngleRad = (vinylAngleRad + dt * (MathF.Tau / 22f)) % MathF.Tau;
        tonearmAngleAnim.Step(ctx.Playing ? 9f : -22f, dt, 0.52f, CurveMode.EaseOut);

        var targetAmbient = cover.AmbientColor ?? Accent;
        ambientRAnim.Step(targetAmbient.X, dt, 0.45f, CurveMode.EaseOut);
        ambientGAnim.Step(targetAmbient.Y, dt, 0.45f, CurveMode.EaseOut);
        ambientBAnim.Step(targetAmbient.Z, dt, 0.45f, CurveMode.EaseOut);
        blurredBackdropAlphaAnim.Step(cover.BlurredBackdrop != null ? 1f : 0f, dt, 0.48f, CurveMode.EaseOut);

        var layout = config.LyricPreviewLayout;
        var style = config.LyricPreviewStyle;
        var showVinyl = layout != LyricPreviewLayout.Lyrics && style == LyricPreviewStyle.AmbientVinyl;
        var showFullCover = layout != LyricPreviewLayout.Lyrics && style == LyricPreviewStyle.FullCover;

        vinylXAnim.Step(layout == LyricPreviewLayout.Vinyl ? 0.50f : 0.25f, dt, 0.48f, CurveMode.EaseOut);
        vinylYAnim.Step(layout == LyricPreviewLayout.Vinyl ? 0.40f : 0.52f, dt, 0.48f, CurveMode.EaseOut);
        vinylScaleAnim.Step(showVinyl ? (layout == LyricPreviewLayout.Vinyl ? 1.02f : 0.98f) : (layout == LyricPreviewLayout.Lyrics ? 0.82f : 0.84f), dt, 0.48f, CurveMode.EaseOut);
        vinylAlphaAnim.Step(showVinyl ? 1f : 0f, dt, 0.34f, CurveMode.EaseOut);

        fullCoverAlphaAnim.Step(showFullCover ? 1f : 0f, dt, 0.38f, CurveMode.EaseOut);
        fullCoverCenterXAnim.Step(layout == LyricPreviewLayout.Vinyl ? 0.50f : 0.31f, dt, 0.46f, CurveMode.EaseOut);
        fullCoverWidthFracAnim.Step(layout == LyricPreviewLayout.Vinyl ? 1.00f : 0.62f, dt, 0.46f, CurveMode.EaseOut);
        fullCoverFullBleedAnim.Step(layout == LyricPreviewLayout.Vinyl ? 1f : 0f, dt, 0.46f, CurveMode.EaseOut);

        vinylCaptionAlphaAnim.Step(layout == LyricPreviewLayout.Vinyl ? 1f : 0f, dt, 0.34f, CurveMode.EaseOut);
        vinylCaptionOffsetYAnim.Step(layout == LyricPreviewLayout.Vinyl ? 0f : 16f, dt, 0.44f, CurveMode.EaseOut);

        lyricsColAlphaAnim.Step(layout == LyricPreviewLayout.Vinyl ? 0f : 1f, dt, 0.32f, CurveMode.EaseOut);
        lyricsColSlideXAnim.Step(layout == LyricPreviewLayout.Vinyl ? 28f : 0f, dt, 0.46f, CurveMode.EaseOut);
        var targetCenterAlign = layout switch
        {
            LyricPreviewLayout.Lyrics => 1f,
            LyricPreviewLayout.Standard => 0f,
            _ => lyricsCenterAlignAnim.Target,
        };
        lyricsCenterAlignAnim.Step(targetCenterAlign, dt, 0.46f, CurveMode.EaseOut);
        ambientGlowXAnim.Step(layout == LyricPreviewLayout.Standard ? 0.25f : 0.50f, dt, 0.46f, CurveMode.EaseOut);
        ambientGlowYAnim.Step(layout == LyricPreviewLayout.Lyrics ? 0.34f : layout == LyricPreviewLayout.Vinyl ? 0.45f : 0.48f, dt, 0.46f, CurveMode.EaseOut);
        stylePopoverHeightAnim.Step(layout == LyricPreviewLayout.Lyrics ? 212f : 228f, dt, 0.24f, CurveMode.EaseOut);

        if (lyricManualScrollCooldown > 0f)
            lyricManualScrollCooldown = MathF.Max(0f, lyricManualScrollCooldown - dt);
    }

    private TimedLyrics? GetActivePreviewLyrics(out string statusLabel)
    {
        if (titles.TryGetLiveLyrics(previewLyricsEffectiveFile, out var live) && live != null)
        {
            previewLyricsUsingLive = true;
            var name = previewLyricsEffectiveFile != null ? Path.GetFileName(previewLyricsEffectiveFile) : T("preview.live_draft");
            statusLabel = T("preview.live_status", name);
            return live;
        }
        previewLyricsUsingLive = false;
        if (previewLyrics?.Lyrics is { } loaded)
        {
            statusLabel = previewLyrics.Status;
            return loaded;
        }
        if (previewLyricsTrack != null &&
            titles.TryGetLoadedLyrics(previewLyricsTrack, previewLyricsBinding, out var shared, out var sharedStatus) &&
            shared != null)
        {
            statusLabel = sharedStatus;
            return shared;
        }
        statusLabel = previewLyrics?.Status ?? "";
        return null;
    }

    internal string GetTimelineLyricCaption(string fallbackStatus)
    {
        var ctx = GetLyricPlaybackContext();
        var lyrics = GetActivePreviewLyrics(out _);
        if (lyrics != null && ctx.Position.HasValue)
        {
            var hit = lyrics.At(ctx.Position.Value, config.LyricAdvanceMs);
            if (hit.Line is { Text.Length: > 0 } line)
                return line.Text;
        }
        if (ctx.Track != null)
            return lyricPreviewOpen ? T("preview.click_collapse") : T("preview.expand_track", SongName(ctx.Track));
        return fallbackStatus.Length > 0 ? fallbackStatus : T("preview.expand_default");
    }

    private void DrawExpandedLyricPane(Vector2 cardMin, Vector2 paneBottomRight, float expandAlpha)
    {
        var paneH = paneBottomRight.Y - cardMin.Y;
        if (paneH < 1f) return;

        var draw = ImGui.GetWindowDrawList();
        var cardAlpha = 1f;
        draw.PushClipRect(cardMin, paneBottomRight, true);

        // Opaque expanding bottom player card body (seamless top-rounded extension of the 88px bottom Card).
        draw.AddRectFilled(cardMin, paneBottomRight, ImGui.GetColorU32(WithAlpha(Card, cardAlpha)), CardRadius, ImDrawFlags.RoundCornersTop);

        if (paneH >= 12 * G && expandAlpha > 0.005f)
        {
            var ctx = GetLyricPlaybackContext();
            var lyrics = GetActivePreviewLyrics(out var lyricStatus);
            var activeLine = lyrics != null && ctx.Position.HasValue
                ? lyrics.IndexAt(ctx.Position.Value, config.LyricAdvanceMs)
                : -1;

            var headerH = MathF.Round(44 * G);
            var headerMax = new Vector2(paneBottomRight.X, MathF.Min(cardMin.Y + headerH, paneBottomRight.Y));
            var bodyMin = new Vector2(cardMin.X + 1, headerMax.Y);
            var bodyMax = new Vector2(paneBottomRight.X - 1, paneBottomRight.Y);

            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * expandAlpha);

            // 1. Top Header Bar (solid DJstudio Panel — NEVER tinted by album cover).
            DrawLyricPreviewHeader(draw, cardMin, headerMax, lyricStatus, expandAlpha);

            // 2. Middle Content Zone (ONLY this area receives cover ambient color & full-cover feathering).
            if (bodyMax.Y - bodyMin.Y > 16 * G)
                DrawLyricPreviewBody(draw, bodyMin, bodyMax, ctx, lyrics, activeLine, expandAlpha);

            // 3. DJstudio-styled Layout & Style Popover (smooth fade + slide + height morph).
            if (stylePopoverAnim.Current > 0.005f)
                DrawLyricStylePopover(draw, cardMin, paneBottomRight, expandAlpha * stylePopoverAnim.Current);

            ImGui.PopStyleVar();
        }

        // Seamless left / top / right Card border (bottom seam is drawn once by the 88px bottom Card's top edge).
        draw.AddRect(cardMin, new Vector2(paneBottomRight.X, paneBottomRight.Y + 2),
            ImGui.GetColorU32(WithAlpha(Edge, Edge.W * cardAlpha)), CardRadius, ImDrawFlags.RoundCornersTop);

        draw.PopClipRect();
    }

    private void DrawLyricPreviewHeader(ImDrawListPtr draw, Vector2 min, Vector2 max, string lyricStatus, float alpha)
    {
        var h = max.Y - min.Y;
        var midY = min.Y + h * 0.5f;
        var frameH = ImGui.GetFrameHeight();

        // Solid DJstudio Panel background with rounded top corners matching outer Card.
        draw.AddRectFilled(min + new Vector2(1, 1), max - new Vector2(1, 0),
            ImGui.GetColorU32(WithAlpha(Panel, alpha)), MathF.Max(0f, CardRadius - 1f), ImDrawFlags.RoundCornersTop);
        draw.AddLine(new Vector2(min.X, max.Y), new Vector2(max.X, max.Y),
            ImGui.GetColorU32(WithAlpha(Edge, alpha)));

        // Left: collapse button + equalizer bars + title + live lyric source.
        var x = min.X + 12 * G;
        ImGui.SetCursorScreenPos(new Vector2(x, midY - frameH * 0.5f));
        if (CompactIconButton("##LyricPreviewCollapse", FontAwesomeIcon.ChevronDown, new Vector2(frameH, frameH),
            T("preview.collapse_tip"), enabled: true, raisedBg: true))
            ToggleLyricPreview();
        x += frameH + 10 * G;

        Bars(draw, new Vector2(x + 10 * G, midY), 0.85f);
        x += 26 * G;

        var headerTitle = T("preview.header_title");
        var headerTitleW = MathF.Ceiling(ImGui.CalcTextSize(headerTitle).X + 4 * G);
        Label(draw, new Vector2(x, midY), headerTitleW, headerTitle, WithAlpha(Ink, alpha));
        x += headerTitleW + 6 * G;

        draw.AddLine(new Vector2(x, min.Y + 13 * G), new Vector2(x, max.Y - 13 * G), ImGui.GetColorU32(WithAlpha(Edge, alpha)));
        x += 10 * G;

        // Right controls: unified text-only toggle buttons (gray when inactive, purple border + purple text when active).
        var editLabel = T("preview.btn_edit");
        var styleLabel = CurrentStyleButtonLabel();
        var floatLabel = T("preview.btn_floating");
        var editW = MathF.Round(ImGui.CalcTextSize(editLabel).X + 20 * G);
        var styleW = MathF.Round(ImGui.CalcTextSize(styleLabel).X + 20 * G);
        var floatW = MathF.Round(ImGui.CalcTextSize(floatLabel).X + 20 * G);
        var btnGap = MathF.Round(6 * G);
        var btnY = MathF.Round(midY - frameH * 0.5f);

        var rightX = MathF.Round(max.X - 12 * G);
        var editX = rightX - editW;
        var styleX = editX - btnGap - styleW;
        var floatX = styleX - btnGap - floatW;

        var statusAvail = floatX - x - 12 * G;
        if (statusAvail > 36 * G)
        {
            var rawInfo = lyricStatus.Length > 0 ? lyricStatus : T(previewLyricsUsingLive ? "preview.status_live" : "preview.status_mode");
            var info = DownloadSuffixRegex.Replace(rawInfo, "");
            Label(draw, new Vector2(MathF.Round(x), MathF.Round(midY)), statusAvail, info, WithAlpha(previewLyricsUsingLive ? Highlight : Muted, alpha));
        }

        // 1. Floating lyrics toggle button.
        ImGui.SetCursorScreenPos(new Vector2(floatX, btnY));
        if (HeaderToggleButton(floatLabel, "FloatingLyricReserve", floatW, frameH, config.FloatingLyricsEnabled))
            ToggleFloatingLyrics();
        Hint(T(config.FloatingLyricsEnabled ? "preview.floating_off_hint" : "preview.floating_on_hint"));

        // 2. Style picker toggle button (text only, no icon).
        var stylePos = new Vector2(styleX, btnY);
        lyricStyleBtnRect = new RectF(stylePos, stylePos + new Vector2(styleW, frameH));
        ImGui.SetCursorScreenPos(stylePos);
        if (HeaderToggleButton(styleLabel, "LyricStylePicker", styleW, frameH, lyricStylePopoverOpen))
            lyricStylePopoverOpen = !lyricStylePopoverOpen;
        Hint(T("preview.style_hint"));

        // 3. Live editor toggle button (opens/closes secondary editor window).
        ImGui.SetCursorScreenPos(new Vector2(editX, btnY));
        if (HeaderToggleButton(editLabel, "JumpLyricEditor", editW, frameH, LyricEditor.IsOpen))
        {
            lyricStylePopoverOpen = false;
            if (LyricEditor.IsOpen) CloseLyricEditor();
            else OpenLyricEditor();
        }
        Hint(T("preview.edit_hint"));
    }

    private static bool HeaderToggleButton(string label, string id, float width, float height, bool active)
    {
        if (!active)
            return ImGui.Button($"{label}##{id}", new Vector2(width, height));

        ImGui.PushStyleColor(ImGuiCol.Button, Tint);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Hover);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, AccentActive);
        ImGui.PushStyleColor(ImGuiCol.Text, Highlight);
        ImGui.PushStyleColor(ImGuiCol.Border, Highlight);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        var pressed = ImGui.Button($"{label}##{id}", new Vector2(width, height));
        ImGui.PopStyleVar();
        ImGui.PopStyleColor(5);
        return pressed;
    }

    private string CurrentStyleButtonLabel()
    {
        if (config.LyricPreviewLayout == LyricPreviewLayout.Lyrics) return T("preview.layout_lyrics");
        var layoutName = T(config.LyricPreviewLayout == LyricPreviewLayout.Vinyl ? "preview.layout_vinyl" : "preview.layout_standard");
        var styleName = T(config.LyricPreviewStyle == LyricPreviewStyle.FullCover ? "preview.style_fullcover" : "preview.style_ambient");
        return $"{layoutName} · {styleName}";
    }

    private void DrawLyricPreviewBody(ImDrawListPtr draw, Vector2 bodyMin, Vector2 bodyMax, LyricPlaybackContext ctx,
        TimedLyrics? lyrics, int activeLine, float alpha)
    {
        EnsureLyricPreviewAssets();
        var bodyW = bodyMax.X - bodyMin.X;
        var bodyH = bodyMax.Y - bodyMin.Y;
        var ambRgb = new Vector4(ambientRAnim.Current, ambientGAnim.Current, ambientBAnim.Current, 1f);
        var ambDeep = Vector4.Lerp(Panel, new Vector4(ambRgb.X * 0.42f, ambRgb.Y * 0.42f, ambRgb.Z * 0.42f, 1f), 0.55f);

        draw.PushClipRect(bodyMin, bodyMax, true);

        // A. Cover-tinted ambient middle backdrop (applies to ALL 5 modes including pure Lyrics, strictly inside body).
        var colTop = ImGui.GetColorU32(WithAlpha(ambDeep, alpha));
        var colBot = ImGui.GetColorU32(WithAlpha(Card, alpha));
        draw.AddRectFilledMultiColor(bodyMin, bodyMax, colTop, colTop, colBot, colBot);

        // Real GPU Gaussian-blurred cover texture for silky, banding-free atmospheric depth.
        var blurAlpha = blurredBackdropAlphaAnim.Current * alpha;
        if (cover.BlurredBackdrop is { } blurred && blurAlpha > 0.005f)
            draw.AddImage(blurred.Handle, bodyMin, bodyMax, new Vector2(0.06f, 0.06f), new Vector2(0.94f, 0.94f),
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.78f * blurAlpha)));

        // Silky hardware-filtered Gaussian radial ambient glow (ZERO concentric circle banding!).
        var glowCenter = new Vector2(bodyMin.X + bodyW * ambientGlowXAnim.Current, bodyMin.Y + bodyH * ambientGlowYAnim.Current);
        if (softGlowTex is { } glow)
        {
            var rx = bodyW * 0.52f;
            var ry = bodyH * 0.72f;
            draw.AddImage(glow.Handle,
                glowCenter - new Vector2(rx, ry),
                glowCenter + new Vector2(rx, ry),
                Vector2.Zero, Vector2.One,
                ImGui.GetColorU32(WithAlpha(ambRgb, 0.34f * alpha)));

            // Secondary subtle DJstudio violet counter-glow on upper-right (matches web prototype).
            var accentCenter = new Vector2(bodyMin.X + bodyW * 0.86f, bodyMin.Y + bodyH * 0.22f);
            var arx = bodyW * 0.44f;
            var ary = bodyH * 0.56f;
            draw.AddImage(glow.Handle,
                accentCenter - new Vector2(arx, ary),
                accentCenter + new Vector2(arx, ary),
                Vector2.Zero, Vector2.One,
                ImGui.GetColorU32(WithAlpha(Accent, 0.16f * alpha)));
        }

        // B. True per-vertex alpha feathered Full-Cover Backdrop (CSS mask-image equivalent — zero seam!).
        var fcAlpha = fullCoverAlphaAnim.Current * alpha;
        if (fcAlpha > 0.005f)
            DrawFeatheredFullCover(draw, bodyMin, bodyMax, fcAlpha);

        // C. Spinning Vinyl Disc + Curved Metallic Tonearm (zero center hole, smooth left <-> center glide & scale).
        var vAlpha = vinylAlphaAnim.Current * alpha;
        if (vAlpha > 0.005f)
            DrawSpinningVinylAndTonearm(draw, bodyMin, bodyMax, vAlpha);

        // D. Vinyl-Layout Centered Bottom Caption (title + artist + live lyric pill).
        var capAlpha = vinylCaptionAlphaAnim.Current * alpha;
        if (capAlpha > 0.005f)
            DrawVinylCenteredCaption(draw, bodyMin, bodyMax, ctx, lyrics, activeLine, capAlpha);

        // E. Lyrics Column (Standard right side <-> Lyrics-only centered, smoothly gliding & cross-fading).
        var lrcAlpha = lyricsColAlphaAnim.Current * alpha;
        if (lrcAlpha > 0.005f)
            DrawPreviewLyricsColumn(draw, bodyMin, bodyMax, ctx, lyrics, activeLine, lrcAlpha);

        draw.PopClipRect();
    }

    private void DrawFeatheredFullCover(ImDrawListPtr draw, Vector2 bodyMin, Vector2 bodyMax, float alpha)
    {
        var bodyW = bodyMax.X - bodyMin.X;
        var bodyH = bodyMax.Y - bodyMin.Y;
        var coverW = bodyW * fullCoverWidthFracAnim.Current;
        var centerX = bodyMin.X + bodyW * fullCoverCenterXAnim.Current;
        var left = centerX - coverW * 0.5f;
        var right = centerX + coverW * 0.5f;
        var cMin = new Vector2(left, bodyMin.Y);
        var cMax = new Vector2(right, bodyMax.Y);
        var fullBleed = fullCoverFullBleedAnim.Current;

        var tex = cover.Texture;
        if (tex != null && tex.Width > 0 && tex.Height > 0)
        {
            // Cover-fit UVs preserving exact aspect ratio without stretching.
            var imgAspect = (float)tex.Width / tex.Height;
            var boxAspect = MathF.Max(0.1f, coverW / MathF.Max(1f, bodyH));
            Vector2 uv0, uv1;
            if (imgAspect > boxAspect)
            {
                var keep = boxAspect / imgAspect;
                var pad = (1f - keep) * 0.5f;
                uv0 = new Vector2(pad, 0f);
                uv1 = new Vector2(1f - pad, 1f);
            }
            else
            {
                var keep = imgAspect / boxAspect;
                var pad = (1f - keep) * 0.5f;
                uv0 = new Vector2(0f, pad);
                uv1 = new Vector2(1f, 1f - pad);
            }
            // Standard: right-edge smooth alpha feather into lyrics column.
            // Vinyl: 100% full-bleed across the entire middle zone with zero side blur.
            DrawTexturedFeatheredRect(draw, tex.Handle, cMin, cMax, uv0, uv1, alpha, fullBleed);
        }
        else
        {
            draw.AddRectFilled(cMin, cMax, ImGui.GetColorU32(WithAlpha(Tint, alpha * 0.55f)));
            Bars(draw, (cMin + cMax) * 0.5f, 2.2f);
        }

        // Soft bottom & top dark scrim inside body so centered captions & lyrics remain crisp over bright covers.
        var scrimTop = ImGui.GetColorU32(WithAlpha(MainWindowBg, 0.22f * alpha));
        var scrimNone = ImGui.GetColorU32(WithAlpha(MainWindowBg, 0f));
        var scrimBot = ImGui.GetColorU32(WithAlpha(MainWindowBg, 0.78f * alpha));
        draw.AddRectFilledMultiColor(bodyMin, new Vector2(bodyMax.X, bodyMin.Y + bodyH * 0.14f), scrimTop, scrimTop, scrimNone, scrimNone);
        draw.AddRectFilledMultiColor(new Vector2(bodyMin.X, bodyMax.Y - bodyH * 0.34f), bodyMax, scrimNone, scrimNone, scrimBot, scrimBot);
    }

    private static void DrawTexturedFeatheredRect(ImDrawListPtr draw, ImTextureID texId, Vector2 min, Vector2 max,
        Vector2 uv0, Vector2 uv1, float alpha, float fullBleed)
    {
        const int cols = 28;
        const int rows = 1;
        var vtxCount = (cols + 1) * (rows + 1);
        var idxCount = cols * rows * 6;

        draw.PushTextureID(texId);
        draw.PrimReserve(idxCount, vtxCount);
        var baseVtx = (ushort)draw.VtxCurrentIdx;

        var width = max.X - min.X;
        var height = max.Y - min.Y;
        for (var r = 0; r <= rows; r++)
        {
            var vy = (float)r;
            var py = min.Y + height * vy;
            var v = float.Lerp(uv0.Y, uv1.Y, vy);
            for (var c = 0; c <= cols; c++)
            {
                var tx = (float)c / cols;
                var px = min.X + width * tx;
                var u = float.Lerp(uv0.X, uv1.X, tx);

                // Left edge is always flush (1.0). Right edge smoothly fades in Standard (fullBleed=0) and stays solid 1.0 in Vinyl (fullBleed=1).
                var stdRight = 1f - SmoothStep01((tx - 0.38f) / 0.62f);
                var rightMask = float.Lerp(stdRight, 1f, fullBleed);

                var vertAlpha = Math.Clamp(rightMask * alpha, 0f, 1f);
                draw.PrimWriteVtx(new Vector2(px, py), new Vector2(u, v),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, vertAlpha)));
            }
        }

        var stride = cols + 1;
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                var i00 = (ushort)(baseVtx + r * stride + c);
                var i10 = (ushort)(i00 + 1);
                var i01 = (ushort)(baseVtx + (r + 1) * stride + c);
                var i11 = (ushort)(i01 + 1);
                draw.PrimWriteIdx(i00);
                draw.PrimWriteIdx(i10);
                draw.PrimWriteIdx(i11);
                draw.PrimWriteIdx(i00);
                draw.PrimWriteIdx(i11);
                draw.PrimWriteIdx(i01);
            }
        }

        draw.PopTextureID();
    }

    private static void DrawTexturedCircleFan(ImDrawListPtr draw, ImTextureID texId, Vector2 center, float radius,
        Vector2 uvMin, Vector2 uvMax, float angleRad, float alpha)
    {
        const int segs = 64;
        var uvCenter = (uvMin + uvMax) * 0.5f;
        var uvRadius = (uvMax - uvMin) * 0.5f;
        var col = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha));

        draw.PushTextureID(texId);
        draw.PrimReserve(segs * 3, segs + 1);
        var centerIdx = (ushort)draw.VtxCurrentIdx;
        draw.PrimWriteVtx(center, uvCenter, col);
        for (var i = 0; i < segs; i++)
        {
            var a = i * (MathF.Tau / segs);
            var px = center.X + MathF.Cos(a) * radius;
            var py = center.Y + MathF.Sin(a) * radius;
            var ua = a - angleRad;
            var u = uvCenter.X + MathF.Cos(ua) * uvRadius.X;
            var v = uvCenter.Y + MathF.Sin(ua) * uvRadius.Y;
            draw.PrimWriteVtx(new Vector2(px, py), new Vector2(u, v), col);
        }
        for (var i = 0; i < segs; i++)
        {
            var next = (i + 1) % segs;
            draw.PrimWriteIdx(centerIdx);
            draw.PrimWriteIdx((ushort)(centerIdx + 1 + i));
            draw.PrimWriteIdx((ushort)(centerIdx + 1 + next));
        }
        draw.PopTextureID();
    }

    private void DrawSpinningVinylAndTonearm(ImDrawListPtr draw, Vector2 bodyMin, Vector2 bodyMax, float alpha)
    {
        var bodyW = bodyMax.X - bodyMin.X;
        var bodyH = bodyMax.Y - bodyMin.Y;
        var baseRadius = Math.Clamp(MathF.Min(bodyW * 0.21f, bodyH * 0.30f), 76 * G, 118 * G);
        var discR = baseRadius * vinylScaleAnim.Current;
        var coverR = discR * 0.63f;

        var center = new Vector2(
            bodyMin.X + bodyW * vinylXAnim.Current,
            bodyMin.Y + bodyH * vinylYAnim.Current);

        // 1. Static soft Gaussian drop shadow + translucent lavender glass halo ring.
        if (vinylShadowHaloTex is { } haloTex)
        {
            var haloHalf = discR / 0.72f;
            draw.AddImage(haloTex.Handle,
                center - new Vector2(haloHalf),
                center + new Vector2(haloHalf),
                Vector2.Zero, Vector2.One,
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)));
        }
        else
        {
            var haloR = discR + 11 * G;
            draw.AddCircleFilled(center + new Vector2(0, 6 * G), haloR + 6 * G, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.34f * alpha)), 64);
            draw.AddCircleFilled(center, haloR, ImGui.GetColorU32(WithAlpha(Highlight, 0.06f * alpha)), 64);
            draw.AddCircle(center, haloR, ImGui.GetColorU32(WithAlpha(Highlight, 0.18f * alpha)), 64, 1.2f * G);
        }

        // 2. Rotating high-DPI matte-black vinyl disc with fine micro-grooves & dual conic specular sheen.
        var cos = MathF.Cos(vinylAngleRad);
        var sin = MathF.Sin(vinylAngleRad);
        Vector2 Rot(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos);

        if (vinylDiscTex is { } discTex)
        {
            var half = discR / 0.985f;
            draw.AddImageQuad(discTex.Handle,
                Rot(-half, -half), Rot(half, -half), Rot(half, half), Rot(-half, half),
                new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1),
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)));
        }
        else
        {
            draw.AddCircleFilled(center, discR, ImGui.GetColorU32(new Vector4(0.065f, 0.065f, 0.082f, alpha)), 64);
        }

        // 3. Razor-smooth 64-segment rotating circular album cover (ZERO center hole, ZERO square corners!).
        var tex = cover.Texture;
        if (tex != null && tex.Width > 0 && tex.Height > 0)
        {
            var side = Math.Min(tex.Width, tex.Height);
            var uPad = (1f - (float)side / tex.Width) * 0.5f;
            var vPad = (1f - (float)side / tex.Height) * 0.5f;
            DrawTexturedCircleFan(draw, tex.Handle, center, coverR,
                new Vector2(uPad, vPad), new Vector2(1f - uPad, 1f - vPad), vinylAngleRad, alpha);
        }
        else
        {
            draw.AddCircleFilled(center, coverR, ImGui.GetColorU32(WithAlpha(Tint, alpha)), 64);
            Bars(draw, center, Math.Clamp(coverR / (42 * G), 0.9f, 1.8f));
        }

        // Subtle dark bevel collar + lavender inner ring framing the circular cover.
        draw.AddCircle(center, coverR + 1.5f * G, ImGui.GetColorU32(new Vector4(0.06f, 0.06f, 0.08f, 0.92f * alpha)), 64, 3.2f * G);
        draw.AddCircle(center, coverR + 3.0f * G, ImGui.GetColorU32(WithAlpha(Highlight, 0.22f * alpha)), 64, 1.1f * G);

        // 4. Curved Brushed-Metal Tonearm (磁头): smoothly swings from parked (-22°) onto vinyl groove (+9°)!
        var scale = discR / (112 * G);
        var pivot = new Vector2(center.X, center.Y - discR - 18 * G * scale);
        var armRad = tonearmAngleAnim.Current * (MathF.PI / 180f);
        var ac = MathF.Cos(armRad);
        var as_ = MathF.Sin(armRad);
        Vector2 ArmPt(float dx, float dy)
        {
            var sx = dx * scale;
            var sy = dy * scale;
            return pivot + new Vector2(sx * ac - sy * as_, sx * as_ + sy * ac);
        }

        var cp1 = ArmPt(18 * G, 28 * G);
        var cp2 = ArmPt(44 * G, 52 * G);
        var tipBase = ArmPt(70 * G, 63 * G);
        var shadowOff = new Vector2(0, 4 * G * scale);

        void StrokeArmCurve(Vector2 offset, uint col, float thickness)
        {
            draw.PathClear();
            draw.PathLineTo(pivot + offset);
            draw.PathBezierCubicCurveTo(cp1 + offset, cp2 + offset, tipBase + offset, 24);
            draw.PathStroke(col, ImDrawFlags.None, thickness);
        }

        // Multi-layer soft drop shadow under arm.
        StrokeArmCurve(shadowOff, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.16f * alpha)), 8.0f * G * scale);
        StrokeArmCurve(shadowOff * 0.7f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.34f * alpha)), 4.6f * G * scale);
        // Brushed dark-silver metallic body + bright inner specular highlight core.
        StrokeArmCurve(Vector2.Zero, ImGui.GetColorU32(new Vector4(0.56f, 0.56f, 0.66f, alpha)), 4.2f * G * scale);
        StrokeArmCurve(new Vector2(-0.5f * G * scale, -0.5f * G * scale),
            ImGui.GetColorU32(new Vector4(0.92f, 0.92f, 0.97f, 0.92f * alpha)), 1.9f * G * scale);

        // Cartridge head (磁头) rotated cleanly along the tip tangent.
        var headAngle = armRad + 22f * (MathF.PI / 180f);
        var hc = MathF.Cos(headAngle);
        var hs = MathF.Sin(headAngle);
        var headCenter = ArmPt(72 * G, 64 * G);
        Vector2 HeadPt(float hx, float hy)
        {
            var sx = hx * scale;
            var sy = hy * scale;
            return headCenter + new Vector2(sx * hc - sy * hs, sx * hs + sy * hc);
        }
        draw.AddQuadFilled(
            HeadPt(-8 * G, -5.4f * G) + shadowOff, HeadPt(10 * G, -5.4f * G) + shadowOff,
            HeadPt(10 * G, 5.4f * G) + shadowOff, HeadPt(-8 * G, 5.4f * G) + shadowOff,
            ImGui.GetColorU32(new Vector4(0, 0, 0, 0.38f * alpha)));
        draw.AddQuadFilled(
            HeadPt(-7.5f * G, -5.0f * G), HeadPt(9.5f * G, -5.0f * G),
            HeadPt(9.5f * G, 5.0f * G), HeadPt(-7.5f * G, 5.0f * G),
            ImGui.GetColorU32(new Vector4(0.22f, 0.22f, 0.28f, alpha)));
        draw.AddQuadFilled(
            HeadPt(-6.5f * G, -4.0f * G), HeadPt(8.5f * G, -4.0f * G),
            HeadPt(8.5f * G, 4.0f * G), HeadPt(-6.5f * G, 4.0f * G),
            ImGui.GetColorU32(new Vector4(0.84f, 0.84f, 0.92f, alpha)));
        // DJstudio purple stylus accent bar on cartridge.
        draw.AddQuadFilled(
            HeadPt(3.2f * G, -3.2f * G), HeadPt(7.6f * G, -3.2f * G),
            HeadPt(7.6f * G, 3.2f * G), HeadPt(3.2f * G, 3.2f * G),
            ImGui.GetColorU32(WithAlpha(Accent, alpha)));

        // Layered metallic pivot mount base.
        draw.AddCircleFilled(pivot + shadowOff * 0.7f, 10.5f * G * scale, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.34f * alpha)), 28);
        draw.AddCircleFilled(pivot, 9.5f * G * scale, ImGui.GetColorU32(new Vector4(0.16f, 0.16f, 0.21f, alpha)), 28);
        draw.AddCircle(pivot, 9.5f * G * scale, ImGui.GetColorU32(WithAlpha(Highlight, 0.65f * alpha)), 28, 1.4f * G);
        draw.AddCircleFilled(pivot, 5.4f * G * scale, ImGui.GetColorU32(new Vector4(0.76f, 0.76f, 0.86f, alpha)), 24);
        draw.AddCircleFilled(pivot, 2.4f * G * scale, ImGui.GetColorU32(WithAlpha(Accent, alpha)), 16);
    }

    private void DrawVinylCenteredCaption(ImDrawListPtr draw, Vector2 bodyMin, Vector2 bodyMax, LyricPlaybackContext ctx,
        TimedLyrics? lyrics, int activeLine, float alpha)
    {
        var bodyW = bodyMax.X - bodyMin.X;
        var centerX = MathF.Round(bodyMin.X + bodyW * 0.5f);
        var offsetY = vinylCaptionOffsetYAnim.Current * G;
        var baseBottomY = MathF.Round(bodyMax.Y - 18 * G) + offsetY;

        var liveText = activeLine >= 0 && lyrics != null && activeLine < lyrics.Lines.Count
            ? lyrics.Lines[activeLine].Text
            : ctx.Track != null ? $"♪ {ctx.Title}" : T("preview.no_track");

        // Live single-line lyric pill at bottom.
        var maxPillW = MathF.Min(520 * G, bodyW * 0.82f);
        var pillTextW = MathF.Min(maxPillW - 24 * G, ImGui.CalcTextSize(liveText).X + 4 * G);
        var pillW = MathF.Round(MathF.Max(110 * G, pillTextW + 24 * G) * 0.5f) * 2f;
        var pillH = MathF.Round(13 * G) * 2f;
        var pillMin = new Vector2(centerX - pillW * 0.5f, baseBottomY - pillH);
        var pillMax = new Vector2(centerX + pillW * 0.5f, baseBottomY);
        draw.AddRectFilled(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(Tint, 0.85f * alpha)), 5 * G);
        draw.AddRect(pillMin, pillMax, ImGui.GetColorU32(WithAlpha(Highlight, 0.40f * alpha)), 5 * G);
        DrawCenteredTruncatedText(draw, centerX, pillMin.Y + pillH * 0.5f, pillW - 18 * G, liveText, WithAlpha(Highlight, alpha));

        // Artist / mode subtitle (never show raw Windows folder paths).
        var detail = PreviewArtistSubtitle(ctx);
        var artistMidY = pillMin.Y - MathF.Round(16 * G);
        var artistW = MathF.Min(bodyW * 0.78f, ImGui.CalcTextSize(detail).X);
        DrawCrispText(draw, new Vector2(MathF.Round(centerX - artistW * 0.5f), artistMidY - MathF.Round(ImGui.GetFontSize() * 0.5f)),
            bodyW * 0.78f, detail, WithAlpha(Muted, alpha), 1f, allowShadow: true);

        // Song title (crisp 1:1 hi-res font).
        var titleMidY = artistMidY - MathF.Round(24 * G);
        DrawScaledCenteredText(draw, centerX, titleMidY, bodyW * 0.82f, ctx.Title, WithAlpha(Ink, alpha), LyricLargeFontScale);
    }

    private static string PreviewArtistSubtitle(LyricPlaybackContext ctx)
    {
        if (ctx.Track is { } track)
        {
            var (_, artist) = SongInfo(track);
            if (!string.IsNullOrWhiteSpace(artist) && !artist.Contains('\\') && !artist.Contains('/'))
                return artist;
        }
        return ctx.ModeLabel;
    }

    private void DrawPreviewLyricsColumn(ImDrawListPtr draw, Vector2 bodyMin, Vector2 bodyMax, LyricPlaybackContext ctx,
        TimedLyrics? lyrics, int activeLine, float alpha)
    {
        var bodyW = bodyMax.X - bodyMin.X;
        var centerMix = lyricsCenterAlignAnim.Current;
        var slideX = lyricsColSlideXAnim.Current * G;

        // Exact integer resting endpoints for Standard & Lyrics layouts so motion is a single monotonic Bezier glide
        // with zero per-frame rounding staircase jitter and exact 1:1 pixel alignment at rest.
        var stdColLeft = MathF.Round(bodyMin.X + bodyW * 0.48f);
        var stdColW = MathF.Round(bodyW * 0.47f);
        var lrcColLeft = MathF.Round(bodyMin.X + bodyW * 0.14f);
        var lrcColW = MathF.Round(bodyW * 0.72f);

        var colLeft = float.Lerp(stdColLeft, lrcColLeft, centerMix) + slideX;
        var colW = float.Lerp(stdColW, lrcColW, centerMix);
        var colTop = MathF.Round(bodyMin.Y + 18 * G);
        var colBot = MathF.Round(bodyMax.Y - 12 * G);

        // Song Header (title + source badge + artist/detail, gliding cleanly between exact resting anchors).
        var titleScale = LyricLargeFontScale;
        var (titleSize, titleFontSize) = MeasureCrispText(ctx.Title, titleScale);
        var tagText = ctx.Track?.Online != null ? (ctx.Track.Online.Platform.Length > 0 ? ctx.Track.Online.Platform : T("preview.online_source")) : ctx.ModeLabel;
        var tagW = MathF.Round(ImGui.CalcTextSize(tagText).X + 14 * G);
        var tagGap = MathF.Round(10 * G);
        var stdTitleDrawW = MathF.Max(60 * G, stdColW - tagW - 12 * G);
        var lrcTitleDrawW = MathF.Max(60 * G, lrcColW - tagW - 12 * G);
        var titleDrawW = float.Lerp(stdTitleDrawW, lrcTitleDrawW, centerMix);

        var stdTitleVisW = MathF.Min(titleSize.X, stdTitleDrawW);
        var lrcTitleVisW = MathF.Min(titleSize.X, lrcTitleDrawW);
        var lrcTotalHeaderW = MathF.Min(lrcColW, lrcTitleVisW + tagGap + tagW);

        var stdHeaderX = stdColLeft;
        var lrcHeaderX = MathF.Round(lrcColLeft + (lrcColW - lrcTotalHeaderW) * 0.5f);
        var headerStartX = float.Lerp(stdHeaderX, lrcHeaderX, centerMix) + slideX;
        DrawCrispText(draw, new Vector2(headerStartX, colTop), titleDrawW, ctx.Title, WithAlpha(Ink, alpha), titleScale, allowShadow: true);

        var stdTagX = MathF.Round(stdHeaderX + stdTitleVisW + tagGap);
        var lrcTagX = MathF.Round(lrcHeaderX + lrcTitleVisW + tagGap);
        var tagX = float.Lerp(stdTagX, lrcTagX, centerMix) + slideX;
        var tagH = MathF.Round(10 * G) * 2f;
        var tagMin = new Vector2(tagX, MathF.Round(colTop + (titleFontSize - tagH) * 0.5f));
        var tagMax = new Vector2(MathF.Min(colLeft + colW, tagX + tagW), tagMin.Y + tagH);
        if (tagMax.X - tagMin.X > 18 * G)
        {
            draw.AddRectFilled(tagMin, tagMax, ImGui.GetColorU32(WithAlpha(Tint, alpha)), 4 * G);
            draw.AddRect(tagMin, tagMax, ImGui.GetColorU32(WithAlpha(Highlight, 0.42f * alpha)), 4 * G);
            DrawCrispText(draw,
                new Vector2(tagMin.X + MathF.Round(7 * G), tagMin.Y + MathF.Round((tagH - ImGui.GetFontSize()) * 0.5f)),
                MathF.Max(8 * G, tagMax.X - tagMin.X - 14 * G), tagText, WithAlpha(Highlight, alpha), 1f, allowShadow: false);
        }

        var metaText = PreviewArtistSubtitle(ctx);
        var metaY = MathF.Round(colTop + titleFontSize + 6 * G);
        var metaW = ImGui.CalcTextSize(metaText).X;
        var stdMetaX = stdColLeft;
        var lrcMetaX = MathF.Round(lrcColLeft + MathF.Max(0f, (lrcColW - metaW) * 0.5f));
        var metaX = float.Lerp(stdMetaX, lrcMetaX, centerMix) + slideX;
        DrawCrispText(draw, new Vector2(metaX, metaY), colW, metaText, WithAlpha(Muted, alpha), 1f, allowShadow: true);

        // Scrolling Lyrics Viewport.
        var viewMin = new Vector2(colLeft, MathF.Round(metaY + ImGui.GetFontSize() + 14 * G));
        var viewMax = new Vector2(colLeft + colW, colBot);
        var viewH = viewMax.Y - viewMin.Y;
        if (viewH < 40 * G) return;

        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var popoverBlocksHover = stylePopoverAnim.Current > 0.01f && RectContains(lyricStylePopoverRect, ImGui.GetMousePos());

        if (lyrics is not { Lines.Count: > 0 })
        {
            var emptyText = T(ctx.Track == null ? "preview.empty_play" : "preview.empty_none");
            var emptyY = MathF.Round(viewMin.Y + viewH * 0.42f);
            var emptyW = ImGui.CalcTextSize(emptyText).X;
            var stdEmptyX = stdColLeft;
            var lrcEmptyX = MathF.Round(lrcColLeft + MathF.Max(0f, (lrcColW - emptyW) * 0.5f));
            var emptyX = float.Lerp(stdEmptyX, lrcEmptyX, centerMix) + slideX;
            DrawCrispText(draw, new Vector2(emptyX, emptyY - MathF.Round(ImGui.GetFontSize() * 0.5f)), colW, emptyText, WithAlpha(Muted, alpha), 1f, allowShadow: true);

            var openEditorLbl = T("preview.open_editor_btn");
            var btnW = MathF.Round(MathF.Max(148 * G, ImGui.CalcTextSize(openEditorLbl).X + 24 * G));
            var stdBtnX = stdColLeft;
            var lrcBtnX = MathF.Round(lrcColLeft + (lrcColW - btnW) * 0.5f);
            var btnX = float.Lerp(stdBtnX, lrcBtnX, centerMix) + slideX;
            ImGui.SetCursorScreenPos(new Vector2(btnX, emptyY + 18 * G));
            if (!popoverBlocksHover && ImGui.Button($"{openEditorLbl}##PreviewEmptyEdit", new Vector2(btnW, 0)))
                OpenLyricEditor();
            return;
        }

        // Handle smooth scrolling & optional mouse-wheel browsing inside the lyric viewport.
        var rowStride = MathF.Round(21 * G) * 2f; // Even integer so resting rowMidY lands on an exact integer pixel.
        var totalContentH = lyrics.Lines.Count * rowStride;
        var focusAnchorY = MathF.Round(viewH * 0.38f);
        var maxScroll = MathF.Max(0f, totalContentH - viewH * 0.45f);

        var mousePos = ImGui.GetMousePos();
        var viewportHovered = !popoverBlocksHover &&
                              mousePos.X >= viewMin.X && mousePos.X <= viewMax.X &&
                              mousePos.Y >= viewMin.Y && mousePos.Y <= viewMax.Y;
        if (viewportHovered)
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (MathF.Abs(wheel) > 0.01f)
            {
                lyricScrollTargetY = Math.Clamp(lyricScrollTargetY - wheel * rowStride * 2.2f, -focusAnchorY, maxScroll);
                lyricManualScrollCooldown = 2.6f;
            }
        }

        if (activeLine != lyricPreviewLastActiveLine)
        {
            lyricPreviewLastActiveLine = activeLine;
            if (activeLine >= 0 && lyricManualScrollCooldown <= 0f)
                lyricScrollTargetY = activeLine * rowStride - focusAnchorY;
        }
        else if (activeLine >= 0 && lyricManualScrollCooldown <= 0f)
        {
            lyricScrollTargetY = activeLine * rowStride - focusAnchorY;
        }

        if (!lyricScrollInitialized)
        {
            lyricScrollInitialized = true;
            lyricScrollY = lyricScrollTargetY;
        }
        else
        {
            var follow = 1f - MathF.Exp(-dt * 9.5f);
            lyricScrollY = float.Lerp(lyricScrollY, lyricScrollTargetY, follow);
            if (MathF.Abs(lyricScrollY - lyricScrollTargetY) < 0.35f)
                lyricScrollY = lyricScrollTargetY;
        }

        draw.PushClipRect(viewMin, viewMax, true);

        var baseHalfFont = MathF.Round(ImGui.GetFontSize() * 0.5f);
        var largeHalfFont = MathF.Round(titleFontSize * 0.5f);
        var padX = MathF.Round(12 * G);
        var stdRowW = stdColW - 4 * G;
        var lrcRowW = lrcColW - 4 * G;
        var stdMaxTextW = MathF.Max(40 * G, stdRowW - padX * 2);
        var lrcMaxTextW = MathF.Max(40 * G, lrcRowW - padX * 2);
        var maxTextW = float.Lerp(stdMaxTextW, lrcMaxTextW, centerMix);

        var fadeTop = 58 * G;
        var fadeBot = 68 * G;
        for (var i = 0; i < lyrics.Lines.Count; i++)
        {
            var rowTop = viewMin.Y + i * rowStride - lyricScrollY;
            var rowBot = rowTop + rowStride;
            if (rowBot < viewMin.Y - 12 * G || rowTop > viewMax.Y + 12 * G) continue;

            var line = lyrics.Lines[i];
            var display = line.Text.Length > 0 ? line.Text : "···";
            var isCurrent = i == activeLine;

            // Smooth per-row active emphasis blend (snaps cleanly to 0 or 1 when settled for 1:1 pixel-sharp glyphs).
            lyricRowFocus.TryGetValue(i, out var focus);
            var targetFocus = isCurrent ? 1f : 0f;
            focus = float.Lerp(focus, targetFocus, 1f - MathF.Exp(-dt * 11f));
            if (MathF.Abs(focus - targetFocus) < 0.004f) focus = targetFocus;
            lyricRowFocus[i] = focus;

            // Smooth cubic vertical edge alpha falloff (mirrors CSS mask-image top/bottom fade).
            var rowMidY = (rowTop + rowBot) * 0.5f;
            var topFactor = SmoothStep01((rowMidY - viewMin.Y) / fadeTop);
            var botFactor = SmoothStep01((viewMax.Y - rowMidY) / fadeBot);
            var edgeAlpha = MathF.Min(topFactor, botFactor) * alpha;
            if (edgeAlpha <= 0.01f) continue;

            var rowMin = new Vector2(viewMin.X, rowTop + 2 * G);
            var rowMax = new Vector2(viewMax.X - 4 * G, rowBot - 2 * G);
            var rowHovered = viewportHovered && mousePos.X >= rowMin.X && mousePos.X <= rowMax.X &&
                             mousePos.Y >= rowMin.Y && mousePos.Y <= rowMax.Y;

            // Exact 1.00x native default font when inactive, exact 1:1 hi-res font when active.
            var textScale = float.Lerp(1.0f, LyricLargeFontScale, focus);
            var (scaledSize, _) = MeasureCrispText(display, textScale);
            var lrcClampedW = MathF.Min(scaledSize.X, lrcMaxTextW);
            var stdTextX = stdColLeft + padX;
            var lrcTextX = MathF.Round(lrcColLeft + MathF.Max(padX, (lrcRowW - lrcClampedW) * 0.5f));
            var textX = float.Lerp(stdTextX, lrcTextX, centerMix) + slideX;
            var textY = rowMidY - float.Lerp(baseHalfFont, largeHalfFont, focus);

            // Soft active / hover glow highlight (gradient-fading bar in Standard, snug pill in pure Lyrics).
            if (focus > 0.01f)
            {
                var stdPillL = stdColLeft;
                var stdPillR = stdColLeft + stdRowW;
                var lrcPillL = MathF.Max(lrcColLeft, lrcTextX - 18 * G);
                var lrcPillR = MathF.Min(lrcColLeft + lrcRowW, lrcTextX + lrcClampedW + 18 * G);
                var pillL = float.Lerp(stdPillL, lrcPillL, centerMix) + slideX;
                var pillR = float.Lerp(stdPillR, lrcPillR, centerMix) + slideX;
                var gLeft = ImGui.GetColorU32(WithAlpha(Accent, float.Lerp(0.20f, 0.14f, centerMix) * focus * edgeAlpha));
                var gRight = ImGui.GetColorU32(WithAlpha(Accent, float.Lerp(0.02f, 0.14f, centerMix) * focus * edgeAlpha));
                draw.AddRectFilledMultiColor(new Vector2(pillL, rowMin.Y), new Vector2(pillR, rowMax.Y), gLeft, gRight, gRight, gLeft);
                var leftBarAlpha = (1f - centerMix) * focus * edgeAlpha;
                if (leftBarAlpha > 0.01f)
                    draw.AddRectFilled(new Vector2(rowMin.X, rowMin.Y + 6 * G), new Vector2(rowMin.X + 3 * G, rowMax.Y - 6 * G),
                        ImGui.GetColorU32(WithAlpha(Highlight, leftBarAlpha)), 1.5f * G);
            }
            else if (rowHovered)
            {
                draw.AddRectFilled(rowMin, rowMax, ImGui.GetColorU32(WithAlpha(Hover, 0.28f * edgeAlpha)), 5 * G);
            }

            // Click any lyric line to seek playback (when seekable).
            if (rowHovered && ctx.CanSeek && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                ctx.Seek?.Invoke(line.StartMs / 1000.0);
                lyricManualScrollCooldown = 0f;
            }

            var baseCol = Vector4.Lerp(
                rowHovered ? WithAlpha(Ink, 0.88f) : WithAlpha(Ink, 0.56f),
                Ink,
                focus);
            var textCol = WithAlpha(baseCol, baseCol.W * edgeAlpha);
            DrawCrispText(draw, new Vector2(textX, textY), maxTextW, display, textCol, textScale, allowShadow: true);
        }

        draw.PopClipRect();
    }

    private void DrawLyricStylePopover(ImDrawListPtr draw, Vector2 cardMin, Vector2 paneBottomRight, float alpha)
    {
        var popW = 336 * G;
        var isLyrics = config.LyricPreviewLayout == LyricPreviewLayout.Lyrics;
        var popH = MathF.Round(stylePopoverHeightAnim.Current * G);
        var slideY = (1f - stylePopoverAnim.Current) * -6 * G;
        var popMin = new Vector2(
            MathF.Max(cardMin.X + 10 * G, paneBottomRight.X - popW - 12 * G),
            cardMin.Y + 48 * G + slideY);
        var popMax = popMin + new Vector2(popW, popH);
        lyricStylePopoverRect = new RectF(popMin, popMax);

        if (lyricStylePopoverOpen)
        {
            ImGui.SetCursorScreenPos(popMin);
            ImGui.InvisibleButton("##LyricStylePopoverCatcher", popMax - popMin);
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                lyricStylePopoverOpen = false;
        }

        // Soft shadow + DJstudio PopupBg card.
        draw.AddRectFilled(popMin + new Vector2(0, 6 * G), popMax + new Vector2(0, 8 * G),
            ImGui.GetColorU32(new Vector4(0, 0, 0, 0.45f * alpha)), CardRadius + 2 * G);
        draw.AddRectFilled(popMin, popMax, ImGui.GetColorU32(WithAlpha(PopupBg, alpha)), CardRadius);
        draw.AddRect(popMin, popMax, ImGui.GetColorU32(WithAlpha(Edge, alpha)), CardRadius);
        draw.PushClipRect(popMin + new Vector2(1, 1), popMax - new Vector2(1, 1), true);

        var pad = 12 * G;
        var x = popMin.X + pad;
        var y = popMin.Y + pad;
        var innerW = popW - pad * 2;

        var brandLbl = T("preview.popover_brand");
        var brandW = MathF.Min(innerW * 0.58f, ImGui.CalcTextSize(brandLbl).X + 4 * G);
        Label(draw, new Vector2(x, y + 7 * G), innerW - brandW - 6 * G, T("preview.popover_layout"), WithAlpha(Muted, alpha));
        Label(draw, new Vector2(popMax.X - pad - brandW, y + 7 * G), brandW, brandLbl, WithAlpha(Highlight, alpha));
        y += 22 * G;

        // 3 Layout wireframe cards: Standard / Vinyl / Lyrics.
        var cardGap = 8 * G;
        var lw = MathF.Floor((innerW - cardGap * 2) / 3f);
        var lh = 64 * G;
        ReadOnlySpan<(LyricPreviewLayout Mode, string Name)> layouts =
        [
            (LyricPreviewLayout.Standard, T("preview.layout_standard")),
            (LyricPreviewLayout.Vinyl, T("preview.layout_vinyl")),
            (LyricPreviewLayout.Lyrics, T("preview.layout_lyrics")),
        ];

        var mouse = ImGui.GetMousePos();
        for (var i = 0; i < layouts.Length; i++)
        {
            var (mode, name) = layouts[i];
            var rMin = new Vector2(x + i * (lw + cardGap), y);
            var rMax = rMin + new Vector2(lw, lh);
            var active = config.LyricPreviewLayout == mode;
            var hov = mouse.X >= rMin.X && mouse.X <= rMax.X && mouse.Y >= rMin.Y && mouse.Y <= rMax.Y;

            var bg = active ? Tint : hov ? Raised : Card;
            var border = active ? Highlight : hov ? WithAlpha(Highlight, 0.45f) : Edge;
            draw.AddRectFilled(rMin, rMax, ImGui.GetColorU32(WithAlpha(bg, alpha)), 5 * G);
            draw.AddRect(rMin, rMax, ImGui.GetColorU32(WithAlpha(border, alpha)), 5 * G);

            // Miniature wireframe icon.
            var wireCol = ImGui.GetColorU32(WithAlpha(active ? Highlight : Muted, (active ? 0.92f : 0.65f) * alpha));
            var wireCy = rMin.Y + 22 * G;
            if (mode == LyricPreviewLayout.Standard)
            {
                draw.AddCircle(new Vector2(rMin.X + 20 * G, wireCy), 8.5f * G, wireCol, 20, 1.5f * G);
                for (var l = 0; l < 3; l++)
                    draw.AddRectFilled(new Vector2(rMin.X + 35 * G, wireCy - 7 * G + l * 6 * G),
                        new Vector2(rMax.X - 10 * G - (l == 2 ? 10 * G : 0), wireCy - 4.5f * G + l * 6 * G), wireCol, 1.5f * G);
            }
            else if (mode == LyricPreviewLayout.Vinyl)
            {
                draw.AddCircle(new Vector2((rMin.X + rMax.X) * 0.5f, wireCy), 10 * G, wireCol, 24, 1.6f * G);
                draw.AddCircleFilled(new Vector2((rMin.X + rMax.X) * 0.5f, wireCy), 4.5f * G,
                    ImGui.GetColorU32(WithAlpha(active ? Accent : Muted, 0.5f * alpha)), 16);
            }
            else
            {
                var cx = (rMin.X + rMax.X) * 0.5f;
                ReadOnlySpan<float> ws = [26 * G, 46 * G, 34 * G];
                for (var l = 0; l < 3; l++)
                    draw.AddRectFilled(new Vector2(cx - ws[l] * 0.5f, wireCy - 7 * G + l * 6 * G),
                        new Vector2(cx + ws[l] * 0.5f, wireCy - 4.5f * G + l * 6 * G), wireCol, 1.5f * G);
            }

            DrawCenteredTruncatedText(draw, (rMin.X + rMax.X) * 0.5f, rMax.Y - 13 * G, lw - 8 * G, name,
                WithAlpha(active ? Ink : Muted, alpha));

            if (lyricStylePopoverOpen && hov && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                config.LyricPreviewLayout = mode;
                Save();
            }
        }

        y += lh + 10 * G;
        draw.AddLine(new Vector2(x, y), new Vector2(popMax.X - pad, y), ImGui.GetColorU32(WithAlpha(Edge, alpha)));
        y += 10 * G;

        var availLbl = T("preview.popover_style_avail");
        var availW = MathF.Min(innerW * 0.58f, ImGui.CalcTextSize(availLbl).X + 4 * G);
        Label(draw, new Vector2(x, y + 7 * G), innerW - availW - 6 * G, T("preview.popover_style"), WithAlpha(Muted, alpha));
        Label(draw, new Vector2(popMax.X - pad - availW, y + 7 * G), availW, availLbl, WithAlpha(Muted, alpha));
        y += 22 * G;

        if (isLyrics)
        {
            var noteMin = new Vector2(x, y);
            var noteMax = new Vector2(popMax.X - pad, MathF.Max(y + 44 * G, popMax.Y - pad));
            draw.AddRectFilled(noteMin, noteMax, ImGui.GetColorU32(WithAlpha(Panel, alpha)), 4 * G);
            draw.AddRect(noteMin, noteMax, ImGui.GetColorU32(WithAlpha(Edge, alpha)), 4 * G);

            var lineH = ImGui.GetFontSize();
            var lineGap = MathF.Round(5 * G);
            var totalTextH = lineH * 2f + lineGap;
            var textX = MathF.Round(noteMin.X + 10 * G);
            var textTop = MathF.Round(noteMin.Y + ((noteMax.Y - noteMin.Y) - totalTextH) * 0.5f);
            var textMaxW = MathF.Max(20 * G, innerW - 20 * G);
            draw.PushClipRect(noteMin + new Vector2(2, 2), noteMax - new Vector2(2, 2), true);
            DrawCrispText(draw, new Vector2(textX, textTop), textMaxW,
                T("preview.popover_lyrics_note1"), WithAlpha(Muted, alpha), 1f, allowShadow: false);
            DrawCrispText(draw, new Vector2(textX, textTop + MathF.Round(lineH) + lineGap), textMaxW,
                T("preview.popover_lyrics_note2"), WithAlpha(Muted, alpha), 1f, allowShadow: false);
            draw.PopClipRect();
        }
        else
        {
            var sw = MathF.Floor((innerW - cardGap) * 0.5f);
            var sh = MathF.Max(40 * G, popMax.Y - pad - y);
            ReadOnlySpan<(LyricPreviewStyle Style, string Name)> styles =
            [
                (LyricPreviewStyle.AmbientVinyl, T("preview.style_ambient")),
                (LyricPreviewStyle.FullCover, T("preview.style_fullcover")),
            ];
            var tex = cover.Texture;
            var ambDeep = Vector4.Lerp(Panel, new Vector4(ambientRAnim.Current * 0.42f, ambientGAnim.Current * 0.42f, ambientBAnim.Current * 0.42f, 1f), 0.55f);

            for (var i = 0; i < styles.Length; i++)
            {
                var (style, name) = styles[i];
                var sMin = new Vector2(x + i * (sw + cardGap), y);
                var sMax = sMin + new Vector2(sw, sh);
                var active = config.LyricPreviewStyle == style;
                var hov = mouse.X >= sMin.X && mouse.X <= sMax.X && mouse.Y >= sMin.Y && mouse.Y <= sMax.Y;

                draw.AddRectFilled(sMin, sMax, ImGui.GetColorU32(WithAlpha(active ? Tint : hov ? Raised : Card, alpha)), 5 * G);
                draw.AddRect(sMin, sMax, ImGui.GetColorU32(WithAlpha(active ? Highlight : hov ? WithAlpha(Highlight, 0.45f) : Edge, alpha)), 5 * G);

                // Miniature thumbnail preview inside card.
                var tMin = sMin + new Vector2(6 * G, 6 * G);
                var tMax = new Vector2(sMax.X - 6 * G, sMax.Y - 24 * G);
                draw.AddRectFilled(tMin, tMax, ImGui.GetColorU32(WithAlpha(ambDeep, alpha)), 4 * G);
                var isVinylLayout = config.LyricPreviewLayout == LyricPreviewLayout.Vinyl;
                if (style == LyricPreviewStyle.AmbientVinyl)
                {
                    var dc = new Vector2(isVinylLayout ? (tMin.X + tMax.X) * 0.5f : tMin.X + 26 * G, (tMin.Y + tMax.Y) * 0.5f);
                    draw.AddCircleFilled(dc, 16 * G, ImGui.GetColorU32(new Vector4(0.07f, 0.07f, 0.09f, alpha)), 24);
                    draw.AddCircle(dc, 16 * G, ImGui.GetColorU32(WithAlpha(Highlight, 0.35f * alpha)), 24, 1.2f * G);
                    draw.AddCircleFilled(dc, 9.5f * G, ImGui.GetColorU32(WithAlpha(Accent, 0.65f * alpha)), 20);
                }
                else if (isVinylLayout)
                {
                    // Vinyl + FullCover thumbnail: cover fills 100% of preview box edge-to-edge.
                    if (tex != null)
                        draw.AddImageRounded(tex.Handle, tMin, tMax, Vector2.Zero, Vector2.One,
                            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)), 4 * G);
                    else
                        draw.AddRectFilled(tMin, tMax, ImGui.GetColorU32(WithAlpha(Accent, 0.50f * alpha)), 4 * G);
                    draw.AddRectFilledMultiColor(new Vector2(tMin.X, (tMin.Y + tMax.Y) * 0.5f), tMax,
                        ImGui.GetColorU32(WithAlpha(MainWindowBg, 0f)), ImGui.GetColorU32(WithAlpha(MainWindowBg, 0f)),
                        ImGui.GetColorU32(WithAlpha(MainWindowBg, 0.78f * alpha)), ImGui.GetColorU32(WithAlpha(MainWindowBg, 0.78f * alpha)));
                    var capW = (tMax.X - tMin.X) * 0.44f;
                    var capCx = (tMin.X + tMax.X) * 0.5f;
                    draw.AddRectFilled(new Vector2(capCx - capW * 0.5f, tMax.Y - 7 * G),
                        new Vector2(capCx + capW * 0.5f, tMax.Y - 4.5f * G),
                        ImGui.GetColorU32(WithAlpha(Highlight, 0.90f * alpha)), 1.5f * G);
                }
                else
                {
                    var imgMax = new Vector2(tMin.X + (tMax.X - tMin.X) * 0.72f, tMax.Y);
                    if (tex != null)
                        draw.AddImageRounded(tex.Handle, tMin, imgMax, Vector2.Zero, Vector2.One,
                            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, alpha)), 4 * G, ImDrawFlags.RoundCornersLeft);
                    else
                        draw.AddRectFilled(tMin, imgMax, ImGui.GetColorU32(WithAlpha(Accent, 0.45f * alpha)), 4 * G, ImDrawFlags.RoundCornersLeft);
                    draw.AddRectFilledMultiColor(new Vector2(tMin.X + (tMax.X - tMin.X) * 0.34f, tMin.Y), imgMax,
                        ImGui.GetColorU32(WithAlpha(ambDeep, 0f)), ImGui.GetColorU32(WithAlpha(ambDeep, alpha)),
                        ImGui.GetColorU32(WithAlpha(ambDeep, alpha)), ImGui.GetColorU32(WithAlpha(ambDeep, 0f)));
                }
                // Mini right-side text lines (Standard layout only).
                if (!isVinylLayout)
                {
                    var lx = tMin.X + (tMax.X - tMin.X) * 0.54f;
                    var ly = (tMin.Y + tMax.Y) * 0.5f - 8 * G;
                    for (var l = 0; l < 3; l++)
                        draw.AddRectFilled(new Vector2(lx, ly + l * 6.5f * G),
                            new Vector2(tMax.X - 6 * G - (l == 2 ? 12 * G : 0), ly + l * 6.5f * G + 2.5f * G),
                            ImGui.GetColorU32(WithAlpha(l == 0 ? Highlight : Ink, (l == 0 ? 0.9f : 0.35f) * alpha)), 1.5f * G);
                }
                draw.AddRect(tMin, tMax, ImGui.GetColorU32(WithAlpha(Edge, alpha)), 4 * G);

                if (active)
                {
                    var bMax = tMax - new Vector2(4 * G, 4 * G);
                    var bMin = bMax - new Vector2(15 * G, 15 * G);
                    draw.AddRectFilled(bMin, bMax, ImGui.GetColorU32(WithAlpha(Accent, alpha)), 3.5f * G);
                    Icon(draw, FontAwesomeIcon.Check, (bMin + bMax) * 0.5f, WithAlpha(Ink, alpha));
                }

                DrawCenteredTruncatedText(draw, (sMin.X + sMax.X) * 0.5f, sMax.Y - 12 * G, sw - 8 * G, name,
                    WithAlpha(active ? Ink : Muted, alpha));

                if (lyricStylePopoverOpen && hov && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                {
                    config.LyricPreviewStyle = style;
                    Save();
                }
            }
        }

        draw.PopClipRect();

        // Click outside popover & style button closes popover cleanly.
        if (lyricStylePopoverOpen && ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
            !RectContains(lyricStylePopoverRect, mouse) && !RectContains(lyricStyleBtnRect, mouse))
            lyricStylePopoverOpen = false;
    }

    private static bool RectContains(RectF r, Vector2 p) =>
        p.X >= r.Min.X && p.X <= r.Max.X && p.Y >= r.Min.Y && p.Y <= r.Max.Y;

    private static float SmoothStep01(float x)
    {
        var t = Math.Clamp(x, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static void DrawCenteredTruncatedText(ImDrawListPtr draw, float centerX, float midY, float maxWidth, string text, Vector4 color)
    {
        var w = MathF.Min(maxWidth, ImGui.CalcTextSize(text).X);
        Label(draw, new Vector2(MathF.Round(centerX - w * 0.5f), midY), maxWidth, text, color);
    }

    private (Vector2 Size, float FontSize) MeasureCrispText(string text, float targetScale)
    {
        var baseSize = ImGui.GetFontSize();
        if (targetScale <= 1.01f || lyricLargeFont is not { Available: true })
        {
            var s = MathF.Abs(targetScale - 1f) <= 0.015f ? 1f : targetScale;
            return (ImGui.CalcTextSize(text) * s, baseSize * s);
        }

        using (lyricLargeFont.Push())
        {
            var nativeSize = ImGui.GetFontSize();
            var rawSize = baseSize * targetScale;
            var effSize = MathF.Abs(rawSize - nativeSize) <= 0.6f ? nativeSize : rawSize;
            var ratio = nativeSize > 0.1f ? effSize / nativeSize : 1f;
            return (ImGui.CalcTextSize(text) * ratio, effSize);
        }
    }

    private void DrawCrispText(ImDrawListPtr draw, Vector2 pos, float maxWidth, string text, Vector4 color, float targetScale, bool allowShadow)
    {
        if (maxWidth <= 0 || text.Length == 0 || color.W <= 0.005f) return;
        var baseSize = ImGui.GetFontSize();

        void Emit(ImFontPtr font, float fontSize)
        {
            draw.PushClipRect(pos - new Vector2(0, 2 * G), pos + new Vector2(maxWidth, fontSize + 6 * G), true);
            if (allowShadow && fullCoverAlphaAnim.Current > 0.02f && color.W > 0.12f)
            {
                var shadowAlpha = 0.42f * fullCoverAlphaAnim.Current * color.W;
                if (shadowAlpha > 0.02f)
                    draw.AddText(font, fontSize, pos + new Vector2(0, MathF.Round(MathF.Max(1f, G))),
                        ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha)), text);
            }
            draw.AddText(font, fontSize, pos, ImGui.GetColorU32(color), text);
            draw.PopClipRect();
        }

        if (targetScale > 1.01f && lyricLargeFont is { Available: true })
        {
            using (lyricLargeFont.Push())
            {
                var hiFont = ImGui.GetFont();
                var nativeSize = ImGui.GetFontSize();
                var rawSize = baseSize * targetScale;
                var effSize = MathF.Abs(rawSize - nativeSize) <= 0.6f ? nativeSize : rawSize;
                Emit(hiFont, effSize);
            }
            return;
        }

        var fallbackSize = MathF.Abs(targetScale - 1f) <= 0.015f ? baseSize : baseSize * targetScale;
        Emit(ImGui.GetFont(), fallbackSize);
    }

    private void DrawScaledCenteredText(ImDrawListPtr draw, float centerX, float midY, float maxWidth, string text, Vector4 color, float scale)
    {
        if (maxWidth <= 0 || text.Length == 0) return;
        var (measured, fontSize) = MeasureCrispText(text, scale);
        var textW = MathF.Min(maxWidth, measured.X);
        DrawCrispText(draw, new Vector2(MathF.Round(centerX - textW * 0.5f), midY - MathF.Round(fontSize * 0.5f)), maxWidth, text, color, scale, allowShadow: true);
    }

    private void RecordPreviewObservedWrite(string? file)
    {
        previewObservedFile = file;
        previewObservedWriteUtc = TryGetPreviewWriteUtc(file);
    }

    private bool HasPreviewExternalFileChanged(string file)
    {
        var stamp = TryGetPreviewWriteUtc(file);
        if (!string.Equals(previewObservedFile, file, StringComparison.OrdinalIgnoreCase))
        {
            previewObservedFile = file;
            previewObservedWriteUtc = stamp;
            return false;
        }
        if (stamp == previewObservedWriteUtc) return false;
        previewObservedWriteUtc = stamp;
        return true;
    }

    private static DateTime? TryGetPreviewWriteUtc(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        try { return File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null; }
        catch (Exception) { return null; }
    }
}
