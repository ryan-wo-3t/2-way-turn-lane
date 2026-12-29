using System.Diagnostics;
using System.Linq;
using Twtl.Core;
using Twtl.Mod.RoadBuilderIntegration;

internal static partial class Program
{
    private static void RunObservationTests()
    {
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
        Test("graph timing separates skipped updates from full and partial passes", () =>
        {
            var window = new TrafficWindow();
            long second = Stopwatch.Frequency;
            window.Reset(0);
            window.RecordFilter(second, false);
            window.RecordFilter(0, true);
            window.RecordGraph(2 * second, true, 64);
            window.RecordGraph(second, false, 64);
            string report = window.ToString();
            Assert(report.Contains("sharedEdges=64 filtered=1 filterMs=1000"));
            Assert(report.Contains("graphPasses=2 fullPasses=1 graphMs=3000"));
            Assert(report.Contains("maxGraphMs=2000"));
            window.Reset(30 * second);
            report = window.ToString();
            Assert(report.Contains("sharedEdges=64 filtered=0 filterMs=0"));
            Assert(report.Contains("graphPasses=0 fullPasses=0 graphMs=0"));
            Assert(report.Contains("maxGraphMs=0"));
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
            window.InsideRequests = window.CrossingReplans = 1;
            Assert(window.ToString().Contains("crossingReplans=1"));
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
            Assert(window.InsideRequests == 0 && window.CrossingReplans == 0);
            Assert(!window.Record(96 * second, 0, true));
        });
    }
}
