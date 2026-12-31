using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using RoadBuilder.Domain.Prefabs;
using RoadBuilder.Domain.Configurations;
using RoadBuilder.Domain.Enums;
using RoadBuilder.Utilities;
using Twtl.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    /// <summary>
    /// Keeps retired research lanes closed and prepares Road Builder turn
    /// lanes for route-specific control. Run after vanilla lane data refresh
    /// and before native path graph updates.
    /// </summary>
    public partial class TurnLanePathSystem : GameSystemBase
    {
        private EntityQuery allLanes;
        private EntityQuery changedLanes;
        private EntityQuery changedJunctionLanes;
        private EntityQuery parkingLanes;
        private EntityQuery changedParkingLanes;
        private EntityQuery sideConnections;
        private EntityQuery buildingOwnedLanes;
        private EntityQuery generatedEntries;
        private EntityQuery generatedExits;
        private EntityQuery generatedRoadsideEntries;
        private EntityQuery generatedRoadsideExits;
        private EntityQuery generatedDrivewayEnds;
        private EntityQuery gatedDirectConnections;
        private EntityQuery routedCars;
        private Entity lastCity;
        // Published only after a complete endpoint pass and connector cleanup.
        // Never infer absence from a missing entry, an empty change set or a
        // closed center: a car may already be occupying that center.
        private Entity snapshotCity;
        internal readonly TrafficWindow Observations = new TrafficWindow();
        internal bool HasNoCenters(Entity city) =>
            HasCenterSnapshot(city) && centerLanes.Count == 0;

        private bool fullScanPending = true;
        private bool unresolvedCenter;
        private int graphRetryFrames;
        private bool pendingGraph;
        private CityConfigurationSystem cityConfiguration = null!;
        private enum CenterKind { None, Shared, Closed, Unresolved }
        private readonly Dictionary<Entity, CenterKind> centerRoads = new();
        private readonly Dictionary<(Entity Center, bool AtStart), Entity> knownEntries = new();
        private readonly Dictionary<(Entity Center, Entity OriginalTurn), Entity> knownExits = new();
        private readonly Dictionary<(Entity Center, Entity Destination), Entity> knownRoadsideEntries = new();
        private readonly Dictionary<(Entity Center, Entity Destination), Entity> knownRoadsideExits = new();
        private readonly Dictionary<(Entity Center, Entity Destination), Entity> knownDrivewayEnds = new();
        private readonly HashSet<(Entity Center, bool AtStart)> wantedEntries = new();
        private readonly HashSet<(Entity Center, Entity OriginalTurn)> wantedExits = new();
        private readonly HashSet<(Entity Center, Entity Destination)> wantedRoadside = new();
        private readonly List<Interval> drivewaySpans = new();
        private readonly Dictionary<Entity, List<ParkingAccess>> parkingByEdge = new();
        private readonly Dictionary<Entity, List<Entity>> buildingSidesByEdge = new();
        private readonly HashSet<Entity> touchedCenters = new();
        private readonly HashSet<Entity> wantedDirectGates = new();
        private readonly HashSet<(Entity Center, bool AtStart)> exclusivePockets = new();
        private readonly HashSet<Entity> observedApproaches = new();
        private readonly HashSet<Entity> observedClosedTurns = new();
        private readonly RouteClosures<Entity> routeClosures = new();
        private readonly HashSet<PathNode> centerEndpoints = new();
        private readonly HashSet<(Entity Node, Entity Edge, int Index)> connectorEnds =
            new HashSet<(Entity, Entity, int)>();
        private TrafficConnectors? traffic;
        private bool trafficChecked;
        private readonly HashSet<Entity> centerEdges = new();
        private readonly HashSet<Entity> centerJunctions = new();
        private readonly HashSet<int> accessNodes = new();
        private readonly Dictionary<Entity, ParkingLink> parkingLinks = new();
        private readonly HashSet<Entity> centerLanes = new();
        internal bool HasCenterSnapshot(Entity city) =>
            city != Entity.Null && city == snapshotCity && city == lastCity && !fullScanPending;
        internal bool ContainsCenter(Entity lane) => centerLanes.Contains(lane);
        internal readonly Dictionary<Entity, Entity> DrivewayEntries = new Dictionary<Entity, Entity>();
        internal readonly Dictionary<Entity, TurnLaneRoadsideEntry> NativeTurns =
            new Dictionary<Entity, TurnLaneRoadsideEntry>();
        private int lastIndexedParkingCount = -1;
        private int lastIndexedSideCount = -1;
        private readonly TwtlOptions options = new();

        protected override void OnCreate()
        {
            base.OnCreate();
            cityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            var all = new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Game.Net.CarLane>(),
                    ComponentType.ReadOnly<EdgeLane>(), ComponentType.ReadOnly<Owner>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>() }
            };
            allLanes = GetEntityQuery(all);
            changedLanes = GetEntityQuery(new EntityQueryDesc
            {
                All = all.All,
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>(),
                    ComponentType.ReadOnly<PathfindUpdated>() },
                None = all.None
            });
            changedJunctionLanes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Game.Net.CarLane>(),
                    ComponentType.ReadOnly<NodeLane>() },
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>() },
                None = all.None
            });
            var parking = new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Game.Net.ParkingLane>(),
                    ComponentType.ReadOnly<LaneConnection>(), ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Curve>() },
                None = all.None
            };
            parkingLanes = GetEntityQuery(parking);
            changedParkingLanes = GetEntityQuery(new EntityQueryDesc
            {
                All = parking.All,
                Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>(),
                    ComponentType.ReadOnly<PathfindUpdated>() },
                None = parking.None
            });
            sideConnections = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(),
                    ComponentType.ReadOnly<Game.Net.CarLane>(),
                    ComponentType.ReadOnly<NodeLane>(), ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<Curve>() },
                None = all.None
            });
            buildingOwnedLanes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Lane>(), ComponentType.ReadOnly<Owner>() },
                None = all.None
            });
            generatedEntries = GetEntityQuery(ComponentType.ReadOnly<TurnLaneEntry>(), ComponentType.Exclude<Deleted>());
            generatedExits = GetEntityQuery(ComponentType.ReadOnly<TurnLaneExit>(), ComponentType.Exclude<Deleted>());
            generatedRoadsideEntries = GetEntityQuery(ComponentType.ReadOnly<TurnLaneRoadsideEntry>(), ComponentType.Exclude<Deleted>());
            generatedRoadsideExits = GetEntityQuery(ComponentType.ReadOnly<TurnLaneRoadsideExit>(), ComponentType.Exclude<Deleted>());
            generatedDrivewayEnds = GetEntityQuery(ComponentType.ReadOnly<TurnLaneDrivewayEnd>(), ComponentType.Exclude<Deleted>());
            gatedDirectConnections = GetEntityQuery(ComponentType.ReadOnly<TurnLaneDirectGate>(), ComponentType.Exclude<Deleted>());
            routedCars = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Vehicles.Car>(),
                    ComponentType.ReadOnly<Game.Vehicles.CarCurrentLane>(),
                    ComponentType.ReadWrite<PathOwner>(),
                    ComponentType.ReadOnly<PathElement>(),
                    ComponentType.ReadOnly<Game.Vehicles.CarNavigationLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>() }
            });
        }

        protected override void OnUpdate()
        {
            Entity city = World.GetExistingSystemManaged<CitySystem>()?.City ?? Entity.Null;
            if (city != lastCity)
            {
                ClearPaint();
                NativeTurns.Clear();
                lastCity = city;
                fullScanPending = true;
                graphRetryFrames = 0;
                centerRoads.Clear();
                observedApproaches.Clear();
                observedClosedTurns.Clear();
                lastIndexedParkingCount = -1;
                lastIndexedSideCount = -1;
            }
            if (city == Entity.Null || World.GetExistingSystemManaged<PrefabSystem>() == null) return;
            if (!trafficChecked)
            {
                trafficChecked = true;
                try { traffic = TrafficConnectors.TryCreate(EntityManager); }
                catch (Exception error) { DisableTrafficBridge(error); }
            }
            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            bool rebuild = NeedsRefresh(out bool scannedAll);
            if (TrafficWindow.Enabled) Observations.RecordFilter(
                System.Diagnostics.Stopwatch.GetTimestamp() - start, rebuild);
            if (rebuild)
            {
                long graphStart = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                RefreshGraph(city, scannedAll);
                long paintStart = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                RefreshPaint();
                if (TrafficWindow.Enabled)
                {
                    long end = System.Diagnostics.Stopwatch.GetTimestamp();
                    Observations.PaintQueueTicks += end - paintStart;
                    Observations.RecordGraph(end - graphStart, scannedAll, centerEdges.Count);
                }
            }
            // Opening the tool does not necessarily rebuild the road.
            try { traffic?.ExposeSources(connectorEnds); }
            catch (Exception error) { DisableTrafficBridge(error); }
        }

        private void DisableTrafficBridge(Exception error)
        {
            traffic?.Dispose();
            traffic = null;
            Mod.Log.Warn("Lane Connector integration disabled: " + error.GetBaseException().Message);
        }

        internal void ReleaseResources()
        {
            traffic?.Dispose();
            traffic = null;
            ClearPaint();
        }

        protected override void OnDestroy()
        {
            ReleaseResources();
            base.OnDestroy();
        }

        // City-wide Updated markers also cover unrelated streets and parking
        // availability. Only invalidate the graph if a shared road, one of
        // its junctions or a linked building can actually be affected.
        private bool NeedsRefresh(out bool scannedAll)
        {
            scannedAll = true;
            if (fullScanPending || snapshotCity != lastCity) return true;
            foreach (var lane in centerLanes)
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)) return true;
            foreach (var key in knownRoadsideExits.Keys)
                if (!EntityManager.Exists(key.Destination) ||
                    EntityManager.HasComponent<Deleted>(key.Destination)) return true;

            if (centerEdges.Count > 0)
            {
                if (!changedJunctionLanes.IsEmptyIgnoreFilter && JunctionChanged())
                {
                    if (TrafficWindow.Enabled) Observations.JunctionChanges++;
                    return true;
                }
                if (!changedParkingLanes.IsEmptyIgnoreFilter && ParkingChanged())
                {
                    if (TrafficWindow.Enabled) Observations.ParkingChanges++;
                    return true;
                }
            }
            if (changedLanes.IsEmptyIgnoreFilter) return false;
            // Only pathfinding data changed on a known center? Reuse the existing
            // topology. Any structural edit or new center needs a full index.
            touchedCenters.Clear();
            using var edges = changedLanes.ToEntityArray(Allocator.Temp);
            foreach (var lane in edges)
            {
                Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                bool structural = EntityManager.HasComponent<Created>(lane) ||
                    EntityManager.HasComponent<Updated>(lane);
                if (centerEdges.Contains(owner) && structural) return true;
                if (centerLanes.Contains(lane))
                {
                    if (structural || !centerEdges.Contains(owner)) return true;
                    touchedCenters.Add(lane);
                }
                else if (HasCenterPrefab(lane)) return true;
            }
            if (touchedCenters.Count == 0) return false;
            centerRoads.Clear();
            foreach (var lane in touchedCenters)
                if (!IsSharedCenter(lane)) return true;
            scannedAll = false;
            return true;
        }

        private bool TouchesAccess(Lane lane) =>
            accessNodes.Contains(lane.m_StartNode.GetOwnerIndex()) ||
            accessNodes.Contains(lane.m_MiddleNode.GetOwnerIndex()) ||
            accessNodes.Contains(lane.m_EndNode.GetOwnerIndex());

        private bool JunctionChanged()
        {
            using var changes = changedJunctionLanes.ToEntityArray(Allocator.Temp);
            foreach (var lane in changes)
            {
                if (EntityManager.HasComponent<Owner>(lane))
                {
                    var owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (centerJunctions.Contains(owner) || centerEdges.Contains(owner)) return true;
                }
                var path = EntityManager.GetComponentData<Lane>(lane);
                if (centerEndpoints.Contains(path.m_StartNode) || centerEndpoints.Contains(path.m_EndNode) ||
                    TouchesAccess(path)) return true;
            }
            return false;
        }

        private bool ParkingChanged()
        {
            using var changes = changedParkingLanes.ToEntityArray(Allocator.Temp);
            foreach (var parking in changes)
            {
                var link = EntityManager.GetComponentData<LaneConnection>(parking);
                bool indexed = parkingLinks.TryGetValue(parking, out var old);
                bool relevant = TryParkingSource(link.m_StartLane, out var owner, out _, out var path);
                if (indexed != relevant) return true;
                if (indexed && !old.Matches(new ParkingLink(EntityManager, parking, link, owner, path))) return true;
            }
            return false;
        }

        private void RefreshGraph(Entity city, bool scannedAll)
        {
            routeClosures.Clear();
            try
            {
                RebuildConnections(city, scannedAll);
            }
            finally
            {
                InvalidateUpcomingRoutes();
            }
        }

        // Junctions can join two shared roads. Index both ends before deciding which
        // outgoing turns are legal, even when only one road's pathfinding data changed.
        private void IndexCenters(NativeArray<Entity> lanes)
        {
            int closed = 0;
            centerRoads.Clear();
            centerEndpoints.Clear();
            connectorEnds.Clear();
            centerEdges.Clear();
            centerJunctions.Clear();
            centerLanes.Clear();
            foreach (Entity candidate in lanes)
            {
                var kind = ClassifyCenter(candidate);
                if (kind == CenterKind.Unresolved) unresolvedCenter = true;
                if (kind == CenterKind.Closed && CloseLane(candidate)) closed++;
                if (kind != CenterKind.Shared) continue;
                touchedCenters.Add(candidate);
                centerLanes.Add(candidate);
                Entity owner = EntityManager.GetComponentData<Owner>(candidate).m_Owner;
                centerEdges.Add(owner);
                var path = EntityManager.GetComponentData<Lane>(candidate);
                centerEndpoints.Add(path.m_StartNode);
                centerEndpoints.Add(path.m_EndNode);
                if (EntityManager.HasComponent<Game.Net.Edge>(owner))
                {
                    var road = EntityManager.GetComponentData<Game.Net.Edge>(owner);
                    centerJunctions.Add(road.m_Start);
                    centerJunctions.Add(road.m_End);
                    var delta = EntityManager.GetComponentData<EdgeLane>(candidate).m_EdgeDelta;
                    AddConnectorEnd(road, owner, path.m_StartNode, delta.x);
                    AddConnectorEnd(road, owner, path.m_EndNode, delta.y);
                }
            }
            if (closed != 0)
                Mod.Log.Warn($"[SAFETY] Closed {closed} experimental center lanes to native pathfinding; ordinary lanes remain open. This is not a functional turn lane.");
        }

        private void RebuildConnections(Entity city, bool scannedAll)
        {
            snapshotCity = Entity.Null;
            wantedEntries.Clear();
            wantedExits.Clear();
            wantedRoadside.Clear();
            wantedDirectGates.Clear();
            exclusivePockets.Clear();
            pendingGraph = false;
            long indexStart = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            IndexExistingConnectors();
            unresolvedCenter = false;
            if (scannedAll)
            {
                using var lanes = allLanes.ToEntityArray(Allocator.Temp);
                touchedCenters.Clear();
                if (fullScanPending && lanes.Length == 0) return;
                IndexCenters(lanes);
            }
            if (TrafficWindow.Enabled) Observations.IndexTicks += System.Diagnostics.Stopwatch.GetTimestamp() - indexStart;
            if (touchedCenters.Count > 0) PrepareCenters();
            // New connector entities reach the native graph after this
            // system runs. Retry briefly before evaluating route access.
            if (pendingGraph && graphRetryFrames < 8) graphRetryFrames++;
            else if (!pendingGraph) graphRetryFrames = 0;
            if (pendingGraph && graphRetryFrames == 8)
                Mod.Log.Warn("[SAFETY] Shared-center route did not verify in the native graph; ordinary left turns remain available.");
            fullScanPending = unresolvedCenter || (pendingGraph && graphRetryFrames < 8);
            RetireUnusedConnectors(scannedAll);
            RestoreUnusedTurnGates(scannedAll);
            DrivewayEntries.Clear();
            foreach (var pair in knownRoadsideEntries)
            {
                if (!centerLanes.Contains(pair.Key.Center) ||
                    !knownRoadsideExits.ContainsKey(pair.Key) ||
                    !EntityManager.Exists(pair.Value) || EntityManager.HasComponent<Deleted>(pair.Value)) continue;
                // An ambiguous access is never a reason to divert a car.
                Entity destination = pair.Key.Destination;
                DrivewayEntries[destination] = DrivewayEntries.ContainsKey(destination)
                    ? Entity.Null : pair.Value;
            }
            if (!fullScanPending) snapshotCity = city;
            if (HasNoCenters(city))
            {
                parkingByEdge.Clear();
                buildingSidesByEdge.Clear();
                accessNodes.Clear();
                parkingLinks.Clear();
            }
        }

        private void PrepareCenters()
        {
            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            IndexBuildingParking();
            if (TrafficWindow.Enabled)
                Observations.RecordParking(System.Diagnostics.Stopwatch.GetTimestamp() - start);

            int gatedJunctions = 0;
            int gatedDirectTurns = 0;
            int centersWithoutExits = 0;
            var visitedNodeLanes = new HashSet<Entity>();
            foreach (var lane in touchedCenters)
            {
                ExcludeBicycles(lane);
                var gate = GateJunctionConnections(lane, visitedNodeLanes);
                gatedJunctions += gate.Closed;
                bool startExit = gate.StartTurnExit || EnsureMissingExits(lane, true);
                bool endExit = gate.EndTurnExit || EnsureMissingExits(lane, false);
                drivewaySpans.Clear();
                long roadsideStart = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                int roadsideExits = EnsureRoadsideTurns(lane);
                if (TrafficWindow.Enabled) Observations.RoadsideTicks += System.Diagnostics.Stopwatch.GetTimestamp() - roadsideStart;
                bool bothEnds = startExit && endExit;
                bool startReady = startExit && EnsureEntry(lane, true, bothEnds);
                bool endReady = endExit && EnsureEntry(lane, false, bothEnds);
                if (!startReady && !endReady && roadsideExits == 0)
                {
                    if (CloseLane(lane)) centersWithoutExits++;
                    continue;
                }
                PrepareControlledLane(lane, startReady, endReady);
                if (startReady) gatedDirectTurns += GateDirectLeftTurns(lane, true);
                if (endReady) gatedDirectTurns += GateDirectLeftTurns(lane, false);
            }
            if (gatedJunctions != 0)
                Mod.Log.Info($"[TURN-LANE] Closed {gatedJunctions} shared center-to-junction connectors that are not verified left-turn exits.");
            if (gatedDirectTurns != 0)
                Mod.Log.Info($"[TURN-LANE] Routed {gatedDirectTurns} ordinary-lane left-turn connectors through the short center approach.");
            if (centersWithoutExits != 0)
                Mod.Log.Warn($"[SAFETY] Closed {centersWithoutExits} shared center lanes without a complete permitted turn and entry.");
        }

        private bool CloseLane(Entity lane, bool forbid = false)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue &&
                (!forbid || (car.m_Flags & CarLaneFlags.Forbidden) != 0)) return false;
            if (forbid) car.m_Flags |= CarLaneFlags.Forbidden;
            car.m_BlockageStart = 0;
            car.m_BlockageEnd = byte.MaxValue;
            EntityManager.SetComponentData(lane, car);
            MarkPathChanged(lane);
            return true;
        }

        private bool IsApproachLane(Entity lane) =>
            EntityManager.Exists(lane) && !EntityManager.HasComponent<SlaveLane>(lane) && IsOrdinaryCarLane(lane);

        private bool IsOrdinaryCarLane(Entity lane)
        {
            if (!EntityManager.HasComponent<EdgeLane>(lane) || !EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                !EntityManager.HasComponent<Curve>(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                !SupportsCars(lane)) return false;
            var flags = EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags;
            return (flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                CarLaneFlags.SideConnection | CarLaneFlags.Roundabout)) == 0;
        }

        private bool SupportsCars(Entity lane)
        {
            if (!EntityManager.HasComponent<PrefabRef>(lane)) return false;
            var prefab = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
            return EntityManager.HasComponent<CarLaneData>(prefab) &&
                (EntityManager.GetComponentData<CarLaneData>(prefab).m_RoadTypes & RoadTypes.Car) != 0;
        }

        private void ExcludeBicycles(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if ((car.m_Flags & CarLaneFlags.ForbidBicycles) != 0) return;
            car.m_Flags |= CarLaneFlags.ForbidBicycles;
            EntityManager.SetComponentData(lane, car);
            MarkPathChanged(lane);
        }

        private void OpenTurnExit(Entity lane)
        {
            if (ReopenLane(lane))
                Mod.Log.Info($"[TURN-LANE] Enabled native left-turn exit {lane} from shared center.");
        }

        private bool ReopenLane(Entity lane, bool clearForbidden = false)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            // Earlier TWTL builds fully blocked every center connector. This
            // exact full interval is the gate we can safely reverse here.
            if (car.m_BlockageStart != 0 || car.m_BlockageEnd != byte.MaxValue) return false;
            if (clearForbidden) car.m_Flags &= ~CarLaneFlags.Forbidden;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            EntityManager.SetComponentData(lane, car);
            MarkPathChanged(lane);
            return true;
        }

        internal static bool IsNativeLeftExit(CarLaneFlags flags, bool leftHandTraffic)
        {
            CarLaneFlags desired = leftHandTraffic
                ? CarLaneFlags.TurnRight | CarLaneFlags.GentleTurnRight
                : CarLaneFlags.TurnLeft | CarLaneFlags.GentleTurnLeft;
            CarLaneFlags excluded = CarLaneFlags.Forward | CarLaneFlags.Roundabout |
                CarLaneFlags.UTurnLeft | CarLaneFlags.UTurnRight |
                (leftHandTraffic
                    ? CarLaneFlags.TurnLeft | CarLaneFlags.GentleTurnLeft
                    : CarLaneFlags.TurnRight | CarLaneFlags.GentleTurnRight);
            return (flags & desired) != 0 && (flags & excluded) == 0;
        }

        private void PrepareControlledLane(Entity lane, bool startReady, bool endReady)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            bool changed = false;
            if ((car.m_Flags & CarLaneFlags.Forbidden) != 0)
            {
                car.m_Flags &= ~CarLaneFlags.Forbidden;
                changed = true;
            }
            // Entry must use the short directed connector. Do not expose the
            // shared corridor as an ordinary lane-passing target.
            if ((car.m_Flags & CarLaneFlags.ForbidPassing) == 0)
            {
                car.m_Flags |= CarLaneFlags.ForbidPassing;
                changed = true;
            }
            float controlledSpeed = (float)options.SpeedLimit;
            if (car.m_SpeedLimit > controlledSpeed || Math.Abs(car.m_SpeedLimit - 5f) < 0.01f)
            {
                car.m_SpeedLimit = controlledSpeed;
                changed = true;
            }
            if (car.m_BlockageStart == 0 &&
                car.m_BlockageEnd == byte.MaxValue)
            {
                // Prior TWTL versions closed this exact shared center when one
                // endpoint had no node connector. An exit at the other end
                // is sufficient for a turn pocket on this edge.
                car.m_BlockageStart = byte.MaxValue;
                car.m_BlockageEnd = 0;
                changed = true;
            }
            double length = EntityManager.GetComponentData<Curve>(lane).m_Length;
            bool owned = EntityManager.HasComponent<TurnLaneJunctionCut>(lane);
            var old = owned ? EntityManager.GetComponentData<TurnLaneJunctionCut>(lane) : default;
            bool ours = owned && car.m_BlockageStart == old.First && car.m_BlockageEnd == old.Last;
            if (!ours && length > 0 && car.m_BlockageStart <= car.m_BlockageEnd)
            {
                // Recognize the exact middle blockage from the older prototype.
                Interval middle = TransitCut.Plan(length, options);
                ours = car.m_BlockageStart == (byte)Math.Floor(255d * middle.Min / length) &&
                    car.m_BlockageEnd == (byte)Math.Ceiling(255d * middle.Max / length);
            }
            if (ours || car.m_BlockageStart > car.m_BlockageEnd)
            {
                drivewaySpans.Sort((a, b) => a.Min.CompareTo(b.Min));
                bool cut = TransitCut.TryJunctionCut(length, options.TransitionLength * 0.6,
                    startReady, endReady, drivewaySpans, out byte first, out byte last);
                if (cut && (!owned || old.First != first || old.Last != last))
                {
                    var marker = new TurnLaneJunctionCut { First = first, Last = last };
                    if (owned) EntityManager.SetComponentData(lane, marker);
                    else EntityManager.AddComponentData(lane, marker);
                    routeClosures.CloseTurn(lane);
                }
                else if (!cut && owned) EntityManager.RemoveComponent<TurnLaneJunctionCut>(lane);
                if (car.m_BlockageStart != first || car.m_BlockageEnd != last)
                {
                    car.m_BlockageStart = first;
                    car.m_BlockageEnd = last;
                    changed = true;
                }
            }
            if (!changed) return;
            EntityManager.SetComponentData(lane, car);
            MarkPathChanged(lane);
            Mod.Log.Info($"[TURN-LANE] Prepared center {lane} for controlled entry; native speed limit={car.m_SpeedLimit}, blockage={car.m_BlockageStart}..{car.m_BlockageEnd}.");
        }

        private bool HasCenterPrefab(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if ((car.m_Flags & CarLaneFlags.Twoway) == 0 &&
                !EntityManager.HasComponent<MasterLane>(lane)) return false;
            if (!EntityManager.HasComponent<PrefabRef>(lane)) return false;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            return prefabs != null && prefabs.TryGetSpecificPrefab<NetLanePrefab>(
                EntityManager.GetComponentData<PrefabRef>(lane), out var prefab) &&
                TurnLanePrefabSystem.IsCenterLane(prefab.name);
        }

        internal bool IsSharedCenter(Entity lane) => ClassifyCenter(lane) == CenterKind.Shared;

        private CenterKind ClassifyCenter(Entity lane)
        {
            if (!HasCenterPrefab(lane)) return CenterKind.None;
            if (!EntityManager.HasComponent<Owner>(lane)) return CenterKind.Unresolved;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.HasComponent<PrefabRef>(owner)) return CenterKind.Unresolved;

            var reference = EntityManager.GetComponentData<PrefabRef>(owner);
            if (!centerRoads.TryGetValue(reference.m_Prefab, out var kind))
            {
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                if (!prefabs.TryGetSpecificPrefab<NetGeometryPrefab>(reference, out var road))
                    return CenterKind.Unresolved;
                kind = CenterKind.None;
                if (road is INetworkBuilderPrefab built)
                {
                    if (built.Config == null) return CenterKind.Unresolved;
                    if (SupportsTurnLane(road, built.Config)) kind = CenterKind.Shared;
                    else if (HasExperimentalSection(built)) kind = CenterKind.Closed;
                }
                centerRoads[reference.m_Prefab] = kind;
            }
            // A grouped master or slave can share the prefab but never the physical lane.
            if (kind == CenterKind.Shared && (EntityManager.HasComponent<MasterLane>(lane) ||
                EntityManager.HasComponent<SlaveLane>(lane))) return CenterKind.Closed;
            return kind;
        }

        // Inspect the resolved cross-section, including Road Builder groups,
        // variants and aggregates. The prefab is in canonical right-hand order.
        // The game mirrors it for left-hand traffic during composition.
        private static bool SupportsTurnLane(NetGeometryPrefab road, INetworkConfig? config)
        {
            if (config?.Category != RoadCategory.Road || config.Lanes == null ||
                road.m_Sections == null) return false;
            int requested = 0;
            foreach (var lane in config.Lanes)
                if (TurnLanePrefabSystem.IsSection(lane.SectionPrefabName) ||
                    lane.GroupPrefabName == TurnLanePrefabSystem.GroupName) requested++;
            if (requested != 1) return false;

            var strips = new List<RoadStrip>(road.m_Sections.Length);
            foreach (var item in road.m_Sections)
            {
                var section = item.m_Section;
                if (section == null) return false;
                if (TurnLanePrefabSystem.IsSection(section.name))
                {
                    // NoDirection sections can inherit Invert from the drag
                    // position. The center's physical lane is bidirectional.
                    strips.Add(new RoadStrip(StripKind.SharedTurn));
                    continue;
                }
                // Road Builder inserts this zero-width placeholder for even
                // lane counts, including asymmetric 1 + center + 2 layouts.
                if (section.name == "Road Median 0" && section.CalculateWidth() == 0f) continue;

                bool travel = false;
                foreach (var car in section.FindLanes<Game.Prefabs.CarLane>())
                {
                    if ((car.m_RoadType & RoadTypes.Car) == 0) continue;
                    if (car.m_Twoway) return false;
                    if (!car.m_BusLane) travel = true;
                }
                // Only ordinary lanes can provide access. Outer features such
                // as sidewalks, parking and bike lanes may vary independently.
                StripKind kind = section.IsMedian() ? StripKind.RaisedMedian :
                    section.FindLanes<Game.Prefabs.TrackLane>().Count != 0 ? StripKind.TramOnly :
                    travel ? StripKind.Travel : StripKind.Barrier;
                strips.Add(new RoadStrip(kind, item.m_Invert ?
                    Twtl.Core.Direction.Backward : Twtl.Core.Direction.Forward));
            }
            return RoadValidation.Configuration(strips, Handedness.Right).Status == ValidationStatus.Valid;
        }

        private void SetLaneConnection(Entity lane, Entity start, float startPosition,
            Entity end, float endPosition)
        {
            var connection = new LaneConnection
            {
                m_StartLane = start,
                m_StartPosition = startPosition,
                m_EndLane = end,
                m_EndPosition = endPosition
            };
            if (EntityManager.HasComponent<LaneConnection>(lane))
                EntityManager.SetComponentData(lane, connection);
            else EntityManager.AddComponentData(lane, connection);
        }

        private void InvalidateUpcomingRoutes()
        {
            if (routeClosures.IsEmpty) return;
            using (var vehicles = routedCars.ToEntityArray(Allocator.Temp))
                foreach (Entity vehicle in vehicles)
                {
                    var current = EntityManager.GetComponentData<Game.Vehicles.CarCurrentLane>(vehicle);
                    bool finishingTurn = routeClosures.FinishingClosedTurn(current.m_Lane, current.m_ChangeLane);
                    var owner = EntityManager.GetComponentData<PathOwner>(vehicle);
                    if ((owner.m_State & (PathFlags.Pending | PathFlags.Scheduled)) != 0) continue;
                    bool usesConnector = false;
                    var upcoming = EntityManager.GetBuffer<Game.Vehicles.CarNavigationLane>(vehicle, true);
                    for (int i = 0; i < upcoming.Length; i++)
                        if (routeClosures.RequiresNewRoute(upcoming[i].m_Lane, current.m_Lane, current.m_ChangeLane, finishingTurn))
                        {
                            usesConnector = true;
                            break;
                        }
                    if (!usesConnector)
                    {
                        var path = EntityManager.GetBuffer<PathElement>(vehicle, true);
                        for (int i = Math.Max(0, owner.m_ElementIndex); i < path.Length; i++)
                            if (routeClosures.RequiresNewRoute(path[i].m_Target, current.m_Lane, current.m_ChangeLane, finishingTurn))
                            {
                                usesConnector = true;
                                break;
                            }
                    }
                    if (!usesConnector) continue;
                    owner.m_State |= PathFlags.Obsolete;
                    EntityManager.SetComponentData(vehicle, owner);
                }
        }

        internal bool FindDrivewayExit(TurnLaneRoadsideEntry turn, out Entity exit)
        {
            return knownRoadsideExits.TryGetValue((turn.Center, turn.Destination), out exit) &&
                EntityManager.Exists(exit) && !EntityManager.HasComponent<Deleted>(exit) &&
                EntityManager.HasComponent<LaneConnection>(exit) &&
                EntityManager.HasComponent<TurnLaneRoadsideExit>(exit) &&
                EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit).Departing == turn.Departing;
        }

        internal bool VerifyDriveway(Entity source, Entity entry, Entity center, Entity destination,
            Entity exit, bool departing)
        {
            var queue = World.GetExistingSystemManaged<PathfindQueueSystem>();
            if (queue == null)
            {
                if (TrafficWindow.Enabled) Observations.MissingGraph++;
                return false;
            }
            var graph = queue.GetDataContainer(out var handle);
            handle.Complete();
            if (!graph.GetEdge(source, out _) || !graph.GetEdge(entry, out _) ||
                !graph.GetEdge(center, out _) || !graph.GetEdge(destination, out _) ||
                !graph.GetEdge(exit, out _))
            {
                if (TrafficWindow.Enabled) Observations.MissingGraph++;
                return false;
            }
            // On a merge, the two road-facing links must exist in the graph.
            // The private center span is checked for direction and blockages
            // by DrivewayRoutingSystem before inserting its three steps.
            float sourceLimit = EntityManager.GetComponentData<Curve>(source).m_Length +
                EntityManager.GetComponentData<Curve>(entry).m_Length + 10f;
            if (!GraphPathContains(graph, source, .01f, entry, .95f, entry, Entity.Null, sourceLimit))
            {
                if (TrafficWindow.Enabled) Observations.EntryFailed++;
                return false;
            }
            // The private entry has no graph link into the shared lane. Verify
            // the independent center-to-property leg from the exact join point.
            if (!departing && !GraphPathContains(graph, center,
                EntityManager.GetComponentData<LaneConnection>(entry).m_EndPosition,
                exit, .95f, center, exit, EntityManager.GetComponentData<Curve>(center).m_Length +
                EntityManager.GetComponentData<Curve>(exit).m_Length + 10f))
            {
                if (TrafficWindow.Enabled) Observations.CenterFailed++;
                return false;
            }
            // Parking is terminal and uses a different path method. For a
            // road-owned access verify that the final link can be driven too.
            bool verified = EntityManager.HasComponent<Game.Net.ParkingLane>(destination) ||
                GraphPathContains(graph, exit, 0.05f, destination, 0.99f, destination, Entity.Null,
                    EntityManager.GetComponentData<Curve>(exit).m_Length +
                    EntityManager.GetComponentData<Curve>(destination).m_Length + 5f);
            if (!verified && TrafficWindow.Enabled) Observations.ExitFailed++;
            return verified;
        }

        private bool RouteThroughCenter(NativePathfindData graph, Entity source,
            Entity entry, Entity center, Entity exit)
        {
            if (!graph.GetEdge(exit, out _)) return false;
            float sourceLimit = EntityManager.GetComponentData<Curve>(source).m_Length +
                EntityManager.GetComponentData<Curve>(entry).m_Length + 10f;
            return GraphPathContains(graph, source, 0.01f, entry, 0.95f,
                entry, Entity.Null, sourceLimit) && CenterPathContains(graph, entry, center, exit);
        }

        private bool CenterPathContains(NativePathfindData graph, Entity entry, Entity center, Entity exit)
        {
            float exitLimit = EntityManager.GetComponentData<Curve>(entry).m_Length +
                EntityManager.GetComponentData<Curve>(center).m_Length +
                EntityManager.GetComponentData<Curve>(exit).m_Length + 10f;
            return GraphPathContains(graph, entry, 0.05f, exit, 0.95f,
                    center, exit, exitLimit);
        }

        private static bool GraphPathContains(NativePathfindData graph, Entity start,
            float startPosition, Entity end, float endPosition,
            Entity requiredFirst, Entity requiredSecond, float maxLength)
        {
            var parameters = new PathfindParameters
            {
                m_Methods = PathMethod.Road | PathMethod.MediumRoad,
                m_PathfindFlags = PathfindFlags.Stable | PathfindFlags.NoHeuristics,
                m_Weights = new PathfindWeights(1f, 1f, 1f, 1f),
                m_MaxSpeed = new float2(30f, 30f),
                m_WalkSpeed = new float2(1f, 1f),
                m_MaxCost = 1000f,
                m_MaxResultCount = 1
            };
            var action = new PathfindActionData(1, 1, Allocator.Temp,
                parameters, SetupTargetType.CurrentLocation, SetupTargetType.CurrentLocation);
            try
            {
                action.m_StartTargets[0] = new PathTarget(start, start, startPosition, 0f);
                action.m_EndTargets[0] = new PathTarget(end, end, endPosition, 0f);
                PathfindJobs.PathfindJob.Execute(graph, Allocator.Temp,
                    new Unity.Mathematics.Random(1u), default(PathfindHeuristicData),
                    30f, 30f, ref action);
                var result = action.m_Result[0];
                bool foundFirst = false;
                bool foundSecond = requiredSecond == Entity.Null;
                for (int i = 0; i < action.m_Path.Length; i++)
                {
                    foundFirst |= action.m_Path[i].m_Target == requiredFirst;
                    foundSecond |= action.m_Path[i].m_Target == requiredSecond;
                }
                return result.m_ErrorCode == 0 && result.m_PathLength > 0 &&
                    result.m_PathLength <= maxLength &&
                    foundFirst && foundSecond;
            }
            finally { action.Dispose(); }
        }

        private static bool HasExperimentalSection(INetworkBuilderPrefab built)
        {
            // Also catch unsupported placements of the selectable section.
            var lanes = built.Config?.Lanes;
            if (lanes == null) return false;
            foreach (var lane in lanes)
            {
                string section = lane.SectionPrefabName ?? "";
                if (section == "TWTL NATIVE TWO-WAY UNSAFE TEST 3m" ||
                    section == "TWTL MEDIAN GRAPH TEST 3m" ||
                    section == "TWTL MEDIAN-FLAG GRAPH TEST 3m" ||
                    section == "TWTL ZERO-WIDTH SEPARATOR GRAPH TEST 3m" ||
                    section == "TWTL SEPARATOR GRAPH TEST 3m" ||
                    TurnLanePrefabSystem.IsSection(section) ||
                    lane.GroupPrefabName == TurnLanePrefabSystem.GroupName) return true;
            }
            return false;
        }
    }
}
