using Twtl.Core;

internal static partial class Program
{
    private static void RunGridlockTests()
    {
        const int delay = GridlockWatch<int>.RequiredSamples;
        const int mergeDelay = GridlockWatch<int>.MergeSamples;
        Test("only a persistent driveway queue on the planned lane can request a gap", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= delay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 10, 11, departureTarget: 14);
                watch.Stopped(2, 3, 14, 15);
                Assert(!watch.CanLeaveGap(1, 10));
                Assert(!watch.CanLeaveGap(2, 14));
                Assert(watch.CanLeaveGap(1, 14) == (i == delay));
            }
            watch.BeginSample();
            watch.Stopped(1, 2, 10, 11, departureTarget: 14);
            watch.Stopped(2, 3, 16, 15);
            Assert(!watch.CanLeaveGap(1, 14));
        });
        Test("Fairview far-side truck must remain blocked by the same queue", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 3 * delay; i++)
            {
                watch.BeginSample();
                Assert(!watch.ReadyDownstream(1, 1, 3, 4, 5));
                Assert(!watch.ReadyDownstream(1, 2, 0, 4, 5));
                bool ready = watch.ReadyDownstream(i < delay ? 9 : 1, 2, 3, 4, 5);
                Assert(ready == (i == 2 * delay - 1));
                if (ready) watch.MarkReleased(2);
            }
        });
        Test("one uncommitted driver breaks a persistent four-vehicle loop", () =>
        {
            var watch = new GridlockWatch<int>();
            int requests = 0;
            for (int i = 1; i <= 3 * delay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 10, 11);
                watch.Stopped(2, 3, 11, 12);
                watch.Stopped(3, 4, 12, 13);
                watch.Stopped(4, 1, 13, 10);
                Assert(watch.TryResolve(1, car =>
                {
                    Assert(car == 2 || car == 3);
                    if (car == 2) return false;
                    requests++;
                    return true;
                }) == (i == delay));
                Assert(!watch.TryResolve(4, _ => true));
            }
            Assert(requests == 1);
        });
        Test("ordinary queues, downstream cycles and self references cannot trigger a diversion", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 0; i < 3 * delay; i++)
            {
                watch.BeginSample();
                Assert(!watch.Stopped(1, 1, 5, 6));
                watch.Stopped(1, 2, 5, 6);
                watch.Stopped(2, 3, 6, 7);
                if (i >= delay) watch.Stopped(3, 2, 7, 6);
                Assert(!watch.TryResolve(1, _ => true));
            }
        });
        Test("movement, changed plans and reloads restart the wait", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 0; i < 4 * delay; i++)
            {
                if (i % delay == 0) watch.Clear();
                watch.BeginSample();
                watch.Stopped(1, 2, 10, 11);
                if (i % delay != 5) watch.Stopped(2, 1, 11, i % 3);
                Assert(!watch.TryResolve(1, _ => true));
            }
        });
        Test("a stationary truck covering the merge needs a longer wait and a clear route", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 2 * mergeDelay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 10, 11, merge: true);
                watch.Stopped(2, 0, 11, 12);
                Assert(!watch.Stopped(2, 0, 11, 12));
                Assert(watch.TryResolve(1, car =>
                {
                    Assert(i >= mergeDelay && car == 2);
                    return i > mergeDelay;
                }) == (i == mergeDelay + 1));
            }
        });
        Test("a changing queue at the same merge does not accumulate a single long wait", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 0; i < 4 * mergeDelay; i++)
            {
                int blocker = 2 + i / (mergeDelay - 1);
                watch.BeginSample();
                watch.Stopped(1, blocker, 10, 11, merge: true);
                watch.Stopped(blocker, 0, 11, 12);
                Assert(watch.SamplesFor(1) == 1 + i % (mergeDelay - 1));
                Assert(!watch.TryResolve(1, _ => true));
            }
        });
        Test("a partial chain beyond the scan limit cannot establish a loop", () =>
        {
            const int limit = GridlockWatch<int>.MaxVehicles;
            foreach (int size in new[] { limit, limit + 1 })
            {
                var watch = new GridlockWatch<int>();
                for (int i = 0; i < delay; i++)
                {
                    watch.BeginSample();
                    for (int car = 1; car <= size; car++)
                        watch.Stopped(car, car == size ? 1 : car + 1, 10, 11);
                }
                Assert(watch.TryResolve(1, car => car == limit) == (size == limit));
            }
        });
        Test("Fairview releases the lead semi beyond the car and angled van only on the receiving lane", () =>
        {
            foreach (int leadLane in new[] { 11, 12 })
            {
                var watch = new GridlockWatch<int>();
                for (int i = 1; i <= 2 * mergeDelay; i++)
                {
                    watch.BeginSample();
                    watch.Stopped(1, 2, 10, 11, merge: true);
                    watch.Stopped(2, 3, 11, 13);
                    watch.Stopped(3, 4, 12, 14);
                    watch.Stopped(4, 5, leadLane, 14);
                    watch.Stopped(5, 0, 14, 15);
                    bool released = watch.TryResolve(1, vehicle =>
                    {
                        Assert(vehicle == 4 && leadLane == 11);
                        return true;
                    }, (car, next) => car < 4 && next == car + 1);
                    Assert(released == (leadLane == 11 && i == mergeDelay));
                }
            }
        });
        Test("Fairview driveway van can release one lead driver before entering the center", () =>
        {
            const int van = 1, semi = 2, loggingTruck = 3, lead = 4, receiving = 11;
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 2 * mergeDelay; i++)
            {
                watch.BeginSample();
                watch.Stopped(van, semi, 7, 8, departureTarget: receiving);
                watch.Stopped(semi, loggingTruck, receiving, 13);
                watch.Stopped(loggingTruck, lead, receiving, 14);
                watch.Stopped(lead, 5, receiving, 13);
                watch.Stopped(5, 6, 13, 15);
                // A second traversal from the driveway must not count the same sample twice.
                Assert(!watch.Stopped(van, semi, 7, 8, departureTarget: receiving));
                bool released = watch.TryResolve(van, car =>
                {
                    Assert(car == lead && i >= mergeDelay);
                    return i > mergeDelay; // First clearance check fails.
                }, (_, next) => next == loggingTruck || next == lead);
                Assert(released == (i == mergeDelay + 1));
            }
        });
        Test("driveway crossing traffic and unverified departures cannot release an open queue", () =>
        {
            foreach (int target in new[] { 0, 12 })
            {
                var watch = new GridlockWatch<int>();
                for (int i = 0; i < 2 * mergeDelay; i++)
                {
                    watch.BeginSample();
                    watch.Stopped(1, 2, 7, 8, departureTarget: target);
                    watch.Stopped(2, 3, 11, 13);
                    Assert(!watch.TryResolve(1, _ => true));
                }
            }
        });
        Test("a driveway in a confirmed cycle keeps its route and uses the shorter loop delay", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 2 * delay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 7, 8, departureTarget: 11);
                watch.Stopped(2, 3, 11, 13);
                watch.Stopped(3, 1, 13, 7);
                Assert(watch.TryResolve(1, car =>
                {
                    Assert(car == 2);
                    return true;
                }) == (i == delay));
            }
        });
        Test("changed merge lane or moving blocker restarts the driveway wait", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 3 * mergeDelay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 7, 8, departureTarget: i < mergeDelay ? 12 : 11);
                if (i != 2 * mergeDelay - 1) watch.Stopped(2, 3, 11, 13);
                Assert(watch.TryResolve(1, car => car == 2) == (i == 3 * mergeDelay - 1));
            }
        });
        Test("two entrances to the same terminal release the front driver after both waits stabilize", () =>
        {
            var watch = new GridlockWatch<int>();
            for (int i = 1; i <= 2 * delay; i++)
            {
                watch.BeginSample();
                watch.Stopped(1, 2, 7, 8, departureTarget: 11);
                watch.Stopped(2, 3, 11, 12, turnBlocker: i < delay ? 9 : 10);
                watch.Stopped(3, 4, 11, 13);
                watch.Stopped(4, 1, 14, 15);
                Assert(watch.TryResolve(1, driver => driver == 3) == (i == 2 * delay - 1));
            }
        });
        Test("a cab beyond the merge may still have its trailer blocking the lane", () =>
        {
            Assert(GridlockWatch<int>.CoversMerge(15, 4, 17, 2));
            Assert(!GridlockWatch<int>.CoversMerge(15, 4, 3, 2));
            Assert(!GridlockWatch<int>.CoversMerge(-7, 4, 17, 2));
            Assert(!GridlockWatch<int>.CoversMerge(float.NaN, 4, 17, 2));
        });
        Test("continuing past a turn needs space for the whole truck", () =>
        {
            Assert(GridlockWatch<int>.HasRoom(.5f, .55f, 80, 4, 17, 2));
            Assert(!GridlockWatch<int>.HasRoom(.7f, .75f, 80, 4, 17, 2));
            Assert(!GridlockWatch<int>.HasRoom(.7f, .5f, 80, 4, 17, 2));
            Assert(!GridlockWatch<int>.HasRoom(.1f, .5f, 80, 4, 17, 2));
        });
        Test("Fairview semi needs full storage on the far side of the junction", () =>
        {
            bool Fits(float space) => GridlockWatch<int>.HasRoom(.796f, .844f, 81.5f, 4.1f, 17.3f, 2, space);
            Assert(!Fits(0));
            Assert(!Fits(15)); // Enough only if we incorrectly add the 12.7 m approach.
            Assert(!Fits(26.3f));
            Assert(Fits(26.5f));
            Assert(!Fits(float.NaN));
            Assert(!Fits(float.PositiveInfinity));
            Assert(!GridlockWatch<int>.HasRoom(.453f, .844f, 81.5f, 4.1f, 17.3f, 2, 100));
        });
        Test("only short, disconnected curb turns need a new route after merging", () =>
        {
            Assert(DrivewayRoute.NeedsThroughRoute(30, false, false, true, false));
            Assert(DrivewayRoute.NeedsThroughRoute(12, true, true, false, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(30.1f, false, false, true, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(20, false, false, true, true));
            Assert(!DrivewayRoute.NeedsThroughRoute(20, false, true, false, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(20, true, false, true, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(20, false, true, true, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(20, false, false, false, false));
            Assert(!DrivewayRoute.NeedsThroughRoute(float.NaN, false, false, true, false));
        });
    }
}
