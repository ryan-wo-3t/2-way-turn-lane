using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Twtl.Core;
using Twtl.Core.Tests.Models;

internal static partial class Program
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
        RunDrivewayTests();
        RunObservationTests();
        RunJunctionTests();
        RunGridlockTests();
        RunMarkingTests();
        RunRoadValidationTests();
        RunAdmissionTests();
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
