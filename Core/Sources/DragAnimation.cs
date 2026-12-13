namespace DJstudio.Core.Sources;

/// <summary>Cubic-Bezier, non-jumping slot shift animation for drag-to-reorder and cross-list insertion.</summary>
public sealed class ListDragAnimation
{
    public const float ShiftDuration = 0.16f;
    public const float SlotDuration = 0.14f;

    private readonly Dictionary<string, BezierTween> offsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> touched = new(StringComparer.OrdinalIgnoreCase);
    private BezierTween lineTween;
    private bool lineActive;
    private BezierTween tailTween;

    public bool HasActiveOffsets => offsets.Count > 0;
    public float TailSpace => tailTween.Current;

    public static int ComputeSortSlot(float relY, float stride, int count)
    {
        if (count <= 1 || stride <= 0) return 0;
        return Math.Clamp((int)MathF.Floor(relY / stride), 0, count - 1);
    }

    public static int ComputeInsertSlot(float relY, float stride, int count)
    {
        if (count <= 0 || stride <= 0) return 0;
        return Math.Clamp((int)MathF.Floor((relY + stride * 0.5f) / stride), 0, count);
    }

    public static float TargetOffset(int index, int? draggedIndex, int? insertIndex, float stride)
    {
        if (insertIndex is not int to || stride <= 0) return 0f;
        if (draggedIndex is int from)
        {
            if (index == from) return 0f;
            if (from < to && index > from && index <= to) return -stride;
            if (from > to && index >= to && index < from) return stride;
            return 0f;
        }
        return index >= to ? stride : 0f;
    }

    public static float MoveTowards(float current, float target, float maxDelta)
    {
        if (maxDelta <= 0) return current;
        var delta = target - current;
        if (MathF.Abs(delta) <= maxDelta) return target;
        return current + MathF.Sign(delta) * maxDelta;
    }

    public void BeginFrame() => touched.Clear();

    public float StepItem(string key, float targetOffset, float dt, float duration = ShiftDuration)
    {
        touched.Add(key);
        if (!offsets.TryGetValue(key, out var tween))
        {
            if (MathF.Abs(targetOffset) <= 0.001f) return 0f;
            tween.ResetFrom(0f, targetOffset, duration);
        }
        var next = tween.Step(targetOffset, dt, duration);
        if (tween.Settled && MathF.Abs(targetOffset) <= 0.001f)
        {
            offsets.Remove(key);
            return 0f;
        }
        offsets[key] = tween;
        return next;
    }

    // Items outside the current viewport still relax smoothly back to zero and are pruned once settled.
    public void EndFrame(float dt, float duration = ShiftDuration)
    {
        if (offsets.Count == 0) return;
        List<string>? done = null;
        foreach (var key in offsets.Keys.ToArray())
        {
            if (touched.Contains(key)) continue;
            var tween = offsets[key];
            tween.Step(0f, dt, duration);
            if (tween.Settled && MathF.Abs(tween.Current) <= 0.001f) (done ??= []).Add(key);
            else offsets[key] = tween;
        }
        if (done != null)
            foreach (var key in done) offsets.Remove(key);
    }

    public float StepLine(float targetY, bool active, float dt, float duration = SlotDuration)
    {
        if (!active)
        {
            lineActive = false;
            lineTween.Clear();
            return targetY;
        }
        if (!lineActive)
        {
            lineActive = true;
            lineTween.Snap(targetY);
            return targetY;
        }
        return lineTween.Step(targetY, dt, duration);
    }

    public float StepTail(float targetTail, float dt, float duration = ShiftDuration) =>
        tailTween.Step(Math.Max(0f, targetTail), dt, duration);

    public void SnapTail(float value) => tailTween.Snap(Math.Max(0f, value));

    /// <summary>
    /// Preserves every row's current visual position across a commit so reordered or shifted rows never jump.
    /// </summary>
    public void Rebase(IReadOnlyList<string> oldKeys, IReadOnlyList<string> newKeys, float stride,
        string? droppedKey = null, float? droppedInitialOffset = null)
    {
        var oldIndex = new Dictionary<string, int>(oldKeys.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < oldKeys.Count; i++) oldIndex.TryAdd(oldKeys[i], i);
        var next = new Dictionary<string, BezierTween>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < newKeys.Count; i++)
        {
            var key = newKeys[i];
            if (droppedKey != null && string.Equals(key, droppedKey, StringComparison.OrdinalIgnoreCase))
            {
                if (droppedInitialOffset is float init && MathF.Abs(init) > 0.001f)
                {
                    var t = new BezierTween();
                    t.ResetFrom(Math.Clamp(init, -stride * 1.5f, stride * 1.5f), 0f, ShiftDuration);
                    next[key] = t;
                }
                continue;
            }
            if (!oldIndex.TryGetValue(key, out var prev)) continue;
            var oldOffset = offsets.TryGetValue(key, out var existing) ? existing.Current : 0f;
            var adjusted = (prev - i) * stride + oldOffset;
            if (MathF.Abs(adjusted) > 0.001f)
            {
                var t = new BezierTween();
                t.ResetFrom(adjusted, 0f, ShiftDuration);
                next[key] = t;
            }
        }
        offsets.Clear();
        foreach (var (key, value) in next) offsets[key] = value;
        lineActive = false;
        lineTween.Clear();
    }

    public void Reset()
    {
        offsets.Clear();
        touched.Clear();
        lineActive = false;
        lineTween.Clear();
        tailTween.Snap(0f);
    }
}
