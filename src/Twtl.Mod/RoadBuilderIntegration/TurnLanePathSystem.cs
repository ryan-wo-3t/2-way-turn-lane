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
    /// Keeps retired research lanes closed and prepares the saved five-lane
    /// road for route-specific control. Run after vanilla lane data refresh
    /// and before native path graph updates.
    /// </summary>
    public partial class TurnLanePathSystem : GameSystemBase
    {
        private const string NativeCenterLane = "Invisible Car Twoway Lane 3";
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
        private EntityQuery gatedDirectConnections;
        private EntityQuery routedCars;
        private Entity lastCity;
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
        private readonly HashSet<EntryKey> wantedEntries = new HashSet<EntryKey>();
        private readonly HashSet<ExitKey> wantedExits = new HashSet<ExitKey>();
        private readonly HashSet<RoadsideKey> wantedRoadside = new HashSet<RoadsideKey>();
        private readonly Dictionary<Entity, List<ParkingAccess>> parkingByEdge = new Dictionary<Entity, List<ParkingAccess>>();
        private readonly Dictionary<Entity, List<Entity>> inboundBuildingSidesByEdge = new Dictionary<Entity, List<Entity>>();
        private readonly HashSet<Entity> touchedCenters = new HashSet<Entity>();
        private readonly HashSet<Entity> wantedDirectGates = new HashSet<Entity>();
        private readonly HashSet<Entity> newlyClosedConnections = new HashSet<Entity>();
        private readonly HashSet<Entity> reportedClosedCenters = new HashSet<Entity>();
        private readonly HashSet<PathNode> centerEndpoints = new HashSet<PathNode>();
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
            public readonly Entity Edge;
            public readonly Entity Lane;
            public readonly PathNode Target;
            public readonly float3 RoadPoint;
            public readonly float3 TargetPoint;

            public SideAccess(Entity edge, Entity lane, PathNode target,
                float3 roadPoint, float3 targetPoint)
            {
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
            if (city == Entity.Null) return;
            if (city != lastCity)
            {
                lastCity = city;
                fullScanPending = true;
                graphRetryFrames = 0;
                unsafeRoadPrefabs.Clear();
                drivableRoadPrefabs.Clear();
                reportedClosedCenters.Clear();
                lastIndexedParkingCount = -1;
                lastIndexedSideCount = -1;
            }
            if (World.GetExistingSystemManaged<PrefabSystem>() == null) return;
            // A road edit can regenerate its junction connectors without also
            // marking the center edge lane as changed. Re-evaluate center
            // endpoints whenever new node lanes appear.
            bool junctionChanged = !changedJunctionLanes.IsEmptyIgnoreFilter;
            bool parkingChanged = !changedParkingLanes.IsEmptyIgnoreFilter;
            bool parkingRemoved = false;
            foreach (var key in knownRoadsideExits.Keys)
                if (!EntityManager.Exists(key.Destination) ||
                    EntityManager.HasComponent<Deleted>(key.Destination))
                {
                    parkingRemoved = true;
                    break;
                }
            if (!fullScanPending && changedLanes.IsEmptyIgnoreFilter &&
                !junctionChanged && !parkingChanged && !parkingRemoved) return;

            bool scannedAll = fullScanPending || junctionChanged || parkingChanged || parkingRemoved;
            EntityQuery query = scannedAll ? allLanes : changedLanes;
            knownEntries.Clear();
            knownExits.Clear();
            knownRoadsideEntries.Clear();
            knownRoadsideExits.Clear();
            wantedEntries.Clear();
            wantedExits.Clear();
            wantedRoadside.Clear();
            touchedCenters.Clear();
            wantedDirectGates.Clear();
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
            IndexBuildingParking();
            using (var lanes = query.ToEntityArray(Allocator.Temp))
            {
                if (fullScanPending && lanes.Length == 0) return;
                unsafeRoadPrefabs.Clear();
                drivableRoadPrefabs.Clear();
                centerEndpoints.Clear();
                unresolvedCenter = false;
                int closed = 0;
                int gatedJunctions = 0;
                int gatedDirectTurns = 0;
                int uncertainPrototypesClosed = 0;
                var visitedNodeLanes = new HashSet<Entity>();
                // A node connector may be shared by two adjacent TWTL road
                // pieces. Discover both endpoints before deciding which
                // connectors are legal exits from either piece.
                using (var allCenters = allLanes.ToEntityArray(Allocator.Temp))
                    foreach (Entity candidate in allCenters)
                        if (IsDrivablePrototypeCenter(candidate))
                        {
                            var path = EntityManager.GetComponentData<Lane>(candidate);
                            centerEndpoints.Add(path.m_StartNode);
                            centerEndpoints.Add(path.m_EndNode);
                        }
                for (int i = 0; i < lanes.Length; i++)
                {
                    Entity lane = lanes[i];
                    if (IsDrivablePrototypeCenter(lane))
                    {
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
                        int roadsideExits = EnsureRoadsideTurns(lane);
                        gate.OpenExits += roadsideExits;
                        if (gate.OpenExits == 0)
                        {
                            if (CloseLane(lane)) uncertainPrototypesClosed++;
                            int parkingCandidates = parkingByEdge.TryGetValue(
                                EntityManager.GetComponentData<Owner>(lane).m_Owner,
                                out List<ParkingAccess> access) ? access.Count : 0;
                            if (reportedClosedCenters.Add(lane))
                                Mod.Log.Warn($"[SAFETY] V3 center {lane} has no verified left-turn exit; center path closed " +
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
                                if (CloseLane(lane)) uncertainPrototypesClosed++;
                                continue;
                            }
                            reportedClosedCenters.Remove(lane);
                            PrepareControlledLane(lane, gate.OpenExits);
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
                    Mod.Log.Info($"[TURN-LANE] Closed {gatedJunctions} V3 center-to-junction connectors that are not verified left-turn exits.");
                if (gatedDirectTurns != 0)
                    Mod.Log.Info($"[TURN-LANE] Routed {gatedDirectTurns} ordinary-lane left-turn connectors through the short center approach.");
                if (uncertainPrototypesClosed != 0)
                    Mod.Log.Warn($"[SAFETY] Closed {uncertainPrototypesClosed} V3 center lanes without a complete permitted turn and entry.");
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
                            ReopenLane(connector);
                        EntityManager.RemoveComponent<TurnLaneDirectGate>(connector);
                    }
                }
            }
            InvalidateUpcomingRoutes(newlyClosedConnections);
        }

        private bool CloseLane(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue) return false;
            car.m_BlockageStart = 0;
            car.m_BlockageEnd = byte.MaxValue;
            EntityManager.SetComponentData(lane, car);
            if (!EntityManager.HasComponent<Created>(lane) &&
                !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
            return true;
        }

        private void OpenTurnExit(Entity lane)
        {
            if (ReopenLane(lane))
                Mod.Log.Info($"[TURN-LANE] Enabled native left-turn exit {lane} from V3 center.");
        }

        private bool ReopenLane(Entity lane)
        {
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            // Earlier TWTL builds fully blocked every center connector. This
            // exact full interval is the gate we can safely reverse here.
            if (car.m_BlockageStart != 0 || car.m_BlockageEnd != byte.MaxValue) return false;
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

        private void PrepareControlledLane(Entity lane, int openExits)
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
            if (openExits > 0 && car.m_BlockageStart == 0 &&
                car.m_BlockageEnd == byte.MaxValue)
            {
                // Prior TWTL versions closed this exact V3 center when one
                // endpoint had no node connector. An exit at the other end
                // is sufficient for a turn pocket on this edge.
                car.m_BlockageStart = byte.MaxValue;
                car.m_BlockageEnd = 0;
                changed = true;
            }
            // Clear only the exact middle blockage applied by our previous
            // prototype. Leave game-created or unknown blockages intact.
            if (EntityManager.HasComponent<Curve>(lane))
            {
                double length = EntityManager.GetComponentData<Curve>(lane).m_Length;
                if (length > 0)
                {
                    Interval middle = TransitCut.Plan(length, new TwtlOptions());
                    byte start = (byte)Math.Floor(255d * middle.Min / length);
                    byte end = (byte)Math.Ceiling(255d * middle.Max / length);
                    if (car.m_BlockageStart == start && car.m_BlockageEnd == end)
                    {
                        car.m_BlockageStart = byte.MaxValue;
                        car.m_BlockageEnd = 0;
                        changed = true;
                    }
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

        internal bool IsDrivablePrototypeCenter(Entity lane)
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
                lanePrefab.name != NativeCenterLane) return false;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.Exists(owner) || !EntityManager.HasComponent<PrefabRef>(owner)) return false;
            Entity roadPrefabEntity = EntityManager.GetComponentData<PrefabRef>(owner).m_Prefab;
            if (drivableRoadPrefabs.TryGetValue(roadPrefabEntity, out bool drivable)) return drivable;
            var roadRef = new PrefabRef(roadPrefabEntity);
            drivable = prefabSystem.TryGetSpecificPrefab<NetGeometryPrefab>(roadRef, out var road) &&
                road is INetworkBuilderPrefab built &&
                IsSimpleRoadConfig(built.Config);
            if (drivable) drivableRoadPrefabs[roadPrefabEntity] = true;
            return drivable;
        }

        private static bool IsSimpleRoadConfig(INetworkConfig? config)
        {
            if (config?.Category != RoadCategory.Road || config.Lanes == null ||
                config.Lanes.Count < 3) return false;
            int center = -1;
            for (int i = 0; i < config.Lanes.Count; i++)
                if (config.Lanes[i].SectionPrefabName == TurnLanePrefabSystem.PrefabName)
                {
                    if (center >= 0) return false;
                    center = i;
                }
            if (center <= 0 || center >= config.Lanes.Count - 1) return false;
            if (config.Lanes[center].Invert ||
                !string.IsNullOrEmpty(config.Lanes[center].GroupPrefabName)) return false;

            int left = 0, right = 0;
            for (int i = 0; i < config.Lanes.Count; i++)
            {
                if (i == center) continue;
                LaneConfig lane = config.Lanes[i];
                if (!string.IsNullOrEmpty(lane.GroupPrefabName)) return false;
                if (lane.SectionPrefabName == "Car Drive Section 3")
                {
                    if (lane.Invert != (i < center)) return false;
                    if (i < center) left++;
                    else right++;
                }
                else if (lane.SectionPrefabName != "Sidewalk With Parking 6" ||
                    (i != 0 && i != config.Lanes.Count - 1)) return false;
            }
            return left > 0 && right > 0;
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
            var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true);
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
                if (!centerEndpoints.Contains(path.m_EndNode) &&
                    (path.m_StartNode.Equals(center.m_StartNode) ||
                     path.m_StartNode.Equals(center.m_EndNode)) &&
                    IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                {
                    OpenTurnExit(connector);
                    result.OpenExits++;
                    result.StartTurnExit |= path.m_StartNode.Equals(center.m_StartNode);
                    result.EndTurnExit |= path.m_StartNode.Equals(center.m_EndNode);
                    continue;
                }
                if (CloseLane(connector))
                {
                    result.Closed++;
                    newlyClosedConnections.Add(connector);
                    Mod.Log.Info($"[JUNCTION-GATE] node={node} connector={connector}; native full blockage at a V3 center endpoint.");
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
            car.m_Flags = CarLaneFlags.ForbidPassing | CarLaneFlags.Unsafe |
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
            EnsureSubLane(edge, entry);
            wantedEntries.Add(key);
            return true;
        }

        private void IndexBuildingParking()
        {
            parkingByEdge.Clear();
            inboundBuildingSidesByEdge.Clear();
            var buildingNodes = new HashSet<int>();
            using (var lanes = buildingOwnedLanes.ToEntityArray(Allocator.Temp))
                foreach (Entity lane in lanes)
                {
                    if (!IsBuildingOwned(EntityManager.GetComponentData<Owner>(lane).m_Owner))
                        continue;
                    var path = EntityManager.GetComponentData<Lane>(lane);
                    if (path.m_StartNode.GetOwnerIndex() > 0)
                        buildingNodes.Add(path.m_StartNode.GetOwnerIndex());
                    if (path.m_MiddleNode.GetOwnerIndex() > 0)
                        buildingNodes.Add(path.m_MiddleNode.GetOwnerIndex());
                    if (path.m_EndNode.GetOwnerIndex() > 0)
                        buildingNodes.Add(path.m_EndNode.GetOwnerIndex());
                }
            var sidesByTarget = new Dictionary<int, List<SideAccess>>();
            using (var sides = sideConnections.ToEntityArray(Allocator.Temp))
                foreach (Entity side in sides)
                {
                    // Our own generated exits also carry SideConnection.
                    if (EntityManager.HasComponent<TurnLaneRoadsideExit>(side)) continue;
                    var car = EntityManager.GetComponentData<Game.Net.CarLane>(side);
                    if ((car.m_Flags & CarLaneFlags.SideConnection) == 0 ||
                        (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue))
                        continue;
                    Entity edge = EntityManager.GetComponentData<Owner>(side).m_Owner;
                    if (!EntityManager.Exists(edge) ||
                        !EntityManager.HasComponent<Game.Net.Edge>(edge)) continue;
                    var path = EntityManager.GetComponentData<Lane>(side);
                    if (path.m_StartNode.GetOwnerIndex() != edge.Index ||
                        path.m_EndNode.GetOwnerIndex() == edge.Index) continue;
                    var curve = EntityManager.GetComponentData<Curve>(side).m_Bezier;
                    var candidate = new SideAccess(edge, side, path.m_EndNode,
                        MathUtils.Position(curve, 0f), MathUtils.Position(curve, 1f));
                    int targetIndex = path.m_EndNode.GetOwnerIndex();
                    if (buildingNodes.Contains(targetIndex))
                    {
                        if (!inboundBuildingSidesByEdge.TryGetValue(edge,
                            out List<Entity> buildingSides))
                            inboundBuildingSidesByEdge.Add(edge,
                                buildingSides = new List<Entity>());
                        buildingSides.Add(side);
                    }
                    if (!sidesByTarget.TryGetValue(targetIndex, out List<SideAccess> list))
                        sidesByTarget.Add(targetIndex, list = new List<SideAccess>());
                    list.Add(candidate);
                }
            using (var lanes = parkingLanes.ToEntityArray(Allocator.Temp))
                foreach (Entity parking in lanes)
                {
                    if (!IsBuildingOwned(EntityManager.GetComponentData<Owner>(parking).m_Owner))
                        continue;
                    var access = EntityManager.GetComponentData<LaneConnection>(parking);
                    Entity roadLane = access.m_StartLane;
                    if (!EntityManager.Exists(roadLane) ||
                        !EntityManager.HasComponent<Game.Net.CarLane>(roadLane) ||
                        !EntityManager.HasComponent<Owner>(roadLane) ||
                        !EntityManager.HasComponent<Lane>(roadLane) ||
                        !EntityManager.HasComponent<Curve>(roadLane)) continue;
                    var road = EntityManager.GetComponentData<Game.Net.CarLane>(roadLane);
                    if ((road.m_Flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                        CarLaneFlags.SideConnection)) != 0) continue;
                    Entity roadOwner = EntityManager.GetComponentData<Owner>(roadLane).m_Owner;
                    if (EntityManager.HasComponent<EdgeLane>(roadLane) &&
                        EntityManager.HasComponent<Game.Net.Edge>(roadOwner))
                    {
                        var roadCurve = EntityManager.GetComponentData<Curve>(roadLane).m_Bezier;
                        AddParkingAccess(roadOwner, parking, Entity.Null,
                            MathUtils.Position(roadCurve,
                                math.clamp(access.m_StartPosition, 0f, 1f)), 0f);
                        continue;
                    }
                    var sourcePath = EntityManager.GetComponentData<Lane>(roadLane);
                    var parkingCurve = EntityManager.GetComponentData<Curve>(parking).m_Bezier;
                    float3 parkingStart = MathUtils.Position(parkingCurve, 0f);
                    foreach (PathNode node in new[] { sourcePath.m_StartNode,
                        sourcePath.m_MiddleNode, sourcePath.m_EndNode })
                    {
                        if (!sidesByTarget.TryGetValue(node.GetOwnerIndex(),
                            out List<SideAccess> candidates)) continue;
                        foreach (var side in candidates)
                            if (side.Target.OwnerEquals(node))
                            {
                                float distance = math.distance(side.TargetPoint, parkingStart);
                                if (distance < 40f)
                                    AddParkingAccess(side.Edge, parking, side.Lane,
                                        side.RoadPoint, distance);
                            }
                    }
                }
            if (graphRetryFrames == 0)
            {
                int count = 0;
                foreach (var group in parkingByEdge.Values) count += group.Count;
                int sides = 0;
                foreach (var group in inboundBuildingSidesByEdge.Values) sides += group.Count;
                if (count != lastIndexedParkingCount || sides != lastIndexedSideCount)
                {
                    Mod.Log.Info($"[TURN-LANE] Indexed {count} building parking accesses and {sides} inbound building connectors.");
                    lastIndexedParkingCount = count;
                    lastIndexedSideCount = sides;
                }
            }
        }

        private bool IsBuildingOwned(Entity owner)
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
            if (centerCurve.m_Length < 25f) return 0;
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
                    RoadsideTarget target;
                    if (parkingAccess.Side != Entity.Null &&
                        EntityManager.Exists(parkingAccess.Side) &&
                        EntityManager.HasComponent<PrefabRef>(parkingAccess.Side))
                    {
                        // Native parking can sit behind a road-owned access lane.
                        // Join that lane so the game retains its path to the lot.
                        Entity side = parkingAccess.Side;
                        var sideCurve = EntityManager.GetComponentData<Curve>(side).m_Bezier;
                        var sidePath = EntityManager.GetComponentData<Lane>(side);
                        var sideCar = EntityManager.GetComponentData<Game.Net.CarLane>(side);
                        target = new RoadsideTarget(side, parkingAccess.RoadPoint,
                            MathUtils.Position(sideCurve, 1f),
                            MathUtils.Position(sideCurve, parkingJoin),
                            math.normalizesafe(MathUtils.Tangent(sideCurve, parkingJoin)),
                            parkingJoin, new PathNode(sidePath.m_MiddleNode, parkingJoin),
                            EntityManager.GetComponentData<PrefabRef>(side),
                            sideCar.m_CarriagewayGroup);
                    }
                    else
                    {
                        target = new RoadsideTarget(parking, parkingAccess.RoadPoint,
                            MathUtils.Position(parkingCurve, 0.5f),
                            MathUtils.Position(parkingCurve, parkingJoin),
                            math.normalizesafe(MathUtils.Tangent(parkingCurve, parkingJoin)),
                            parkingJoin, new PathNode(parkingPath.m_MiddleNode, parkingJoin),
                            EntityManager.GetComponentData<PrefabRef>(centerEntity),
                            roadCar.m_CarriagewayGroup);
                    }
                    if (EnsureRoadsideTurn(centerEntity, edge, centerCurve, target)) count++;
                }
            if (inboundBuildingSidesByEdge.TryGetValue(edge, out List<Entity> sides))
                foreach (Entity side in sides)
                {
                    if (!EntityManager.Exists(side) || EntityManager.HasComponent<Deleted>(side))
                        continue;
                    var path = EntityManager.GetComponentData<Lane>(side);
                    if (path.m_MiddleNode.GetOwnerIndex() != side.Index ||
                        !EntityManager.HasComponent<PrefabRef>(side)) continue;
                    var curve = EntityManager.GetComponentData<Curve>(side).m_Bezier;
                    var car = EntityManager.GetComponentData<Game.Net.CarLane>(side);
                    const float sideJoin = 0.1f;
                    var target = new RoadsideTarget(side,
                        MathUtils.Position(curve, 0f), MathUtils.Position(curve, 1f),
                        MathUtils.Position(curve, sideJoin),
                        math.normalizesafe(MathUtils.Tangent(curve, sideJoin)),
                        sideJoin, new PathNode(path.m_MiddleNode, sideJoin),
                        EntityManager.GetComponentData<PrefabRef>(side),
                        car.m_CarriagewayGroup);
                    if (EnsureRoadsideTurn(centerEntity, edge, centerCurve, target)) count++;
                }
            return count;
        }

        private bool EnsureRoadsideTurn(Entity centerEntity, Entity edge,
            Curve centerCurve, RoadsideTarget target)
        {
            float distance = MathUtils.Distance(centerCurve.m_Bezier,
                target.RoadPoint, out float centerExitPosition);
            if (distance > 25f || centerExitPosition < 0.08f ||
                centerExitPosition > 0.92f) return false;
            float3 centerPoint = MathUtils.Position(centerCurve.m_Bezier, centerExitPosition);
            float2 along = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition).xz);
            float2 aside = target.BuildingPoint.xz - centerPoint.xz;
            if (math.lengthsq(along) < 0.5f || math.length(aside) > 40f)
                return false;
            float cross = along.x * aside.y - along.y * aside.x;
            if (math.abs(cross) < 2f) return false;
            int direction = (cityConfiguration.leftHandTraffic ? cross < 0f : cross > 0f)
                ? 1 : -1;
            float upstream = (direction > 0 ? centerExitPosition :
                1f - centerExitPosition) * centerCurve.m_Length;
            // Short road pieces cannot fit the full junction approach.
            // Keep at least 12 m, while leaving room before the edge end.
            float approach = math.min(25f,
                math.min((float)options.TransitionLength, upstream * 0.8f));
            if (approach < 12f) return false;
            Entity source = FindInnerRoadsideApproach(edge, centerEntity,
                centerExitPosition, direction, approach);
            if (source == Entity.Null) return false;
            var sourceCurve = EntityManager.GetComponentData<Curve>(source);
            MathUtils.Distance(sourceCurve.m_Bezier, centerPoint,
                out float sourceAtExit);
            float sourceEntryPosition = sourceAtExit - approach / sourceCurve.m_Length;
            float centerEntryPosition = centerExitPosition -
                direction * 0.6f * approach / centerCurve.m_Length;
            if (sourceEntryPosition < 0.05f || sourceEntryPosition > 0.95f ||
                centerEntryPosition < 0.05f || centerEntryPosition > 0.95f)
                return false;

            float3 from = MathUtils.Position(sourceCurve.m_Bezier, sourceEntryPosition);
            float3 centerEntry = MathUtils.Position(centerCurve.m_Bezier,
                centerEntryPosition);
            float3 fromTangent = math.normalizesafe(
                MathUtils.Tangent(sourceCurve.m_Bezier, sourceEntryPosition));
            float3 entryTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerEntryPosition)) * direction;
            if (math.lengthsq(fromTangent) < 0.5f ||
                math.lengthsq(entryTangent) < 0.5f ||
                math.distance(from, centerEntry) > 30f) return false;
            var entryCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(from, fromTangent,
                    -entryTangent, centerEntry)
            };
            entryCurve.m_Length = MathUtils.Length(entryCurve.m_Bezier);
            if (entryCurve.m_Length < 5f || entryCurve.m_Length > 40f) return false;

            float3 exitTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition)) * direction;
            if (math.lengthsq(target.ExitTangent) < 0.5f ||
                math.distance(centerPoint, target.ExitPoint) > 45f) return false;
            var exitCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(centerPoint, exitTangent,
                    -target.ExitTangent, target.ExitPoint)
            };
            exitCurve.m_Length = MathUtils.Length(exitCurve.m_Bezier);
            if (exitCurve.m_Length < 3f || exitCurve.m_Length > 60f) return false;

            var key = new RoadsideKey(centerEntity, target.Destination);
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            Entity entry = EnsureRoadsideEntry(key, edge, source, target.Destination,
                centerPath, sourceEntryPosition, centerEntryPosition, entryCurve);
            Entity exit = EnsureRoadsideExit(key, edge, centerPath,
                centerExitPosition, target, exitCurve);
            if (entry == Entity.Null || exit == Entity.Null) return false;
            wantedRoadside.Add(key);
            return true;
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
                    EntityManager.HasComponent<SlaveLane>(lane)) continue;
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
            Entity destination, Lane centerPath, float sourcePosition,
            float centerPosition, Curve curve)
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
                    Center = key.Center,
                    Source = source,
                    Destination = destination,
                    Edge = edge
                });
            }
            var sourcePath = EntityManager.GetComponentData<Lane>(source);
            EntityManager.SetComponentData(entry, new Lane
            {
                m_StartNode = new PathNode(sourcePath.m_MiddleNode, sourcePosition),
                m_MiddleNode = new PathNode(entry, (ushort)0),
                m_EndNode = new PathNode(centerPath.m_MiddleNode, centerPosition)
            });
            EntityManager.SetComponentData(entry, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(entry);
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = EntityManager.GetComponentData<Game.Net.CarLane>(source)
                .m_CarriagewayGroup;
            EntityManager.SetComponentData(entry, car);
            SetLaneConnection(entry, source, sourcePosition,
                key.Center, centerPosition);
            if (!EntityManager.HasComponent<Created>(entry) &&
                !EntityManager.HasComponent<Updated>(entry) &&
                !EntityManager.HasComponent<PathfindUpdated>(entry))
                EntityManager.AddComponent<PathfindUpdated>(entry);
            EnsureSubLane(edge, entry);
            return entry;
        }

        private Entity EnsureRoadsideExit(RoadsideKey key, Entity edge,
            Lane centerPath, float centerPosition, RoadsideTarget target, Curve curve)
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
                    Center = key.Center,
                    Destination = target.Destination,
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
                    Center = key.Center,
                    Destination = target.Destination,
                    Edge = edge
                });
            }
            EntityManager.SetComponentData(exit, new Lane
            {
                m_StartNode = new PathNode(centerPath.m_MiddleNode, centerPosition),
                m_MiddleNode = new PathNode(exit, (ushort)0),
                m_EndNode = target.ExitNode
            });
            EntityManager.SetComponentData(exit, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
            // The native property access lane is already a SideConnection.
            // PathfindJobs rejects two consecutive SingleOnly edges, and
            // PathUtils maps SideConnection to SingleOnly. Keep our crossing
            // unsafe, but let it lead into the native access lane.
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = target.CarriagewayGroup;
            EntityManager.SetComponentData(exit, car);
            SetLaneConnection(exit, key.Center, centerPosition,
                target.Destination, target.JoinPosition);
            if (!EntityManager.HasComponent<Created>(exit) &&
                !EntityManager.HasComponent<Updated>(exit) &&
                !EntityManager.HasComponent<PathfindUpdated>(exit))
                EntityManager.AddComponent<PathfindUpdated>(exit);
            EnsureSubLane(edge, exit);
            if (created)
                Mod.Log.Info($"[TURN-LANE] Created building left-turn exit {exit} from center {key.Center} to {target.Destination}.");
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

        private ExitDiscovery EnsureMissingExits(Entity centerEntity, bool atStart)
        {
            var discovery = default(ExitDiscovery);
            Entity edgeEntity = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(edgeEntity);
            Entity node = atStart ? edge.m_Start : edge.m_End;
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node))
                return discovery;
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity).m_Bezier;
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
                if (!IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic) ||
                    (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue &&
                     !EntityManager.HasComponent<TurnLaneDirectGate>(original))) continue;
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
                car.m_BlockageStart = byte.MaxValue;
                car.m_BlockageEnd = 0;
                car.m_SpeedLimit = math.min(car.m_SpeedLimit, (float)options.SpeedLimit);
                EntityManager.SetComponentData(exit, car);
                if (!EntityManager.HasComponent<Created>(exit) &&
                    !EntityManager.HasComponent<Updated>(exit) &&
                    !EntityManager.HasComponent<PathfindUpdated>(exit))
                    EntityManager.AddComponent<PathfindUpdated>(exit);
                EnsureSubLane(node, exit);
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
                    EntityManager.HasComponent<Deleted>(candidate)) continue;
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

        private void EnsureSubLane(Entity edge, Entity entry)
        {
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
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(edgeEntity);
            Entity junction = atStart ? edge.m_Start : edge.m_End;
            PathNode centerEnd = atStart
                ? EntityManager.GetComponentData<Lane>(centerEntity).m_StartNode
                : EntityManager.GetComponentData<Lane>(centerEntity).m_EndNode;
            PathNode approachEnd = EntityManager.GetComponentData<Lane>(source).m_EndNode;
            int closed = 0;
            var routeCache = new Dictionary<Entity, bool>();
            foreach (Entity node in new[] { junction })
            {
                if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node))
                    continue;
                var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true);
                foreach (var subLane in lanes)
                {
                    Entity connector = subLane.m_SubLane;
                    if (!EntityManager.Exists(connector) ||
                        !EntityManager.HasComponent<NodeLane>(connector) ||
                        !EntityManager.HasComponent<Lane>(connector) ||
                        !EntityManager.HasComponent<Game.Net.CarLane>(connector) ||
                        EntityManager.HasComponent<Deleted>(connector)) continue;
                    var path = EntityManager.GetComponentData<Lane>(connector);
                    // The controller currently admits only a direct approach
                    // from this entry's source. Keep other ordinary turns
                    // available until a preceding lane change is supported.
                    if (!path.m_StartNode.Equals(approachEnd)) continue;
                    var car = EntityManager.GetComponentData<Game.Net.CarLane>(connector);
                    if (!IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                        continue;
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
                        if (!exitPath.m_StartNode.Equals(centerEnd) ||
                            !exitPath.m_EndNode.Equals(path.m_EndNode)) continue;
                        var exitCar = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
                        if (!IsNativeLeftExit(exitCar.m_Flags, cityConfiguration.leftHandTraffic) ||
                            (exitCar.m_BlockageStart == 0 && exitCar.m_BlockageEnd == byte.MaxValue))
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
                        pendingGraph = true;
                        continue;
                    }
                    bool owned = EntityManager.HasComponent<TurnLaneDirectGate>(connector);
                    bool changed = CloseLane(connector);
                    if (!changed && !owned) continue;
                    wantedDirectGates.Add(connector);
                    if (changed)
                    {
                        closed++;
                        newlyClosedConnections.Add(connector);
                    }
                    if (!owned)
                        EntityManager.AddComponentData(connector,
                            new TurnLaneDirectGate { Center = centerEntity });
                }
            }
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

        private bool RouteThroughCenter(NativePathfindData graph, Entity source,
            Entity entry, Entity center, Entity exit)
        {
            if (!graph.GetEdge(exit, out _)) return false;
            float sourceLimit = EntityManager.GetComponentData<Curve>(source).m_Length +
                EntityManager.GetComponentData<Curve>(entry).m_Length + 10f;
            float exitLimit = EntityManager.GetComponentData<Curve>(entry).m_Length +
                EntityManager.GetComponentData<Curve>(center).m_Length +
                EntityManager.GetComponentData<Curve>(exit).m_Length + 10f;
            return GraphPathContains(graph, source, 0.05f, entry, 0.95f,
                entry, Entity.Null, sourceLimit) &&
                GraphPathContains(graph, entry, 0.05f, exit, 0.95f,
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
            if (lanePrefab.name != NativeCenterLane) return false;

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
            // The separate, explicitly opted-in disposable-city road is the
            // only experiment allowed past the hard pathfinder closure.
            var lanes = built.Config?.Lanes;
            if (lanes == null) return false;
            foreach (var lane in lanes)
            {
                string section = lane.SectionPrefabName ?? "";
                if (section == "TWTL NATIVE TWO-WAY UNSAFE TEST 3m" ||
                    section == "TWTL MEDIAN GRAPH TEST 3m" ||
                    section == "TWTL SEPARATOR GRAPH TEST 3m" ||
                    section == TurnLanePrefabSystem.PrefabName) return true;
            }
            return false;
        }
    }
}
