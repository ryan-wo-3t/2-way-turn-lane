using System;
using System.Diagnostics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Wall time, so fast-forward never increases sampling frequency.
    internal sealed class TrafficWindow
    {
        internal static bool Enabled { get; set; }
        private long nextSample;
        private long controllerTicks, maxControllerTicks, parkingTicks, maxParkingTicks;
        private long filterTicks, graphTicks, maxGraphTicks;
        internal long IndexTicks, RoadsideTicks, PaintQueueTicks;
        internal int JunctionChanges, ParkingChanges;
        private int filtered, graphPasses, fullPasses, sharedEdges;
        internal int Scans { get; private set; }
        internal int Skipped { get; private set; }
        internal int Indexes { get; private set; }
        internal int Allowed, Held, Entered, FoundInside, JunctionExits, PropertyExits;
        internal int NoAccess, Outside, TooShort, NoSource, Geometry, Connected;
        internal int DirectPlans, OtherApproach, Unverified, Diverted, InvalidEntry, ReversePlans;
        internal long RoutingTicks;
        internal int MergeConnections, DeparturePlans, MergeRoutes, MergeExits, YieldTicks;
        internal int MergeArrivals, InsideMerges, OutsideMerges, PropertyArrivals;
        internal int MissingGraph, EntryFailed, CenterFailed, ExitFailed;
        internal int InsideRequests, CrossingReplans, MissedEntries;
        internal int ThroughRejected, SpanRejected;
        internal int SplitRejected, SpecialRejected, BlockedRejected, PropertyRejected;

        internal static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        internal void Reset(long now)
        {
            nextSample = now + 30L * Stopwatch.Frequency;
            Scans = Skipped = Indexes = 0;
            Allowed = Held = Entered = FoundInside = JunctionExits = PropertyExits = 0;
            NoAccess = Outside = TooShort = NoSource = Geometry = Connected = 0;
            DirectPlans = OtherApproach = Unverified = Diverted = InvalidEntry = ReversePlans = 0;
            RoutingTicks = 0;
            MergeConnections = DeparturePlans = MergeRoutes = MergeExits = YieldTicks = 0;
            MergeArrivals = InsideMerges = OutsideMerges = PropertyArrivals = 0;
            MissingGraph = EntryFailed = CenterFailed = ExitFailed = 0;
            InsideRequests = CrossingReplans = MissedEntries = 0;
            ThroughRejected = SpanRejected = 0;
            SplitRejected = SpecialRejected = BlockedRejected = PropertyRejected = 0;
            controllerTicks = maxControllerTicks = parkingTicks = maxParkingTicks = 0;
            filterTicks = graphTicks = maxGraphTicks = 0;
            IndexTicks = RoadsideTicks = PaintQueueTicks = 0;
            JunctionChanges = ParkingChanges = 0;
            filtered = graphPasses = fullPasses = 0;
        }

        internal void RecordFilter(long ticks, bool rebuild)
        {
            filterTicks += ticks;
            if (!rebuild) filtered++;
        }

        internal void RecordGraph(long ticks, bool full, int edges)
        {
            graphTicks += ticks;
            maxGraphTicks = Math.Max(maxGraphTicks, ticks);
            graphPasses++;
            if (full) fullPasses++;
            sharedEdges = edges;
        }

        internal void RecordParking(long ticks)
        {
            Indexes++;
            parkingTicks += ticks;
            maxParkingTicks = Math.Max(maxParkingTicks, ticks);
        }

        internal bool Record(long now, long ticks, bool idle)
        {
            if (idle) Skipped++;
            else
            {
                Scans++;
                controllerTicks += ticks;
                maxControllerTicks = Math.Max(maxControllerTicks, ticks);
            }
            return now >= nextSample;
        }

        public override string ToString() =>
            $"scans={Scans} skipped={Skipped} controllerMs={Milliseconds(controllerTicks):F2} " +
            $"maxControllerMs={Milliseconds(maxControllerTicks):F2} indexes={Indexes} " +
            $"parkingMs={Milliseconds(parkingTicks):F2} maxParkingMs={Milliseconds(maxParkingTicks):F2} " +
            $"allowedTicks={Allowed} heldTicks={Held} entered={Entered} foundInside={FoundInside} " +
            $"junctionExits={JunctionExits} propertyExits={PropertyExits} " +
            $"noAccess={NoAccess} outside={Outside} tooShort={TooShort} noSource={NoSource} " +
            $"geometry={Geometry} connected={Connected} directPlanChecks={DirectPlans} " +
            $"otherApproachChecks={OtherApproach} unverified={Unverified} diverted={Diverted} " +
            $"splitRejected={SplitRejected} specialRejected={SpecialRejected} " +
            $"blockedRejected={BlockedRejected} propertyRejected={PropertyRejected} " +
            $"invalidEntryTicks={InvalidEntry} reverseReplans={ReversePlans} routingMs={Milliseconds(RoutingTicks):F2} " +
            $"mergeConnections={MergeConnections} departureChecks={DeparturePlans} mergeRoutes={MergeRoutes} " +
            $"mergeExits={MergeExits} mergeArrivals={MergeArrivals} propertyArrivals={PropertyArrivals} " +
            $"insideMerges={InsideMerges} outsideMerges={OutsideMerges} " +
            $"yieldTicks={YieldTicks} throughRejected={ThroughRejected} spanRejected={SpanRejected} " +
            $"missingGraph={MissingGraph} entryFailed={EntryFailed} centerFailed={CenterFailed} exitFailed={ExitFailed} " +
            $"insideRequests={InsideRequests} sharedEdges={sharedEdges} filtered={filtered} " +
            $"filterMs={Milliseconds(filterTicks):F2} graphPasses={graphPasses} fullPasses={fullPasses} " +
            $"graphMs={Milliseconds(graphTicks):F2} maxGraphMs={Milliseconds(maxGraphTicks):F2} " +
            $"junctionChanges={JunctionChanges} parkingChanges={ParkingChanges} indexMs={Milliseconds(IndexTicks):F2} " +
            $"roadsideMs={Milliseconds(RoadsideTicks):F2} paintQueueMs={Milliseconds(PaintQueueTicks):F2} " +
            $"crossingReplans={CrossingReplans} missedEntryReplans={MissedEntries}";
    }
}
