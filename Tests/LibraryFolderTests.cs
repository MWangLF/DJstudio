using System.Numerics;
using DJstudio.Core.Sources;

internal static class LibraryFolderTests
{
    public static void Check(string temp)
    {
        var root = Directory.CreateDirectory(Path.Combine(temp, "library")).FullName;
        var a = Path.Combine(root, "one", "Mix");
        var b = Path.Combine(root, "two", "Mix");
        var sibling = a + "2";
        var storage = Path.Combine(a, "Saved");
        var gd = MusicStorage.DownloadDirectory(storage, true);
        var other = MusicStorage.DownloadDirectory(storage, false);
        string Song(string folder, string title)
        {
            var path = Path.Combine(Directory.CreateDirectory(folder).FullName, title + ".mp3");
            File.WriteAllBytes(path, [1]);
            return path;
        }
        var first = Song(a, "One");
        var nested = Song(Path.Combine(a, "Sub"), "Nested");
        var second = Song(b, "Two");
        var third = Song(sibling, "Three");
        var single = Song(root, "Single");
        var saved = Song(gd, "Saved");
        var custom = Song(other, "Custom");
        string[] folders = [a, b, sibling, a + Path.DirectorySeparatorChar];
        string[] files = [first, single];
        var views = new LibraryFolders(folders, files, storage);
        var local = new LocalTrackSource();
        Require(local.Reload(files, folders, storage, default) == 0, "library reload");
        var all = local.SearchAsync("", default).Result;
        Require(all.Count == 7 && views.Groups.Length == 7, "no duplicate groups or files");
        Require(views.Groups[views.IndexOf(a)].Name != views.Groups[views.IndexOf(b)].Name, "duplicate folder names");
        Require(views.IndexOf("missing") == views.IndexOf(LibraryFolders.All), "unknown group fallback");
        void Expect(string key, params string[] paths) => Require(views.Filter(all, views.IndexOf(key)).Select(t => t.Id)
            .Order().SequenceEqual(paths.Order()), "incorrect contents of " + key);
        Expect(a, first, nested);
        Expect(b, second);
        Expect(sibling, third);
        Expect(LibraryFolders.Singles, first, single);
        Expect(LibraryFolders.Gd, saved);
        Expect(LibraryFolders.Other, custom);
        Require(views.Filter(local.SearchAsync("Nested", default).Result, views.IndexOf(a)).Single().Id == nested, "filtered folder");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { local.Reload(files, [], "", cancelled.Token); throw new Exception("cancelled reload completed"); }
            catch (OperationCanceledException) { }
        }
        Require(local.SearchAsync("", default).Result.Count == 7, "cancelled reload kept old catalog");
        local.Reload([single], [b], storage, default);
        Require(local.SearchAsync("", default).Result.Count == 4, "download directories restored independently");
        local.Reload([single], [b], Path.Combine(root, "New"), default);
        Require(local.SearchAsync("", default).Result.Count == 2 && File.Exists(saved) && File.Exists(custom), "storage change keeps old files");
        Console.WriteLine("PASS: folder switching, nested roots, duplicate names, separate downloads, refresh and cancellation");

        string[] original = ["A.mp3", "hidden.ogg", "B.mp3", "C.mp3"];
        var moved = TrackOrdering.Move(original, "C.mp3", "a.mp3", false, ".mp3")!;
        Require(moved.SequenceEqual(["C.mp3", "hidden.ogg", "A.mp3", "B.mp3"]), "filtered move preserves hidden slots");
        Require(TrackOrdering.Move(moved, "C.mp3", "B.mp3", true, ".mp3")!.SequenceEqual(original), "insert after last");
        Require(TrackOrdering.Move(moved, "C.mp3", "missing", true) == null, "missing drop target");
        Require(TrackOrdering.Move(moved, "C.mp3", "A.mp3", false, ".mp3") == null, "no-op drop");
        string[] refreshed = ["A.mp3", "C.mp3", "D.mp3"];
        Require(TrackOrdering.Apply(refreshed, moved, x => x).SequenceEqual(["C.mp3", "A.mp3", "D.mp3"]), "restore manual order on refresh");
        Require(TrackOrdering.Apply(refreshed, moved, x => x, true).SequenceEqual(["D.mp3", "C.mp3", "A.mp3"]) && refreshed[0] == "A.mp3", "recent order leaves LRU untouched");

        var anim = new ListDragAnimation();
        const float stride = 40f;
        Require(ListDragAnimation.ComputeSortSlot(-10f, stride, 4) == 0 && ListDragAnimation.ComputeSortSlot(55f, stride, 4) == 1 &&
            ListDragAnimation.ComputeSortSlot(999f, stride, 4) == 3, "sort slot clamping");
        Require(ListDragAnimation.ComputeInsertSlot(5f, stride, 3) == 0 && ListDragAnimation.ComputeInsertSlot(25f, stride, 3) == 1 &&
            ListDragAnimation.ComputeInsertSlot(150f, stride, 3) == 3, "insert slot boundaries");
        Require(ListDragAnimation.TargetOffset(1, 0, 2, stride) == -stride && ListDragAnimation.TargetOffset(2, 0, 2, stride) == -stride &&
            ListDragAnimation.TargetOffset(3, 0, 2, stride) == 0f, "downward shift targets");
        Require(ListDragAnimation.TargetOffset(0, 2, 0, stride) == stride && ListDragAnimation.TargetOffset(1, 2, 0, stride) == stride &&
            ListDragAnimation.TargetOffset(2, 2, 0, stride) == 0f, "upward shift targets");
        Require(ListDragAnimation.TargetOffset(0, null, 1, stride) == 0f && ListDragAnimation.TargetOffset(1, null, 1, stride) == stride &&
            ListDragAnimation.TargetOffset(2, null, 1, stride) == stride, "cross-list insert shift targets");

        // Verify cubic-Bezier easing properties: fast-out slow-in (strictly monotonic, > linear at midpoint).
        Require(MotionCurve.EaseOut(0f) == 0f && MotionCurve.EaseOut(1f) == 1f &&
            MotionCurve.EaseOut(0.25f) > 0.45f && MotionCurve.EaseOut(0.5f) > 0.78f &&
            MotionCurve.EaseStandard(0.5f) > 0.75f && MotionCurve.EaseOut(0.25f) < MotionCurve.EaseOut(0.5f),
            "cubic-Bezier curves are monotonic and snappy fast-out slow-in");

        // Verify Bezier row shift decelerates smoothly (first half covers more distance than second half) and rebases with zero jump.
        anim.BeginFrame();
        var s1 = anim.StepItem("B", -stride, ListDragAnimation.ShiftDuration * 0.5f);
        var s2 = anim.StepItem("C", -stride, ListDragAnimation.ShiftDuration * 0.5f);
        anim.EndFrame(ListDragAnimation.ShiftDuration * 0.5f);
        Require(s1 < -stride * 0.75f && s1 > -stride && MathF.Abs(s1 - s2) < 1e-4f, "Bezier shift fast-out in first half");
        var visualB = 1 * stride + s1;
        var visualC = 2 * stride + s2;
        anim.Rebase(["A", "B", "C"], ["B", "C", "A"], stride, "A", 12f);
        anim.BeginFrame();
        var afterB = anim.StepItem("B", 0f, 0f);
        var afterC = anim.StepItem("C", 0f, 0f);
        var afterA = anim.StepItem("A", 0f, 0f);
        anim.EndFrame(0f);
        Require(MathF.Abs(0 * stride + afterB - visualB) < 1e-4f && MathF.Abs(1 * stride + afterC - visualC) < 1e-4f &&
            MathF.Abs(afterA - 12f) < 1e-4f, "zero-jump rebase preserves visual coordinates");
        for (var k = 0; k < 15; k++)
        {
            anim.BeginFrame();
            anim.EndFrame(0.02f);
        }
        Require(!anim.HasActiveOffsets, "settled offsets are pruned");
        var l0 = anim.StepLine(60f, true, 0.02f);
        var l1 = anim.StepLine(100f, true, ListDragAnimation.SlotDuration * 0.5f);
        Require(MathF.Abs(l0 - 60f) < 1e-4f && l1 > 90f && l1 < 100f, "Bezier insertion slot eases smoothly");

        // Verify drag bubble pickup with hovered tooltip merge: tooltip morphs into bubble while row border snaps onto it.
        var bubble = new DragBubbleAnimation();
        var originRect = new RectF(new(100, 50), new(500, 83));
        var tooltipRect = new RectF(new(250, 92), new(530, 146));
        var bubbleRect = new RectF(new(240, 120), new(420, 154));
        var dropRect = new RectF(new(100, 130), new(500, 163));
        bubble.BeginPickup(originRect, 5f, "Song", "调整顺序", tooltipRect, 5f, "Song\n右键操作");
        bubble.UpdateHolding(bubbleRect, 17f, "调整顺序", DragBubbleAnimation.PickupDuration * 0.06f);
        var fFade = bubble.Evaluate();
        Require(fFade.Active && fFade.HasTooltip && fFade.Rect == originRect && fFade.BorderAlpha > 0.35f &&
            fFade.TooltipRect.Size.X < tooltipRect.Size.X && fFade.TooltipTextAlpha > 0.4f && fFade.ContentAlpha == 0f,
            "pickup morphs tooltip immediately while fading in original row border");
        bubble.UpdateHolding(bubbleRect, 17f, "调整顺序", DragBubbleAnimation.PickupDuration * 0.44f); // total 0.50
        var fMid = bubble.Evaluate();
        Require(fMid.HasTooltip && fMid.Rect.Size.X < originRect.Size.X && fMid.Rect.Size.X > bubbleRect.Size.X &&
            fMid.TooltipRect.Size.X > bubbleRect.Size.X && fMid.TooltipRect.Size.X < tooltipRect.Size.X &&
            fMid.TooltipTextAlpha == 0f && fMid.ContentAlpha > 0f,
            "tooltip carrier and original row border converge simultaneously toward floating bubble");
        bubble.UpdateHolding(bubbleRect, 17f, "调整顺序", DragBubbleAnimation.PickupDuration);
        var fHeld = bubble.Evaluate();
        Require(bubble.CurrentPhase == DragBubbleAnimation.Phase.Holding && !fHeld.HasTooltip && fHeld.Rect == bubbleRect,
            "merged pickup settles seamlessly into holding bubble");

        // Verify drag bubble width animates smoothly via cubic Bezier when badge length changes.
        var widerBubble = new RectF(bubbleRect.Min, new(bubbleRect.Min.X + 250f, bubbleRect.Max.Y));
        bubble.UpdateHolding(widerBubble, 17f, "插到第 10 位", DragBubbleAnimation.ResizeDuration * 0.35f);
        var fGrow = bubble.Evaluate();
        Require(fGrow.Rect.Size.X > bubbleRect.Size.X && fGrow.Rect.Size.X < 250f && MathF.Abs(fGrow.Rect.Min.X - bubbleRect.Min.X) < 1e-3f,
            "bubble width eases smoothly instead of snapping when badge grows");
        bubble.UpdateHolding(widerBubble, 17f, "插到第 10 位", DragBubbleAnimation.ResizeDuration);
        Require(MathF.Abs(bubble.Evaluate().Rect.Size.X - 250f) < 1e-2f, "bubble width settles to target");
        var flippedBubble = new RectF(new(700f, 120f), new(880f, 154f));
        bubble.UpdateHolding(flippedBubble, 17f, "拖动中", DragBubbleAnimation.ResizeDuration * 0.35f, alignRight: true);
        var fShrinkRight = bubble.Evaluate();
        Require(fShrinkRight.Rect.Size.X < 250f && fShrinkRight.Rect.Size.X > 180f && MathF.Abs(fShrinkRight.Rect.Max.X - 880f) < 1e-3f,
            "right-aligned flipped bubble keeps cursor-side edge anchored while resizing");

        bubble.BeginDrop(dropRect, 5f);
        bubble.StepDrop(DragBubbleAnimation.DropDuration * 0.35f);
        var dMid = bubble.Evaluate();
        Require(dMid.Active && dMid.Rect.Size.X > bubbleRect.Size.X && dMid.Rect.Size.X < dropRect.Size.X &&
            dMid.Rounding < 17f && MathF.Abs(dMid.BorderAlpha - 1f) < 1e-3f,
            "drop smoothly expands bubble back toward target row border");
        bubble.StepDrop(DragBubbleAnimation.DropDuration * 0.45f); // total 0.80 => fading out while nearly settled
        var dFade = bubble.Evaluate();
        Require(dFade.Active && dFade.BorderAlpha > 0f && dFade.BorderAlpha < 0.8f && dFade.Rect.Size.X > 380f,
            "drop blends fade-out smoothly as border finishes expanding");
        bubble.StepDrop(DragBubbleAnimation.DropDuration * 0.30f);
        Require(!bubble.Active, "drop returns to idle");

        // Verify Bezier collapsible section expand/collapse (smooth non-vanishing close) and zero-jump reversal.
        var section = new CollapsibleSectionAnimation();
        Require(section.Step(false, 0.016f) == SectionRenderMode.Hidden, "closed section stays hidden");
        Require(section.Step(true, CollapsibleSectionAnimation.Duration * 0.5f) == SectionRenderMode.Animating, "opening section animates");
        section.RecordHeight(200f);
        var halfHeight = section.VisibleHeight;
        Require(halfHeight > 110f && halfHeight < 195f && section.ContentAlpha > 0.9f, "Bezier section expands briskly with crisp content");
        Require(section.Step(false, CollapsibleSectionAnimation.Duration * 0.25f) == SectionRenderMode.Animating &&
            section.VisibleHeight < halfHeight, "reversing collapse continues smoothly from current progress");
        Require(section.Step(false, CollapsibleSectionAnimation.Duration) == SectionRenderMode.Hidden, "collapsed section hides cleanly");
        Require(section.Step(true, CollapsibleSectionAnimation.Duration) == SectionRenderMode.Expanded, "fully opened section becomes expanded");
        // Closing from fully expanded must shrink smoothly without dropping below 80% height or fading out on frame 1.
        Require(section.Step(false, 1f / 60f) == SectionRenderMode.Animating &&
            section.VisibleHeight > 170f && section.VisibleHeight < 200f && MathF.Abs(section.ContentAlpha - 1f) < 1e-3f,
            "closing frame 1 preserves crisp visibility and smooth start");
        var closeMid = section.Step(false, CollapsibleSectionAnimation.Duration * 0.35f);
        Require(closeMid == SectionRenderMode.Animating && section.VisibleHeight > 30f && section.VisibleHeight < 140f,
            "closing mid-flight visibly shrinks height");
        Require(section.Step(false, CollapsibleSectionAnimation.Duration) == SectionRenderMode.Hidden, "closing finishes cleanly");

        // Verify ComboPopupAnimation auto direction (upward near bottom, downward with room) and smooth open/close.
        var combo = new ComboPopupAnimation();
        var anchorBottom = new RectF(new(700, 960), new(818, 988));
        combo.Open(anchorBottom, 110f, 1000f);
        Require(combo.IsOpen && combo.OpeningUpward, "near-bottom combo opens upward");
        Require(combo.Step(ComboPopupAnimation.OpenDuration * 0.5f) && combo.Progress > 0.75f && combo.Progress < 1f,
            "combo open eases quickly via cubic Bezier");
        var popUp = combo.CurrentPopupRect(118f, 1600f, 3f);
        Require(MathF.Abs(popUp.Max.Y - (anchorBottom.Min.Y - 3f)) < 1e-2f, "upward combo anchors to trigger top edge");
        combo.Step(ComboPopupAnimation.OpenDuration);
        combo.Close();
        Require(combo.Step(1f / 60f) && combo.Progress > 0.85f && combo.Progress < 1f && MathF.Abs(combo.Alpha - 1f) < 1e-3f,
            "combo close starts smoothly without instant vanish");
        Require(!combo.Step(ComboPopupAnimation.CloseDuration) && !combo.Visible, "combo close settles cleanly");

        var anchorTop = new RectF(new(700, 200), new(818, 228));
        combo.Open(anchorTop, 110f, 1000f);
        Require(!combo.OpeningUpward && combo.Step(ComboPopupAnimation.OpenDuration), "combo with space below opens downward");
        var popDown = combo.CurrentPopupRect(118f, 1600f, 3f);
        Require(MathF.Abs(popDown.Min.Y - (anchorTop.Max.Y + 3f)) < 1e-2f, "downward combo anchors to trigger bottom edge");
        combo.ScrollY = 48f;
        combo.Cancel();
        Require(combo.ScrollY == 0f && !combo.Visible, "combo cancel resets scroll offset and closes immediately");
        var anchorTight = new RectF(new(700, 140), new(818, 168));
        combo.Open(anchorTight, 200f, 240f);
        Require(combo.OpeningUpward, "tight screen opens toward roomier side above");
        combo.Open(new(new(700, 60), new(818, 88)), 200f, 240f);
        Require(!combo.OpeningUpward, "tight screen opens toward roomier side below");

        // Verify main <-> mini window Bezier transition and mid-flight reversal.
        var winTrans = new WindowModeTransition();
        var mainRect = new RectF(new(200, 100), new(1088, 670));
        var miniRect = WindowModeTransition.DefaultMiniRect(mainRect, new(440, 82), new(1920, 1080));
        Require(MathF.Abs(miniRect.Size.X - 440f) < 1e-3f && MathF.Abs(miniRect.Max.Y - mainRect.Max.Y) < 1e-3f,
            "default mini rect aligns to main bottom strip");
        winTrans.Start(WindowModeTransition.Target.Mini, mainRect, miniRect);
        Require(MathF.Abs(winTrans.MainContentAlpha - 1f) < 1e-4f, "main content starts fully visible when shrinking to mini");
        Require(!winTrans.Step(WindowModeTransition.Duration * 0.15f), "window transition early shrink");
        var earlyShrinkAlpha = winTrans.MainContentAlpha;
        Require(earlyShrinkAlpha > 0.05f && earlyShrinkAlpha < 0.95f, "main content fades out during shrink");
        Require(!winTrans.Step(WindowModeTransition.Duration * 0.35f), "window transition mid-flight");
        var midWin = winTrans.CurrentRect;
        var midBlend = winTrans.MiniBlend;
        var midAlpha = winTrans.MainContentAlpha;
        Require(midBlend > 0.75f && midBlend < 1f && midWin.Size.X < (888f + 440f) * 0.5f && midAlpha < earlyShrinkAlpha,
            "window transition eases quickly via cubic Bezier while fading content out");
        winTrans.Start(WindowModeTransition.Target.Main, miniRect, mainRect);
        Require(MathF.Abs(winTrans.CurrentRect.Size.X - midWin.Size.X) < 1e-2f &&
            MathF.Abs(winTrans.MiniBlend - midBlend) < 1e-4f &&
            MathF.Abs(winTrans.MainContentAlpha - midAlpha) < 1e-4f,
            "reversing window transition preserves exact visual rect, shared-element blend and content alpha");
        Require(!winTrans.Step(WindowModeTransition.Duration * 0.45f), "expanding window transition mid-flight");
        Require(winTrans.MainContentAlpha > midAlpha && winTrans.MainContentAlpha < 1f,
            "main content fades in smoothly while expanding back to main");
        Require(winTrans.Step(WindowModeTransition.Duration) && !winTrans.Active &&
            winTrans.CompletedTarget == WindowModeTransition.Target.Main &&
            MathF.Abs(winTrans.MainContentAlpha - 1f) < 1e-4f,
            "reversed window transition completes into main target at full content alpha");

        // Verify unified SecondaryOverlayAnimation: cursor positioning, tooltip open/resize/close, tooltip->menu morph, mutual exclusion.
        var overlay = new SecondaryOverlayAnimation();
        var cursor = new System.Numerics.Vector2(400f, 300f);
        var display = new System.Numerics.Vector2(1920f, 1080f);
        var tipTarget = SecondaryOverlayAnimation.PositionNearCursor(cursor, new(220f, 54f), display);
        var menuTarget = SecondaryOverlayAnimation.PositionNearCursor(cursor, new(200f, 190f), display);
        Require(tipTarget.Min == menuTarget.Min && tipTarget.Min == new System.Numerics.Vector2(412f, 310f),
            "tooltip and context menu share unified cursor-relative origin");
        var edgeRect = SecondaryOverlayAnimation.PositionNearCursor(new(1880f, 1040f), new(220f, 120f), display);
        Require(edgeRect.Max.X <= display.X - 6f && edgeRect.Max.Y <= display.Y - 6f,
            "cursor positioning flips and clamps inside viewport edges");

        overlay.ShowTooltip(tipTarget, SecondaryOverlayAnimation.TooltipOpenDuration * 0.4f);
        var tipOpening = overlay.CurrentFrame;
        Require(tipOpening.Visible && tipOpening.Kind == SecondaryOverlayKind.Tooltip && tipOpening.BgAlpha > 0f && tipOpening.Rect.Size.Y < tipTarget.Size.Y,
            "tooltip opens smoothly via cubic Bezier");
        overlay.ShowTooltip(tipTarget, SecondaryOverlayAnimation.TooltipOpenDuration);
        var tipOpen = overlay.CurrentFrame;
        Require(MathF.Abs(tipOpen.BgAlpha - 1f) < 1e-3f && MathF.Abs(tipOpen.Rect.Size.X - 220f) < 1e-2f, "tooltip settles at target size");

        // Morph active hover tooltip directly into right-click context menu.
        overlay.OpenContextMenu(menuTarget);
        overlay.StepContextMenu(SecondaryOverlayAnimation.MorphDuration * 0.45f);
        var morphMid = overlay.CurrentFrame;
        Require(morphMid.Visible && morphMid.Kind == SecondaryOverlayKind.ContextMenu && morphMid.Morphing &&
            morphMid.Rect.Size.Y > tipTarget.Size.Y && morphMid.Rect.Size.Y < menuTarget.Size.Y &&
            morphMid.BgAlpha > 0.9f && morphMid.MenuAlpha > 0f && morphMid.MenuInteractive,
            "tooltip morphs smoothly into context menu without blinking");
        // Mutual exclusion: tooltip request while menu is open must be ignored.
        overlay.ShowTooltip(tipTarget, 0.016f);
        Require(overlay.Kind == SecondaryOverlayKind.ContextMenu && overlay.IsContextMenuOpen,
            "tooltip cannot override an open context menu");
        overlay.StepContextMenu(SecondaryOverlayAnimation.MorphDuration);
        var menuSettled = overlay.CurrentFrame;
        Require(!menuSettled.Morphing && MathF.Abs(menuSettled.Rect.Size.Y - menuTarget.Size.Y) < 1e-2f &&
            menuSettled.TooltipAlpha == 0f && MathF.Abs(menuSettled.MenuAlpha - 1f) < 1e-3f,
            "morphed context menu settles cleanly");
        overlay.CloseContextMenu();
        overlay.StepContextMenu(1f / 60f);
        var menuClosing = overlay.CurrentFrame;
        Require(menuClosing.Visible && !menuClosing.MenuInteractive && menuClosing.BgAlpha > 0.8f,
            "context menu close starts smoothly without instant vanish");
        // Hovering an item while context menu is closing must morph smoothly back into tooltip.
        var nextTipTarget = SecondaryOverlayAnimation.PositionNearCursor(new(460f, 340f), new(240f, 54f), display);
        overlay.ShowTooltip(nextTipTarget, SecondaryOverlayAnimation.MorphDuration * 0.45f);
        var backMorph = overlay.CurrentFrame;
        Require(backMorph.Visible && backMorph.Kind == SecondaryOverlayKind.Tooltip && backMorph.Morphing &&
            backMorph.BgAlpha > 0.85f && backMorph.TooltipAlpha > 0f && backMorph.Rect.Size.Y < menuTarget.Size.Y &&
            backMorph.Rect.Size.Y > nextTipTarget.Size.Y,
            "closing context menu morphs smoothly back into incoming hover tooltip");
        overlay.ShowTooltip(nextTipTarget, SecondaryOverlayAnimation.MorphDuration);
        var backSettled = overlay.CurrentFrame;
        Require(!backSettled.Morphing && backSettled.MenuAlpha == 0f && MathF.Abs(backSettled.TooltipAlpha - 1f) < 1e-3f &&
            MathF.Abs(backSettled.Rect.Size.X - nextTipTarget.Size.X) < 1e-2f,
            "context-menu-to-tooltip morph settles cleanly");
        overlay.HideTooltip(SecondaryOverlayAnimation.TooltipCloseDuration * 2f);
        Require(!overlay.Visible && overlay.Kind == SecondaryOverlayKind.None, "tooltip closes cleanly");

        // Verify TooltipCardAnimation: anchored dropdown item hints and menu sub-hints ease open/move/resize/close.
        var cardAnim = new TooltipCardAnimation();
        var cardA = new RectF(new(300f, 400f), new(520f, 444f));
        var cardB = new RectF(new(260f, 430f), new(520f, 496f));
        cardAnim.Show(cardA, TooltipCardAnimation.OpenDuration * 0.15f, smoothPosition: true);
        var cardOpening = cardAnim.CurrentFrame;
        Require(cardOpening.Visible && cardOpening.BgAlpha > 0f && cardOpening.BgAlpha < 1f &&
            MathF.Abs(cardOpening.Rect.Min.X - cardA.Min.X) < 1e-3f && cardOpening.Rect.Size.Y < cardA.Size.Y,
            "TooltipCardAnimation snaps initial origin and fades/scales in without flying from zero");
        cardAnim.Show(cardA, TooltipCardAnimation.OpenDuration, smoothPosition: true);
        var cardSettledA = cardAnim.CurrentFrame;
        Require(MathF.Abs(cardSettledA.BgAlpha - 1f) < 1e-3f && MathF.Abs(cardSettledA.Rect.Size.X - cardA.Size.X) < 1e-2f,
            "TooltipCardAnimation settles cleanly at first item rect");
        cardAnim.Show(cardB, TooltipCardAnimation.TransitionDuration * 0.35f, smoothPosition: true);
        var cardMid = cardAnim.CurrentFrame;
        Require(cardMid.Rect.Min.X < cardA.Min.X && cardMid.Rect.Min.X > cardB.Min.X &&
            cardMid.Rect.Min.Y > cardA.Min.Y && cardMid.Rect.Min.Y < cardB.Min.Y &&
            cardMid.Rect.Size.X > cardA.Size.X && cardMid.Rect.Size.X < cardB.Size.X &&
            cardMid.Rect.Size.Y > cardA.Size.Y && cardMid.Rect.Size.Y < cardB.Size.Y,
            "TooltipCardAnimation eases both position and size smoothly between sibling options");
        cardAnim.Show(cardB, TooltipCardAnimation.TransitionDuration, smoothPosition: true);
        var cardSettledB = cardAnim.CurrentFrame;
        Require(MathF.Abs(cardSettledB.Rect.Min.Y - cardB.Min.Y) < 1e-2f &&
            MathF.Abs(cardSettledB.Rect.Size.Y - cardB.Size.Y) < 1e-2f,
            "TooltipCardAnimation settles at next item rect");
        cardAnim.Show(cardA, TooltipCardAnimation.TransitionDuration * 0.35f, smoothPosition: false);
        var cardCursorMode = cardAnim.CurrentFrame;
        Require(MathF.Abs(cardCursorMode.Rect.Min.X - cardA.Min.X) < 1e-2f &&
            cardCursorMode.Rect.Size.Y < cardB.Size.Y && cardCursorMode.Rect.Size.Y > cardA.Size.Y,
            "TooltipCardAnimation with smoothPosition=false tracks cursor instantly while easing size");
        cardAnim.Hide(TooltipCardAnimation.CloseDuration * 0.4f);
        var cardClosing = cardAnim.CurrentFrame;
        Require(cardClosing.Visible && !cardAnim.IsOpen && cardClosing.BgAlpha > 0f && cardClosing.BgAlpha < 1f,
            "TooltipCardAnimation fades out smoothly on Hide");
        cardAnim.Hide(TooltipCardAnimation.CloseDuration * 2f);
        Require(!cardAnim.Visible, "TooltipCardAnimation finishes hiding cleanly");

        Console.WriteLine("PASS: manual ordering, filtered moves, refresh, cubic-Bezier drag/bubble/section/overlay/window animations and zero-jump rebase");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception("Library folders: " + message);
    }
}
