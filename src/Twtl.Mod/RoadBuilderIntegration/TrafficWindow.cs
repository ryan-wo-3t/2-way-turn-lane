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
        internal int Scans { get; private set; }
        internal int Skipped { get; private set; }
        internal int Indexes { get; private set; }
        internal int Allowed, Held, Entered, FoundInside, JunctionExits, PropertyExits;
        internal int NoAccess, Outside, TooShort, NoSource, Geometry, Connected;
        internal int DirectPlans, OtherApproach, Unverified, Diverted, InvalidEntry, ReversePlans;
        internal long RoutingTicks;
        internal int MergeConnections, DeparturePlans, MergeRoutes, MergeExits, YieldTicks;
        internal int MergeArrivals, PropertyArrivals;
        internal int MissingGraph, EntryFailed, CenterFailed, ExitFailed;
        internal int InsideRequests;
        internal int ThroughRejected, SpanRejected;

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
            MergeArrivals = PropertyArrivals = 0;
            MissingGraph = EntryFailed = CenterFailed = ExitFailed = 0;
            InsideRequests = 0;
            ThroughRejected = SpanRejected = 0;
            controllerTicks = maxControllerTicks = parkingTicks = maxParkingTicks = 0;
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
            $"invalidEntryTicks={InvalidEntry} reverseReplans={ReversePlans} routingMs={Milliseconds(RoutingTicks):F2} " +
            $"mergeConnections={MergeConnections} departureChecks={DeparturePlans} mergeRoutes={MergeRoutes} " +
            $"mergeExits={MergeExits} mergeArrivals={MergeArrivals} propertyArrivals={PropertyArrivals} " +
            $"yieldTicks={YieldTicks} throughRejected={ThroughRejected} spanRejected={SpanRejected} " +
            $"missingGraph={MissingGraph} entryFailed={EntryFailed} centerFailed={CenterFailed} exitFailed={ExitFailed} " +
            $"insideRequests={InsideRequests}";
    }
}
