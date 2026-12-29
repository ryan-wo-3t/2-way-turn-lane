using System;
using System.Linq;
using Twtl.Core;
using Twtl.Core.Tests.Models;

internal static partial class Program
{
    private static void RunAdmissionTests()
    {
        Test("continuous invalid junction entry makes one request then abandons the stale lane once", () =>
        {
            var wait = new JunctionEntryWait<int>();
            for (int i = 1; i <= 30000; i++)
            {
                wait.BeginStep();
                var expected = i == JunctionEntryWait<int>.ReplanSteps ? EntryAction.Replan :
                    i == JunctionEntryWait<int>.ReplanSteps + JunctionEntryWait<int>.RecoverySteps
                        ? EntryAction.ReacquireLane : EntryAction.Wait;
                Assert(wait.Record(1, 2, true, true, false) == expected);
                Assert(wait.Record(1, 2, true, true, false) == EntryAction.Wait);
            }
        });
        Test("empty navigation during a retry preserves the attempt but restarts the stop timer", () =>
        {
            var wait = new JunctionEntryWait<int>();
            Assert(wait.Record(1, 2, true, true, true) == EntryAction.Replan);
            for (int i = 0; i < 80; i++) wait.BeginStep((car, entry) => car == 1 && entry == 2);
            for (int i = 1; i <= JunctionEntryWait<int>.RecoverySteps; i++)
            {
                wait.BeginStep((car, entry) => false);
                Assert(wait.Record(1, 2, true, true, false) ==
                    (i == JunctionEntryWait<int>.RecoverySteps ? EntryAction.ReacquireLane : EntryAction.Wait));
            }
            wait.BeginStep((car, entry) => true);
            wait.BeginStep();
            Assert(wait.Record(1, 2, true, true, true) == EntryAction.Wait);
        });
        Test("a valid route, different vehicle or different entry cannot inherit a hold", () =>
        {
            var wait = new JunctionEntryWait<int>();
            for (int i = 1; i < JunctionEntryWait<int>.ReplanSteps; i++)
            {
                wait.BeginStep();
                Assert(wait.Record(1, 2, true, true, false) == EntryAction.Wait);
            }
            wait.BeginStep();
            Assert(wait.Record(1, 3, true, true, false) == EntryAction.Wait);
            Assert(wait.Record(2, 2, true, true, false) == EntryAction.Wait);
            wait.BeginStep();
            Assert(wait.Record(1, 2, true, true, false) == EntryAction.Wait);
            wait.Clear();
            Assert(wait.Record(1, 2, true, true, true) == EntryAction.Replan);
        });
        Test("a pending path delays the first retry and does not count as a failed retry", () =>
        {
            var wait = new JunctionEntryWait<int>();
            for (int i = 0; i < JunctionEntryWait<int>.RecoverySteps * 2; i++)
            {
                wait.BeginStep();
                Assert(wait.Record(1, 2, true, false, false) == EntryAction.Wait);
            }
            wait.BeginStep();
            Assert(wait.Record(1, 2, true, true, false) == EntryAction.Replan);
            wait.BeginStep();
            Assert(wait.Record(1, 2, true, true, false) == EntryAction.Wait);
        });
        Test("never reset a moving car or interrupt a pending path", () =>
        {
            var wait = new JunctionEntryWait<int>();
            Assert(wait.Record(1, 2, false, true, true) == EntryAction.Replan);
            for (int i = 0; i < JunctionEntryWait<int>.RecoverySteps * 2; i++)
            {
                wait.BeginStep();
                bool moving = i == JunctionEntryWait<int>.RecoverySteps - 1;
                Assert(wait.Record(1, 2, !moving, i < JunctionEntryWait<int>.RecoverySteps + 1, false)
                    == EntryAction.Wait);
            }
            wait.BeginStep();
            Assert(wait.Record(1, 2, true, true, false) == EntryAction.ReacquireLane);
        });
        Test("through traffic, overtaking, unknown movements denied", () =>
        {
            foreach (var purpose in new[] { MovementPurpose.Through, MovementPurpose.Overtake, MovementPurpose.Unknown })
                Assert(!RoutePolicy.Eligible(Intent(10, 30, purpose: purpose), Handedness.Right, Options, new Interval(0, 100)));
            Assert(!RoutePolicy.Eligible(Intent(10, 30, connection: false), Handedness.Right, Options, new Interval(0, 100)));
            Assert(!RoutePolicy.Eligible(Intent(10, 30, validExit: false), Handedness.Right, Options, new Interval(0, 100)));
        });
        Test("LHT turns and property exit intent", () =>
        {
            Assert(RoutePolicy.Eligible(Intent(70, 40, Direction.Backward, MovementPurpose.PropertyExitMerge, TurnSide.Right),
                Handedness.Left, Options, new Interval(0, 100)));
            Assert(!RoutePolicy.Eligible(Intent(10, 30), Handedness.Left, Options, new Interval(0, 100)));
        });
        Test("distance and direction gate before admission", () =>
        {
            Assert(!Grant(Manager(), Request(1, 10, 61)));
            Assert(!Grant(Manager(), Request(1, 80, 50)));
            Assert(!Grant(Manager(), Request(1, speed: 20)));
        });
        Test("legitimate turn continues beyond intended distance", () =>
        {
            Assert(RoutePolicy.Recovery(90, true, false, Options) == RecoveryAction.FollowPlannedTurn);
            Assert(RoutePolicy.Recovery(50, false, false, Options) == RecoveryAction.SlowOrStop);
            Assert(RoutePolicy.Recovery(36, false, true, Options) == RecoveryAction.SeekGap);
        });
        Test("opposing conflicting reservations rejected", () =>
        {
            var manager = Manager(); Assert(Grant(manager, Request(1)));
            Assert(!Grant(manager, Request(2, 90, 60, Direction.Backward)));
        });
        Test("opposing disjoint sections simultaneously permitted", () =>
        {
            var manager = Manager();
            Assert(Grant(manager, Request(1))); Assert(Grant(manager, Request(2, 180, 150, Direction.Backward)));
        });
        Test("vehicle body and braking space protected", () =>
        {
            var manager = Manager(); Assert(Grant(manager, Request(1, 50, 70, length: 14, speed: 8)));
            Assert(!Grant(manager, Request(2, 98, 90, Direction.Backward)));
            Assert(!Grant(Manager(), Request(3, 1, 20)));
        });
        Test("deterministic priority independent of input order", () =>
        {
            var requests = new[] { Request(20), Request(10), Request(30, priority: 1) };
            foreach (var ordered in new[] { requests, requests.Reverse().ToArray() })
            {
                var decisions = Manager().AdmitBatch(ordered, 0);
                Assert(decisions.Single(x => x.Granted).Vehicle == 30);
            }
            Assert(Manager().AdmitBatch(requests.Take(2), 0).Single(x => x.Granted).Vehicle == 10);
        });
        Test("duplicate vehicle batch denied without arbitrary winner", () =>
            Assert(Manager().AdmitBatch(new[] { Request(1), Request(1, 150, 180) }, 0).All(x => !x.Granted)));
        Test("expired held requests cleaned, occupied reservations retained and closed", () =>
        {
            var manager = Manager(); Assert(Grant(manager, Request(1))); Assert(manager.ConfirmEntered(1, 0));
            manager.Reconcile(30, _ => true, _ => true);
            Assert(manager.Snapshot(1).Single().State == ReservationState.Recovering);
            Assert(!Grant(manager, Request(2, 180, 150, Direction.Backward, clear: 50), 30));
            var held = Manager(); Assert(Grant(held, Request(1))); held.Reconcile(30, _ => true, _ => true);
            Assert(held.Snapshot(1).Count == 0);
        });
        Test("route cancellation never clears occupied space", () =>
        {
            var manager = Manager(); Grant(manager, Request(1)); manager.ConfirmEntered(1, 0); manager.Cancel(1);
            Assert(manager.Snapshot(1).Count == 1); Assert(manager.ConfirmCleared(1));
            Assert(!Grant(manager, Request(2))); // explicit revalidation is required to reopen
            manager.Register(1, 2, new Interval(0, 500), Verified, true);
            Assert(!Grant(manager, Request(3))); Assert(Grant(manager, Request(4, revision: 2)));
        });
        Test("despawn, deletion, invalidation and reset cleanup", () =>
        {
            var manager = Manager(); Grant(manager, Request(1)); manager.ConfirmEntered(1, 0);
            manager.Reconcile(1, _ => false, _ => true); Assert(manager.Snapshot(1).Count == 0);
            Grant(manager, Request(2), 1); manager.Invalidate(1); Assert(manager.Snapshot(1).Count == 0);
            Assert(!Grant(manager, Request(3), 1)); manager.RoadDeleted(1);
            manager.Reset(); Assert(!Grant(manager, Request(4)));
        });
        Test("cannot overwrite occupied geometry; backwards time rejected", () =>
        {
            var manager = Manager(); Grant(manager, Request(1));
            Throws<InvalidOperationException>(() => manager.Register(1, 2, new Interval(0, 500), Verified, true));
            manager.Reconcile(2, _ => true, _ => true);
            Throws<ArgumentException>(() => manager.Reconcile(1, _ => true, _ => true));
        });
        Test("expired holds cannot enter even before the next reconciliation", () =>
        {
            var manager = Manager(); Grant(manager, Request(1));
            Assert(!manager.ConfirmEntered(1, 20)); Assert(manager.Snapshot(1).Count == 0);
        });
        Test("occupied hold invalidation retains space until actual clearance", () =>
        {
            var manager = Manager(); Grant(manager, Request(1)); manager.ConfirmEntered(1, 0);
            manager.Invalidate(1);
            Assert(manager.Snapshot(1).Single().State == ReservationState.Recovering);
            Assert(!Grant(manager, Request(2, 180, 150, Direction.Backward)));
            manager.RoadDeleted(1); Assert(manager.Snapshot(1).Count == 0);
        });
        Test("randomized accepted intervals never overlap", () =>
        {
            var manager = Manager(); var random = new Random(617);
            var requests = Enumerable.Range(1, 500).Select(i =>
            {
                double entry = random.Next(10, 480); bool forward = random.Next(2) == 0;
                return Request(i, entry, entry + (forward ? 10 : -10), forward ? Direction.Forward : Direction.Backward);
            }).ToArray();
            manager.AdmitBatch(requests, 0);
            var reservations = manager.Snapshot(1);
            Assert(reservations.Count > 1);
            for (int i = 0; i < reservations.Count; i++)
                for (int j = i + 1; j < reservations.Count; j++)
                    Assert(!reservations[i].ProtectedSpace.Overlaps(reservations[j].ProtectedSpace));
        });
        Test("short intersection fallback has no overlapping approaches", () =>
        {
            var shortPlan = Transitions.Plan(50, 30, 10, true, true, true, true);
            Assert(shortPlan.Shared == null && shortPlan.ForwardApproach == null && shortPlan.BackwardApproach == null);
            var normal = Transitions.Plan(150, 30, 10, true, true, false, true);
            Assert(normal.Shared?.Min == 30 && normal.Shared?.Max == 120);
            Assert(normal.BackwardApproach == null && normal.ForwardApproach?.Max == 150);
        });
        Test("merge acceleration selects reachable gap while respecting speed cap", () =>
        {
            var plan = Gap(new LaneVehicle(1, 100, 5, 4), new[] { new LaneVehicle(2, 80, 9, 4), new LaneVehicle(3, 160, 5, 4) });
            Assert(plan.GapAvailable && plan.SuggestedAcceleration > 0 && !plan.MayInitiateLaneChange);
        });
        Test("merge deceleration yields behind slower front vehicle", () =>
        {
            var plan = Gap(new LaneVehicle(1, 100, 10, 4), new[] { new LaneVehicle(2, 130, 0, 4) });
            Assert(plan.GapAvailable && plan.SuggestedAcceleration < 0);
        });
        Test("blocked merge slows, never forces lane change", () =>
        {
            var plan = Gap(new LaneVehicle(1, 100, 10, 4), new[] { new LaneVehicle(2, 101, 10, 4) });
            Assert(!plan.GapAvailable && plan.SuggestedAcceleration < 0 && !plan.MayInitiateLaneChange);
            Assert(!Gap(new LaneVehicle(1, 100, 10, 4), Array.Empty<LaneVehicle>(), false).GapAvailable);
        });
        Test("stable gap under unchanged observations and shuffled neighbours", () =>
        {
            var ego = new LaneVehicle(1, 100, 5, 4);
            var neighbours = new[] { new LaneVehicle(2, 60, 5, 4), new LaneVehicle(3, 150, 5, 4) };
            var previous = Gap(ego, neighbours);
            for (int i = 0; i < 30; i++)
            {
                var next = Gap(ego, neighbours.Reverse().ToArray(), previous: previous);
                Assert(next.GapAvailable && next.RearId == previous.RearId && next.FrontId == previous.FrontId);
                previous = next;
            }
        });
        Test("trajectory crossing rejected despite free endpoint", () =>
        {
            var plan = Gap(new LaneVehicle(1, 100, 10, 4), new[] { new LaneVehicle(2, 110, 0, 4) });
            Assert(!plan.GapAvailable);
        });
    }
}
