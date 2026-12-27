using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Twtl.Core;
using Twtl.Mod.RoadBuilderIntegration;

internal static class Program
{
    private static int passed;
    private static int failed;
    private static readonly TwtlOptions Options = new TwtlOptions();
    private static readonly ValidationResult Verified = new ValidationResult(ValidationStatus.Valid, Array.Empty<string>());
    private static readonly RuntimeSafetyEvidence AllVerified = new RuntimeSafetyEvidence(
        Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes,
        Evidence.Yes, Evidence.Yes, Evidence.Yes, Evidence.Yes);
    private static void Assert(bool condition, string message = "Assertion failed")
    { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static void Test(string name, Action action)
    {
        try { action(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception error) { failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }
    private static RoadStrip Travel(Direction direction) => new RoadStrip(StripKind.Travel, direction);
    private static List<RoadStrip> Road(int left, int right, Handedness handedness = Handedness.Right)
    {
        var direction = handedness == Handedness.Right ? Direction.Backward : Direction.Forward;
        return Enumerable.Repeat(Travel(direction), left).Concat(new[] { new RoadStrip(StripKind.SharedTurn) })
            .Concat(Enumerable.Repeat(Travel((Direction)(-(int)direction)), right)).ToList();
    }
    private static RouteIntent Intent(double entry, double exit, Direction direction = Direction.Forward,
        MovementPurpose purpose = MovementPurpose.RoadsideTurn, TurnSide side = TurnSide.Left,
        bool connection = true, bool validExit = true) => new RouteIntent(purpose, side, connection, validExit, entry, exit, direction);
    private static ReservationRequest Request(long vehicle, double entry = 50, double exit = 80,
        Direction direction = Direction.Forward, int priority = 0, double length = 4, double speed = 2,
        double arrival = 1, double clear = 20, int revision = 1, long corridor = 1) =>
        new ReservationRequest(vehicle, corridor, revision, Intent(entry, exit, direction), length, speed, 4, arrival, clear, priority);
    private static ReservationManager Manager()
    {
        var manager = new ReservationManager(Options, Handedness.Right);
        manager.Register(1, 1, new Interval(0, 500), Verified, true); return manager;
    }
    private static bool Grant(ReservationManager manager, ReservationRequest request, double now = 0) =>
        manager.AdmitBatch(new[] { request }, now)[0].Granted;
    private static MergePlan Gap(LaneVehicle ego, LaneVehicle[] others, bool reserved = true, MergePlan? previous = null) =>
        GapSelection.Select(ego, others, 3, 2, 3, 15, 2, 0.5, reserved, previous);

    public static int Main(string[] args)
    {
        if (args.Contains("--experiment")) { Experiment(); return 0; }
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
        Test("traffic sampling uses elapsed time even when every controller scan is skipped", () =>
        {
            var window = new TrafficWindow();
            long interval = 30L * Stopwatch.Frequency;
            window.Reset(12);
            for (int i = 0; i < 10000; i++)
                Assert(!window.Record(12 + interval - 1, 0, true));
            Assert(window.Record(12 + interval, 0, true));
            Assert(window.Scans == 0 && window.Skipped == 10001 && window.Indexes == 0);
        });
        Test("traffic observation separates parking and controller costs and drops stale windows", () =>
        {
            var window = new TrafficWindow();
            long second = Stopwatch.Frequency;
            window.Reset(0);
            window.RecordParking(2 * second);
            window.RecordParking(second);
            window.Allowed = 3;
            window.Held = 4;
            window.Entered = window.FoundInside = window.JunctionExits = window.PropertyExits = 1;
            window.NoAccess = window.Outside = window.TooShort = window.NoSource = window.Geometry = window.Connected = 1;
            window.DirectPlans = window.OtherApproach = window.Unverified = window.Diverted = window.InvalidEntry = window.ReversePlans = 1;
            window.RoutingTicks = second;
            window.MergeConnections = window.DeparturePlans = window.MergeRoutes = window.MergeExits = 1;
            window.MergeArrivals = window.PropertyArrivals = 1;
            window.MissingGraph = window.EntryFailed = window.CenterFailed = window.ExitFailed = 1;
            window.InsideRequests = 1;
            Assert(window.ToString().Contains("insideRequests=1"));
            Assert(window.ToString().Contains("missingGraph=1 entryFailed=1 centerFailed=1 exitFailed=1"));
            window.YieldTicks = window.ThroughRejected = window.SpanRejected = 1;
            Assert(window.ToString().Contains("routingMs=1000"));
            Assert(!window.Record(second, second, false));
            Assert(window.Record(95 * second, second, true));
            Assert(window.Scans == 1 && window.Skipped == 1 && window.Indexes == 2);
            Assert(window.ToString().Contains("controllerMs=1000") && window.ToString().Contains("parkingMs=3000")
                && window.ToString().Contains("maxParkingMs=2000"));
            window.Reset(95 * second);
            Assert(window.Allowed == 0 && window.Held == 0 && window.Entered == 0 &&
                window.FoundInside == 0 && window.JunctionExits == 0 && window.PropertyExits == 0);
            Assert(window.NoAccess == 0 && window.Outside == 0 && window.TooShort == 0 &&
                window.NoSource == 0 && window.Geometry == 0 && window.Connected == 0);
            Assert(window.Scans == 0 && window.Skipped == 0 && window.Indexes == 0);
            Assert(window.DirectPlans == 0 && window.Unverified == 0 && window.Diverted == 0 && window.InvalidEntry == 0);
            Assert(window.OtherApproach == 0 && window.RoutingTicks == 0 && window.ReversePlans == 0);
            Assert(window.MergeConnections == 0 && window.DeparturePlans == 0 && window.MergeRoutes == 0 &&
                window.MergeExits == 0 && window.MergeArrivals == 0 && window.PropertyArrivals == 0 &&
                window.YieldTicks == 0 && window.ThroughRejected == 0 && window.SpanRejected == 0);
            Assert(window.MissingGraph == 0 && window.EntryFailed == 0 &&
                window.CenterFailed == 0 && window.ExitFailed == 0);
            Assert(window.InsideRequests == 0);
            Assert(!window.Record(96 * second, 0, true));
        });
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
        Console.WriteLine($"RESULT {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static void Experiment()
    {
        Console.WriteLine("OFFLINE MODEL ONLY — no game lanes or vanilla braking are exercised.");
        var manager = Manager();
        var timer = Stopwatch.StartNew();
        var decisions = manager.AdmitBatch(new[] { Request(1), Request(2, 180, 150, Direction.Backward), Request(3, 90, 60, Direction.Backward) }, 0);
        timer.Stop();
        foreach (var decision in decisions) Console.WriteLine($"vehicle={decision.Vehicle} granted={decision.Granted} reason={decision.Reason}");
        foreach (var reservation in manager.Snapshot(1))
            Console.WriteLine($"vehicle={reservation.Request.Vehicle} direction={reservation.Request.Intent.Direction} space=[{reservation.ProtectedSpace.Min},{reservation.ProtectedSpace.Max}] state={reservation.State}");
        Console.WriteLine($"batchMs={timer.Elapsed.TotalMilliseconds:F3}; includes first-call JIT; not game overhead");
    }
}
