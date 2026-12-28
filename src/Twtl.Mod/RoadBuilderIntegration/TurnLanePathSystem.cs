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
        private readonly Dictionary<Entity, bool> unsafeRoadPrefabs = new Dictionary<Entity, bool>();
        private readonly Dictionary<Entity, bool> drivableRoadPrefabs = new Dictionary<Entity, bool>();
        private readonly Dictionary<EntryKey, Entity> knownEntries = new Dictionary<EntryKey, Entity>();
        private readonly Dictionary<ExitKey, Entity> knownExits = new Dictionary<ExitKey, Entity>();
        private readonly Dictionary<RoadsideKey, Entity> knownRoadsideEntries = new Dictionary<RoadsideKey, Entity>();
        private readonly Dictionary<RoadsideKey, Entity> knownRoadsideExits = new Dictionary<RoadsideKey, Entity>();
        private readonly Dictionary<RoadsideKey, Entity> knownDrivewayEnds = new Dictionary<RoadsideKey, Entity>();
        private readonly HashSet<EntryKey> wantedEntries = new HashSet<EntryKey>();
        private readonly HashSet<ExitKey> wantedExits = new HashSet<ExitKey>();
        private readonly HashSet<RoadsideKey> wantedRoadside = new HashSet<RoadsideKey>();
        private readonly List<Interval> drivewaySpans = new List<Interval>();
        private readonly Dictionary<Entity, List<ParkingAccess>> parkingByEdge = new Dictionary<Entity, List<ParkingAccess>>();
        private readonly Dictionary<Entity, List<Entity>> buildingSidesByEdge = new Dictionary<Entity, List<Entity>>();
        private readonly HashSet<Entity> touchedCenters = new HashSet<Entity>();
        private readonly HashSet<Entity> wantedDirectGates = new HashSet<Entity>();
        private readonly HashSet<EntryKey> exclusivePockets = new HashSet<EntryKey>();
        private readonly HashSet<Entity> observedApproaches = new HashSet<Entity>();
        private readonly HashSet<Entity> observedClosedTurns = new HashSet<Entity>();
        private readonly HashSet<Entity> newlyClosedConnections = new HashSet<Entity>();
        private readonly HashSet<Entity> reportedClosedCenters = new HashSet<Entity>();
        private readonly HashSet<PathNode> centerEndpoints = new HashSet<PathNode>();
        private readonly HashSet<(Entity Node, Entity Edge, int Index)> connectorEnds =
            new HashSet<(Entity, Entity, int)>();
        private TrafficConnectors? traffic;
        private bool trafficChecked;
        private readonly HashSet<Entity> centerEdges = new HashSet<Entity>();
        private readonly HashSet<Entity> centerJunctions = new HashSet<Entity>();
        private readonly HashSet<int> accessNodes = new HashSet<int>();
        private readonly Dictionary<Entity, LaneConnection> parkingLinks = new Dictionary<Entity, LaneConnection>();
        private readonly HashSet<Entity> centerLanes = new HashSet<Entity>();
        internal bool HasCenterSnapshot(Entity city) =>
            city != Entity.Null && city == snapshotCity && city == lastCity && !fullScanPending;
        internal bool ContainsCenter(Entity lane) => centerLanes.Contains(lane);
        internal readonly Dictionary<Entity, Entity> DrivewayEntries = new Dictionary<Entity, Entity>();
        internal readonly Dictionary<Entity, TurnLaneRoadsideEntry> NativeTurns =
            new Dictionary<Entity, TurnLaneRoadsideEntry>();
        private int lastIndexedParkingCount = -1;
        private int lastIndexedSideCount = -1;
        private readonly TwtlOptions options = new TwtlOptions();

        private readonly struct EntryKey : IEquatable<EntryKey>
        {
            public readonly Entity Center;
            public readonly bool AtStart;

            public EntryKey(Entity center, bool atStart)
            {
                Center = center;
                AtStart = atStart;
            }

            public bool Equals(EntryKey other) => Center == other.Center && AtStart == other.AtStart;
            public override bool Equals(object obj) => obj is EntryKey other && Equals(other);
            public override int GetHashCode() => (Center.GetHashCode() * 397) ^ AtStart.GetHashCode();
        }

        private readonly struct ExitKey : IEquatable<ExitKey>
        {
            public readonly Entity Center;
            public readonly Entity OriginalTurn;

            public ExitKey(Entity center, Entity originalTurn)
            {
                Center = center;
                OriginalTurn = originalTurn;
            }

            public bool Equals(ExitKey other) => Center == other.Center && OriginalTurn == other.OriginalTurn;
            public override bool Equals(object obj) => obj is ExitKey other && Equals(other);
            public override int GetHashCode() => (Center.GetHashCode() * 397) ^ OriginalTurn.GetHashCode();
        }

        private readonly struct RoadsideKey : IEquatable<RoadsideKey>
        {
            public readonly Entity Center;
            public readonly Entity Destination;

            public RoadsideKey(Entity center, Entity destination)
            {
                Center = center;
                Destination = destination;
            }

            public bool Equals(RoadsideKey other) => Center == other.Center && Destination == other.Destination;
            public override bool Equals(object obj) => obj is RoadsideKey other && Equals(other);
            public override int GetHashCode() => (Center.GetHashCode() * 397) ^ Destination.GetHashCode();
        }

        private readonly struct ParkingAccess
        {
            public readonly Entity Parking;
            public readonly Entity Side;
            public readonly float3 RoadPoint;
            public readonly float DistanceToParking;

            public ParkingAccess(Entity parking, Entity side, float3 roadPoint,
                float distanceToParking)
            {
                Parking = parking;
                Side = side;
                RoadPoint = roadPoint;
                DistanceToParking = distanceToParking;
            }
        }

        private readonly struct RoadsideTarget
        {
            public readonly Entity Destination;
            public readonly float3 RoadPoint;
            public readonly float3 BuildingPoint;
            public readonly float3 ExitPoint;
            public readonly float3 ExitTangent;
            public readonly float JoinPosition;
            public readonly PathNode ExitNode;
            public readonly PrefabRef Prefab;
            public readonly ushort CarriagewayGroup;

            public RoadsideTarget(Entity destination, float3 roadPoint,
                float3 buildingPoint, float3 exitPoint, float3 exitTangent,
                float joinPosition, PathNode exitNode, PrefabRef prefab,
                ushort carriagewayGroup)
            {
                Destination = destination;
                RoadPoint = roadPoint;
                BuildingPoint = buildingPoint;
                ExitPoint = exitPoint;
                ExitTangent = exitTangent;
                JoinPosition = joinPosition;
                ExitNode = exitNode;
                Prefab = prefab;
                CarriagewayGroup = carriagewayGroup;
            }
        }

        private readonly struct SideAccess
        {
            public readonly bool Departing;
            public readonly Entity Edge;
            public readonly Entity Lane;
            public readonly PathNode Target;
            public readonly float3 RoadPoint;
            public readonly float3 TargetPoint;

            public SideAccess(Entity edge, Entity lane, PathNode target,
                float3 roadPoint, float3 targetPoint, bool departing)
            {
                Departing = departing;
                Edge = edge;
                Lane = lane;
                Target = target;
                RoadPoint = roadPoint;
                TargetPoint = targetPoint;
            }
        }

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
            generatedEntries = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneEntry>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            generatedExits = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneExit>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            generatedRoadsideEntries = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneRoadsideEntry>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            generatedRoadsideExits = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneRoadsideExit>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            generatedDrivewayEnds = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneDrivewayEnd>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
            gatedDirectConnections = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<TurnLaneDirectGate>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() }
            });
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
                unsafeRoadPrefabs.Clear();
                drivableRoadPrefabs.Clear();
                reportedClosedCenters.Clear();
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
                RefreshPaint();
                if (TrafficWindow.Enabled) Observations.RecordGraph(
                    System.Diagnostics.Stopwatch.GetTimestamp() - graphStart, scannedAll, centerEdges.Count);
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
                if (!changedJunctionLanes.IsEmptyIgnoreFilter && JunctionChanged()) return true;
                if (!changedParkingLanes.IsEmptyIgnoreFilter && ParkingChanged()) return true;
            }
            if (changedLanes.IsEmptyIgnoreFilter) return false;
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            bool centerChanged = false;
            using var edges = changedLanes.ToEntityArray(Allocator.Temp);
            foreach (var lane in edges)
            {
                Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                bool structural = EntityManager.HasComponent<Created>(lane) ||
                    EntityManager.HasComponent<Updated>(lane);
                if (centerEdges.Contains(owner) && structural) return true;
                if (centerLanes.Contains(lane))
                {
                    centerChanged = true;
                    continue;
                }
                // A newly placed or previously blocked center isn't in the
                // snapshot. Check its native prefab before skipping an edit.
                var flags = EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags;
                if ((flags & CarLaneFlags.Twoway) == 0 && !EntityManager.HasComponent<MasterLane>(lane))
                    continue;
                if (EntityManager.HasComponent<PrefabRef>(lane) &&
                    prefabs.TryGetSpecificPrefab<NetLanePrefab>(EntityManager.GetComponentData<PrefabRef>(lane),
                        out var prefab) && TurnLanePrefabSystem.IsCenterLane(prefab.name)) return true;
            }
            scannedAll = false;
            return centerChanged;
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
                if (parkingLinks.TryGetValue(parking, out var old))
                {
                    // A pathfinding-only update on an unchanged stall doesn't
                    // move its driveway. Leave availability to the base game.
                    if (link.m_StartLane != old.m_StartLane || link.m_StartPosition != old.m_StartPosition ||
                        EntityManager.HasComponent<Updated>(parking) ||
                        EntityManager.HasComponent<Created>(parking)) return true;
                    continue;
                }
                Entity lane = link.m_StartLane;
                if (!EntityManager.HasComponent<Owner>(lane)) continue;
                Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if (centerEdges.Contains(owner) || (EntityManager.HasComponent<Lane>(lane) &&
                    TouchesAccess(EntityManager.GetComponentData<Lane>(lane)))) return true;
            }
            return false;
        }

        private void RefreshGraph(Entity city, bool scannedAll)
        {
            snapshotCity = Entity.Null;
            EntityQuery query = scannedAll ? allLanes : changedLanes;
            knownEntries.Clear();
            knownExits.Clear();
            knownRoadsideEntries.Clear();
            knownRoadsideExits.Clear();
            knownDrivewayEnds.Clear();
            wantedEntries.Clear();
            wantedExits.Clear();
            wantedRoadside.Clear();
            touchedCenters.Clear();
            wantedDirectGates.Clear();
            exclusivePockets.Clear();
            newlyClosedConnections.Clear();
            pendingGraph = false;
            using (var entries = generatedEntries.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entry in entries)
                {
                    var data = EntityManager.GetComponentData<TurnLaneEntry>(entry);
                    var key = new EntryKey(data.Center, data.AtStart);
                    if (!knownEntries.ContainsKey(key)) knownEntries.Add(key, entry);
                    else RetireEntry(entry, data.Edge);
                }
            }
            using (var exits = generatedExits.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity exit in exits)
                {
                    var data = EntityManager.GetComponentData<TurnLaneExit>(exit);
                    var key = new ExitKey(data.Center, data.OriginalTurn);
                    if (!knownExits.ContainsKey(key)) knownExits.Add(key, exit);
                    else RetireEntry(exit, data.Node);
                }
            }
            using (var entries = generatedRoadsideEntries.ToEntityArray(Allocator.Temp))
                foreach (Entity entry in entries)
                {
                    var data = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(entry);
                    var key = new RoadsideKey(data.Center, data.Destination);
                    if (!knownRoadsideEntries.ContainsKey(key)) knownRoadsideEntries.Add(key, entry);
                    else RetireEntry(entry, data.Edge);
                }
            using (var exits = generatedRoadsideExits.ToEntityArray(Allocator.Temp))
                foreach (Entity exit in exits)
                {
                    var data = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
                    var key = new RoadsideKey(data.Center, data.Destination);
                    if (!knownRoadsideExits.ContainsKey(key)) knownRoadsideExits.Add(key, exit);
                    else RetireEntry(exit, data.Edge);
                }
            using (var ends = generatedDrivewayEnds.ToEntityArray(Allocator.Temp))
                foreach (Entity end in ends)
                {
                    var data = EntityManager.GetComponentData<TurnLaneDrivewayEnd>(end);
                    var key = new RoadsideKey(data.Center, data.Access);
                    if (!knownDrivewayEnds.ContainsKey(key)) knownDrivewayEnds.Add(key, end);
                    else RetireEntry(end, data.Edge);
                }
            bool parkingIndexed = false;
            using (var lanes = query.ToEntityArray(Allocator.Temp))
            {
                if (fullScanPending && lanes.Length == 0) return;
                unsafeRoadPrefabs.Clear();
                drivableRoadPrefabs.Clear();
                centerEndpoints.Clear();
                connectorEnds.Clear();
                centerEdges.Clear();
                centerJunctions.Clear();
                centerLanes.Clear();
                unresolvedCenter = false;
                int closed = 0;
                int gatedJunctions = 0;
                int gatedDirectTurns = 0;
                int centersWithoutExits = 0;
                var visitedNodeLanes = new HashSet<Entity>();
                // A node connector may be shared by two adjacent TWTL road
                // pieces. Discover both endpoints before deciding which
                // connectors are legal exits from either piece.
                using (var allCenters = allLanes.ToEntityArray(Allocator.Temp))
                    foreach (Entity candidate in allCenters)
                        if (IsSharedCenter(candidate))
                        {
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
                for (int i = 0; i < lanes.Length; i++)
                {
                    Entity lane = lanes[i];
                    if (centerLanes.Contains(lane))
                    {
                        ExcludeBicycles(lane);
                        // All centers are known before the first access lookup.
                        if (!parkingIndexed)
                        {
                            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                            IndexBuildingParking();
                            if (TrafficWindow.Enabled)
                                Observations.RecordParking(System.Diagnostics.Stopwatch.GetTimestamp() - start);
                            parkingIndexed = true;
                        }
                        touchedCenters.Add(lane);
                        var gate = GateJunctionConnections(lane, visitedNodeLanes);
                        gatedJunctions += gate.Closed;
                        var startDiscovery = default(ExitDiscovery);
                        var endDiscovery = default(ExitDiscovery);
                        if (!gate.StartTurnExit)
                        {
                            startDiscovery = EnsureMissingExits(lane, true);
                            gate.StartTurnExit = startDiscovery.Created > 0;
                            gate.OpenExits += startDiscovery.Created;
                        }
                        if (!gate.EndTurnExit)
                        {
                            endDiscovery = EnsureMissingExits(lane, false);
                            gate.EndTurnExit = endDiscovery.Created > 0;
                            gate.OpenExits += endDiscovery.Created;
                        }
                        drivewaySpans.Clear();
                        int roadsideExits = EnsureRoadsideTurns(lane);
                        gate.OpenExits += roadsideExits;
                        if (gate.OpenExits == 0)
                        {
                            if (CloseLane(lane)) centersWithoutExits++;
                            int parkingCandidates = parkingByEdge.TryGetValue(
                                EntityManager.GetComponentData<Owner>(lane).m_Owner,
                                out List<ParkingAccess> access) ? access.Count : 0;
                            if (reportedClosedCenters.Add(lane))
                                Mod.Log.Warn($"[SAFETY] shared center {lane} has no verified left-turn exit; center path closed " +
                                    $"(building parking candidates={parkingCandidates}; " +
                                    $"length={EntityManager.GetComponentData<Curve>(lane).m_Length:0.0}; " +
                                    $"start node={gate.StartMatched}, approach={startDiscovery.HasApproach}, legal={startDiscovery.Legal}, aligned={startDiscovery.Aligned}; " +
                                    $"end node={gate.EndMatched}, approach={endDiscovery.HasApproach}, legal={endDiscovery.Legal}, aligned={endDiscovery.Aligned}).");
                        }
                        else
                        {
                            bool bothEnds = gate.StartTurnExit && gate.EndTurnExit;
                            bool startReady = gate.StartTurnExit && EnsureEntry(lane, true, bothEnds);
                            bool endReady = gate.EndTurnExit && EnsureEntry(lane, false, bothEnds);
                            if (!startReady && !endReady && roadsideExits == 0)
                            {
                                if (CloseLane(lane)) centersWithoutExits++;
                                continue;
                            }
                            reportedClosedCenters.Remove(lane);
                            PrepareControlledLane(lane, startReady, endReady);
                            if (startReady) gatedDirectTurns += GateDirectLeftTurns(lane, true);
                            if (endReady) gatedDirectTurns += GateDirectLeftTurns(lane, false);
                        }
                        continue;
                    }
                    if (!IsExperimentalCenter(lane)) continue;
                    if (CloseLane(lane)) closed++;
                }
                if (closed != 0)
                    Mod.Log.Warn($"[SAFETY] Closed {closed} experimental center lanes to native pathfinding; ordinary lanes remain open. This is not a functional turn lane.");
                if (gatedJunctions != 0)
                    Mod.Log.Info($"[TURN-LANE] Closed {gatedJunctions} shared center-to-junction connectors that are not verified left-turn exits.");
                if (gatedDirectTurns != 0)
                    Mod.Log.Info($"[TURN-LANE] Routed {gatedDirectTurns} ordinary-lane left-turn connectors through the short center approach.");
                if (centersWithoutExits != 0)
                    Mod.Log.Warn($"[SAFETY] Closed {centersWithoutExits} shared center lanes without a complete permitted turn and entry.");
                // New connector entities reach the native graph after this
                // system runs. Retry briefly before evaluating route access.
                if (pendingGraph && graphRetryFrames < 8) graphRetryFrames++;
                else if (!pendingGraph) graphRetryFrames = 0;
                if (pendingGraph && graphRetryFrames == 8)
                    Mod.Log.Warn("[SAFETY] Shared-center route did not verify in the native graph; ordinary left turns remain available.");
                fullScanPending = unresolvedCenter || (pendingGraph && graphRetryFrames < 8);
            }
            foreach (var pair in knownEntries)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wantedEntries.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                {
                    var data = EntityManager.GetComponentData<TurnLaneEntry>(pair.Value);
                    RetireEntry(pair.Value, data.Edge);
                }
            foreach (var pair in knownExits)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wantedExits.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                {
                    var data = EntityManager.GetComponentData<TurnLaneExit>(pair.Value);
                    RetireEntry(pair.Value, data.Node);
                }
            foreach (var pair in knownRoadsideEntries)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wantedRoadside.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                {
                    var data = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(pair.Value);
                    RetireEntry(pair.Value, data.Edge);
                }
            foreach (var pair in knownRoadsideExits)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wantedRoadside.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                {
                    var data = EntityManager.GetComponentData<TurnLaneRoadsideExit>(pair.Value);
                    RetireEntry(pair.Value, data.Edge);
                }
            foreach (var pair in knownDrivewayEnds)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wantedRoadside.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                    RetireEntry(pair.Value, EntityManager.GetComponentData<TurnLaneDrivewayEnd>(pair.Value).Edge);
            // A rebuilt or removed approach must give its original junction
            // turns back. Only reverse gates that this mod explicitly owns.
            using (var gates = gatedDirectConnections.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity connector in gates)
                {
                    var gate = EntityManager.GetComponentData<TurnLaneDirectGate>(connector);
                    if ((scannedAll || touchedCenters.Contains(gate.Center)) &&
                        !wantedDirectGates.Contains(connector))
                    {
                        if (EntityManager.HasComponent<Game.Net.CarLane>(connector))
                            ReopenLane(connector, clearForbidden: true);
                        EntityManager.RemoveComponent<TurnLaneDirectGate>(connector);
                    }
                }
            }
            InvalidateUpcomingRoutes(newlyClosedConnections);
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

        private bool CloseLane(Entity lane, bool forbid = false)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue &&
                (!forbid || (car.m_Flags & CarLaneFlags.Forbidden) != 0)) return false;
            if (forbid) car.m_Flags |= CarLaneFlags.Forbidden;
            car.m_BlockageStart = 0;
            car.m_BlockageEnd = byte.MaxValue;
            EntityManager.SetComponentData(lane, car);
            if (!EntityManager.HasComponent<Created>(lane) &&
                !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
            return true;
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
            if (!EntityManager.HasComponent<Created>(lane) && !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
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
            if (!EntityManager.HasComponent<Created>(lane) &&
                !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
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
                    newlyClosedConnections.Add(lane);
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
            if (!EntityManager.HasComponent<Created>(lane) &&
                !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
            Mod.Log.Info($"[TURN-LANE] Prepared center {lane} for controlled entry; native speed limit={car.m_SpeedLimit}, blockage={car.m_BlockageStart}..{car.m_BlockageEnd}.");
        }

        private struct JunctionGateResult
        {
            public int Closed;
            public bool StartMatched;
            public bool EndMatched;
            public int OpenExits;
            public bool StartTurnExit;
            public bool EndTurnExit;
        }

        internal bool IsSharedCenter(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if ((car.m_Flags & CarLaneFlags.Twoway) == 0 ||
                EntityManager.HasComponent<SlaveLane>(lane) ||
                EntityManager.HasComponent<MasterLane>(lane) ||
                !EntityManager.HasComponent<PrefabRef>(lane) ||
                !EntityManager.HasComponent<Owner>(lane)) return false;
            var prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
            if (prefabSystem == null) return false;
            var laneRef = EntityManager.GetComponentData<PrefabRef>(lane);
            if (!prefabSystem.TryGetSpecificPrefab<NetLanePrefab>(laneRef, out var lanePrefab) ||
                !TurnLanePrefabSystem.IsCenterLane(lanePrefab.name)) return false;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.Exists(owner) || !EntityManager.HasComponent<PrefabRef>(owner)) return false;
            Entity roadPrefabEntity = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (drivableRoadPrefabs.TryGetValue(roadPrefabEntity, out bool drivable)) return drivable;
            var roadRef = new PrefabRef(roadPrefabEntity);
            drivable = prefabSystem.TryGetSpecificPrefab<NetGeometryPrefab>(roadRef, out var road) &&
                road is INetworkBuilderPrefab built &&
                SupportsTurnLane(road, built.Config);
            drivableRoadPrefabs[roadPrefabEntity] = drivable;
            return drivable;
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

        private void AddConnectorEnd(Game.Net.Edge road, Entity owner, PathNode endpoint, float position)
        {
            // Traffic keys a lane end by its low byte and its owning road.
            // An interior split of an edge has no intersection handle.
            if (position != 0 && position != 1) return;
            connectorEnds.Add((position == 0 ? road.m_Start : road.m_End, owner,
                endpoint.GetLaneIndex() & 255));
        }

        private JunctionGateResult GateJunctionConnections(Entity centerEntity, HashSet<Entity> visited)
        {
            var result = new JunctionGateResult();
            Entity owner = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            if (!EntityManager.HasComponent<Game.Net.Edge>(owner) ||
                !EntityManager.HasComponent<Lane>(centerEntity)) return result;
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(owner);
            var center = EntityManager.GetComponentData<Lane>(centerEntity);
            GateNode(edge.m_Start, center, visited, ref result);
            if (edge.m_End != edge.m_Start) GateNode(edge.m_End, center, visited, ref result);
            return result;
        }

        private void GateNode(Entity node, Lane center, HashSet<Entity> visited, ref JunctionGateResult result)
        {
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node)) return;
            // Adding a path refresh marker can invalidate the live sublane buffer.
            using var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true)
                .ToNativeArray(Allocator.Temp);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity connector = subLanes[i].m_SubLane;
                if (!EntityManager.Exists(connector) ||
                    !EntityManager.HasComponent<NodeLane>(connector) ||
                    !EntityManager.HasComponent<Lane>(connector) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(connector) ||
                    EntityManager.HasComponent<TurnLaneExit>(connector) ||
                    EntityManager.HasComponent<Deleted>(connector) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(connector)) continue;
                var path = EntityManager.GetComponentData<Lane>(connector);
                bool startMatch = path.m_StartNode.Equals(center.m_StartNode) ||
                    path.m_EndNode.Equals(center.m_StartNode);
                bool endMatch = path.m_StartNode.Equals(center.m_EndNode) ||
                    path.m_EndNode.Equals(center.m_EndNode);
                if (!startMatch && !endMatch) continue;
                result.StartMatched |= startMatch;
                result.EndMatched |= endMatch;
                if (!visited.Add(connector)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(connector);
                bool incoming = centerEndpoints.Contains(path.m_EndNode);
                bool outgoing = path.m_StartNode.Equals(center.m_StartNode) ||
                    path.m_StartNode.Equals(center.m_EndNode);
                if (SupportsCars(connector) && TransitCut.AllowsJunctionExit(outgoing, incoming,
                    (car.m_Flags & CarLaneFlags.Twoway) != 0,
                    IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic)))
                {
                    ExcludeBicycles(connector);
                    OpenTurnExit(connector);
                    result.OpenExits++;
                    result.StartTurnExit |= path.m_StartNode.Equals(center.m_StartNode);
                    result.EndTurnExit |= path.m_StartNode.Equals(center.m_EndNode);
                    continue;
                }
                if (CloseLane(connector, incoming))
                {
                    result.Closed++;
                    newlyClosedConnections.Add(connector);
                    Mod.Log.Info($"[JUNCTION-GATE] node={node} connector={connector}; native full blockage at a shared center endpoint.");
                }
            }
        }

        private bool EnsureEntry(Entity centerEntity, bool atStart, bool bothEnds)
        {
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float approach = (float)options.TransitionLength;
            if (centerCurve.m_Length < (bothEnds ? 2f * approach + 10f : approach + 15f))
                return false;
            Entity edge = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity source = FindInnerApproach(edge, centerEntity, atStart, approach);
            if (source == Entity.Null) return false;

            var sourceCurve = EntityManager.GetComponentData<Curve>(source);
            float sourcePosition = math.clamp(1f - approach / sourceCurve.m_Length, 0.05f, 0.95f);
            Entity inside = InsideStreetLane(edge, source, centerCurve, sourcePosition);
            if (inside != Entity.Null) sourceCurve = EntityManager.GetComponentData<Curve>(inside);
            else if (EntityManager.HasComponent<MasterLane>(source)) return false;
            float centerPosition = atStart
                ? 0.6f * approach / centerCurve.m_Length
                : 1f - 0.6f * approach / centerCurve.m_Length;
            float3 from = MathUtils.Position(sourceCurve.m_Bezier, sourcePosition);
            float3 to = MathUtils.Position(centerCurve.m_Bezier, centerPosition);
            float3 fromTangent = math.normalizesafe(MathUtils.Tangent(sourceCurve.m_Bezier, sourcePosition));
            float3 toTangent = math.normalizesafe(MathUtils.Tangent(centerCurve.m_Bezier, centerPosition)) *
                (atStart ? -1f : 1f);
            if (math.lengthsq(fromTangent) < 0.5f || math.lengthsq(toTangent) < 0.5f ||
                math.distance(from, to) > 25f) return false;

            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            var sourcePath = EntityManager.GetComponentData<Lane>(source);
            var curve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(from, fromTangent, -toTangent, to)
            };
            curve.m_Length = MathUtils.Length(curve.m_Bezier);
            if (curve.m_Length < 5f || curve.m_Length > 35f) return false;

            var key = new EntryKey(centerEntity, atStart);
            if (!knownEntries.TryGetValue(key, out Entity entry) ||
                !EntityManager.Exists(entry) || EntityManager.HasComponent<Deleted>(entry))
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(centerEntity);
                entry = EntityManager.CreateEntity();
                EntityManager.AddComponentData(entry, prefab);
                EntityManager.AddComponentData(entry, new Owner { m_Owner = edge });
                EntityManager.AddComponentData(entry, default(NodeLane));
                EntityManager.AddComponent<Created>(entry);
                EntityManager.AddComponentData(entry, default(Lane));
                EntityManager.AddComponentData(entry, default(Curve));
                EntityManager.AddComponentData(entry, default(Game.Net.CarLane));
                EntityManager.AddComponentData(entry, new TurnLaneEntry
                {
                    InsideLane = inside,
                    Center = centerEntity,
                    Source = source,
                    Edge = edge,
                    AtStart = atStart
                });
                knownEntries[key] = entry;
                pendingGraph = true;
                Mod.Log.Info($"[TURN-LANE] Created {approach:0} m entry {entry}: {source} -> {centerEntity} ({(atStart ? "start" : "end")}).");
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneEntry>(entry);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, entry);
                EntityManager.SetComponentData(entry, new TurnLaneEntry
                {
                    InsideLane = inside,
                    Center = centerEntity,
                    Source = source,
                    Edge = edge,
                    AtStart = atStart
                });
            }

            EntityManager.SetComponentData(entry, new Lane
            {
                m_StartNode = new PathNode(sourcePath.m_MiddleNode, sourcePosition),
                m_MiddleNode = new PathNode(entry, (ushort)0),
                m_EndNode = new PathNode(centerPath.m_MiddleNode, centerPosition)
            });
            EntityManager.SetComponentData(entry, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(entry);
            car.m_Flags = CarLaneFlags.ForbidPassing | CarLaneFlags.Unsafe | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = (float)options.SpeedLimit;
            car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = EntityManager.GetComponentData<Game.Net.CarLane>(source)
                .m_CarriagewayGroup;
            EntityManager.SetComponentData(entry, car);
            SetLaneConnection(entry, source, sourcePosition,
                centerEntity, centerPosition);
            if (!EntityManager.HasComponent<Created>(entry) &&
                !EntityManager.HasComponent<Updated>(entry) &&
                !EntityManager.HasComponent<PathfindUpdated>(entry))
                EntityManager.AddComponent<PathfindUpdated>(entry);
            EnsureSubLane(edge, entry, centerEntity);
            wantedEntries.Add(key);
            return true;
        }

        private void IndexBuildingParking()
        {
            parkingByEdge.Clear();
            buildingSidesByEdge.Clear();
            accessNodes.Clear();
            parkingLinks.Clear();
            var sidesByTarget = new Dictionary<int, List<SideAccess>>();
            // Discard unrelated roads before doing per-entity lookups. Keep the
            // original node-owner test below, including indirect building owners.
            sideConnections.CompleteDependency();
            var ownerType = GetComponentTypeHandle<Owner>(true);
            var entityType = GetEntityTypeHandle();
            using (var chunks = sideConnections.ToArchetypeChunkArray(Allocator.Temp))
            foreach (var chunk in chunks)
            {
                var owners = chunk.GetNativeArray(ref ownerType);
                var sides = chunk.GetNativeArray(entityType);
                for (int i = 0; i < sides.Length; i++)
                {
                    Entity edge = owners[i].m_Owner;
                    if (!centerEdges.Contains(edge)) continue;
                    Entity side = sides[i];
                    if (EntityManager.HasComponent<TurnLaneRoadsideExit>(side) ||
                        EntityManager.HasComponent<TurnLaneDrivewayEnd>(side)) continue;
                    var car = EntityManager.GetComponentData<Game.Net.CarLane>(side);
                    if ((car.m_Flags & CarLaneFlags.SideConnection) == 0 || !SupportsCars(side) ||
                        (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue))
                        continue;
                    if (!EntityManager.Exists(edge) ||
                        !EntityManager.HasComponent<Game.Net.Edge>(edge)) continue;
                    var path = EntityManager.GetComponentData<Lane>(side);
                    bool departing = path.m_EndNode.GetOwnerIndex() == edge.Index;
                    if ((path.m_StartNode.GetOwnerIndex() == edge.Index) == departing ||
                        EntityManager.HasComponent<SlaveLane>(side)) continue;
                    var curve = EntityManager.GetComponentData<Curve>(side).m_Bezier;
                    PathNode property = departing ? path.m_StartNode : path.m_EndNode;
                    var candidate = new SideAccess(edge, side, property,
                        MathUtils.Position(curve, departing ? 1f : 0f),
                        MathUtils.Position(curve, departing ? 0f : 1f), departing);
                    int targetIndex = property.GetOwnerIndex();
                    if (targetIndex > 0) accessNodes.Add(targetIndex);
                    if (!sidesByTarget.TryGetValue(targetIndex, out List<SideAccess> list))
                        sidesByTarget.Add(targetIndex, list = new List<SideAccess>());
                    list.Add(candidate);
                }
            }
            IndexBuildingSides(sidesByTarget);
            using (var lanes = parkingLanes.ToEntityArray(Allocator.Temp))
                foreach (Entity parking in lanes)
                {
                    var access = EntityManager.GetComponentData<LaneConnection>(parking);
                    Entity roadLane = access.m_StartLane;
                    if (!EntityManager.HasComponent<Owner>(roadLane)) continue;
                    Entity roadOwner = EntityManager.GetComponentData<Owner>(roadLane).m_Owner;
                    bool direct = EntityManager.HasComponent<EdgeLane>(roadLane) &&
                        EntityManager.HasComponent<Game.Net.Edge>(roadOwner);
                    if (direct ? !centerEdges.Contains(roadOwner) : sidesByTarget.Count == 0) continue;
                    if (!EntityManager.HasComponent<Lane>(roadLane)) continue;
                    var sourcePath = EntityManager.GetComponentData<Lane>(roadLane);
                    if (!direct && !sidesByTarget.ContainsKey(sourcePath.m_StartNode.GetOwnerIndex()) &&
                        !sidesByTarget.ContainsKey(sourcePath.m_MiddleNode.GetOwnerIndex()) &&
                        !sidesByTarget.ContainsKey(sourcePath.m_EndNode.GetOwnerIndex())) continue;
                    parkingLinks[parking] = access;
                    if (!EntityManager.HasComponent<Game.Net.CarLane>(roadLane) ||
                        !EntityManager.HasComponent<Curve>(roadLane) || !SupportsCars(roadLane) ||
                        !IsBuildingOwned(EntityManager.GetComponentData<Owner>(parking).m_Owner)) continue;
                    var road = EntityManager.GetComponentData<Game.Net.CarLane>(roadLane);
                    if ((road.m_Flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                        CarLaneFlags.SideConnection)) != 0) continue;
                    if (direct)
                    {
                        var roadCurve = EntityManager.GetComponentData<Curve>(roadLane).m_Bezier;
                        AddParkingAccess(roadOwner, parking, Entity.Null,
                            MathUtils.Position(roadCurve,
                                math.clamp(access.m_StartPosition, 0f, 1f)), 0f);
                        continue;
                    }
                    var parkingCurve = EntityManager.GetComponentData<Curve>(parking).m_Bezier;
                    float3 parkingStart = MathUtils.Position(parkingCurve, 0f);
                    foreach (PathNode node in new[] { sourcePath.m_StartNode,
                        sourcePath.m_MiddleNode, sourcePath.m_EndNode })
                    {
                        if (!sidesByTarget.TryGetValue(node.GetOwnerIndex(),
                            out List<SideAccess> candidates)) continue;
                        foreach (var side in candidates)
                            if (!side.Departing && side.Target.OwnerEquals(node))
                            {
                                float distance = math.distance(side.TargetPoint, parkingStart);
                                if (distance < 40f)
                                    AddParkingAccess(side.Edge, parking, side.Lane,
                                        side.RoadPoint, distance);
                            }
                    }
                }
            // A parking stall can establish ownership even when the internal
            // approach lane itself has no building in its owner chain.
            foreach (var group in parkingByEdge)
                foreach (var access in group.Value)
                    if (access.Side != Entity.Null) AddBuildingSide(group.Key, access.Side);
            if (graphRetryFrames == 0)
            {
                int count = 0;
                foreach (var group in parkingByEdge.Values) count += group.Count;
                int sides = 0;
                foreach (var group in buildingSidesByEdge.Values) sides += group.Count;
                if (count != lastIndexedParkingCount || sides != lastIndexedSideCount)
                {
                    Mod.Log.Info($"[TURN-LANE] Across {centerEdges.Count} shared road edges: {count} parking accesses, {sides} building connectors in both directions.");
                    lastIndexedParkingCount = count;
                    lastIndexedSideCount = sides;
                }
            }
        }

        private void AddBuildingSide(Entity edge, Entity side)
        {
            if (!buildingSidesByEdge.TryGetValue(edge, out List<Entity> list))
                buildingSidesByEdge.Add(edge, list = new List<Entity>());
            if (!list.Contains(side)) list.Add(side);
        }

        private void IndexBuildingSides(Dictionary<int, List<SideAccess>> sidesByTarget)
        {
            if (sidesByTarget.Count == 0) return;
            // Only walk an ownership chain if a lane actually touches a candidate
            // node. Resolve each target once, regardless of the number of stalls.
            var pending = new HashSet<int>(sidesByTarget.Keys);
            pending.RemoveWhere(index => index <= 0);
            buildingOwnedLanes.CompleteDependency();
            var laneType = GetComponentTypeHandle<Lane>(true);
            var ownerType = GetComponentTypeHandle<Owner>(true);
            using (var chunks = buildingOwnedLanes.ToArchetypeChunkArray(Allocator.Temp))
            foreach (var chunk in chunks)
            {
                var lanes = chunk.GetNativeArray(ref laneType);
                var owners = chunk.GetNativeArray(ref ownerType);
                for (int i = 0; i < lanes.Length; i++)
                {
                    if (pending.Count == 0) return;
                    var path = lanes[i];
                    int a = path.m_StartNode.GetOwnerIndex();
                    int b = path.m_MiddleNode.GetOwnerIndex();
                    int c = path.m_EndNode.GetOwnerIndex();
                    if (!pending.Contains(a) && !pending.Contains(b) && !pending.Contains(c)) continue;
                    if (!IsBuildingOwned(owners[i].m_Owner)) continue;
                    Resolve(a);
                    Resolve(b);
                    Resolve(c);
                }
            }

            void Resolve(int index)
            {
                if (!pending.Remove(index)) return;
                foreach (var side in sidesByTarget[index])
                {
                    AddBuildingSide(side.Edge, side.Lane);
                }
            }
        }

        internal bool IsBuildingOwned(Entity owner)
        {
            int depth = 0;
            while (EntityManager.Exists(owner) &&
                !EntityManager.HasComponent<Game.Buildings.Building>(owner) &&
                EntityManager.HasComponent<Owner>(owner) && depth++ < 8)
                owner = EntityManager.GetComponentData<Owner>(owner).m_Owner;
            return EntityManager.Exists(owner) &&
                EntityManager.HasComponent<Game.Buildings.Building>(owner);
        }

        private void AddParkingAccess(Entity edge, Entity parking, Entity side,
            float3 roadPoint, float distanceToParking)
        {
            if (!parkingByEdge.TryGetValue(edge, out List<ParkingAccess> list))
                parkingByEdge.Add(edge, list = new List<ParkingAccess>());
            for (int i = 0; i < list.Count; i++)
                if (list[i].Parking == parking)
                {
                    if (distanceToParking < list[i].DistanceToParking)
                        list[i] = new ParkingAccess(parking, side, roadPoint,
                            distanceToParking);
                    return;
                }
            list.Add(new ParkingAccess(parking, side, roadPoint,
                distanceToParking));
        }

        private int EnsureRoadsideTurns(Entity centerEntity)
        {
            // Join an inbound lane before its shared property node. Joining
            // the node itself can give through traffic a new road shortcut.
            Entity edge = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            if (centerCurve.m_Length < 25f)
            {
                if (TrafficWindow.Enabled) Observations.TooShort++;
                return 0;
            }
            if (TrafficWindow.Enabled && !parkingByEdge.ContainsKey(edge) &&
                !buildingSidesByEdge.ContainsKey(edge)) Observations.NoAccess++;
            int count = 0;
            if (parkingByEdge.TryGetValue(edge, out List<ParkingAccess> parkingLanesOnEdge))
                foreach (var parkingAccess in parkingLanesOnEdge)
                {
                    Entity parking = parkingAccess.Parking;
                    var access = EntityManager.GetComponentData<LaneConnection>(parking);
                    Entity nativeSource = access.m_StartLane;
                    if (!EntityManager.Exists(nativeSource) ||
                        !EntityManager.HasComponent<Lane>(nativeSource)) continue;
                    var parkingCurve = EntityManager.GetComponentData<Curve>(parking).m_Bezier;
                    var parkingPath = EntityManager.GetComponentData<Lane>(parking);
                    const float parkingJoin = 0.1f;
                    var roadCar = EntityManager.GetComponentData<Game.Net.CarLane>(nativeSource);
                    // Indirect parking uses the directed property connector
                    // indexed below. Do not also create a competing entrance.
                    if (parkingAccess.Side != Entity.Null) continue;
                    var target = new RoadsideTarget(parking, parkingAccess.RoadPoint,
                        MathUtils.Position(parkingCurve, 0.5f),
                        MathUtils.Position(parkingCurve, parkingJoin),
                        math.normalizesafe(MathUtils.Tangent(parkingCurve, parkingJoin)),
                        parkingJoin, new PathNode(parkingPath.m_MiddleNode, parkingJoin),
                        EntityManager.GetComponentData<PrefabRef>(centerEntity),
                        roadCar.m_CarriagewayGroup);
                    if (EnsureRoadsideTurn(centerEntity, edge, centerCurve, target)) count++;
                }
            if (buildingSidesByEdge.TryGetValue(edge, out List<Entity> sides))
            {
                IndexApproaches(edge, centerCurve, sides);
                foreach (Entity side in sides)
                    if (EnsureDirectedDriveway(centerEntity, edge, centerCurve, side)) count++;
            }
            return count;
        }

        private bool EnsureRoadsideTurn(Entity centerEntity, Entity edge,
            Curve centerCurve, RoadsideTarget target)
        {
            float distance = MathUtils.Distance(centerCurve.m_Bezier,
                target.RoadPoint, out float centerExitPosition);
            if (distance > 25f || centerExitPosition < 0.08f ||
                centerExitPosition > 0.92f)
            {
                if (TrafficWindow.Enabled) Observations.Outside++;
                return false;
            }
            float3 centerPoint = MathUtils.Position(centerCurve.m_Bezier, centerExitPosition);
            float2 along = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition).xz);
            float2 aside = target.BuildingPoint.xz - centerPoint.xz;
            if (math.lengthsq(along) < 0.5f || math.length(aside) > 40f)
                return RejectDrivewayGeometry();
            float cross = along.x * aside.y - along.y * aside.x;
            if (math.abs(cross) < 2f) return RejectDrivewayGeometry();
            int direction = (cityConfiguration.leftHandTraffic ? cross < 0f : cross > 0f)
                ? 1 : -1;
            float upstream = (direction > 0 ? centerExitPosition :
                1f - centerExitPosition) * centerCurve.m_Length;
            // Short road pieces cannot fit the full junction approach.
            // Keep at least 12 m, while leaving room before the edge end.
            float approach = math.min(25f,
                math.min((float)options.TransitionLength, upstream * 0.8f));
            if (approach < 12f)
            {
                if (TrafficWindow.Enabled) Observations.TooShort++;
                return false;
            }
            Entity source = FindInnerRoadsideApproach(edge, centerEntity,
                centerExitPosition, direction, approach);
            if (source == Entity.Null)
            {
                if (TrafficWindow.Enabled) Observations.NoSource++;
                return false;
            }
            var sourceCurve = EntityManager.GetComponentData<Curve>(source);
            MathUtils.Distance(sourceCurve.m_Bezier, centerPoint,
                out float sourceAtExit);
            float sourceEntryPosition = sourceAtExit - approach / sourceCurve.m_Length;
            float centerEntryPosition = centerExitPosition -
                direction * 0.6f * approach / centerCurve.m_Length;
            if (sourceEntryPosition < 0.05f || sourceEntryPosition > 0.95f ||
                centerEntryPosition < 0.05f || centerEntryPosition > 0.95f)
                return RejectDrivewayGeometry();

            Entity inside = InsideStreetLane(edge, source, centerCurve, sourceEntryPosition);
            if (inside != Entity.Null) sourceCurve = EntityManager.GetComponentData<Curve>(inside);
            else if (EntityManager.HasComponent<MasterLane>(source)) return RejectDrivewayGeometry();
            float3 from = MathUtils.Position(sourceCurve.m_Bezier, sourceEntryPosition);
            float3 centerEntry = MathUtils.Position(centerCurve.m_Bezier,
                centerEntryPosition);
            float3 fromTangent = math.normalizesafe(
                MathUtils.Tangent(sourceCurve.m_Bezier, sourceEntryPosition));
            float3 entryTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerEntryPosition)) * direction;
            if (math.lengthsq(fromTangent) < 0.5f ||
                math.lengthsq(entryTangent) < 0.5f ||
                math.distance(from, centerEntry) > 30f) return RejectDrivewayGeometry();
            var entryCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(from, fromTangent,
                    -entryTangent, centerEntry)
            };
            entryCurve.m_Length = MathUtils.Length(entryCurve.m_Bezier);
            if (entryCurve.m_Length < 5f || entryCurve.m_Length > 40f) return RejectDrivewayGeometry();

            float3 exitTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition)) * direction;
            if (math.lengthsq(target.ExitTangent) < 0.5f ||
                math.distance(centerPoint, target.ExitPoint) > 45f) return RejectDrivewayGeometry();
            var exitCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(centerPoint, exitTangent,
                    -target.ExitTangent, target.ExitPoint)
            };
            exitCurve.m_Length = MathUtils.Length(exitCurve.m_Bezier);
            if (exitCurve.m_Length < 3f || exitCurve.m_Length > 60f) return RejectDrivewayGeometry();

            var key = new RoadsideKey(centerEntity, target.Destination);
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            Entity entry = EnsureRoadsideEntry(key, edge, source, target.Destination,
                sourceEntryPosition, centerEntryPosition, entryCurve, insideLane: inside);
            Entity exit = EnsureRoadsideExit(key, edge, centerPath,
                centerExitPosition, target, exitCurve);
            if (entry == Entity.Null || exit == Entity.Null) return false;
            wantedRoadside.Add(key);
            drivewaySpans.Add(new Interval(
                math.min(centerEntryPosition, centerExitPosition) * centerCurve.m_Length,
                math.max(centerEntryPosition, centerExitPosition) * centerCurve.m_Length));
            if (TrafficWindow.Enabled) Observations.Connected++;
            return true;
        }

        private bool RejectDrivewayGeometry()
        {
            if (TrafficWindow.Enabled) Observations.Geometry++;
            return false;
        }

        private Entity FindInnerRoadsideApproach(Entity edge, Entity centerEntity,
            float centerPosition, int direction, float approach)
        {
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float3 point = MathUtils.Position(centerCurve.m_Bezier, centerPosition);
            float2 travel = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerPosition).xz) * direction;
            float bestDistance = 7f;
            Entity best = Entity.Null;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
            foreach (var sub in lanes)
            {
                Entity lane = sub.m_SubLane;
                if (lane == centerEntity || !EntityManager.Exists(lane) ||
                    !EntityManager.HasComponent<EdgeLane>(lane) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                    !EntityManager.HasComponent<Curve>(lane) ||
                    EntityManager.HasComponent<Deleted>(lane) ||
                    EntityManager.HasComponent<SlaveLane>(lane) || !SupportsCars(lane)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
                if ((car.m_Flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                    CarLaneFlags.SideConnection | CarLaneFlags.Roundabout)) != 0) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane);
                if (curve.m_Length < approach + 10f) continue;
                float distance = MathUtils.Distance(curve.m_Bezier, point,
                    out float position);
                if (distance >= bestDistance ||
                    position < approach / curve.m_Length + 0.05f) continue;
                float2 tangent = math.normalizesafe(
                    MathUtils.Tangent(curve.m_Bezier, position).xz);
                if (math.dot(travel, tangent) < 0.7f) continue;
                float3 at = MathUtils.Position(curve.m_Bezier, position);
                float2 offset = at.xz - point.xz;
                float side = travel.x * offset.y - travel.y * offset.x;
                if (cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f)
                    continue;
                best = lane;
                bestDistance = distance;
            }
            return best;
        }

        private Entity EnsureRoadsideEntry(RoadsideKey key, Entity edge, Entity source,
            Entity destination, float sourcePosition,
            float centerPosition, Curve curve, Entity attachedRoad = default, bool departing = false,
            Entity insideLane = default)
        {
            if (!knownRoadsideEntries.TryGetValue(key, out Entity entry) ||
                !EntityManager.Exists(entry) || EntityManager.HasComponent<Deleted>(entry))
            {
                entry = EntityManager.CreateEntity();
                EntityManager.AddComponentData(entry,
                    EntityManager.GetComponentData<PrefabRef>(key.Center));
                EntityManager.AddComponentData(entry, new Owner { m_Owner = edge });
                EntityManager.AddComponentData(entry, default(NodeLane));
                EntityManager.AddComponentData(entry, default(Lane));
                EntityManager.AddComponentData(entry, default(Curve));
                EntityManager.AddComponentData(entry, default(Game.Net.CarLane));
                EntityManager.AddComponentData(entry, new TurnLaneRoadsideEntry
                {
                    InsideLane = insideLane,
                    Departing = departing,
                    AttachedRoad = attachedRoad,
                    Center = key.Center,
                    Source = source,
                    Destination = destination,
                    Edge = edge
                });
                EntityManager.AddComponent<Created>(entry);
                knownRoadsideEntries[key] = entry;
                pendingGraph = true;
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(entry);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, entry);
                EntityManager.SetComponentData(entry, new TurnLaneRoadsideEntry
                {
                    InsideLane = insideLane,
                    Departing = departing,
                    AttachedRoad = attachedRoad,
                    Center = key.Center,
                    Source = source,
                    Destination = destination,
                    Edge = edge
                });
            }
            var sourcePath = EntityManager.GetComponentData<Lane>(source);
            EntityManager.SetComponentData(entry, new Lane
            {
                m_StartNode = departing ? sourcePath.m_EndNode : new PathNode(sourcePath.m_MiddleNode, sourcePosition),
                m_MiddleNode = new PathNode(entry, (ushort)0),
                // A driveway is never a public shortcut to a junction. Only
                // the matched native trip receives the private center step.
                m_EndNode = new PathNode(entry, (ushort)1)
            });
            EntityManager.SetComponentData(entry, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(entry);
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = EntityManager.GetComponentData<Game.Net.CarLane>(source)
                .m_CarriagewayGroup;
            EntityManager.SetComponentData(entry, car);
            if (departing)
            {
                car.m_Flags |= CarLaneFlags.Yield;
                EntityManager.SetComponentData(entry, car);
            }
            // A non-null LaneConnection rewrites the corresponding node to
            // a mid-lane connection during the game's graph refresh.
            SetLaneConnection(entry, departing ? Entity.Null : source, sourcePosition,
                Entity.Null, centerPosition);
            if (!EntityManager.HasComponent<Created>(entry) &&
                !EntityManager.HasComponent<Updated>(entry) &&
                !EntityManager.HasComponent<PathfindUpdated>(entry))
                EntityManager.AddComponent<PathfindUpdated>(entry);
            EnsureSubLane(edge, entry, key.Center);
            return entry;
        }

        private Entity EnsureRoadsideExit(RoadsideKey key, Entity edge,
            Lane centerPath, float centerPosition, RoadsideTarget target, Curve curve, bool departing = false,
            Entity propertyEnd = default, Entity insideLane = default)
        {
            bool created = false;
            if (!knownRoadsideExits.TryGetValue(key, out Entity exit) ||
                !EntityManager.Exists(exit) || EntityManager.HasComponent<Deleted>(exit))
            {
                exit = EntityManager.CreateEntity();
                EntityManager.AddComponentData(exit, target.Prefab);
                EntityManager.AddComponentData(exit, new Owner { m_Owner = edge });
                EntityManager.AddComponentData(exit, default(NodeLane));
                EntityManager.AddComponentData(exit, default(Lane));
                EntityManager.AddComponentData(exit, default(Curve));
                EntityManager.AddComponentData(exit, default(Game.Net.CarLane));
                EntityManager.AddComponentData(exit, new TurnLaneRoadsideExit
                {
                    InsideLane = insideLane,
                    PropertyEnd = propertyEnd,
                    Departing = departing,
                    Center = key.Center,
                    Destination = key.Destination,
                    Edge = edge
                });
                EntityManager.AddComponent<Created>(exit);
                knownRoadsideExits[key] = exit;
                pendingGraph = true;
                created = true;
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, exit);
                EntityManager.SetComponentData(exit, new TurnLaneRoadsideExit
                {
                    InsideLane = insideLane,
                    PropertyEnd = propertyEnd,
                    Departing = departing,
                    Center = key.Center,
                    Destination = key.Destination,
                    Edge = edge
                });
            }
            EntityManager.SetComponentData(exit, new Lane
            {
                m_StartNode = departing ? new PathNode(exit, (ushort)1) :
                    new PathNode(centerPath.m_MiddleNode, centerPosition),
                m_MiddleNode = new PathNode(exit, (ushort)0),
                m_EndNode = target.ExitNode
            });
            EntityManager.SetComponentData(exit, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
            // The native property access lane is already a SideConnection.
            // PathfindJobs rejects two consecutive SingleOnly edges, and
            // PathUtils maps SideConnection to SingleOnly. Keep our crossing
            // unsafe, but let it lead into the native access lane.
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = target.CarriagewayGroup;
            EntityManager.SetComponentData(exit, car);
            // The two center-facing ends of a departure are private nodes.
            // Only the matched vehicle gets this pair in its future path.
            // Ordinary route searches cannot see a new center-to-road shortcut.
            if (departing)
            {
                car.m_Flags &= ~(CarLaneFlags.TurnLeft | CarLaneFlags.TurnRight);
                car.m_Flags |= CarLaneFlags.Yield | (cityConfiguration.leftHandTraffic
                    ? CarLaneFlags.GentleTurnLeft : CarLaneFlags.GentleTurnRight);
                EntityManager.SetComponentData(exit, car);
            }
            SetLaneConnection(exit, departing ? Entity.Null : key.Center, centerPosition,
                propertyEnd != Entity.Null ? Entity.Null : target.Destination, target.JoinPosition);
            if (!EntityManager.HasComponent<Created>(exit) &&
                !EntityManager.HasComponent<Updated>(exit) &&
                !EntityManager.HasComponent<PathfindUpdated>(exit))
                EntityManager.AddComponent<PathfindUpdated>(exit);
            EnsureSubLane(edge, exit, key.Center);
            if (created)
                Mod.Log.Info($"[TURN-LANE] Created {(departing ? "driveway merge" : "building left-turn exit")} {exit} from center {key.Center} to {target.Destination}.");
            return exit;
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

        private struct ExitDiscovery
        {
            public int Legal;
            public int Aligned;
            public int Created;
            public bool HasApproach;
        }

        private Entity JunctionNode(Entity lane, Entity owner, bool atStart)
        {
            var delta = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(owner);
            int end = TransitCut.JunctionEnd(delta.x, delta.y, atStart);
            return end == 0 ? edge.m_Start : end == 1 ? edge.m_End : Entity.Null;
        }

        private ExitDiscovery EnsureMissingExits(Entity centerEntity, bool atStart)
        {
            var discovery = default(ExitDiscovery);
            Entity edgeEntity = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity node = JunctionNode(centerEntity, edgeEntity, atStart);
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node))
                return discovery;
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity).m_Bezier;
            // An explicit disconnect is intentional. Do not recreate it from
            // the ordinary lane's left turn on the following graph update.
            var endpoint = atStart ? centerPath.m_StartNode : centerPath.m_EndNode;
            try
            {
                if (traffic?.HasOverride(node, edgeEntity, endpoint.GetLaneIndex() & 255) == true)
                    return discovery;
            }
            catch (Exception error)
            {
                DisableTrafficBridge(error);
                return discovery;
            }
            Entity source = FindInnerApproach(edgeEntity, centerEntity, atStart,
                (float)options.TransitionLength);
            discovery.HasApproach = source != Entity.Null;
            if (!discovery.HasApproach) return discovery;
            PathNode sourceEnd = EntityManager.GetComponentData<Lane>(source).m_EndNode;
            float3 from = MathUtils.Position(centerCurve, atStart ? 0f : 1f);
            float3 fromTangent = math.normalizesafe(MathUtils.Tangent(centerCurve,
                atStart ? 0f : 1f)) * (atStart ? -1f : 1f);
            if (math.lengthsq(fromTangent) < 0.5f) return discovery;

            int count = 0;
            var turns = EntityManager.GetBuffer<Game.Net.SubLane>(node, true);
            var originalTurns = new List<Entity>(turns.Length);
            for (int i = 0; i < turns.Length; i++)
                originalTurns.Add(turns[i].m_SubLane);
            // Copy the existing permitted turn's destination, priority and
            // curve end. This retains the native junction's traffic rules.
            for (int i = 0; i < originalTurns.Count; i++)
            {
                Entity original = originalTurns[i];
                if (!EntityManager.Exists(original) ||
                    !EntityManager.HasComponent<NodeLane>(original) ||
                    !EntityManager.HasComponent<Lane>(original) ||
                    !EntityManager.HasComponent<Curve>(original) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(original) ||
                    !EntityManager.HasComponent<PrefabRef>(original) ||
                    EntityManager.HasComponent<TurnLaneExit>(original) ||
                    EntityManager.HasComponent<Deleted>(original)) continue;
                var path = EntityManager.GetComponentData<Lane>(original);
                if (path.m_StartNode.Equals(atStart ? centerPath.m_StartNode : centerPath.m_EndNode))
                    continue;
                // Do not synthesize a replacement turn that would simply
                // hand traffic to the next shared center road piece.
                if (centerEndpoints.Contains(path.m_EndNode)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(original);
                if (!SupportsCars(original) || !IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                    continue;
                if (EntityManager.HasComponent<TurnLaneDirectGate>(original))
                    car.m_Flags &= ~CarLaneFlags.Forbidden;
                else if ((car.m_Flags & CarLaneFlags.Forbidden) != 0 ||
                    (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue)) continue;
                discovery.Legal++;
                var originalCurve = EntityManager.GetComponentData<Curve>(original).m_Bezier;
                // A native permitted turn is the authority for this junction.
                // Its own start geometry identifies the matching approach even
                // when Road Builder splits or offsets the ordinary edge lane.
                float2 approach = math.normalizesafe(MathUtils.Tangent(originalCurve, 0f).xz);
                float2 travel = math.normalizesafe(fromTangent.xz);
                float2 offset = MathUtils.Position(originalCurve, 0f).xz - from.xz;
                float side = travel.x * offset.y - travel.y * offset.x;
                bool sameApproach = path.m_StartNode.Equals(sourceEnd);
                if (math.length(offset) > 40f ||
                    (!sameApproach &&
                     ((cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f) ||
                      math.dot(travel, approach) < 0.5f)))
                    continue;
                discovery.Aligned++;
                float3 to = MathUtils.Position(originalCurve, 1f);
                float3 toTangent = math.normalizesafe(MathUtils.Tangent(originalCurve, 1f));
                if (math.distance(from, to) > 60f || math.lengthsq(toTangent) < 0.5f)
                    continue;
                var curve = new Curve
                {
                    m_Bezier = NetUtils.FitCurve(from, fromTangent, -toTangent, to)
                };
                curve.m_Length = MathUtils.Length(curve.m_Bezier);
                if (curve.m_Length < 5f || curve.m_Length > 80f) continue;

                var key = new ExitKey(centerEntity, original);
                if (!knownExits.TryGetValue(key, out Entity exit) ||
                    !EntityManager.Exists(exit) || EntityManager.HasComponent<Deleted>(exit))
                {
                    exit = EntityManager.CreateEntity();
                    EntityManager.AddComponentData(exit,
                        EntityManager.GetComponentData<PrefabRef>(original));
                    EntityManager.AddComponentData(exit, new Owner { m_Owner = node });
                    EntityManager.AddComponentData(exit, default(NodeLane));
                    EntityManager.AddComponentData(exit, default(Lane));
                    EntityManager.AddComponentData(exit, default(Curve));
                    EntityManager.AddComponentData(exit, default(Game.Net.CarLane));
                    EntityManager.AddComponentData(exit, new TurnLaneExit
                    {
                        Center = centerEntity,
                        OriginalTurn = original,
                        Node = node
                    });
                    EntityManager.AddComponent<Created>(exit);
                    knownExits[key] = exit;
                    pendingGraph = true;
                    Mod.Log.Info($"[TURN-LANE] Created center left exit {exit} following {original} at {node}.");
                }
                EntityManager.SetComponentData(exit, new Lane
                {
                    m_StartNode = atStart ? centerPath.m_StartNode : centerPath.m_EndNode,
                    m_MiddleNode = new PathNode(exit, (ushort)0),
                    m_EndNode = path.m_EndNode
                });
                EntityManager.SetComponentData(exit, curve);
                car.m_Flags |= CarLaneFlags.ForbidBicycles;
                car.m_BlockageStart = byte.MaxValue;
                car.m_BlockageEnd = 0;
                car.m_SpeedLimit = math.min(car.m_SpeedLimit, (float)options.SpeedLimit);
                EntityManager.SetComponentData(exit, car);
                if (!EntityManager.HasComponent<Created>(exit) &&
                    !EntityManager.HasComponent<Updated>(exit) &&
                    !EntityManager.HasComponent<PathfindUpdated>(exit))
                    EntityManager.AddComponent<PathfindUpdated>(exit);
                EnsureSubLane(node, exit, centerEntity);
                wantedExits.Add(key);
                count++;
            }
            discovery.Created = count;
            return discovery;
        }

        private Entity FindInnerApproach(Entity edge, Entity centerEntity, bool atStart, float approach)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasBuffer<Game.Net.SubLane>(edge))
                return Entity.Null;
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float3 junction = MathUtils.Position(centerCurve.m_Bezier, atStart ? 0f : 1f);
            float3 forward = MathUtils.Tangent(centerCurve.m_Bezier, atStart ? 0f : 1f) *
                (atStart ? -1f : 1f);
            float2 travel = math.normalizesafe(new float2(forward.x, forward.z));
            float best = 7f;
            Entity bestLane = Entity.Null;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
            foreach (var subLane in lanes)
            {
                Entity candidate = subLane.m_SubLane;
                if (candidate == centerEntity || !EntityManager.Exists(candidate) ||
                    !EntityManager.HasComponent<EdgeLane>(candidate) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(candidate) ||
                    !EntityManager.HasComponent<Curve>(candidate) ||
                    EntityManager.HasComponent<SlaveLane>(candidate) ||
                    EntityManager.HasComponent<Deleted>(candidate) || !SupportsCars(candidate)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(candidate);
                if ((car.m_Flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                    CarLaneFlags.SideConnection | CarLaneFlags.Roundabout)) != 0) continue;
                var curve = EntityManager.GetComponentData<Curve>(candidate);
                if (curve.m_Length < approach + 15f) continue;
                float3 end = MathUtils.Position(curve.m_Bezier, 1f);
                float2 offset = new float2(end.x - junction.x, end.z - junction.z);
                float side = travel.x * offset.y - travel.y * offset.x;
                if (cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f)
                    continue;
                float2 tangent = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 1f).xz);
                if (math.dot(travel, tangent) < 0.7f) continue;
                float distance = math.length(offset);
                if (distance >= best) continue;
                best = distance;
                bestLane = candidate;
            }
            return bestLane;
        }

        private void EnsureSubLane(Entity edge, Entity entry, Entity center)
        {
            // These connectors are created after the native lane builder.
            // Mirror CarLane.GetArchetypeComponents for a non-master lane.
            // Never replace buffers or reservations on an occupied connector.
            if (!EntityManager.HasBuffer<LaneObject>(entry)) EntityManager.AddBuffer<LaneObject>(entry);
            if (!EntityManager.HasBuffer<LaneOverlap>(entry)) EntityManager.AddBuffer<LaneOverlap>(entry);
            if (!EntityManager.HasComponent<LaneReservation>(entry))
                EntityManager.AddComponentData(entry, default(LaneReservation));
            if (!EntityManager.HasComponent<UpdateFrame>(entry))
                EntityManager.AddSharedComponent(entry, EntityManager.HasComponent<UpdateFrame>(center)
                    ? EntityManager.GetSharedComponent<UpdateFrame>(center) : default);
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge);
            for (int i = 0; i < lanes.Length; i++)
                if (lanes[i].m_SubLane == entry) return;
            lanes.Add(new Game.Net.SubLane { m_SubLane = entry, m_PathMethods = PathMethod.Road });
        }

        private void RemoveFromSubLanes(Entity edge, Entity entry)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasBuffer<Game.Net.SubLane>(edge))
                return;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge);
            for (int i = lanes.Length - 1; i >= 0; i--)
                if (lanes[i].m_SubLane == entry) lanes.RemoveAt(i);
        }

        private void RetireEntry(Entity entry, Entity edge)
        {
            RemoveFromSubLanes(edge, entry);
            if (EntityManager.Exists(entry) && !EntityManager.HasComponent<Deleted>(entry))
            {
                InvalidateUpcomingRoutes(entry);
                EntityManager.AddComponent<Deleted>(entry);
            }
        }

        private int GateDirectLeftTurns(Entity centerEntity, bool atStart)
        {
            var key = new EntryKey(centerEntity, atStart);
            if (!knownEntries.TryGetValue(key, out Entity entry)) return 0;
            var queue = World.GetExistingSystemManaged<PathfindQueueSystem>();
            if (queue == null) return 0;
            var graph = queue.GetDataContainer(out var graphHandle);
            graphHandle.Complete();
            if (!graph.GetEdge(entry, out _) || !graph.GetEdge(centerEntity, out _))
            {
                pendingGraph = true;
                return 0;
            }
            Entity source = EntityManager.GetComponentData<TurnLaneEntry>(entry).Source;
            if (!graph.GetEdge(source, out _))
            {
                pendingGraph = true;
                return 0;
            }
            Entity edgeEntity = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity node = JunctionNode(centerEntity, edgeEntity, atStart);
            if (node == Entity.Null || !EntityManager.HasBuffer<Game.Net.SubLane>(node)) return 0;
            PathNode centerEnd = atStart
                ? EntityManager.GetComponentData<Lane>(centerEntity).m_StartNode
                : EntityManager.GetComponentData<Lane>(centerEntity).m_EndNode;
            // The pathfinder uses the master lane. The visible connectors
            // and vehicle navigation can instead refer to its physical lanes.
            var approachEnds = new HashSet<PathNode> { EntityManager.GetComponentData<Lane>(source).m_EndNode };
            if (EntityManager.HasComponent<MasterLane>(source) && EntityManager.HasBuffer<Game.Net.SubLane>(edgeEntity))
                foreach (var sub in EntityManager.GetBuffer<Game.Net.SubLane>(edgeEntity, true))
                {
                    Entity physical = sub.m_SubLane;
                    if (EntityManager.HasComponent<SlaveLane>(physical) && StreetLane(physical) &&
                        SameLane(physical, source))
                        approachEnds.Add(EntityManager.GetComponentData<Lane>(physical).m_EndNode);
                }
            // A Traffic edit to a physical lane also affects its routing
            // master. Never close the entire group underneath a manual turn.
            try
            {
                foreach (var endpoint in approachEnds)
                    if (traffic?.HasOverride(node, edgeEntity, endpoint.GetLaneIndex() & 255) == true)
                        return 0;
            }
            catch (Exception error)
            {
                DisableTrafficBridge(error);
                return 0;
            }
            int closed = 0, matched = 0, verified = 0, alreadyClosed = 0;
            var routeCache = new Dictionary<Entity, bool>();
            bool hasGate = false, hasOtherTurn = false;
            using var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true).ToNativeArray(Allocator.Temp);
            foreach (var subLane in lanes)
            {
                Entity connector = subLane.m_SubLane;
                if (!EntityManager.Exists(connector) ||
                    !EntityManager.HasComponent<NodeLane>(connector) ||
                    !EntityManager.HasComponent<Lane>(connector) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(connector) ||
                    EntityManager.HasComponent<Deleted>(connector)) continue;
                var path = EntityManager.GetComponentData<Lane>(connector);
                if (centerEndpoints.Contains(path.m_StartNode) || centerEndpoints.Contains(path.m_EndNode) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(connector)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(connector);
                if (!SupportsCars(connector) || !IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                    continue;
                if (!approachEnds.Contains(path.m_StartNode))
                {
                    // Split road pieces can use a different curve position
                    // for the same endpoint. Keep owner, lane and segment.
                    bool sameLane = false;
                    foreach (var endpoint in approachEnds)
                        if (endpoint.EqualsIgnoreCurvePos(path.m_StartNode)) { sameLane = true; break; }
                    if (!sameLane) continue;
                }
                matched++;
                bool owned = EntityManager.HasComponent<TurnLaneDirectGate>(connector);
                bool forbidden = (car.m_Flags & CarLaneFlags.Forbidden) != 0;
                bool savedClosure = !owned && forbidden && car.m_BlockageStart == 0 &&
                    car.m_BlockageEnd == byte.MaxValue;
                if (!owned && !savedClosure && (forbidden || car.m_BlockageStart <= car.m_BlockageEnd))
                {
                    hasOtherTurn |= !forbidden;
                    continue;
                }
                bool routed = false;
                foreach (var junctionLane in lanes)
                {
                    Entity exit = junctionLane.m_SubLane;
                    if (exit == connector || !EntityManager.Exists(exit) ||
                        !EntityManager.HasComponent<NodeLane>(exit) ||
                        !EntityManager.HasComponent<Lane>(exit) ||
                        !EntityManager.HasComponent<Game.Net.CarLane>(exit) ||
                        EntityManager.HasComponent<Deleted>(exit)) continue;
                    var exitPath = EntityManager.GetComponentData<Lane>(exit);
                    if (!exitPath.m_StartNode.Equals(centerEnd) || centerEndpoints.Contains(exitPath.m_EndNode) ||
                        EntityManager.HasComponent<Game.Tools.Temp>(exit) ||
                        !TransitCut.SameTurnDestination(exitPath.m_EndNode.Equals(path.m_EndNode),
                            edgeEntity.Index, path.m_EndNode.GetOwnerIndex(), exitPath.m_EndNode.GetOwnerIndex()))
                        continue;
                    var exitCar = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
                    if (!SupportsCars(exit) || !IsNativeLeftExit(exitCar.m_Flags, cityConfiguration.leftHandTraffic) ||
                        (exitCar.m_Flags & CarLaneFlags.Forbidden) != 0 ||
                        exitCar.m_BlockageStart <= exitCar.m_BlockageEnd)
                        continue;
                    if (!routeCache.TryGetValue(exit, out bool ready))
                    {
                        ready = RouteThroughCenter(graph, source, entry, centerEntity, exit);
                        routeCache.Add(exit, ready);
                    }
                    routed |= ready;
                    if (routed) break;
                }
                if (!routed)
                {
                    hasOtherTurn = true;
                    pendingGraph = true;
                    continue;
                }
                verified++;
                // Full blockages can survive a save without our ownership
                // marker. Recheck stale routes once, but never claim or undo
                // another mod's closure.
                if (savedClosure)
                {
                    if (observedClosedTurns.Add(connector)) newlyClosedConnections.Add(connector);
                    alreadyClosed++;
                    hasGate = true;
                    continue;
                }
                bool changed = CloseLane(connector, forbid: true);
                if (!changed && !owned) continue;
                wantedDirectGates.Add(connector);
                hasGate = true;
                if (changed)
                {
                    closed++;
                    newlyClosedConnections.Add(connector);
                }
                if (!owned)
                    EntityManager.AddComponentData(connector,
                        new TurnLaneDirectGate { Center = centerEntity });
            }
            if (hasGate && !hasOtherTurn) exclusivePockets.Add(key);
            if (TrafficWindow.Enabled && observedApproaches.Add(entry))
                Mod.Log.Info($"[TWTL-JUNCTION] approachLanes={approachEnds.Count} matched={matched} " +
                    $"verified={verified} alreadyClosed={alreadyClosed} newlyClosed={closed}");
            return closed;
        }

        private void InvalidateUpcomingRoutes(Entity closedConnector)
        {
            InvalidateUpcomingRoutes(new HashSet<Entity> { closedConnector });
        }

        private void InvalidateUpcomingRoutes(HashSet<Entity> closedConnectors)
        {
            if (closedConnectors.Count == 0) return;
            using (var vehicles = routedCars.ToEntityArray(Allocator.Temp))
                foreach (Entity vehicle in vehicles)
                {
                    var current = EntityManager.GetComponentData<Game.Vehicles.CarCurrentLane>(vehicle);
                    if (closedConnectors.Contains(current.m_Lane) ||
                        closedConnectors.Contains(current.m_ChangeLane)) continue;
                    var owner = EntityManager.GetComponentData<PathOwner>(vehicle);
                    if ((owner.m_State & (PathFlags.Pending | PathFlags.Scheduled)) != 0) continue;
                    bool usesConnector = false;
                    var upcoming = EntityManager.GetBuffer<Game.Vehicles.CarNavigationLane>(vehicle, true);
                    for (int i = 0; i < upcoming.Length; i++)
                        if (closedConnectors.Contains(upcoming[i].m_Lane))
                        {
                            usesConnector = true;
                            break;
                        }
                    if (!usesConnector)
                    {
                        var path = EntityManager.GetBuffer<PathElement>(vehicle, true);
                        for (int i = Math.Max(0, owner.m_ElementIndex); i < path.Length; i++)
                            if (closedConnectors.Contains(path[i].m_Target))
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
            return knownRoadsideExits.TryGetValue(new RoadsideKey(turn.Center, turn.Destination), out exit) &&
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

        private bool IsExperimentalCenter(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if ((car.m_Flags & CarLaneFlags.Twoway) == 0 &&
                !EntityManager.HasComponent<MasterLane>(lane)) return false;
            if (!EntityManager.HasComponent<PrefabRef>(lane)) return false;
            var prefabSystem = World.GetExistingSystemManaged<PrefabSystem>();
            var laneRef = EntityManager.GetComponentData<PrefabRef>(lane);
            if (!prefabSystem.TryGetSpecificPrefab<NetLanePrefab>(laneRef, out var lanePrefab)) return false;
            if (!TurnLanePrefabSystem.IsCenterLane(lanePrefab.name)) return false;

            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.Exists(owner) || !EntityManager.HasComponent<PrefabRef>(owner))
            {
                unresolvedCenter = true;
                return false;
            }
            Entity roadPrefabEntity = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (unsafeRoadPrefabs.TryGetValue(roadPrefabEntity, out bool unsafeRoad)) return unsafeRoad;
            var roadRef = new PrefabRef(roadPrefabEntity);
            if (!prefabSystem.TryGetSpecificPrefab<NetGeometryPrefab>(roadRef, out var road))
            {
                unresolvedCenter = true;
                return false;
            }
            if (road is INetworkBuilderPrefab built && built.Config == null)
            {
                unresolvedCenter = true;
                return false;
            }
            unsafeRoad = road is INetworkBuilderPrefab builder && HasExperimentalSection(builder);
            unsafeRoadPrefabs[roadPrefabEntity] = unsafeRoad;
            return unsafeRoad;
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
