using System;
using System.Collections.Generic;
using Twtl.Core;

internal static partial class Program
{
    private static void RunDrivewayTests()
    {
        Test("driveway direction distinguishes crossing turns from near-side traffic in both traffic systems", () =>
        {
            Assert(DrivewayRoute.CrossesCenter(-3, 11, false));
            Assert(DrivewayRoute.CrossesCenter(3, -11, true));
            Assert(!DrivewayRoute.CrossesCenter(-3, -11, false));
            Assert(!DrivewayRoute.CrossesCenter(3, 11, true));
            Assert(!DrivewayRoute.CrossesCenter(0, 11, false));
            Assert(!DrivewayRoute.CrossesCenter(-3, 11, true));
        });
        Test("driveway route only replaces future street and access steps, including one split", () =>
        {
            foreach (bool leaving in new[] { false, true })
            foreach (bool split in new[] { false, true })
            {
                int count = split ? 3 : 2;
                int access = leaving ? 2 : 2 + count - 1;
                Assert(DrivewayRoute.TryWindow(2, 2 + count, access, leaving, split, out int first, out int last));
                Assert(first == 2 && last == 2 + count - 1);
                Assert(!DrivewayRoute.TryWindow(3, 2 + count, access, leaving, split, out _, out _));
                Assert(!DrivewayRoute.TryWindow(2, 1 + count, access, leaving, split, out _, out _));
            }
        });
        Test("arrival and departure are short, oriented and on opposite sides of the same mouth", () =>
        {
            foreach (int direction in new[] { -1, 1 })
            {
                Assert(DrivewayRoute.TrySpan(92, 46, direction, false, 30, out float a, out float b));
                Assert(DrivewayRoute.TrySpan(92, 46, direction, true, 30, out float c, out float d));
                Assert((b - a) * direction > 0 && (d - c) * direction > 0);
                Assert((c - b) * direction > 0);
                Assert(Math.Abs((b - a) * 92 * direction - 15) < .001);
                Assert(Math.Abs((d - c) * 92 * direction - 15) < .001);
                Assert(DrivewayRoute.CanJoin(0, .45f, .2f, a, b, 92, 50, 0, 1, .75f));
                Assert(DrivewayRoute.CanJoin(0, 1, .25f, c, d, 92, 50, .55f, 1, .8f));
            }
        });
        Test("driveway endpoints preserve the property quarter for arrivals and departures", () =>
        {
            Assert(DrivewayRoute.PropertyJoin(false) == .75f);
            Assert(DrivewayRoute.PropertyJoin(true) == .25f);
            foreach (bool leaving in new[] { false, true })
            {
                Assert(DrivewayRoute.CanReplaceSide(0, 1, leaving, .1f, .9f, .4f, .2f, .35f, 92, 50));
                Assert(DrivewayRoute.CanReplaceSide(0, 1, leaving, .1f, .9f, .4f, .8f, .65f, 92, 50));
            }
        });
        Test("driveway endpoints reject consumed, partial and reverse native access", () =>
        {
            foreach (bool leaving in new[] { false, true })
            {
                Assert(!DrivewayRoute.CanReplaceSide(.02f, 1, leaving, 0, 1, .5f, .3f, .45f, 92, 50));
                Assert(!DrivewayRoute.CanReplaceSide(0, .99f, leaving, 0, 1, .5f, .3f, .45f, 92, 50));
                Assert(!DrivewayRoute.CanReplaceSide(1, 0, leaving, 0, 1, .5f, .3f, .45f, 92, 50));
                Assert(!DrivewayRoute.CanReplaceSide(0, 1, leaving, .6f, 1, .5f, .3f, .45f, 92, 50));
                Assert(!DrivewayRoute.CanReplaceSide(0, 1, leaving, 0, 1, .5f, 0, 1, 92, 50));
            }
        });
        Test("driveways near a 184 m road split choose exactly one center piece per direction", () =>
        {
            foreach (bool leaving in new[] { true, false })
            foreach (int direction in new[] { -1, 1 })
            for (int station = 62; station <= 122; station++)
            {
                int accepted = 0;
                foreach (int start in new[] { 0, 92 })
                {
                    if (!DrivewayRoute.TrySpan(92, station - start, direction, leaving, 30,
                        out float a, out float b)) continue;
                    Assert(a > 0 && a < 1 && b > 0 && b < 1 && (b - a) * direction > 0);
                    Assert(Math.Abs(b - a) * 92 <= 15.001);
                    accepted++;
                }
                Assert(accepted == 1, $"station {station}, direction {direction}, departure {leaving}");
            }
        });
        Test("driveway span rejects invalid or unreachable approaches", () =>
        {
            Assert(!DrivewayRoute.TrySpan(24, 18, 1, false, 30, out _, out _));
            Assert(!DrivewayRoute.TrySpan(92, 2, 1, false, 30, out _, out _));
            Assert(!DrivewayRoute.TrySpan(92, 90, 1, true, 30, out _, out _));
            Assert(!DrivewayRoute.TrySpan(92, 30, 0, false, 30, out _, out _));
            Assert(!DrivewayRoute.TrySpan(92, float.NaN, -1, true, 30, out _, out _));
        });
        Test("outside approaches must complete the lane change or pass the entry", () =>
        {
            Assert(!DrivewayRoute.MissedInsideLane(16, 15, false));
            Assert(DrivewayRoute.MissedInsideLane(8, 15, false));
            Assert(!DrivewayRoute.MissedInsideLane(8, 15, true));
            Assert(DrivewayRoute.MissedInsideLane(3, 15, true));
            Assert(DrivewayRoute.MissedInsideLane(0, 0, true));
            Assert(DrivewayRoute.MissedInsideLane(float.NaN, 15, false));
        });
        Test("inside lane requests need advance notice and room in the native queue", () =>
        {
            Assert(DrivewayRoute.CanRequestInside(11, .1f, .6f, 92, false, false));
            Assert(!DrivewayRoute.CanRequestInside(12, .1f, .6f, 92, false, false));
            Assert(!DrivewayRoute.CanRequestInside(3, .5f, .6f, 92, false, false));
            Assert(!DrivewayRoute.CanRequestInside(3, .6f, .1f, 92, false, false));
            Assert(!DrivewayRoute.CanRequestInside(3, .1f, .6f, 92, true, false));
            Assert(!DrivewayRoute.CanRequestInside(3, .1f, .6f, 92, false, true));
        });
        Test("a fast curb lane approach needs time to change lanes before the driveway", () =>
        {
            Assert(!DrivewayRoute.CanRequestInside(6, 0, .5f, 40, false, false, 22.22f));
            Assert(DrivewayRoute.CanRequestInside(6, 0, .5f, 80, false, false, 22.22f));
            Assert(DrivewayRoute.CanRequestInside(6, 0, .5f, 24, false, false, 8f));
            Assert(!DrivewayRoute.CanRequestInside(6, 0, .5f, 24, false, false, float.NaN));
        });
        Test("a van yielding on a 15 m center span can advance while protecting its front", () =>
        {
            float previous = 0;
            for (int i = 0; i <= 150; i++)
            {
                float distance = i * .1f;
                float speed = DrivewayRoute.YieldSpeed(8.33f, distance, 3, 2, 5);
                Assert(speed >= previous && speed <= 8.33f);
                if (distance <= 5) Assert(speed == 0);
                else Assert(speed * .25f + speed * speed / 5 <= distance - 5 + .001f);
                previous = speed;
            }
            Assert(previous > 5);
        });
        Test("yielding keeps game stops, lower speed limits and weaker braking", () =>
        {
            Assert(DrivewayRoute.YieldSpeed(0, 15, 3, 2, 5) == 0);
            Assert(DrivewayRoute.YieldSpeed(2, 15, 3, 2, 5) == 2);
            Assert(DrivewayRoute.YieldSpeed(8, 15, 3, 2, 1) < DrivewayRoute.YieldSpeed(8, 15, 3, 2, 5));
            Assert(DrivewayRoute.YieldSpeed(8, 15, 3, 2, 0) == 0);
            Assert(DrivewayRoute.YieldSpeed(8, float.NaN, 3, 2, 5) == 0);
        });
        Test("merge start only applies to the matching forward street step", () =>
        {
            Assert(DrivewayRoute.MatchesMergeStart(.3f, .3f, 1, true, 255, 0));
            Assert(DrivewayRoute.MatchesMergeStart(.3f, .301f, .6f, true, 180, 205));
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .4f, 1, true, 255, 0));
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .3f, .2f, true, 255, 0));
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .3f, .3f, true, 255, 0));
            Assert(!DrivewayRoute.MatchesMergeStart(float.NaN, .3f, 1, true, 255, 0));
        });
        Test("merge rejects a sibling even with the same join and no blockage", () =>
        {
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .3f, 1, false, 255, 0));
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .301f, .6f, false, 180, 205));
        });
        Test("merge avoids blocked receiving lane spans", () =>
        {
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .3f, 1, true, 65, 85));
            Assert(!DrivewayRoute.MatchesMergeStart(.3f, .3f, 1, true, 160, 180));
            Assert(DrivewayRoute.MatchesMergeStart(.3f, .3f, 1, true, 0, 60));
        });
        Test("merge yields to overlapping bodies and fast approaching traffic until a gap opens", () =>
        {
            Assert(!DrivewayRoute.MergeGap(-4, 6, 0, 2, 1.5f));
            Assert(!DrivewayRoute.MergeGap(-38, -20, 15, 2, 1.5f));
            Assert(DrivewayRoute.MergeGap(-38, -20, 2, 2, 1.5f));
            Assert(!DrivewayRoute.MergeGap(-2, 20, 20, 2, 1.5f));
            Assert(DrivewayRoute.MergeGap(15, 29, 0, 2, 1.5f));
            Assert(!DrivewayRoute.MergeGap(10, 5, 0, 2, 1.5f));
            Assert(!DrivewayRoute.MergeGap(-100, -70, float.NaN, 2, 1.5f));
        });
        Test("driveway approach measures to the branch on a long road", () =>
        {
            Assert(Math.Abs(DrivewayRoute.DistanceToEntry(.2f, .3f, 200) - 20) < .001);
            Assert(DrivewayRoute.DistanceToEntry(.1f, .6f, 200) > 50);
            Assert(DrivewayRoute.DistanceToEntry(.3f, .3f, 200) == 0);
            Assert(float.IsPositiveInfinity(DrivewayRoute.DistanceToEntry(.4f, .3f, 200)));
            Assert(float.IsPositiveInfinity(DrivewayRoute.DistanceToEntry(float.NaN, .3f, 200)));
        });
        Test("driveway route can move either direction on the center and preserve a partial destination", () =>
        {
            Assert(DrivewayRoute.CanJoin(.1f, .7f, .5f, .2f, .35f, 100, 50, 0, .4f, .1f));
            Assert(DrivewayRoute.CanJoin(.1f, .7f, .5f, .35f, .2f, 100, 50, 0, .4f, .1f));
        });
        Test("driveway route rejects late entries, reversed approaches, and access already past the join", () =>
        {
            Assert(!DrivewayRoute.CanJoin(.6f, .7f, .5f, .2f, .35f, 100, 50, 0, 1, .1f));
            Assert(!DrivewayRoute.CanJoin(.7f, 0, .5f, .2f, .35f, 100, 50, 0, 1, .1f));
            Assert(!DrivewayRoute.CanJoin(0, .4f, .5f, .2f, .35f, 100, 50, 0, 1, .1f));
            Assert(!DrivewayRoute.CanJoin(0, .7f, .5f, .2f, .35f, 100, 50, .1f, 1, .1f));
            Assert(!DrivewayRoute.CanJoin(0, .7f, .5f, .2f, .35f, 100, 50, 0, .05f, .1f));
        });
        Test("driveway route rejects excessive, degenerate or invalid center travel", () =>
        {
            foreach (float end in new[] { .2f, .8f, float.NaN, -.1f, 1.01f })
                Assert(!DrivewayRoute.CanJoin(0, .7f, .5f, .2f, end, 100, 50, 0, 1, .1f));
        });
        Test("turn substitution stays on the same receiving road", () =>
        {
            Assert(TransitCut.SameTurnDestination(true, 1, 2, 2));
            Assert(TransitCut.SameTurnDestination(false, 1, 2, 2));
            Assert(!TransitCut.SameTurnDestination(false, 1, 2, 3));
            Assert(!TransitCut.SameTurnDestination(false, 1, 1, 1));
            Assert(!TransitCut.SameTurnDestination(true, 1, 1, 1));
            Assert(!TransitCut.SameTurnDestination(false, 1, 0, 0));
        });
        Test("opposing driveway lookup considers only the access passed before the turn", () =>
        {
            var mouths = new List<float> { 12, 37, 74 };
            Assert(DrivewayRoute.PreviousAccess(mouths, 50, 1) == 13);
            Assert(DrivewayRoute.PreviousAccess(mouths, 50, -1) == 24);
            Assert(float.IsPositiveInfinity(DrivewayRoute.PreviousAccess(mouths, 8, 1)));
            Assert(float.IsPositiveInfinity(DrivewayRoute.PreviousAccess(mouths, 80, -1)));
        });
        Test("staggered driveways delay entry in both directions without extending a short run", () =>
        {
            Assert(Math.Abs(DrivewayRoute.LaterEntry(.3f, .45f, 100, 20) - .39f) < .001f);
            Assert(Math.Abs(DrivewayRoute.LaterEntry(.7f, .55f, 100, 20) - .61f) < .001f);
            Assert(DrivewayRoute.LaterEntry(.3f, .45f, 100, float.PositiveInfinity) == .3f);
            Assert(DrivewayRoute.LaterEntry(.3f, .35f, 100, 12) == .3f);
            Assert(DrivewayRoute.LaterEntry(.3f, .45f, 100, 40) == .3f);
        });
        Test("missed driveway requires both vehicle and navigation target beyond the branch", () =>
        {
            Assert(DrivewayRoute.PassedEntry(.68f, .64f, .6f, 100));
            Assert(!DrivewayRoute.PassedEntry(.68f, .58f, .6f, 100));
            Assert(!DrivewayRoute.PassedEntry(.58f, .64f, .6f, 100));
            Assert(!DrivewayRoute.PassedEntry(.68f, .61f, .6f, 100));
            Assert(!DrivewayRoute.PassedEntry(.68f, float.NaN, .6f, 100));
        });
        Test("queue recovery only considers nearby opposing traffic ahead", () =>
        {
            Assert(DrivewayRoute.OpposingQueue(-1, 12, 13));
            Assert(!DrivewayRoute.OpposingQueue(1, 12, 13));
            Assert(!DrivewayRoute.OpposingQueue(0, 12, 13));
            Assert(!DrivewayRoute.OpposingQueue(-1, -9, 13));
            Assert(!DrivewayRoute.OpposingQueue(-1, 31, 32));
        });
    }
}
