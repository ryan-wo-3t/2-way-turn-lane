using System;
using System.Linq;
using Twtl.Core;
using Twtl.Core.Tests.Models;

internal static partial class Program
{
    private static void RunRoadValidationTests()
    {
        Test("opposite curved corridor geometry is orientation independent", () =>
        {
            var a = new Position3(-50, 4, 10); var b = new Position3(-20, 6, 70);
            var c = new Position3(30, 8, 80); var d = new Position3(70, 12, 90);
            var curve = new CorridorCurve(a, b, c, d);
            Assert(curve.IsReverseOf(new CorridorCurve(d, c, b, a), 0.05));
            Assert(!curve.IsReverseOf(curve, 0.05));
        });
        Test("matching endpoints do not hide diverging or vertically separated curves", () =>
        {
            var a = new Position3(0, 0, 0); var b = new Position3(30, 0, 0);
            var c = new Position3(70, 0, 0); var d = new Position3(100, 0, 0);
            var curve = new CorridorCurve(a, b, c, d);
            Assert(!curve.IsReverseOf(new CorridorCurve(d, new Position3(70, 0, 5), b, a), 0.05));
            Assert(!curve.IsReverseOf(new CorridorCurve(new Position3(100, 3, 0), c, b, a), 0.05));
        });
        Test("reverse corridor comparison bounds numerical tolerance", () =>
        {
            var curve = new CorridorCurve(new Position3(0, 0, 0), new Position3(30, 0, 0),
                new Position3(70, 0, 0), new Position3(100, 0, 0));
            Assert(curve.IsReverseOf(new CorridorCurve(new Position3(100, 0.04, 0), curve.C, curve.B, curve.A), 0.05));
            Assert(!curve.IsReverseOf(new CorridorCurve(new Position3(100, 0.06, 0), curve.C, curve.B, curve.A), 0.05));
            Throws<ArgumentOutOfRangeException>(() => curve.IsReverseOf(curve, double.NaN));
            Throws<ArgumentOutOfRangeException>(() => curve.IsReverseOf(curve, 0));
        });
        Test("degenerate corridor direction and non-finite geometry rejected", () =>
        {
            Assert(!default(CorridorCurve).IsReverseOf(default, 0.05));
            Throws<ArgumentOutOfRangeException>(() => new Position3(0, double.PositiveInfinity, 0));
        });
        Test("touching and reversed interval boundaries", () =>
        {
            Assert(new Interval(1, 2).Overlaps(new Interval(2, 3)));
            Assert(!new Interval(1, 2).Overlaps(new Interval(2.01, 3)));
            Throws<ArgumentException>(() => new Interval(2, 1));
        });
        Test("non-finite safety input rejected", () =>
        {
            Throws<ArgumentOutOfRangeException>(() => new Interval(double.NaN, 5));
            Throws<ArgumentOutOfRangeException>(() => new TwtlOptions(speedLimit: double.PositiveInfinity));
            Throws<ArgumentOutOfRangeException>(() => Request(1, speed: -1));
        });
        Test("settings enforce planning order", () =>
        {
            Throws<ArgumentException>(() => new TwtlOptions(exitPlanningDistance: 60));
            Throws<ArgumentException>(() => new TwtlOptions(urgentExitDistance: 40));
            Assert(Options.IntendedDistance == 50 && Options.ExitPlanningDistance == 35 && Options.TransitionLength == 30);
        });
        Test("all symmetric and asymmetric layouts, no parity or maximum", () =>
        {
            foreach (var hand in new[] { Handedness.Right, Handedness.Left })
                foreach (int left in new[] { 1, 2, 3, 17, 100 })
                    foreach (int right in new[] { 1, 2, 3, 22 })
                        Assert(RoadValidation.Configuration(Road(left, right, hand), hand).Status == ValidationStatus.Valid);
        });
        Test("ordinary opposing travel lanes required", () =>
        {
            var road = Road(0, 2); road.Insert(0, new RoadStrip(StripKind.TramOnly, crossable: Evidence.Yes));
            Assert(RoadValidation.Configuration(road, Handedness.Right).Status == ValidationStatus.Invalid);
        });
        Test("wrong handedness and multiple corridors rejected", () =>
        {
            Assert(RoadValidation.Configuration(Road(1, 1), Handedness.Left).Status == ValidationStatus.Invalid);
            var road = Road(1, 1); road.Insert(1, new RoadStrip(StripKind.SharedTurn));
            Assert(RoadValidation.Configuration(road, Handedness.Right).Status == ValidationStatus.Invalid);
        });
        Test("physical barriers invalid, paint valid, outer sidewalks ignored", () =>
        {
            foreach (var kind in new[] { StripKind.RaisedMedian, StripKind.Barrier, StripKind.Sidewalk, StripKind.Parking, StripKind.Bicycle })
            {
                var road = Road(1, 1); road.Insert(1, new RoadStrip(kind));
                Assert(RoadValidation.Configuration(road, Handedness.Right).Status == ValidationStatus.Invalid);
            }
            var painted = Road(1, 1); painted.Insert(1, new RoadStrip(StripKind.Painted));
            painted.Insert(0, new RoadStrip(StripKind.Sidewalk));
            Assert(RoadValidation.Configuration(painted, Handedness.Right).Status == ValidationStatus.Valid);
        });
        Test("crossable trams warning, impassable trams invalid", () =>
        {
            foreach (var crossing in new[] { Evidence.Yes, Evidence.Unknown, Evidence.No })
            {
                var road = Road(2, 2); road.Insert(2, new RoadStrip(StripKind.TramOnly, crossable: crossing));
                Assert(RoadValidation.Configuration(road, Handedness.Right).Status ==
                    (crossing == Evidence.No ? ValidationStatus.Invalid : ValidationStatus.Warning));
            }
        });
        Test("runtime failure dominates unknown, warning blocks activation", () =>
        {
            var failedEvidence = new RuntimeSafetyEvidence(Evidence.Unknown, Evidence.Yes, Evidence.Yes,
                Evidence.No, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes);
            var failed = RoadValidation.Runtime(Verified, failedEvidence);
            Assert(failed.Status == ValidationStatus.Invalid && failed.Reasons[0].Contains("opposing conflict"));
            var manager = new ReservationManager(Options, Handedness.Right);
            manager.Register(1, 1, new Interval(0, 500), RoadValidation.Runtime(Verified, RuntimeSafetyEvidence.Unknown), true);
            Assert(!Grant(manager, Request(1)));
        });
        Test("complete runtime evidence cannot erase configuration warnings", () =>
        {
            Assert(RoadValidation.Runtime(Verified, AllVerified).Status == ValidationStatus.Valid);
            var incomplete = new RuntimeSafetyEvidence(Evidence.Yes, Evidence.Yes, Evidence.Yes,
                Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Unknown);
            var result = RoadValidation.Runtime(Verified, incomplete);
            Assert(result.Status == ValidationStatus.Warning && result.Reasons[0].Contains("tram conflict"));
            var configWarning = new ValidationResult(ValidationStatus.Warning, new[] { "Crossable tram requires verification." });
            Assert(RoadValidation.Runtime(configWarning, AllVerified).Status == ValidationStatus.Warning);
            Assert(RoadValidation.Runtime(configWarning, new RuntimeSafetyEvidence(Evidence.Yes,
                Evidence.Yes, Evidence.Yes, Evidence.No, Evidence.Yes, Evidence.Yes, Evidence.Yes,
                Evidence.Yes, Evidence.Yes)).Status == ValidationStatus.Invalid);
            Throws<ArgumentOutOfRangeException>(() => new RuntimeSafetyEvidence((Evidence)17,
                Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes,
                Evidence.Yes, Evidence.Yes));
        });
        Test("occupancy reconciliation required even after valid checks", () =>
        {
            var manager = new ReservationManager(Options, Handedness.Right);
            manager.Register(1, 1, new Interval(0, 500), Verified, false);
            Assert(!Grant(manager, Request(1)));
        });
    }
}
