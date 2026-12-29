using System;
using System.Linq;
using Twtl.Core;

internal static partial class Program
{
    private static void RunMarkingTests()
    {
        Test("only parallel dividers flanking the shared lane qualify", () =>
        {
            foreach (float width in new[] { 3f, 4f })
            {
                float side = width / 2;
                Assert(LanePaint.IsDivider(width, side + .34f, .25f, -1));
                Assert(LanePaint.IsDivider(width, side, .75f, .98f));
                Assert(!LanePaint.IsDivider(width, side, 1, 1));
                Assert(!LanePaint.IsDivider(width, side, .5f, 0));
                Assert(!LanePaint.IsDivider(width, side + 3, .5f, 1));
            }
        });
        Test("through arrows change only on the verified side and end of a pocket", () =>
        {
            foreach (bool left in new[] { false, true })
            foreach (bool start in new[] { false, true })
            {
                float dir = start ? -1 : 1;
                float side = left ? -3 * dir : 3 * dir;
                float at = start ? 8 : 92;
                Assert(LanePaint.IsThroughArrow(left, start, !start, 3, dir, side, at, 100, 30));
                Assert(!LanePaint.IsThroughArrow(left, !start, start, 3, dir, side, at, 100, 30));
                Assert(!LanePaint.IsThroughArrow(left, true, true, 3, dir, -side, at, 100, 30));
                Assert(!LanePaint.IsThroughArrow(left, true, true, 4, dir, 0, at, 100, 30));
                Assert(!LanePaint.IsThroughArrow(left, true, true, 4, dir, side, 50, 100, 30));
            }
        });
        Test("paint follows both road widths with the dashes on the inside", () =>
        {
            var marks = LanePaint.Plan(120, 30, true, true, false);
            foreach (var line in marks.Where(x => x.Kind != PaintKind.TurnArrow))
            {
                float inset = line.Kind == PaintKind.Dash ? .46f : 0;
                Assert(line.LineOffset(3) == line.Side * (1.5f - inset));
                Assert(line.LineOffset(4) == line.Side * (2f - inset));
                Throws<ArgumentOutOfRangeException>(() => line.LineOffset(0));
            }
        });
        Test("a turn pocket opens beside the hatched taper and mirrors at both ends", () =>
        {
            foreach (bool left in new[] { false, true })
            foreach (float width in new[] { 3f, 4f })
            {
                var lines = LanePaint.Plan(120, 30, true, true, left)
                    .Where(p => p.Kind == PaintKind.Solid && !p.Yellow).OrderBy(p => p.From).ToList();
                Assert(lines.Count == 2 && lines[0].Side == (left ? 1 : -1));
                Assert(lines[1].Side == -lines[0].Side);
                foreach (var line in lines)
                {
                    Assert(line.StorageLength == 18);
                    Assert(Math.Abs(line.TaperOffset(width, 0) + line.Side * (width / 2 - .36f)) < .001f);
                    Assert(Math.Abs(line.TaperOffset(width, 1) - line.LineOffset(width)) < .001f);
                    Assert(line.Side * line.TaperOffset(width, .25f) < line.Side * line.TaperOffset(width, .75f));
                }
            }
        });
        Test("each pair faces inward across a two metre gap and mirrors with traffic", () =>
        {
            foreach (bool left in new[] { false, true })
            foreach (int length in new[] { 14, 65, 101, 260 })
            {
                var arrows = LanePaint.Plan(length, 30, false, false, left)
                    .Where(p => p.Kind == PaintKind.TurnArrow).ToList();
                Assert(arrows.Count == 2 * Math.Ceiling(length / 100d));
                for (int i = 0; i < arrows.Count; i += 2)
                {
                    var a = arrows[i];
                    var b = arrows[i + 1];
                    Assert(a.From < a.To && b.From > b.To && Math.Abs(b.To - a.To - 2f) < .001f);
                    Assert(a.Side == (left ? 1 : -1) && b.Side == -a.Side);
                }
            }
        });
        Test("shared lane uses outer solid yellow, inner yellow dashes and opposing white arrows", () =>
        {
            var paint = LanePaint.Plan(60, 30, false, false, false).ToList();
            foreach (int side in new[] { -1, 1 })
            {
                var edge = paint.Single(p => p.Side == side && p.Kind == PaintKind.Solid);
                Assert(edge.Yellow && edge.From == 0 && edge.To == 60);
                var dashes = paint.Where(p => p.Side == side && p.Kind == PaintKind.Dash).ToList();
                Assert(dashes.Count == 7 && dashes.All(p => p.Yellow && p.To - p.From == 3));
                Assert(dashes[1].From - dashes[0].To == 6);
                var arrow = paint.Single(p => p.Side == side && p.Kind == PaintKind.TurnArrow);
                Assert(!arrow.Yellow && (arrow.To - arrow.From) * side == -5);
            }
        });
        Test("turn pockets follow actual ends and mirror arrows and separators for left-hand traffic", () =>
        {
            foreach (bool left in new[] { true, false })
            foreach (bool start in new[] { true, false })
            foreach (bool end in new[] { true, false })
            {
                var paint = LanePaint.Plan(100, 30, start, end, left).ToList();
                int forward = left ? 1 : -1;
                var arrows = paint.Where(p => p.Kind == PaintKind.TurnArrow).ToList();
                Assert(arrows.Count == 2 + (start ? 1 : 0) + (end ? 1 : 0));
                Assert(arrows.All(p => Math.Sign(p.To - p.From) * forward == p.Side));
                if (start) Assert(arrows.Single(p => p.To < 30).Side == -forward);
                if (end) Assert(arrows.Single(p => p.To > 70).Side == forward);
                foreach (var line in paint.Where(p => p.Kind != PaintKind.TurnArrow))
                {
                    if (start && line.From < 30)
                        Assert(line.Kind == PaintKind.Solid && line.To == 30 && line.Yellow == (line.Side == -forward));
                    else if (end && line.To > 70)
                        Assert(line.Kind == PaintKind.Solid && line.From == 70 && line.Yellow == (line.Side == forward));
                    else Assert(line.Yellow);
                }
            }
        });
        Test("short pieces never overlap pockets or crop arrow pairs", () =>
        {
            Assert(!LanePaint.Plan(float.NaN, 30, false, false, false).Any());
            for (int length = 1; length <= 75; length++)
            {
                var paint = LanePaint.Plan(length, 30, true, true, false).ToList();
                Assert(paint.All(p => Math.Min(p.From, p.To) >= 0 && Math.Max(p.From, p.To) <= length));
                Assert(paint.Count(p => p.Kind == PaintKind.TurnArrow) == (length < 14 ? 0 : length < 74 ? 2 : 4));
            }
        });
    }
}
