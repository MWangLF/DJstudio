using System.Numerics;

namespace DJstudio.Core.Sources;

/// <summary>Analytic cubic-Bezier easing curves (snappy ease-out / standard ease) for smooth, non-sluggish UI motion.</summary>
public static class MotionCurve
{
    public static float CubicBezier(float t, float x1, float y1, float x2, float y2)
    {
        if (t <= 0f) return 0f;
        if (t >= 1f) return 1f;
        var u = t;
        for (var i = 0; i < 6; i++)
        {
            var x = Sample(u, x1, x2) - t;
            if (MathF.Abs(x) < 1e-5f) return Sample(u, y1, y2);
            var dx = Derivative(u, x1, x2);
            if (MathF.Abs(dx) < 1e-5f) break;
            var next = u - x / dx;
            if (next < 0f || next > 1f) break;
            u = next;
        }
        // Bisection fallback guarantees monotonic convergence for steep control points.
        var lo = 0f;
        var hi = 1f;
        u = t;
        for (var i = 0; i < 12; i++)
        {
            var x = Sample(u, x1, x2);
            if (MathF.Abs(x - t) < 1e-5f) break;
            if (x < t) lo = u;
            else hi = u;
            u = (lo + hi) * 0.5f;
        }
        return Sample(u, y1, y2);
    }

    /// <summary>Fast-out, crisp-settle curve: responsive immediately without sluggish tail.</summary>
    public static float EaseOut(float t) => CubicBezier(t, 0.22f, 1.00f, 0.36f, 1.00f);

    /// <summary>Slightly softer snappy curve for panel expansion and window morphs.</summary>
    public static float EaseStandard(float t) => CubicBezier(t, 0.25f, 0.90f, 0.30f, 1.00f);

    /// <summary>Smooth ease-in-out curve for symmetric open/close transitions so collapsing never vanishes on frame 1.</summary>
    public static float EaseInOut(float t) => CubicBezier(t, 0.32f, 0.00f, 0.18f, 1.00f);

    private static float Sample(float u, float p1, float p2)
    {
        var inv = 1f - u;
        return 3f * inv * inv * u * p1 + 3f * inv * u * u * p2 + u * u * u;
    }

    private static float Derivative(float u, float p1, float p2)
    {
        var inv = 1f - u;
        return 3f * inv * inv * p1 + 6f * inv * u * (p2 - p1) + 3f * u * u * (1f - p2);
    }
}

public enum CurveMode { EaseOut, EaseStandard, EaseInOut }

/// <summary>Reusable scalar cubic-Bezier tween with zero-jump retargeting.</summary>
public struct BezierTween
{
    private float start, target, elapsed, duration;
    private bool initialized;

    public float Current { get; private set; }
    public float Target => target;
    public bool Settled => !initialized || elapsed >= duration || MathF.Abs(Current - target) <= 0.0005f;

    public float Step(float newTarget, float dt, float durationSeconds, bool standard = false) =>
        Step(newTarget, dt, durationSeconds, standard ? CurveMode.EaseStandard : CurveMode.EaseOut);

    public float Step(float newTarget, float dt, float durationSeconds, CurveMode curve)
    {
        if (!initialized)
        {
            initialized = true;
            start = target = Current = newTarget;
            duration = MathF.Max(0.01f, durationSeconds);
            elapsed = duration;
            return Current;
        }
        if (MathF.Abs(newTarget - target) > 0.0005f)
        {
            start = Current;
            target = newTarget;
            duration = MathF.Max(0.01f, durationSeconds);
            elapsed = 0f;
        }
        if (elapsed >= duration)
        {
            Current = target;
            return Current;
        }
        elapsed = MathF.Min(duration, elapsed + MathF.Max(0f, dt));
        var k = elapsed / duration;
        var eased = curve switch
        {
            CurveMode.EaseStandard => MotionCurve.EaseStandard(k),
            CurveMode.EaseInOut => MotionCurve.EaseInOut(k),
            _ => MotionCurve.EaseOut(k),
        };
        Current = k >= 1f ? target : float.Lerp(start, target, eased);
        return Current;
    }

    public void Snap(float value)
    {
        initialized = true;
        start = target = Current = value;
        duration = 0.01f;
        elapsed = duration;
    }

    public void ResetFrom(float currentValue, float newTarget, float durationSeconds)
    {
        initialized = true;
        start = Current = currentValue;
        target = newTarget;
        duration = MathF.Max(0.01f, durationSeconds);
        elapsed = MathF.Abs(currentValue - newTarget) <= 0.0005f ? duration : 0f;
    }

    public void Clear()
    {
        initialized = false;
        start = target = Current = elapsed = duration = 0f;
    }
}

/// <summary>Screen-space rectangle used by UI transition animations.</summary>
public readonly record struct RectF(Vector2 Min, Vector2 Max)
{
    public Vector2 Size => Max - Min;
    public Vector2 Center => (Min + Max) * 0.5f;

    public static RectF Lerp(RectF a, RectF b, float t)
    {
        var k = Math.Clamp(t, 0f, 1f);
        return new(Vector2.Lerp(a.Min, b.Min, k), Vector2.Lerp(a.Max, b.Max, k));
    }

    public static RectF CenteredAt(Vector2 center, Vector2 size, Vector2 boundsMin, Vector2 boundsMax)
    {
        var avail = Vector2.Max(Vector2.Zero, boundsMax - boundsMin);
        var w = avail.X > 0f ? MathF.Min(size.X, avail.X) : size.X;
        var h = avail.Y > 0f ? MathF.Min(size.Y, avail.Y) : size.Y;
        var clampedSize = new Vector2(MathF.Max(0f, w), MathF.Max(0f, h));
        var min = center - clampedSize * 0.5f;
        if (avail.X > 0f) min.X = Math.Clamp(min.X, boundsMin.X, MathF.Max(boundsMin.X, boundsMax.X - clampedSize.X));
        if (avail.Y > 0f) min.Y = Math.Clamp(min.Y, boundsMin.Y, MathF.Max(boundsMin.Y, boundsMax.Y - clampedSize.Y));
        return new(min, min + clampedSize);
    }
}

/// <summary>
/// Cubic-Bezier morph animation for dragging a track:
/// morphs the hovered track tooltip into the floating bubble while the original row border fades in
/// and snaps onto it to merge cleanly, and expands back into the drop target border on release.
/// </summary>
public sealed class DragBubbleAnimation
{
    public enum Phase { Idle, Pickup, Holding, Drop }

    public readonly record struct Frame(
        bool Active,
        RectF Rect,
        float Rounding,
        float BorderAlpha,
        float FillAlpha,
        float ContentAlpha,
        string Title,
        string Badge,
        bool HasTooltip = false,
        RectF TooltipRect = default,
        float TooltipRounding = 0f,
        float TooltipMerge = 0f,
        float TooltipTextAlpha = 0f,
        string TooltipText = "");

    public const float PickupDuration = 0.21f;
    public const float DropDuration = 0.19f;
    public const float ResizeDuration = 0.16f;

    private Phase phase;
    private float progress;
    private RectF originRect, liveBubbleRect, dropStartRect, dropTargetRect;
    private float originRadius, liveBubbleRadius, dropStartRadius, dropTargetRadius;
    private float dropStartBorderAlpha, dropStartFillAlpha, dropStartContentAlpha;
    private BezierTween widthTween;
    private bool hasTooltip;
    private RectF tooltipOriginRect;
    private float tooltipOriginRadius;
    private string tooltipText = "";
    private string title = "", badge = "";

    public Phase CurrentPhase => phase;
    public bool Active => phase != Phase.Idle;
    public float Progress => progress;

    public void BeginPickup(RectF originRect, float originRadius, string title, string badge = "",
        RectF? tooltipRect = null, float tooltipRadius = 0f, string? tooltipText = null)
    {
        this.originRect = originRect;
        this.originRadius = originRadius;
        liveBubbleRect = originRect;
        liveBubbleRadius = originRadius;
        widthTween.Clear();
        hasTooltip = tooltipRect.HasValue;
        tooltipOriginRect = tooltipRect ?? default;
        tooltipOriginRadius = tooltipRadius;
        this.tooltipText = tooltipText ?? "";
        this.title = title;
        this.badge = badge;
        phase = Phase.Pickup;
        progress = 0f;
    }

    public void UpdateHolding(RectF bubbleRect, float bubbleRadius, string badge, float dt, bool alignRight = false)
    {
        if (phase is not (Phase.Pickup or Phase.Holding)) return;
        var targetWidth = MathF.Max(1f, bubbleRect.Size.X);
        var currentWidth = widthTween.Step(targetWidth, dt, ResizeDuration, CurveMode.EaseOut);
        liveBubbleRect = alignRight
            ? new(new(bubbleRect.Max.X - currentWidth, bubbleRect.Min.Y), bubbleRect.Max)
            : new(bubbleRect.Min, new(bubbleRect.Min.X + currentWidth, bubbleRect.Max.Y));
        liveBubbleRadius = bubbleRadius;
        this.badge = badge;
        if (phase == Phase.Pickup)
        {
            progress = ListDragAnimation.MoveTowards(progress, 1f, dt / PickupDuration);
            if (progress >= 1f)
            {
                progress = 1f;
                hasTooltip = false;
                phase = Phase.Holding;
            }
        }
    }

    public void BeginDrop(RectF targetRect, float targetRadius, string? badge = null)
    {
        var snap = Evaluate();
        if (!snap.Active)
        {
            phase = Phase.Idle;
            progress = 0f;
            hasTooltip = false;
            return;
        }
        dropStartRect = snap.HasTooltip ? snap.TooltipRect : snap.Rect;
        dropStartRadius = snap.HasTooltip ? snap.TooltipRounding : snap.Rounding;
        dropStartBorderAlpha = MathF.Max(snap.BorderAlpha, snap.HasTooltip ? 1f : 0f);
        dropStartFillAlpha = snap.HasTooltip ? float.Lerp(0.95f, 0.94f, snap.TooltipMerge) : snap.FillAlpha;
        dropStartContentAlpha = snap.ContentAlpha;
        dropTargetRect = targetRect;
        dropTargetRadius = targetRadius;
        hasTooltip = false;
        if (badge != null) this.badge = badge;
        phase = Phase.Drop;
        progress = 0f;
    }

    public void StepDrop(float dt)
    {
        if (phase != Phase.Drop) return;
        progress = ListDragAnimation.MoveTowards(progress, 1f, dt / DropDuration);
        if (progress >= 1f)
        {
            progress = 0f;
            phase = Phase.Idle;
        }
    }

    public void Cancel()
    {
        phase = Phase.Idle;
        progress = 0f;
        hasTooltip = false;
        widthTween.Clear();
    }

    public Frame Evaluate()
    {
        switch (phase)
        {
            case Phase.Pickup:
            {
                var fadeT = MotionCurve.EaseOut(Math.Clamp(progress / 0.22f, 0f, 1f));
                var shrinkT = MotionCurve.EaseOut(Math.Clamp((progress - 0.08f) / 0.92f, 0f, 1f));
                var rect = RectF.Lerp(originRect, liveBubbleRect, shrinkT);
                var rounding = float.Lerp(originRadius, liveBubbleRadius, shrinkT);
                if (hasTooltip)
                {
                    var mergeT = MotionCurve.EaseOut(progress);
                    var tipRect = RectF.Lerp(tooltipOriginRect, liveBubbleRect, mergeT);
                    var tipRounding = float.Lerp(tooltipOriginRadius, liveBubbleRadius, mergeT);
                    var tipTextAlpha = 1f - MotionCurve.EaseOut(Math.Clamp(progress / 0.36f, 0f, 1f));
                    var contentAlpha = MotionCurve.EaseOut(Math.Clamp((progress - 0.28f) / 0.72f, 0f, 1f));
                    var rowFillAlpha = fadeT * 0.14f * (1f - shrinkT);
                    return new(true, rect, rounding, fadeT, rowFillAlpha, contentAlpha, title, badge,
                        HasTooltip: true, TooltipRect: tipRect, TooltipRounding: tipRounding,
                        TooltipMerge: mergeT, TooltipTextAlpha: tipTextAlpha, TooltipText: tooltipText);
                }
                var fillAlpha = fadeT * (0.14f + 0.80f * shrinkT);
                var singleContentAlpha = MotionCurve.EaseOut(Math.Clamp((shrinkT - 0.22f) / 0.78f, 0f, 1f));
                return new(true, rect, rounding, fadeT, fillAlpha, singleContentAlpha, title, badge);
            }
            case Phase.Holding:
                return new(true, liveBubbleRect, liveBubbleRadius, 1f, 0.94f, 1f, title, badge);
            case Phase.Drop:
            {
                var expandT = MotionCurve.EaseOut(progress);
                var fadeOutT = MotionCurve.EaseOut(Math.Clamp((progress - 0.52f) / 0.48f, 0f, 1f));
                var rect = RectF.Lerp(dropStartRect, dropTargetRect, expandT);
                var rounding = float.Lerp(dropStartRadius, dropTargetRadius, expandT);
                var borderAlpha = dropStartBorderAlpha * (1f - fadeOutT);
                var fillAlpha = float.Lerp(dropStartFillAlpha, 0.14f, expandT) * (1f - fadeOutT);
                var contentAlpha = dropStartContentAlpha * Math.Clamp(1f - expandT / 0.55f, 0f, 1f);
                return new(true, rect, rounding, borderAlpha, fillAlpha, contentAlpha, title, badge);
            }
            default:
                return default;
        }
    }
}

public enum SectionRenderMode { Hidden, Animating, Expanded }

/// <summary>Cubic-Bezier expand/collapse animator for collapsible settings sections.</summary>
public sealed class CollapsibleSectionAnimation
{
    public const float Duration = 0.19f;

    private BezierTween tween;

    public bool IsOpen { get; private set; }
    public float Progress => tween.Current;
    public float ContentAlpha => Math.Clamp(Progress / 0.60f, 0f, 1f);
    public float MeasuredHeight { get; private set; }
    public float VisibleHeight => MeasuredHeight > 0f ? MathF.Max(1f, MeasuredHeight * tween.Current) : 1f;

    public SectionRenderMode Step(bool open, float dt)
    {
        if (!IsOpen && tween.Settled && tween.Current == 0f && !open)
        {
            tween.Snap(0f);
            return SectionRenderMode.Hidden;
        }
        IsOpen = open;
        if (tween.Settled && tween.Current == 0f && open)
            tween.ResetFrom(0f, 1f, Duration);
        var p = tween.Step(open ? 1f : 0f, dt, Duration, CurveMode.EaseInOut);
        if (!open && (tween.Settled || p <= 0.002f))
        {
            tween.Snap(0f);
            return SectionRenderMode.Hidden;
        }
        if (open && (tween.Settled || p >= 0.998f))
        {
            tween.Snap(1f);
            return SectionRenderMode.Expanded;
        }
        return SectionRenderMode.Animating;
    }

    public void RecordHeight(float contentHeight)
    {
        if (contentHeight > 0f) MeasuredHeight = MathF.Max(1f, contentHeight);
    }

    public void Snap(bool open)
    {
        IsOpen = open;
        tween.Snap(open ? 1f : 0f);
    }
}

/// <summary>Cubic-Bezier open/close animator for custom dropdown selector popups.</summary>
public sealed class ComboPopupAnimation
{
    public const float OpenDuration = 0.16f;
    public const float CloseDuration = 0.14f;

    private BezierTween tween;

    public bool IsOpen { get; private set; }
    public bool OpeningUpward { get; private set; }
    public RectF AnchorRect { get; private set; }
    public float FullHeight { get; private set; }
    public float ScrollY { get; set; }
    public float Progress => tween.Current;
    public float Alpha => Math.Clamp(Progress / 0.55f, 0f, 1f);
    public bool Visible => IsOpen || tween.Current > 0.002f;

    public void Open(RectF anchorRect, float fullHeight, float displayHeight)
    {
        AnchorRect = anchorRect;
        FullHeight = MathF.Max(1f, fullHeight);
        var spaceBelow = displayHeight - anchorRect.Max.Y - 6f;
        var spaceAbove = anchorRect.Min.Y - 6f;
        OpeningUpward = displayHeight > 0f && spaceBelow < FullHeight && spaceAbove > spaceBelow;
        if (!Visible) tween.ResetFrom(0f, 1f, OpenDuration);
        IsOpen = true;
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        if (tween.Current > 0.002f) tween.ResetFrom(tween.Current, 0f, CloseDuration);
    }

    public void UpdateAnchor(RectF anchorRect) => AnchorRect = anchorRect;

    public void Cancel()
    {
        IsOpen = false;
        ScrollY = 0f;
        tween.Snap(0f);
    }

    public bool Step(float dt)
    {
        if (!IsOpen && tween.Current <= 0.002f)
        {
            tween.Snap(0f);
            return false;
        }
        var p = tween.Step(IsOpen ? 1f : 0f, dt, IsOpen ? OpenDuration : CloseDuration,
            IsOpen ? CurveMode.EaseOut : CurveMode.EaseInOut);
        if (!IsOpen && (tween.Settled || p <= 0.002f))
        {
            tween.Snap(0f);
            return false;
        }
        if (IsOpen && tween.Settled) tween.Snap(1f);
        return true;
    }

    public RectF CurrentPopupRect(float minWidth, float displayWidth, float gap = 2f)
    {
        var width = MathF.Max(minWidth, AnchorRect.Size.X);
        var height = MathF.Max(1f, FullHeight * Progress);
        var x = AnchorRect.Min.X;
        if (displayWidth > 0f)
            x = Math.Clamp(x, 4f, MathF.Max(4f, displayWidth - width - 4f));
        var y = OpeningUpward ? AnchorRect.Min.Y - gap - height : AnchorRect.Max.Y + gap;
        return new(new(x, y), new(x + width, y + height));
    }
}

/// <summary>Cubic-Bezier geometry transition between the main studio window and the mini player.</summary>
public sealed class WindowModeTransition
{
    public enum Target { None, Mini, Main }

    public const float Duration = 0.26f;

    private BezierTween blend;

    public Target Destination { get; private set; }
    public Target CompletedTarget { get; private set; }
    public bool Active => Destination != Target.None;
    public float Progress { get; private set; }
    public float EasedProgress => MotionCurve.EaseStandard(Progress);
    public RectF FromRect { get; private set; }
    public RectF ToRect { get; private set; }
    public RectF MainRect { get; private set; }
    public RectF MiniRect { get; private set; }
    public RectF CurrentRect => RectF.Lerp(MainRect, MiniRect, MiniBlend);
    public float MiniBlend => blend.Current;
    public float MainContentAlpha
    {
        get
        {
            var open = Math.Clamp((1f - MiniBlend - 0.10f) / 0.90f, 0f, 1f);
            return open * open;
        }
    }

    public void Start(Target destination, RectF from, RectF to)
    {
        if (destination == Target.None)
        {
            Cancel();
            return;
        }
        var currentBlend = Active ? blend.Current : destination == Target.Mini ? 0f : 1f;
        FromRect = Active ? CurrentRect : from;
        ToRect = to;
        if (destination == Target.Mini)
        {
            if (!Active) MainRect = from;
            MiniRect = to;
        }
        else
        {
            MainRect = to;
            if (!Active) MiniRect = from;
        }
        Destination = destination;
        CompletedTarget = Target.None;
        Progress = 0f;
        blend.ResetFrom(currentBlend, destination == Target.Mini ? 1f : 0f, Duration);
    }

    public bool Step(float dt)
    {
        if (!Active) return false;
        Progress = ListDragAnimation.MoveTowards(Progress, 1f, dt / Duration);
        blend.Step(Destination == Target.Mini ? 1f : 0f, dt, Duration, standard: true);
        if (Progress < 1f && !blend.Settled) return false;
        blend.Snap(Destination == Target.Mini ? 1f : 0f);
        Progress = 1f;
        CompletedTarget = Destination;
        Destination = Target.None;
        return true;
    }

    public void Cancel()
    {
        Destination = Target.None;
        CompletedTarget = Target.None;
        Progress = 0f;
        blend.Clear();
    }

    public static RectF DefaultMiniRect(RectF mainRect, Vector2 miniSize, Vector2 displaySize)
    {
        var min = new Vector2(mainRect.Min.X + (mainRect.Size.X - miniSize.X) * 0.5f, mainRect.Max.Y - miniSize.Y);
        return ClampToDisplay(min, miniSize, displaySize);
    }

    public static RectF DefaultMainRect(RectF miniRect, Vector2 mainSize, Vector2 displaySize)
    {
        var min = new Vector2(miniRect.Center.X - mainSize.X * 0.5f, miniRect.Max.Y - mainSize.Y);
        return ClampToDisplay(min, mainSize, displaySize);
    }

    private static RectF ClampToDisplay(Vector2 min, Vector2 size, Vector2 displaySize)
    {
        if (displaySize.X > 0f && displaySize.Y > 0f)
        {
            min.X = Math.Clamp(min.X, 0f, MathF.Max(0f, displaySize.X - size.X));
            min.Y = Math.Clamp(min.Y, 0f, MathF.Max(0f, displaySize.Y - size.Y));
        }
        return new(min, min + size);
    }
}

public enum SecondaryOverlayKind { None, Tooltip, ContextMenu }

/// <summary>
/// Unified cubic-Bezier animator for secondary floating surfaces (hover tooltips and right-click context menus).
/// Keeps both surfaces mutually exclusive, anchors them with a single cursor-relative layout,
/// eases open/close/resize transitions, and smoothly morphs an active hover tooltip into a context menu.
/// </summary>
public sealed class SecondaryOverlayAnimation
{
    public const float TooltipOpenDuration = 0.14f;
    public const float TooltipCloseDuration = 0.12f;
    public const float TooltipResizeDuration = 0.14f;
    public const float MenuOpenDuration = 0.16f;
    public const float MenuCloseDuration = 0.14f;
    public const float MorphDuration = 0.18f;

    public readonly record struct Frame(
        bool Visible,
        SecondaryOverlayKind Kind,
        RectF Rect,
        float BgAlpha,
        float TooltipAlpha,
        float MenuAlpha,
        bool Morphing,
        bool MenuInteractive);

    private SecondaryOverlayKind kind, morphFromKind;
    private bool isOpen, morphing, hasCachedFrame;
    private BezierTween visibility, morph, tipWidth, tipHeight;
    private Vector2 tipAnchorMin;
    private RectF menuTargetRect, morphFromRect, closeAnchorRect;
    private float morphFromBgAlpha, morphFromTooltipAlpha, morphFromMenuAlpha;
    private Frame cachedFrame;

    public SecondaryOverlayKind Kind => kind;
    public bool IsOpen => isOpen;
    public bool Visible => kind != SecondaryOverlayKind.None && (isOpen || visibility.Current > 0.002f);
    public bool IsContextMenuOpen => kind == SecondaryOverlayKind.ContextMenu && isOpen;
    public bool IsContextMenuVisible => kind == SecondaryOverlayKind.ContextMenu && Visible;
    public Frame CurrentFrame => hasCachedFrame ? cachedFrame : ComputeFrame();

    public static RectF PositionNearCursor(Vector2 cursor, Vector2 size, Vector2 displaySize, float scale = 1f)
    {
        var pad = 6f * scale;
        var pos = cursor + new Vector2(12f * scale, 10f * scale);
        if (displaySize.X > 0f)
        {
            if (pos.X + size.X > displaySize.X - pad)
                pos.X = cursor.X - size.X - 10f * scale;
            pos.X = Math.Clamp(pos.X, pad, MathF.Max(pad, displaySize.X - size.X - pad));
        }
        if (displaySize.Y > 0f)
        {
            if (pos.Y + size.Y > displaySize.Y - pad)
                pos.Y = cursor.Y - size.Y - 8f * scale;
            pos.Y = Math.Clamp(pos.Y, pad, MathF.Max(pad, displaySize.Y - size.Y - pad));
        }
        return new(pos, pos + size);
    }

    public void ShowTooltip(RectF targetRect, float dt)
    {
        if (kind == SecondaryOverlayKind.ContextMenu && isOpen) return;
        var w = MathF.Max(1f, targetRect.Size.X);
        var h = MathF.Max(1f, targetRect.Size.Y);
        if (kind == SecondaryOverlayKind.ContextMenu && Visible)
        {
            // Morph smoothly from the closing context menu directly into the incoming hover tooltip.
            var prev = CurrentFrame;
            morphFromKind = SecondaryOverlayKind.ContextMenu;
            morphFromRect = prev.Rect;
            morphFromBgAlpha = prev.BgAlpha;
            morphFromTooltipAlpha = prev.TooltipAlpha;
            morphFromMenuAlpha = prev.MenuAlpha;
            kind = SecondaryOverlayKind.Tooltip;
            isOpen = true;
            morphing = true;
            tipAnchorMin = targetRect.Min;
            tipWidth.Snap(w);
            tipHeight.Snap(h);
            visibility.Snap(1f);
            morph.ResetFrom(0f, 1f, MorphDuration);
            morph.Step(1f, dt, MorphDuration, CurveMode.EaseStandard);
            if (morph.Settled || morph.Current >= 0.998f)
            {
                morph.Snap(1f);
                morphing = false;
            }
            CacheFrame();
            return;
        }
        if (kind != SecondaryOverlayKind.Tooltip || !Visible)
        {
            kind = SecondaryOverlayKind.Tooltip;
            morphFromKind = SecondaryOverlayKind.None;
            morphing = false;
            tipAnchorMin = targetRect.Min;
            tipWidth.Snap(w);
            tipHeight.Snap(h);
            visibility.ResetFrom(0f, 1f, TooltipOpenDuration);
            isOpen = true;
        }
        else
        {
            tipAnchorMin = targetRect.Min;
            if (!isOpen) visibility.ResetFrom(visibility.Current, 1f, TooltipOpenDuration);
            isOpen = true;
            tipWidth.Step(w, dt, TooltipResizeDuration, CurveMode.EaseOut);
            tipHeight.Step(h, dt, TooltipResizeDuration, CurveMode.EaseOut);
        }
        if (morphing)
        {
            morph.Step(1f, dt, MorphDuration, CurveMode.EaseStandard);
            if (morph.Settled || morph.Current >= 0.998f)
            {
                morph.Snap(1f);
                morphing = false;
            }
        }
        else
        {
            visibility.Step(1f, dt, TooltipOpenDuration, CurveMode.EaseOut);
        }
        CacheFrame();
    }

    public void HideTooltip(float dt)
    {
        if (kind != SecondaryOverlayKind.Tooltip) return;
        if (isOpen)
        {
            if (morphing)
            {
                var snap = CurrentFrame;
                tipAnchorMin = snap.Rect.Min;
                tipWidth.Snap(MathF.Max(1f, snap.Rect.Size.X));
                tipHeight.Snap(MathF.Max(1f, snap.Rect.Size.Y));
                morphing = false;
                visibility.ResetFrom(MathF.Max(snap.BgAlpha, 0.01f), 0f, TooltipCloseDuration);
            }
            else if (visibility.Current > 0.002f)
            {
                visibility.ResetFrom(visibility.Current, 0f, TooltipCloseDuration);
            }
            isOpen = false;
        }
        var p = visibility.Step(0f, dt, TooltipCloseDuration, CurveMode.EaseInOut);
        if (visibility.Settled || p <= 0.002f)
        {
            Cancel();
            return;
        }
        CacheFrame();
    }

    public void OpenContextMenu(RectF targetRect)
    {
        var prev = CurrentFrame;
        if (prev.Visible && prev.BgAlpha > 0.02f)
        {
            morphFromKind = prev.TooltipAlpha >= prev.MenuAlpha ? SecondaryOverlayKind.Tooltip : SecondaryOverlayKind.ContextMenu;
            morphFromRect = prev.Rect;
            morphFromBgAlpha = prev.BgAlpha;
            morphFromTooltipAlpha = prev.TooltipAlpha;
            morphFromMenuAlpha = prev.MenuAlpha;
            kind = SecondaryOverlayKind.ContextMenu;
            isOpen = true;
            morphing = true;
            menuTargetRect = targetRect;
            visibility.Snap(1f);
            morph.ResetFrom(0f, 1f, MorphDuration);
        }
        else
        {
            kind = SecondaryOverlayKind.ContextMenu;
            morphFromKind = SecondaryOverlayKind.None;
            isOpen = true;
            morphing = false;
            menuTargetRect = targetRect;
            visibility.ResetFrom(0f, 1f, MenuOpenDuration);
        }
        CacheFrame();
    }

    public void UpdateContextMenuTarget(RectF targetRect)
    {
        if (kind == SecondaryOverlayKind.ContextMenu && isOpen)
            menuTargetRect = targetRect;
    }

    public void CloseContextMenu()
    {
        if (kind != SecondaryOverlayKind.ContextMenu || !isOpen) return;
        var snap = CurrentFrame;
        closeAnchorRect = snap.Rect;
        isOpen = false;
        morphing = false;
        visibility.ResetFrom(MathF.Max(snap.BgAlpha, 0.01f), 0f, MenuCloseDuration);
        CacheFrame();
    }

    public void StepContextMenu(float dt)
    {
        if (kind != SecondaryOverlayKind.ContextMenu) return;
        if (isOpen)
        {
            if (morphing)
            {
                morph.Step(1f, dt, MorphDuration, CurveMode.EaseStandard);
                if (morph.Settled || morph.Current >= 0.998f)
                {
                    morph.Snap(1f);
                    morphing = false;
                }
            }
            else
            {
                visibility.Step(1f, dt, MenuOpenDuration, CurveMode.EaseOut);
            }
        }
        else
        {
            var p = visibility.Step(0f, dt, MenuCloseDuration, CurveMode.EaseInOut);
            if (visibility.Settled || p <= 0.002f)
            {
                Cancel();
                return;
            }
        }
        CacheFrame();
    }

    public void CancelTooltip()
    {
        if (kind == SecondaryOverlayKind.Tooltip) Cancel();
    }

    public void Cancel()
    {
        kind = SecondaryOverlayKind.None;
        morphFromKind = SecondaryOverlayKind.None;
        isOpen = false;
        morphing = false;
        visibility.Snap(0f);
        morph.Clear();
        tipWidth.Clear();
        tipHeight.Clear();
        cachedFrame = default;
        hasCachedFrame = false;
    }

    private void CacheFrame()
    {
        cachedFrame = ComputeFrame();
        hasCachedFrame = true;
    }

    private Frame ComputeFrame()
    {
        if (kind == SecondaryOverlayKind.Tooltip)
        {
            if (isOpen && morphing)
            {
                var t = morph.Current;
                var liveSize = new Vector2(MathF.Max(1f, tipWidth.Current), MathF.Max(1f, tipHeight.Current));
                var liveTarget = new RectF(tipAnchorMin, tipAnchorMin + liveSize);
                var rect = RectF.Lerp(morphFromRect, liveTarget, t);
                var bgAlpha = float.Lerp(morphFromBgAlpha, 1f, MotionCurve.EaseOut(Math.Clamp(t / 0.40f, 0f, 1f)));
                var menuAlpha = morphFromKind == SecondaryOverlayKind.ContextMenu
                    ? morphFromMenuAlpha * (1f - MotionCurve.EaseOut(Math.Clamp(t / 0.35f, 0f, 1f)))
                    : 0f;
                var tipAlpha = MotionCurve.EaseOut(Math.Clamp((t - 0.16f) / 0.84f, 0f, 1f));
                return new(true, SecondaryOverlayKind.Tooltip, rect, bgAlpha, tipAlpha, menuAlpha, true, false);
            }
            var p = visibility.Current;
            if (!isOpen && p <= 0.002f) return default;
            var fullSize = new Vector2(MathF.Max(1f, tipWidth.Current), MathF.Max(1f, tipHeight.Current));
            var scaleX = float.Lerp(0.95f, 1f, p);
            var scaleY = float.Lerp(0.86f, 1f, p);
            var offsetY = (1f - p) * -3f;
            var min = new Vector2(tipAnchorMin.X, tipAnchorMin.Y + offsetY);
            var size = new Vector2(MathF.Max(1f, fullSize.X * scaleX), MathF.Max(1f, fullSize.Y * scaleY));
            var alpha = Math.Clamp(p / 0.65f, 0f, 1f);
            return new(true, SecondaryOverlayKind.Tooltip, new(min, min + size), alpha, alpha, 0f, false, false);
        }

        if (kind == SecondaryOverlayKind.ContextMenu)
        {
            if (isOpen && morphing)
            {
                var t = morph.Current;
                var rect = RectF.Lerp(morphFromRect, menuTargetRect, t);
                var bgAlpha = float.Lerp(morphFromBgAlpha, 1f, MotionCurve.EaseOut(Math.Clamp(t / 0.40f, 0f, 1f)));
                var tipAlpha = morphFromKind == SecondaryOverlayKind.Tooltip
                    ? morphFromTooltipAlpha * (1f - MotionCurve.EaseOut(Math.Clamp(t / 0.35f, 0f, 1f)))
                    : 0f;
                var menuAlpha = MotionCurve.EaseOut(Math.Clamp((t - 0.16f) / 0.84f, 0f, 1f));
                return new(true, SecondaryOverlayKind.ContextMenu, rect, bgAlpha, tipAlpha, menuAlpha, true, true);
            }
            if (isOpen)
            {
                var p = visibility.Current;
                var scaleX = float.Lerp(0.95f, 1f, p);
                var scaleY = float.Lerp(0.80f, 1f, p);
                var offsetY = (1f - p) * -4f;
                var min = new Vector2(menuTargetRect.Min.X, menuTargetRect.Min.Y + offsetY);
                var size = new Vector2(MathF.Max(1f, menuTargetRect.Size.X * scaleX), MathF.Max(1f, menuTargetRect.Size.Y * scaleY));
                var alpha = Math.Clamp(p / 0.60f, 0f, 1f);
                return new(true, SecondaryOverlayKind.ContextMenu, new(min, min + size), alpha, 0f, alpha, false, true);
            }
            var closeP = visibility.Current;
            if (closeP <= 0.002f) return default;
            var cScaleX = float.Lerp(0.95f, 1f, closeP);
            var cScaleY = float.Lerp(0.84f, 1f, closeP);
            var cMin = closeAnchorRect.Min;
            var cSize = new Vector2(MathF.Max(1f, closeAnchorRect.Size.X * cScaleX), MathF.Max(1f, closeAnchorRect.Size.Y * cScaleY));
            var cAlpha = Math.Clamp(closeP / 0.65f, 0f, 1f);
            return new(true, SecondaryOverlayKind.ContextMenu, new(cMin, cMin + cSize), cAlpha, 0f, cAlpha, false, false);
        }

        return default;
    }
}

/// <summary>
/// Unified cubic-Bezier animator for anchored or secondary tooltip cards (dropdown item hints, menu sub-hints).
/// Matches SecondaryOverlayAnimation's open/close/resize feel and optionally eases position between sibling items.
/// </summary>
public sealed class TooltipCardAnimation
{
    public const float OpenDuration = 0.14f;
    public const float CloseDuration = 0.12f;
    public const float TransitionDuration = 0.14f;

    public readonly record struct Frame(bool Visible, RectF Rect, float BgAlpha, float TextAlpha);

    private bool isOpen;
    private BezierTween visibility, posX, posY, width, height;

    public bool IsOpen => isOpen;
    public bool Visible => isOpen || visibility.Current > 0.002f;
    public Frame CurrentFrame => ComputeFrame();

    public void Show(RectF targetRect, float dt, bool smoothPosition = true)
    {
        var w = MathF.Max(1f, targetRect.Size.X);
        var h = MathF.Max(1f, targetRect.Size.Y);
        if (!Visible)
        {
            posX.Snap(targetRect.Min.X);
            posY.Snap(targetRect.Min.Y);
            width.Snap(w);
            height.Snap(h);
            visibility.ResetFrom(0f, 1f, OpenDuration);
            isOpen = true;
        }
        else
        {
            if (!isOpen)
                visibility.ResetFrom(visibility.Current, 1f, OpenDuration);
            isOpen = true;
            if (smoothPosition)
            {
                posX.Step(targetRect.Min.X, dt, TransitionDuration, CurveMode.EaseOut);
                posY.Step(targetRect.Min.Y, dt, TransitionDuration, CurveMode.EaseOut);
            }
            else
            {
                posX.Snap(targetRect.Min.X);
                posY.Snap(targetRect.Min.Y);
            }
            width.Step(w, dt, TransitionDuration, CurveMode.EaseOut);
            height.Step(h, dt, TransitionDuration, CurveMode.EaseOut);
        }
        visibility.Step(1f, dt, OpenDuration, CurveMode.EaseOut);
    }

    public void Hide(float dt)
    {
        if (!Visible) return;
        if (isOpen)
        {
            isOpen = false;
            if (visibility.Current > 0.002f)
                visibility.ResetFrom(visibility.Current, 0f, CloseDuration);
        }
        var p = visibility.Step(0f, dt, CloseDuration, CurveMode.EaseInOut);
        if (visibility.Settled || p <= 0.002f)
            Cancel();
    }

    public void Cancel()
    {
        isOpen = false;
        visibility.Snap(0f);
        posX.Clear();
        posY.Clear();
        width.Clear();
        height.Clear();
    }

    private Frame ComputeFrame()
    {
        var p = visibility.Current;
        if (!isOpen && p <= 0.002f) return default;
        var scaleX = float.Lerp(0.95f, 1f, p);
        var scaleY = float.Lerp(0.86f, 1f, p);
        var offsetY = (1f - p) * -3f;
        var min = new Vector2(posX.Current, posY.Current + offsetY);
        var size = new Vector2(MathF.Max(1f, width.Current * scaleX), MathF.Max(1f, height.Current * scaleY));
        var alpha = Math.Clamp(p / 0.65f, 0f, 1f);
        return new(true, new(min, min + size), alpha, alpha);
    }
}

/// <summary>
/// Hover-triggered ping-pong marquee animator for overflowing single-line labels.
/// Pauses briefly on hover, smoothly scrolls to reveal the end, pauses, scrolls back, and eases to 0 on hover exit.
/// </summary>
public sealed class TextMarqueeAnimation
{
    public const float InitialPause = 0.35f;
    public const float CycleStartPause = 0.65f;
    public const float EndPause = 0.85f;
    public const float ReturnDuration = 0.22f;

    private enum Phase { PauseStart, ScrollForward, PauseEnd, ScrollBack }

    private Phase phase;
    private float phaseTimer;
    private float offset;
    private bool wasHovered;
    private bool returning;
    private float returnElapsed;
    private float returnStart;
    private string lastText = "";
    private float lastOverflow;

    public float Offset => offset;
    public bool Active => wasHovered || offset > 0.5f;

    public void Reset()
    {
        phase = Phase.PauseStart;
        phaseTimer = InitialPause;
        offset = 0f;
        wasHovered = false;
        returning = false;
        returnElapsed = 0f;
        returnStart = 0f;
        lastOverflow = 0f;
    }

    public float Step(bool hovered, float overflow, string text, float dt, float speedPxPerSec)
    {
        if (overflow <= 0.5f || speedPxPerSec <= 0f)
        {
            lastText = text;
            Reset();
            return 0f;
        }
        if (!string.Equals(text, lastText, StringComparison.Ordinal))
        {
            lastText = text;
            Reset();
            lastOverflow = overflow;
        }
        else if (MathF.Abs(overflow - lastOverflow) > 0.5f)
        {
            lastOverflow = overflow;
            offset = Math.Clamp(offset, 0f, overflow);
        }

        dt = Math.Clamp(dt, 0f, 0.05f);
        if (hovered)
        {
            if (!wasHovered)
            {
                wasHovered = true;
                returning = false;
                if (offset <= 0.5f)
                {
                    offset = 0f;
                    phase = Phase.PauseStart;
                    phaseTimer = InitialPause;
                }
                else
                {
                    phase = Phase.ScrollForward;
                }
            }

            var remaining = dt;
            while (remaining > 1e-6f)
            {
                switch (phase)
                {
                    case Phase.PauseStart:
                        if (remaining < phaseTimer)
                        {
                            phaseTimer -= remaining;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= phaseTimer;
                            phaseTimer = 0f;
                            phase = Phase.ScrollForward;
                        }
                        break;
                    case Phase.ScrollForward:
                        var distFwd = overflow - offset;
                        var stepFwd = speedPxPerSec * remaining;
                        if (stepFwd < distFwd)
                        {
                            offset += stepFwd;
                            remaining = 0f;
                        }
                        else
                        {
                            offset = overflow;
                            remaining -= distFwd / speedPxPerSec;
                            phase = Phase.PauseEnd;
                            phaseTimer = EndPause;
                        }
                        break;
                    case Phase.PauseEnd:
                        if (remaining < phaseTimer)
                        {
                            phaseTimer -= remaining;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= phaseTimer;
                            phaseTimer = 0f;
                            phase = Phase.ScrollBack;
                        }
                        break;
                    case Phase.ScrollBack:
                        var stepBack = speedPxPerSec * remaining;
                        if (stepBack < offset)
                        {
                            offset -= stepBack;
                            remaining = 0f;
                        }
                        else
                        {
                            remaining -= offset / speedPxPerSec;
                            offset = 0f;
                            phase = Phase.PauseStart;
                            phaseTimer = CycleStartPause;
                        }
                        break;
                }
            }
            return offset;
        }

        if (wasHovered)
        {
            wasHovered = false;
            if (offset > 0.5f)
            {
                returning = true;
                returnStart = offset;
                returnElapsed = 0f;
            }
            else
            {
                offset = 0f;
                returning = false;
            }
        }

        if (returning)
        {
            returnElapsed += dt;
            var t = Math.Clamp(returnElapsed / ReturnDuration, 0f, 1f);
            offset = returnStart * (1f - MotionCurve.EaseOut(t));
            if (t >= 1f || offset <= 0.25f)
            {
                offset = 0f;
                returning = false;
            }
        }

        return offset;
    }
}
