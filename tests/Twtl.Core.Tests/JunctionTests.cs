using System;
using System.Linq;
using Twtl.Core;
using Twtl.Core.Tests.Models;

internal static partial class Program
{
    private static void CheckRouteClosures()
    {
        var changes = new RouteClosures<int>();
        var removed = new[] { 1, 2, 3 };
        var closed = new[] { 3, 4 };
        foreach (int lane in removed) changes.RemoveConnector(lane);
        foreach (int lane in closed) changes.CloseTurn(lane);

        foreach (int current in Enumerable.Range(0, 6))
        foreach (int changing in Enumerable.Range(0, 6))
        foreach (int upcoming in Enumerable.Range(0, 6))
        {
            bool finishing = changes.FinishingClosedTurn(current, changing);
            bool previouslyInvalidated = removed.Any(lane =>
                lane == upcoming && lane != current && lane != changing) ||
                (closed.Contains(upcoming) && !closed.Contains(current) && !closed.Contains(changing));
            Assert(changes.RequiresNewRoute(upcoming, current, changing, finishing) == previouslyInvalidated);
        }
        changes.Clear();
        Assert(changes.IsEmpty && !changes.RequiresNewRoute(3, 0, 0, false));
    }

    private static void RunJunctionTests()
    {
        Test("batched connector removals preserve individual occupancy exemptions", CheckRouteClosures);
        Test("junctions only allow one-way legal turns out of a shared center", () =>
        {
            for (int bits = 0; bits < 16; bits++)
                Assert(TransitCut.AllowsJunctionExit((bits & 1) != 0, (bits & 2) != 0,
                    (bits & 4) != 0, (bits & 8) != 0) == (bits == 9));
        });
        Test("approaching a junction from either interior direction remains legal", () =>
        {
            Assert(TransitCut.EntersFromJunction(0, .15f));
            Assert(TransitCut.EntersFromJunction(1, .85f));
            Assert(!TransitCut.EntersFromJunction(.15f, 0));
            Assert(!TransitCut.EntersFromJunction(.85f, 1));
            Assert(!TransitCut.EntersFromJunction(.25f, .5f));
            Assert(!TransitCut.EntersFromJunction(1, 1));
        });
        Test("saved partial blockages leave driveway spans on either side usable", () =>
        {
            Assert(TransitCut.IsSpanOpen(.2f, .45f, 0, 5));
            Assert(TransitCut.IsSpanOpen(.45f, .2f, 190, 255));
            Assert(TransitCut.IsSpanOpen(0, 1, 255, 0));
            Assert(!TransitCut.IsSpanOpen(.2f, .5f, 77, 90));
            Assert(!TransitCut.IsSpanOpen(.5f, .2f, 77, 90));
            Assert(!TransitCut.IsSpanOpen(.1f, .2f, 51, 90));
            Assert(!TransitCut.IsSpanOpen(.9f, .1f, 0, 255));
            Assert(!TransitCut.IsSpanOpen(float.NaN, .4f, 255, 0));
            Assert(!TransitCut.IsSpanOpen(.4f, .4f, 255, 0));
        });
        Test("reloaded Oakdale driveway turns avoid the saved 130 to 193 blockage", () =>
        {
            // Two 15 m trips observed in opposite directions, in the game's
            // 0..255 blockage coordinates. The lane can be partially closed.
            Assert(TransitCut.IsSpanOpen(35.7f / 255, 81.5f / 255, 130, 193));
            Assert(TransitCut.IsSpanOpen(51.9f / 255, 6.1f / 255, 130, 193));
            Assert(!TransitCut.IsSpanOpen(35.7f / 255, 130f / 255, 130, 193));
            Assert(!TransitCut.IsSpanOpen(205f / 255, 193f / 255, 130, 193));
            Assert(!TransitCut.IsSpanOpen(205f / 255, 81.5f / 255, 130, 193));
        });
        Test("turn pockets follow reversed road pieces and skip the internal seam", () =>
        {
            Assert(TransitCut.JunctionEnd(0, 1, true) == 0);
            Assert(TransitCut.JunctionEnd(1, 0, true) == 1);
            Assert(TransitCut.JunctionEnd(1, 0, false) == 0);
            Assert(TransitCut.JunctionEnd(.5f, 1, false) == 1);
            Assert(TransitCut.JunctionEnd(.5f, 1, true) == -1);
            Assert(TransitCut.JunctionEnd(0, .5f, false) == -1);
        });
        Test("a tanker can approach a van queued at either end of the center", () =>
        {
            foreach (bool start in new[] { false, true })
            {
                float merge = start ? 18 : 82;
                float gap = PocketQueue.Gap(start, merge, start ? 7 : 93);
                Assert(gap == 11);
                float entering = PocketQueue.SpeedLimit(true, gap, 12, 12, 5, 5, 2, 4, 8.33f);
                float merging = PocketQueue.SpeedLimit(true, gap, 12, 0, 5, 5, 2, 4, 8.33f);
                Assert(entering > merging && entering <= 8.33f && merging > 0);
                Assert(PocketQueue.SpeedLimit(true, gap, 12, 0, 5, 5, 2, 4, 1) == 1);
                Assert(PocketQueue.SpeedLimit(false, gap, 12, 12, 5, 5, 2, 4, 8.33f) == 0);
            }
        });
        Test("pocket following stops for a blocked merge or insufficient vehicle storage", () =>
        {
            foreach (float gap in new[] { -2f, 0, 7, float.NaN, float.PositiveInfinity })
                Assert(PocketQueue.SpeedLimit(true, gap, 12, 12, 5, 5, 2, 4, 8) == 0);
            Assert(PocketQueue.SpeedLimit(true, 11, 12, 12, 5, 17, 2, 4, 8) == 0);
            Assert(PocketQueue.SpeedLimit(true, 11, 12, 12, 5, 16, 2, 4, 8) > 0);
            Assert(PocketQueue.SpeedLimit(true, 11, 12, 12, 5, 5, 2, 0, 8) == 0);
        });
        Test("a stopped crossing pair produces one recovery request after sustained mutual waiting", () =>
        {
            var waits = new CrossingWait<int>();
            for (int i = 1; i < 300; i++)
            {
                waits.BeginStep();
                Assert(waits.Record(12, 34, 56, 0, .05f) == (i == CrossingWait<int>.MinimumSteps));
                Assert(!waits.Record(12, 34, 56, 0, 0));
            }
            waits.Clear();
            waits.BeginStep();
            Assert(!waits.Record(12, 34, 56, 0, 0));
        });
        Test("a busy pathfinder can retry a continuous wait without issuing a second successful request", () =>
        {
            var waits = new CrossingWait<int>();
            for (int i = 0; i < CrossingWait<int>.MinimumSteps; i++)
            {
                waits.BeginStep();
                waits.Record(1, 2, 3, 0, 0);
            }
            waits.Retry(1, 2, 3);
            waits.BeginStep();
            Assert(waits.Record(1, 2, 3, 0, 0));
            waits.BeginStep();
            Assert(!waits.Record(1, 2, 3, 0, 0));
        });
        Test("crossing waits cannot carry over between vehicles, routes, movement or missing steps", () =>
        {
            var waits = new CrossingWait<int>();
            for (int i = 0; i < 240; i++)
            {
                waits.BeginStep();
                Assert(!waits.Record(1, 2 + i % 2, 8, 0, 0));
                Assert(!waits.Record(4, 5, 8 + i % 2, 0, 0));
                Assert(!waits.Record(6, 7, 8, 0, i % 100 == 0 ? .2f : 0));
                Assert(!waits.Record(8, 9, 10, float.NaN, 0));
                Assert(!waits.Record(9, 9, 10, 0, 0));
                if (i % 100 != 0) Assert(!waits.Record(10, 11, 12, 0, 0));
            }
        });
        Test("route trace separates junction and through trips from roadside candidates", () =>
        {
            var center = new TraceStep(TraceLaneKind.SharedCenter, 27);
            Assert(RouteTracePolicy.Assess(new[] { center, new TraceStep(TraceLaneKind.Junction, 5, TurnSide.Left) },
                0, Handedness.Right, Options) == TraceResult.JunctionTurn);
            Assert(RouteTracePolicy.Assess(new[] { center, new TraceStep(TraceLaneKind.Ordinary, 27) },
                0, Handedness.Right, Options) == TraceResult.ThroughOrMerge);
            Assert(RouteTracePolicy.Assess(new[] { center, new TraceStep(TraceLaneKind.RoadsideConnection, 3, TurnSide.Left) },
                0, Handedness.Right, Options) == TraceResult.PossibleRoadsideTurn);
            Assert(RouteTracePolicy.Assess(new[] { center, new TraceStep(TraceLaneKind.Parking, 3, TurnSide.Right) },
                0, Handedness.Left, Options) == TraceResult.PossibleRoadsideTurn);
        });
        Test("route trace rejects incomplete, wrong-side and long center travel", () =>
        {
            Assert(RouteTracePolicy.Assess(new[] { new TraceStep(TraceLaneKind.SharedCenter, 27) },
                0, Handedness.Right, Options) == TraceResult.Incomplete);
            Assert(RouteTracePolicy.Assess(new[] { new TraceStep(TraceLaneKind.SharedCenter, 27),
                new TraceStep(TraceLaneKind.RoadsideConnection, 3, TurnSide.Right) },
                0, Handedness.Right, Options) == TraceResult.Incomplete);
            Assert(RouteTracePolicy.Assess(new[] { new TraceStep(TraceLaneKind.SharedCenter, 30),
                new TraceStep(TraceLaneKind.SharedCenter, 25),
                new TraceStep(TraceLaneKind.RoadsideConnection, 3, TurnSide.Left) },
                0, Handedness.Right, Options) == TraceResult.TooLong);
        });
        Test("intersection entry can only point toward its own end of the shared lane", () =>
        {
            Assert(TransitCut.HeadsToJunction(true, .2f, 0));
            Assert(TransitCut.HeadsToJunction(false, .8f, 1));
            Assert(!TransitCut.HeadsToJunction(true, .2f, 1));
            Assert(!TransitCut.HeadsToJunction(false, .8f, 0));
            Assert(!TransitCut.HeadsToJunction(false, .8f, .8f));
        });
        Test("junction-only restriction keeps short entries open without connecting opposite ends", () =>
        {
            foreach (double length in new[] { 45d, 70d, 92d, 184d, 500d })
            foreach (var ends in new[] { (true, false), (false, true), (true, true) })
            {
                Assert(TransitCut.TryJunctionCut(length, 18, ends.Item1, ends.Item2, Array.Empty<Interval>(), out byte lo, out byte hi));
                Assert(lo < hi);
                Assert(ends.Item1 ? length * lo / 255 > 18 : lo == 0);
                Assert(ends.Item2 ? length * (255 - hi) / 255 > 18 : hi == 255);
            }
        });
        Test("junction restriction stays off property routes and cannot cover a short entry", () =>
        {
            var full = new[] { new Interval(18, 166) };
            Assert(!TransitCut.TryJunctionCut(184, 18, true, true, full, out byte lo, out byte hi));
            Assert(lo == 255 && hi == 0);
            Assert(!TransitCut.TryJunctionCut(40, 18, true, true, Array.Empty<Interval>(), out _, out _));
            Assert(!TransitCut.TryJunctionCut(92, 18, false, false, Array.Empty<Interval>(), out _, out _));
            Assert(!TransitCut.TryJunctionCut(double.NaN, 18, true, false, Array.Empty<Interval>(), out _, out _));
        });
        Test("Brookside length leaves all driveway movements and both intersection approaches open", () =>
        {
            var turns = new[] { new Interval(36, 51), new Interval(46, 62), new Interval(120, 136) };
            Assert(TransitCut.TryJunctionCut(184, 18, true, true, turns, out byte lo, out byte hi));
            Assert(lo * 184d / 255 >= 64 && hi * 184d / 255 <= 118 && hi > lo);
            Assert(!TransitCut.TryJunctionCut(184, 18, true, true, turns.Reverse().ToArray(), out _, out _));
        });
        Test("transit cut blocks full center traversal and bounds both end approaches", () =>
        {
            foreach (double length in new[] { 9d, 27d, 104d, 500d })
            {
                var cut = TransitCut.Plan(length, Options);
                Assert(cut.Min > 0 && cut.Max < length && cut.Max > cut.Min);
                Assert(cut.Min <= Options.IntendedDistance && length - cut.Max <= Options.IntendedDistance);
                Assert(Math.Abs(cut.Min - (length - cut.Max)) < 0.00001);
            }
            Throws<ArgumentOutOfRangeException>(() => TransitCut.Plan(0, Options));
        });
    }
}
