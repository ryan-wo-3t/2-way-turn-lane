using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Simulation;
using Game.Vehicles;
using Twtl.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    /// <summary>
    /// Admission for turn movements on one physical shared lane.
    /// Runs after native route selection and before car movement. This uses the
    /// game's own speed command, so denied cars brake through normal movement.
    /// Only an explicit short left-turn exit can receive an admission.
    /// </summary>
    public partial class TurnLaneControlSystem : GameSystemBase
    {
        // At the capped 30 km/h, this includes a car body, a braking envelope
        // and position uncertainty. Following in a junction pocket is checked
        // separately against the actual space behind its occupants.
        private const float ProtectionMeters = 35f;

        private sealed class Claim
        {
            public Entity Vehicle;
            public bool Entered;
            public float Min;
            public float Max;
        }

        private struct Candidate
        {
            public Entity Vehicle;
            public Entity Center;
            public Entity Connector;
            public float Min;
            public float Max;
            public float Remaining;
            public bool Committed;
            public bool HasTurnSpace;
            public bool JunctionTurn;
        }

        private EntityQuery cars;
        private EntityQuery occupants;
        private Entity city;
        private TurnLanePathSystem closure = null!;
        private readonly TwtlOptions options = new TwtlOptions();
        private CityConfigurationSystem cityConfiguration = null!;
        private readonly Dictionary<Entity, List<Claim>> claims = new Dictionary<Entity, List<Claim>>();
        private readonly List<Entity> expired = new List<Entity>();
        private readonly Dictionary<Entity, Entity> pendingHandoffs = new Dictionary<Entity, Entity>();
        private readonly HashSet<Entity> yieldingAtDriveway = new HashSet<Entity>();
        private readonly CrossingWait<Entity> crossingWait = new CrossingWait<Entity>();
        private readonly List<Candidate> candidates = new List<Candidate>();
        private int sampleOffset;
        private long nextSelectedSample;
        private Entity lastSelected, lastLane, lastChange;
        private bool requestedSibling;

        protected override void OnCreate()
        {
            base.OnCreate();
            closure = World.GetOrCreateSystemManaged<TurnLanePathSystem>();
            cityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            cars = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(),
                    ComponentType.ReadWrite<CarCurrentLane>(),
                    ComponentType.ReadWrite<CarNavigation>(),
                    ComponentType.ReadWrite<CarNavigationLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>() }
            });
            occupants = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(),
                    ComponentType.ReadOnly<CarCurrentLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Game.Tools.Temp>() }
            });
        }

        protected override void OnUpdate()
        {
            Entity currentCity = World.GetExistingSystemManaged<CitySystem>()?.City ?? Entity.Null;
            if (currentCity == Entity.Null) return;
            if (currentCity != city)
            {
                city = currentCity;
                claims.Clear();
                crossingWait.Clear();
                closure.NativeTurns.Clear();
                pendingHandoffs.Clear();
                closure.Observations.Reset(System.Diagnostics.Stopwatch.GetTimestamp());
                sampleOffset = 0;
                lastSelected = lastLane = lastChange = Entity.Null;
            }
            bool idle = closure.HasNoCenters(currentCity);
            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (idle)
            {
                if (claims.Count != 0) claims.Clear();
                crossingWait.Clear();
                closure.NativeTurns.Clear();
                if (pendingHandoffs.Count != 0) pendingHandoffs.Clear();
            }
            else
            {
                UpdateTraffic();
            }
            if (!TrafficWindow.Enabled) return;
            if (idle) lastSelected = Entity.Null;
            else ObserveApproach();
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!idle && now >= nextSelectedSample)
            {
                nextSelectedSample = now + 2L * System.Diagnostics.Stopwatch.Frequency;
                ObserveSelectedVehicle();
            }
            if (closure.Observations.Record(now, now - start, idle))
            {
                SampleTraffic();
                closure.Observations.Reset(System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }

        // A two-second sample can miss the entire lateral movement. Compare
        // consecutive updates only for the selected vehicle, logging once
        // when it actually transitions from the source street onto the entry.
        private void ObserveApproach()
        {
            Entity vehicle = World.GetExistingSystemManaged<Game.Tools.ToolSystem>()?.selected ?? Entity.Null;
            if (vehicle == Entity.Null || !EntityManager.HasComponent<CarCurrentLane>(vehicle))
            {
                lastSelected = Entity.Null;
                return;
            }
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            if (vehicle == lastSelected && lastLane != current.m_Lane &&
                EntityManager.HasComponent<TurnLaneRoadsideEntry>(current.m_Lane))
            {
                var entry = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(current.m_Lane);
                if (!entry.Departing && closure.SameLane(lastLane, entry.Source))
                {
                    string lane = entry.InsideLane == Entity.Null ||
                        !EntityManager.HasComponent<SlaveLane>(lastLane) ? "unknown" :
                        lastLane == entry.InsideLane ? "inside" : "outside";
                    bool changingIn = lastChange != Entity.Null && lastChange == entry.InsideLane;
                    Mod.Log.Info($"[TWTL-SELECTED] lane=propertyEntry from={lane} changingIn={changingIn} " +
                        $"requestedSibling={requestedSibling} {EntryAlignment(current.m_Lane, entry.Source)}");
                }
            }
            // Remember a short-lived request to leave the final approach lane
            // even if native navigation cancels it before the next sample.
            if (vehicle != lastSelected || lastLane != current.m_Lane) requestedSibling = false;
            if (!requestedSibling && current.m_ChangeLane != Entity.Null &&
                current.m_ChangeLane != current.m_Lane && EntityManager.HasComponent<SlaveLane>(current.m_Lane) &&
                EntityManager.HasComponent<SlaveLane>(current.m_ChangeLane))
                requestedSibling = closure.SameLane(current.m_ChangeLane, closure.GraphLane(current.m_Lane));
            lastSelected = vehicle;
            lastLane = current.m_Lane;
            lastChange = current.m_ChangeLane;
        }

        private string EntryAlignment(Entity connector, Entity source)
        {
            if (!EntityManager.HasComponent<LaneConnection>(connector) ||
                !EntityManager.HasComponent<Curve>(connector) || !EntityManager.HasComponent<Curve>(source) ||
                !EntityManager.HasComponent<Curve>(lastLane)) return "joinGapM=unknown";
            float t = EntityManager.GetComponentData<LaneConnection>(connector).m_StartPosition;
            var physical = EntityManager.GetComponentData<Curve>(lastLane).m_Bezier;
            float3 point = MathUtils.Position(physical, t);
            float3 group = MathUtils.Position(EntityManager.GetComponentData<Curve>(source).m_Bezier, t);
            var entry = EntityManager.GetComponentData<Curve>(connector).m_Bezier;
            float alignment = math.dot(math.normalizesafe(MathUtils.Tangent(physical, t)),
                math.normalizesafe(MathUtils.Tangent(entry, 0f)));
            return $"joinGapM={math.distance(point, entry.a):F3} groupGapM={math.distance(point, group):F3} " +
                $"headingDeg={math.degrees(math.acos(math.clamp(alignment, -1f, 1f))):F2}";
        }

        // Record only the selected vehicle's lane roles, without identifiers or
        // coordinates. A route preview alone does not establish lane occupancy.
        private void ObserveSelectedVehicle()
        {
            Entity vehicle = World.GetExistingSystemManaged<Game.Tools.ToolSystem>()?.selected ?? Entity.Null;
            if (vehicle == Entity.Null || !EntityManager.HasComponent<CarCurrentLane>(vehicle) ||
                !EntityManager.HasBuffer<CarNavigationLane>(vehicle) ||
                !EntityManager.HasComponent<CarNavigation>(vehicle)) return;
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            var nav = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
            string action = yieldingAtDriveway.Contains(vehicle) ? "crossingYield" :
                IsCenter(current.m_Lane) ? "centerCap" : "none";
            foreach (var candidate in candidates)
            {
                if (candidate.Vehicle != vehicle) continue;
                action = closure.NativeTurns.ContainsKey(vehicle) ? "nativeReplan" :
                    !candidate.HasTurnSpace ? "invalidHold" :
                    claims.TryGetValue(candidate.Center, out var list) && HasClaim(list, vehicle)
                        ? "admitted" : "conflictHold";
                break;
            }
            string route = DescribeRoute(nav);
            float speed = EntityManager.HasComponent<Game.Objects.Moving>(vehicle)
                ? math.length(EntityManager.GetComponentData<Game.Objects.Moving>(vehicle).m_Velocity) : -1f;
            float limit = EntityManager.GetComponentData<CarNavigation>(vehicle).m_MaxSpeed;
            Mod.Log.Info($"[TWTL-SELECTED] lane={LaneRole(current.m_Lane)} listed={Membership(current.m_Lane)} " +
                $"changingTo={LaneRole(current.m_ChangeLane)} listedThere={Membership(current.m_ChangeLane)} " +
                $"speed={speed:F2} maxSpeed={limit:F2} action={action} next={route}");

            string Membership(Entity lane)
            {
                if (lane == Entity.Null || !EntityManager.HasBuffer<LaneObject>(lane)) return "unknown";
                foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
                    if (item.m_LaneObject == vehicle) return "yes";
                return "no";
            }
        }

        private string DescribeRoute(DynamicBuffer<CarNavigationLane> nav)
        {
            string route = "";
            for (int i = 0; i < nav.Length && i < 8; i++)
            {
                var step = nav[i];
                string role = LaneRole(step.m_Lane);
                if ((step.m_Flags & Game.Vehicles.CarLaneFlags.GroupTarget) != 0) role = "laneTarget";
                if (i != 0) route += ">";
                route += role;
                if (role == "center")
                {
                    float length = EntityManager.GetComponentData<Curve>(step.m_Lane).m_Length;
                    route += $"({(step.m_CurvePosition.y - step.m_CurvePosition.x) * length:F1}m)";
                }
            }
            return route;
        }

        private string LaneRole(Entity lane)
        {
            if (lane == Entity.Null || !EntityManager.Exists(lane)) return "none";
            if (IsCenter(lane) && EntityManager.HasComponent<Curve>(lane)) return "center";
            if (EntityManager.HasComponent<TurnLaneEntry>(lane))
                return EntityManager.GetComponentData<TurnLaneEntry>(lane).AtStart ? "toStart" : "toEnd";
            if (EntityManager.HasComponent<TurnLaneRoadsideEntry>(lane))
                return EntityManager.GetComponentData<TurnLaneRoadsideEntry>(lane).Departing ? "fromProperty" : "propertyEntry";
            if (EntityManager.HasComponent<TurnLaneRoadsideExit>(lane))
                return EntityManager.GetComponentData<TurnLaneRoadsideExit>(lane).Departing ? "merge" : "propertyExit";
            if (EntityManager.HasComponent<TurnLaneDrivewayEnd>(lane)) return "driveway";
            if (EntityManager.HasComponent<ParkingLane>(lane)) return "parking";
            if (EntityManager.HasComponent<Game.Net.CarLane>(lane) &&
                (EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags &
                    Game.Net.CarLaneFlags.SideConnection) != 0) return "side";
            if (EntityManager.HasComponent<EdgeLane>(lane)) return closure.PublicRoad(lane) ? "road" : "internal";
            return EntityManager.HasComponent<NodeLane>(lane) ? "junction" : "other";
        }

        // Optional read-only snapshots of native lookahead. No vehicle identifiers,
        // route edits or extra speed commands. Rotate across the matching chunks.
        private void SampleTraffic()
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            int count = cars.CalculateEntityCount();
            int sampled = 0, empty = 0, turns = 0, terminalTurns = 0, sides = 0;
            using (var chunks = cars.ToArchetypeChunkArray(Allocator.Temp))
            {
                var handle = GetEntityTypeHandle();
                int skip = count == 0 ? 0 : sampleOffset % count;
                foreach (var chunk in chunks)
                {
                    if (skip >= chunk.Count) { skip -= chunk.Count; continue; }
                    var entities = chunk.GetNativeArray(handle);
                    for (int i = skip; i < entities.Length && sampled < 64; i++)
                    {
                        var nav = EntityManager.GetBuffer<CarNavigationLane>(entities[i], true);
                        sampled++;
                        if (nav.Length == 0) empty++;
                        bool turn = false, side = false;
                        for (int j = 0; j < nav.Length && j < 12; j++)
                        {
                            Entity lane = nav[j].m_Lane;
                            if (!EntityManager.Exists(lane) || !EntityManager.HasComponent<Game.Net.CarLane>(lane))
                                continue;
                            var flags = EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags;
                            if ((flags & Game.Net.CarLaneFlags.SideConnection) != 0) side = true;
                            if (!turn && EntityManager.HasComponent<NodeLane>(lane) &&
                                TurnLanePathSystem.IsNativeLeftExit(flags, cityConfiguration.leftHandTraffic))
                            {
                                turn = true;
                                if (j + 1 == nav.Length) terminalTurns++;
                            }
                        }
                        if (turn) turns++;
                        if (side) sides++;
                    }
                    skip = 0;
                    if (sampled == 64) break;
                }
                sampleOffset = count == 0 ? 0 : (sampleOffset % count + sampled) % count;
            }
            double sampleMs = TrafficWindow.Milliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - start);
            Mod.Log.Info($"[TWTL-OBS] {closure.Observations} cars={count} sampled={sampled} empty={empty} " +
                $"turnAhead={turns} turnAtBufferEnd={terminalTurns} sideAhead={sides} sampleMs={sampleMs:F2}");
        }

        // Count only the first observed lane after each generated exit.
        // A replan, despawn or missing connector is not a completed turn.
        private void ObserveHandoffs()
        {
            expired.Clear();
            foreach (var pair in pendingHandoffs)
            {
                Entity exit = pair.Value;
                if (EntityManager.HasComponent<CarCurrentLane>(pair.Key) &&
                    EntityManager.HasComponent<TurnLaneRoadsideExit>(exit) &&
                    EntityManager.HasComponent<LaneConnection>(exit))
                {
                    Entity lane = EntityManager.GetComponentData<CarCurrentLane>(pair.Key).m_Lane;
                    if (lane == exit) continue;
                    var movement = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
                    Entity target = movement.PropertyEnd != Entity.Null ? movement.PropertyEnd :
                        EntityManager.GetComponentData<LaneConnection>(exit).m_EndLane;
                    if (closure.SameLane(lane, target))
                    {
                        if (movement.Departing)
                        {
                            closure.Observations.MergeArrivals++;
                            if (movement.InsideLane != Entity.Null)
                            {
                                if (lane == movement.InsideLane) closure.Observations.InsideMerges++;
                                else closure.Observations.OutsideMerges++;
                            }
                        }
                        else closure.Observations.PropertyArrivals++;
                    }
                }
                expired.Add(pair.Key);
            }
            foreach (Entity vehicle in expired) pendingHandoffs.Remove(vehicle);
        }

        private void UpdateTraffic()
        {
            yieldingAtDriveway.Clear();
            crossingWait.BeginStep();
            if (closure.NativeTurns.Count > 0) ExpireNativeTurns();
            using (var vehicles = cars.ToEntityArray(Allocator.Temp))
            using (var occupiedVehicles = occupants.ToEntityArray(Allocator.Temp))
            {
                if (TrafficWindow.Enabled && pendingHandoffs.Count > 0) ObserveHandoffs();
                expired.Clear();
                foreach (var pair in claims)
                {
                    if (!EntityManager.Exists(pair.Key) ||
                        !EntityManager.HasComponent<Curve>(pair.Key) ||
                        !IsCenter(pair.Key))
                    {
                        expired.Add(pair.Key);
                        continue;
                    }
                    List<Claim> laneClaims = pair.Value;
                    for (int i = laneClaims.Count - 1; i >= 0; i--)
                    {
                        Claim claim = laneClaims[i];
                        Entity vehicle = claim.Vehicle;
                        if (!EntityManager.Exists(vehicle) ||
                            !EntityManager.HasComponent<CarCurrentLane>(vehicle))
                        {
                            laneClaims.RemoveAt(i);
                            continue;
                        }
                        var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
                        if (current.m_Lane == pair.Key)
                        {
                            if (TrafficWindow.Enabled && !claim.Entered) closure.Observations.Entered++;
                            claim.Entered = true;
                            float length = EntityManager.GetComponentData<Curve>(pair.Key).m_Length;
                            bool hasRoute = EntityManager.HasBuffer<CarNavigationLane>(vehicle);
                            var navigation = hasRoute
                                ? EntityManager.GetBuffer<CarNavigationLane>(vehicle, true)
                                : default;
                            int centerIndex = hasRoute ? FindCenter(navigation, pair.Key) : -1;
                            if (centerIndex < 0 ||
                                !TryGetTurnSpace(navigation, centerIndex, pair.Key,
                                    out float plannedMin, out float plannedMax))
                            {
                                claim.Min = 0f;
                                claim.Max = length;
                            }
                            else
                            {
                                float position = current.m_CurvePosition.x * length;
                                claim.Min = Math.Min(claim.Min,
                                    Math.Max(0f, Math.Min(position, plannedMin) - ProtectionMeters));
                                claim.Max = Math.Max(claim.Max,
                                    Math.Min(length, Math.Max(position, plannedMax) + ProtectionMeters));
                            }
                            continue;
                        }
                        if (TrafficWindow.Enabled && claim.Entered && EntityManager.Exists(current.m_Lane))
                        {
                            // Only count a transition observed directly onto a matching connector.
                            if (EntityManager.HasComponent<TurnLaneRoadsideExit>(current.m_Lane) &&
                                EntityManager.GetComponentData<TurnLaneRoadsideExit>(current.m_Lane).Center == pair.Key)
                            {
                                if (EntityManager.GetComponentData<TurnLaneRoadsideExit>(current.m_Lane).Departing)
                                    closure.Observations.MergeExits++;
                                else closure.Observations.PropertyExits++;
                                pendingHandoffs[vehicle] = current.m_Lane;
                            }
                            else if (EntityManager.HasComponent<NodeLane>(current.m_Lane) &&
                                EntityManager.HasComponent<Game.Net.CarLane>(current.m_Lane) &&
                                TurnLanePathSystem.IsNativeLeftExit(
                                    EntityManager.GetComponentData<Game.Net.CarLane>(current.m_Lane).m_Flags,
                                    cityConfiguration.leftHandTraffic))
                                closure.Observations.JunctionExits++;
                        }
                        // Waiting claims are rebuilt in road order below.
                        // Keeping one from an arbitrary entity iteration can
                        // stop the lead car behind a claimant farther back.
                        laneClaims.RemoveAt(i);
                    }
                    if (laneClaims.Count == 0) expired.Add(pair.Key);
                }
                foreach (Entity lane in expired) claims.Remove(lane);

                // Native occupancy is authoritative after a load or a route
                // change. Unknown travel claims the whole edge until it clears.
                for (int i = 0; i < occupiedVehicles.Length; i++)
                {
                    Entity vehicle = occupiedVehicles[i];
                    var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
                    Entity center = current.m_Lane;
                    if (!IsCenter(center)) continue;
                    List<Claim> laneClaims = GetClaims(center);
                    if (HasClaim(laneClaims, vehicle)) continue;
                    if (TrafficWindow.Enabled) closure.Observations.FoundInside++;
                    float length = EntityManager.GetComponentData<Curve>(center).m_Length;
                    float min = 0f, max = length;
                    bool hasRoute = EntityManager.HasBuffer<CarNavigationLane>(vehicle);
                    var navigation = hasRoute
                        ? EntityManager.GetBuffer<CarNavigationLane>(vehicle, true)
                        : default;
                    int centerIndex = hasRoute ? FindCenter(navigation, center) : -1;
                    if (centerIndex >= 0 &&
                        TryGetTurnSpace(navigation, centerIndex, center, out float plannedMin, out float plannedMax))
                    {
                        float position = current.m_CurvePosition.x * length;
                        min = Math.Max(0f, Math.Min(position, plannedMin) - ProtectionMeters);
                        max = Math.Min(length, Math.Max(position, plannedMax) + ProtectionMeters);
                    }
                    laneClaims.Add(new Claim { Vehicle = vehicle, Entered = true, Min = min, Max = max });
                }

                candidates.Clear();
                for (int i = 0; i < vehicles.Length; i++)
                {
                    Entity vehicle = vehicles[i];
                    var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
                    if (IsCenter(current.m_Lane))
                    {
                        var inCenter = EntityManager.GetComponentData<CarNavigation>(vehicle);
                        inCenter.m_MaxSpeed = Math.Min(inCenter.m_MaxSpeed,
                            (float)options.SpeedLimit);
                        var next = EntityManager.GetBuffer<CarNavigationLane>(vehicle);
                        if (ShouldYieldAtExit(vehicle, current.m_Lane, next, out Entity inboundExit))
                        {
                            if (inboundExit != Entity.Null) yieldingAtDriveway.Add(vehicle);
                            inCenter.m_MaxSpeed = inboundExit == Entity.Null ? 0f :
                                ApproachLimit(vehicle, current, inboundExit, inCenter.m_MaxSpeed);
                            if (TrafficWindow.Enabled) closure.Observations.YieldTicks++;
                        }
                        EntityManager.SetComponentData(vehicle, inCenter);
                        continue;
                    }
                    var navigation = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
                    Entity center = IsCenter(current.m_ChangeLane) ? current.m_ChangeLane : Entity.Null;
                    int centerIndex = -1;
                    for (int j = 0; j < navigation.Length; j++)
                    {
                        if (!IsCenter(navigation[j].m_Lane)) continue;
                        center = navigation[j].m_Lane;
                        centerIndex = j;
                        break;
                    }
                    if (center == Entity.Null) continue;
                    if (centerIndex >= 0 && !IsOnEntry(current, center))
                    {
                        var span = navigation[centerIndex].m_CurvePosition;
                        var previous = centerIndex == 0 ? current.m_Lane : navigation[centerIndex - 1].m_Lane;
                        if (TransitCut.EntersFromJunction(span.x, span.y) &&
                            EntityManager.HasComponent<NodeLane>(previous) &&
                            EntityManager.HasComponent<Owner>(previous) &&
                            EntityManager.HasComponent<Game.Net.Node>(EntityManager.GetComponentData<Owner>(previous).m_Owner))
                        {
                            RequestNewRoute(vehicle);
                            continue;
                        }
                    }
                    if (centerIndex > 0 && RequestInside(vehicle, current, navigation, centerIndex, center))
                    {
                        navigation = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
                        centerIndex++;
                    }
                    if (!CanApproachCenter(current, navigation, centerIndex, center, out float remaining,
                        out Entity connector))
                    {
                        if (float.IsPositiveInfinity(remaining) && connector != Entity.Null &&
                            !OutsideApproach(vehicle, current, center, connector, remaining))
                            CheckMissedEntry(vehicle, current, navigation, centerIndex, connector);
                        // Lookahead can name the center while the car is
                        // still on a preceding road edge. Stopping it there
                        // traps the approach and every vehicle behind it.
                        // Only cars on our entry connector, or on its actual
                        // source lane near the connector, receive a speed
                        // command below. Invalid center routes are gated by
                        // the lane graph rather than by stopping through
                        // traffic on an ordinary lane.
                        continue;
                    }

                    if (OutsideApproach(vehicle, current, center, connector, remaining)) continue;
                    bool hasTurnSpace = TryGetTurnSpace(navigation, centerIndex,
                        center, out float min, out float max, out bool junctionTurn);
                    if (hasTurnSpace && EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector))
                    {
                        var driveway = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector);
                        hasTurnSpace = MatchesDriveway(driveway, connector, navigation, centerIndex);
                        if (hasTurnSpace && driveway.Departing && !IsOnEntry(current, center) &&
                            !CrossingClear(vehicle, driveway.Edge, connector, true))
                        {
                            var waiting = EntityManager.GetComponentData<CarNavigation>(vehicle);
                            waiting.m_MaxSpeed = 0;
                            EntityManager.SetComponentData(vehicle, waiting);
                            if (TrafficWindow.Enabled) closure.Observations.YieldTicks++;
                            continue;
                        }
                    }
                    bool wrongWay = false;
                    if (EntityManager.HasComponent<TurnLaneEntry>(connector))
                    {
                        var entry = EntityManager.GetComponentData<TurnLaneEntry>(connector);
                        var delta = navigation[centerIndex].m_CurvePosition;
                        wrongWay = !TransitCut.HeadsToJunction(entry.AtStart, delta.x, delta.y);
                        hasTurnSpace &= !wrongWay;
                    }
                    if (!hasTurnSpace)
                    {
                        // A proposed lane change is not occupancy. Ask for a new
                        // route on a reversal without braking on the through lane.
                        bool occupyingEntry = current.m_Lane == connector;
                        if ((wrongWay || occupyingEntry || current.m_ChangeLane == connector) &&
                            RequestNewRoute(vehicle) && TrafficWindow.Enabled && wrongWay)
                            closure.Observations.ReversePlans++;
                        if (!occupyingEntry) continue;
                        // At most one anonymous route sample per observation
                        // window, even when the hold persists for many ticks.
                        if (TrafficWindow.Enabled)
                        {
                            closure.Observations.InvalidEntry++;
                            if (closure.Observations.InvalidEntry == 1)
                                Mod.Log.Info($"[TWTL-HOLD] entry={LaneRole(connector)} wrongWay={wrongWay} " +
                                    $"next={DescribeRoute(navigation)}");
                        }
                    }
                    if (hasTurnSpace)
                    {
                        float length = EntityManager.GetComponentData<Curve>(center).m_Length;
                        min = Math.Max(0f, min - ProtectionMeters);
                        max = Math.Min(length, max + ProtectionMeters);
                    }
                    candidates.Add(new Candidate
                    {
                        Vehicle = vehicle,
                        Center = center,
                        Connector = connector,
                        Min = min,
                        Max = max,
                        Remaining = remaining,
                        Committed = IsOnEntry(current, center),
                        HasTurnSpace = hasTurnSpace,
                        JunctionTurn = junctionTurn
                    });
                }

                candidates.Sort(CompareCandidates);
                foreach (Candidate candidate in candidates)
                {
                    bool admitted = false;
                    float limit = (float)options.SpeedLimit;
                    if (candidate.HasTurnSpace)
                    {
                        List<Claim> laneClaims = GetClaims(candidate.Center);
                        if (CanAdmit(laneClaims, candidate, ref limit))
                        {
                            laneClaims.Add(new Claim
                            {
                                Vehicle = candidate.Vehicle,
                                Min = candidate.Min,
                                Max = candidate.Max
                            });
                            admitted = true;
                        }
                        else if (!candidate.Committed && yieldingAtDriveway.Count != 0)
                            CheckCrossingWait(candidate, laneClaims);
                    }

                    if (TrafficWindow.Enabled)
                    {
                        if (admitted) closure.Observations.Allowed++;
                        else closure.Observations.Held++;
                    }
                    var speed = EntityManager.GetComponentData<CarNavigation>(candidate.Vehicle);
                    // The native move system applies acceleration and braking
                    // limits to this command. Never force a teleport or lane swap.
                    if (admitted)
                        speed.m_MaxSpeed = Math.Min(speed.m_MaxSpeed, limit);
                    else if (candidate.HasTurnSpace && !candidate.Committed &&
                        EntityManager.HasComponent<TurnLaneRoadsideEntry>(candidate.Connector) &&
                        !EntityManager.GetComponentData<TurnLaneRoadsideEntry>(candidate.Connector).Departing)
                        speed.m_MaxSpeed = ApproachLimit(candidate.Vehicle,
                            EntityManager.GetComponentData<CarCurrentLane>(candidate.Vehicle),
                            candidate.Connector, speed.m_MaxSpeed);
                    else
                        speed.m_MaxSpeed = 0f;
                    EntityManager.SetComponentData(candidate.Vehicle, speed);
                }
            }
        }

        private bool RequestNewRoute(Entity vehicle)
        {
            if (!EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle)) return false;
            var owner = EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle);
            if ((owner.m_State & (Game.Pathfind.PathFlags.Pending | Game.Pathfind.PathFlags.Scheduled |
                Game.Pathfind.PathFlags.Obsolete | Game.Pathfind.PathFlags.Append |
                Game.Pathfind.PathFlags.Failed | Game.Pathfind.PathFlags.Updated)) != 0) return false;
            owner.m_State |= Game.Pathfind.PathFlags.Obsolete;
            EntityManager.SetComponentData(vehicle, owner);
            return true;
        }

        private void ExpireNativeTurns()
        {
            expired.Clear();
            foreach (var pair in closure.NativeTurns)
            {
                if (EntityManager.HasComponent<CarCurrentLane>(pair.Key) &&
                    !EntityManager.HasComponent<Deleted>(pair.Key) &&
                    EntityManager.HasComponent<Curve>(pair.Value.Destination))
                {
                    var lane = EntityManager.GetComponentData<CarCurrentLane>(pair.Key).m_Lane;
                    if (closure.SameLane(lane, pair.Value.Source) ||
                        closure.SameLane(lane, pair.Value.AttachedRoad)) continue;
                }
                expired.Add(pair.Key);
            }
            foreach (var vehicle in expired) closure.NativeTurns.Remove(vehicle);
        }

        // A trailer or another queued vehicle can be the first obstacle
        // returned by the crossing check. Match the opposing movements, not
        // the identity of that obstacle. Keep both speed constraints until
        // navigation replaces the uncommitted approach.
        private void CheckCrossingWait(Candidate car, List<Claim> laneClaims)
        {
            if (car.Remaining > 12f || closure.NativeTurns.ContainsKey(car.Vehicle) ||
                !EntityManager.HasComponent<TurnLaneRoadsideEntry>(car.Connector)) return;
            var turn = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(car.Connector);
            if (turn.Departing || turn.Center != car.Center || turn.AttachedRoad == Entity.Null ||
                !EntityManager.HasComponent<Game.Net.CarLane>(turn.Destination) ||
                EntityManager.HasComponent<Deleted>(turn.Destination)) return;
            var current = EntityManager.GetComponentData<CarCurrentLane>(car.Vehicle);
            if (current.m_ChangeLane != Entity.Null || !closure.SameLane(current.m_Lane, turn.Source)) return;
            foreach (var claim in laneClaims)
            {
                if (!claim.Entered || car.Min > claim.Max || claim.Min > car.Max ||
                    !yieldingAtDriveway.Contains(claim.Vehicle) ||
                    !FacingEachOther(car.Vehicle, claim.Vehicle) ||
                    !crossingWait.Record(car.Vehicle, claim.Vehicle, car.Connector,
                        Speed(car.Vehicle), Speed(claim.Vehicle))) continue;
                if (!RequestNewRoute(car.Vehicle))
                {
                    crossingWait.Retry(car.Vehicle, claim.Vehicle, car.Connector);
                    return;
                }
                closure.NativeTurns.Add(car.Vehicle, turn);
                if (TrafficWindow.Enabled) closure.Observations.CrossingReplans++;
                return;
            }

            float Speed(Entity vehicle) => EntityManager.HasComponent<Game.Objects.Moving>(vehicle)
                ? math.length(EntityManager.GetComponentData<Game.Objects.Moving>(vehicle).m_Velocity) : -1f;
        }

        private bool FacingEachOther(Entity approaching, Entity crossing)
        {
            if (!EntityManager.HasComponent<Game.Objects.Transform>(approaching) ||
                !EntityManager.HasComponent<Game.Objects.Transform>(crossing)) return false;
            var a = EntityManager.GetComponentData<Game.Objects.Transform>(approaching);
            var b = EntityManager.GetComponentData<Game.Objects.Transform>(crossing);
            var forward = math.forward(a.m_Rotation).xz;
            var delta = b.m_Position.xz - a.m_Position.xz;
            return DrivewayRoute.OpposingQueue(math.dot(forward, math.forward(b.m_Rotation).xz),
                math.dot(forward, delta), math.length(delta));
        }

        private List<Claim> GetClaims(Entity center)
        {
            if (!claims.TryGetValue(center, out List<Claim> laneClaims))
                claims.Add(center, laneClaims = new List<Claim>());
            return laneClaims;
        }

        private static bool HasClaim(List<Claim> laneClaims, Entity vehicle)
        {
            foreach (Claim claim in laneClaims)
                if (claim.Vehicle == vehicle) return true;
            return false;
        }

        private bool CanAdmit(List<Claim> laneClaims, Candidate candidate, ref float limit)
        {
            foreach (Claim claim in laneClaims)
            {
                if (candidate.Min > claim.Max || claim.Min > candidate.Max) continue;
                // Only one vehicle can acquire the entry at a time. Once on
                // the center, a leader can be followed to the same junction.
                if (!claim.Entered || !candidate.JunctionTurn ||
                    !EntityManager.HasComponent<TurnLaneEntry>(candidate.Connector)) return false;
                limit = FollowingLimit(candidate, claim.Vehicle, limit);
                if (!(limit > 0)) return false;
            }
            return true;
        }

        private static int CompareCandidates(Candidate left, Candidate right)
        {
            if (left.Committed != right.Committed) return left.Committed ? -1 : 1;
            int byDistance = left.Remaining.CompareTo(right.Remaining);
            if (byDistance != 0) return byDistance;
            int byCenter = left.Center.Index.CompareTo(right.Center.Index);
            if (byCenter != 0) return byCenter;
            int byVehicle = left.Vehicle.Index.CompareTo(right.Vehicle.Index);
            return byVehicle != 0 ? byVehicle : left.Vehicle.Version.CompareTo(right.Vehicle.Version);
        }

        private static int FindCenter(DynamicBuffer<CarNavigationLane> navigation, Entity center)
        {
            for (int i = 0; i < navigation.Length; i++)
                if (navigation[i].m_Lane == center) return i;
            return -1;
        }

        private bool IsCenter(Entity lane)
        {
            // The path pass already classified every edge lane. Use full
            // entity identities (including version) until the next refresh.
            if (closure.HasCenterSnapshot(city) && !closure.ContainsCenter(lane)) return false;
            if (lane == Entity.Null || !EntityManager.Exists(lane) ||
                !EntityManager.HasComponent<EdgeLane>(lane) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(lane)) return false;
            return closure.IsSharedCenter(lane);
        }

        private bool IsOnEntry(CarCurrentLane current, Entity center)
        {
            if (TryGetEntrySource(current.m_Lane, center, out _))
                return true;
            return current.m_ChangeLane != Entity.Null &&
                TryGetEntrySource(current.m_ChangeLane, center, out _);
        }

        private bool TryGetEntrySource(Entity lane, Entity center, out Entity source)
        {
            source = Entity.Null;
            if (lane == Entity.Null || !EntityManager.Exists(lane)) return false;
            if (EntityManager.HasComponent<TurnLaneEntry>(lane))
            {
                var entry = EntityManager.GetComponentData<TurnLaneEntry>(lane);
                source = entry.Source;
                return entry.Center == center;
            }
            if (!EntityManager.HasComponent<TurnLaneRoadsideEntry>(lane)) return false;
            var roadside = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(lane);
            source = roadside.Source;
            return roadside.Center == center;
        }

        private bool CanApproachCenter(CarCurrentLane current,
            DynamicBuffer<CarNavigationLane> navigation, int centerIndex, Entity center,
            out float remaining, out Entity connector)
        {
            remaining = float.PositiveInfinity;
            connector = Entity.Null;
            if (centerIndex < 0 || centerIndex > 2) return false;
            bool onEntry = TryGetEntrySource(current.m_Lane, center, out _);
            bool changingToEntry = current.m_ChangeLane != Entity.Null &&
                TryGetEntrySource(current.m_ChangeLane, center, out Entity changingSource) &&
                closure.SameLane(current.m_Lane, changingSource);
            for (int i = 0; i < centerIndex; i++)
            {
                Entity step = navigation[i].m_Lane;
                if (step == current.m_Lane) continue;
                if (i + 1 < centerIndex &&
                    IsInsideTarget(current.m_Lane, navigation[i], navigation[i + 1].m_Lane, center)) continue;
                if (!TryGetEntrySource(step, center, out Entity source) ||
                    (!closure.SameLane(current.m_Lane, source) && current.m_ChangeLane != step)) return false;
                connector = step;
            }
            // A car may not enter laterally from an ordinary lane by naming
            // the center as its next lane. Require our short entry connector.
            if (!onEntry && !changingToEntry && connector == Entity.Null) return false;
            // Native navigation removes a connector from its lookahead once
            // the vehicle occupies it. Preserve that car's admission while
            // it finishes the short approach.
            if (!EntityManager.HasComponent<Curve>(current.m_Lane)) return false;
            float length = EntityManager.GetComponentData<Curve>(current.m_Lane).m_Length;
            if (onEntry || changingToEntry)
            {
                connector = onEntry ? current.m_Lane : current.m_ChangeLane;
                remaining = onEntry ? Math.Max(0f, (1f - current.m_CurvePosition.x) * length) : 0f;
                return true;
            }
            if (!EntityManager.HasComponent<LaneConnection>(connector)) return false;
            var connection = EntityManager.GetComponentData<LaneConnection>(connector);
            bool roadside = EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector);
            bool departing = roadside &&
                EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector).Departing;
            Entity origin = departing ? EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector).Source :
                connection.m_StartLane;
            if (!closure.SameLane(current.m_Lane, origin) ||
                connection.m_EndLane != (roadside ? Entity.Null : center)) return false;
            remaining = DrivewayRoute.DistanceToEntry(current.m_CurvePosition.x,
                connection.m_StartPosition, length);
            return remaining <= options.UrgentExitDistance;
        }

        private bool TryGetTurnSpace(DynamicBuffer<CarNavigationLane> navigation,
            int centerIndex, Entity center, out float min, out float max)
            => TryGetTurnSpace(navigation, centerIndex, center, out min, out max, out _);

        private bool TryGetTurnSpace(DynamicBuffer<CarNavigationLane> navigation,
            int centerIndex, Entity center, out float min, out float max, out bool junctionTurn)
        {
            junctionTurn = false;
            min = max = 0f;
            if (centerIndex < 0 || !EntityManager.HasComponent<Curve>(center)) return false;
            float length = EntityManager.GetComponentData<Curve>(center).m_Length;
            double travelled = 0;
            int direction = 0;
            float start = 1f, end = 0f;
            for (int i = centerIndex; i < navigation.Length; i++)
            {
                var step = navigation[i];
                if (step.m_Lane != center)
                {
                    if (travelled <= 0 || travelled > options.UrgentExitDistance ||
                        !EntityManager.Exists(step.m_Lane) ||
                        !EntityManager.HasComponent<Curve>(step.m_Lane)) return false;
                    if (EntityManager.HasComponent<TurnLaneRoadsideExit>(step.m_Lane))
                    {
                        var roadside = EntityManager.GetComponentData<TurnLaneRoadsideExit>(step.m_Lane);
                        if (roadside.Center != center || i + 1 >= navigation.Length) return false;
                        Entity after = navigation[i + 1].m_Lane;
                        bool valid = roadside.Departing
                            ? EntityManager.HasComponent<LaneConnection>(step.m_Lane) &&
                                (roadside.InsideLane == Entity.Null || after == roadside.InsideLane) &&
                                closure.SameLane(after, EntityManager.GetComponentData<LaneConnection>(step.m_Lane).m_EndLane) &&
                                closure.PublicRoad(after) && !IsCenter(after)
                            : IsPropertyContinuation(roadside, after) &&
                                !HasRoadContinuation(navigation, i + 2);
                        if (valid) { min = start * length; max = end * length; }
                        return valid;
                    }
                    if (EntityManager.HasComponent<NodeLane>(step.m_Lane) &&
                        EntityManager.HasComponent<Game.Net.CarLane>(step.m_Lane))
                    {
                        // Native node lanes carry the actual turn classification.
                        // Require an exit from this center, not an incoming or
                        // through connector that happens to touch its endpoint.
                        var centerPath = EntityManager.GetComponentData<Lane>(center);
                        var exitPath = EntityManager.GetComponentData<Lane>(step.m_Lane);
                        var flags = EntityManager.GetComponentData<Game.Net.CarLane>(step.m_Lane).m_Flags;
                        bool valid = exitPath.m_StartNode.Equals(direction < 0
                                ? centerPath.m_StartNode : centerPath.m_EndNode) &&
                            TurnLanePathSystem.IsNativeLeftExit(flags, cityConfiguration.leftHandTraffic) &&
                            // A left-turn flag alone does not make the next
                            // shared road piece a legal destination. Require
                            // the route to leave the shared corridor here.
                            i + 1 < navigation.Length &&
                            !IsCenter(navigation[i + 1].m_Lane);
                        if (valid) { min = start * length; max = end * length; }
                        junctionTurn = valid;
                        return valid;
                    }
                    if (!EntityManager.HasComponent<ConnectionLane>(step.m_Lane) ||
                        !EntityManager.HasComponent<Owner>(step.m_Lane)) return false;
                    var connection = EntityManager.GetComponentData<ConnectionLane>(step.m_Lane);
                    Entity destination = EntityManager.GetComponentData<Owner>(step.m_Lane).m_Owner;
                    bool left = (connection.m_Flags & ConnectionLaneFlags.Road) != 0 &&
                        EntityManager.Exists(destination) &&
                        EntityManager.HasComponent<Game.Buildings.Building>(destination) &&
                        IsLeftOfTravel(center, navigation[i - 1], step, direction);
                    if (left) { min = start * length; max = end * length; }
                    return left;
                }
                double delta = step.m_CurvePosition.y - step.m_CurvePosition.x;
                if (Math.Abs(delta) < 0.0001) return false;
                int stepDirection = delta > 0 ? 1 : -1;
                if (direction != 0 && stepDirection != direction) return false;
                direction = stepDirection;
                travelled += Math.Abs(delta) * length;
                start = Math.Min(start, Math.Min(step.m_CurvePosition.x, step.m_CurvePosition.y));
                end = Math.Max(end, Math.Max(step.m_CurvePosition.x, step.m_CurvePosition.y));
            }
            return false;
        }

        private bool IsPropertyContinuation(TurnLaneRoadsideExit exit, Entity next)
        {
            Entity destination = exit.Destination;
            if (!EntityManager.Exists(destination)) return false;
            if (exit.PropertyEnd != Entity.Null)
            {
                if (next != exit.PropertyEnd || !EntityManager.HasComponent<TurnLaneDrivewayEnd>(next))
                    return false;
                var piece = EntityManager.GetComponentData<TurnLaneDrivewayEnd>(next);
                return !piece.Departing && piece.Access == destination && piece.Center == exit.Center &&
                    piece.Edge == exit.Edge;
            }
            if (!closure.SameLane(next, destination)) return false;
            if (EntityManager.HasComponent<ParkingLane>(destination)) return true;
            if (!EntityManager.HasComponent<Game.Net.CarLane>(destination) ||
                !EntityManager.HasComponent<Lane>(destination)) return false;
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(destination);
            return (car.m_Flags & Game.Net.CarLaneFlags.SideConnection) != 0;
        }

        private bool HasRoadContinuation(DynamicBuffer<CarNavigationLane> navigation, int start)
        {
            for (int i = start; i < navigation.Length; i++)
            {
                Entity lane = navigation[i].m_Lane;
                if (EntityManager.HasComponent<ParkingLane>(lane)) break;
                if (closure.PublicRoad(lane)) return true;
            }
            return false;
        }

        private bool IsLeftOfTravel(Entity center, CarNavigationLane centerStep,
            CarNavigationLane exitStep, int direction)
        {
            var centerCurve = EntityManager.GetComponentData<Curve>(center).m_Bezier;
            var exitCurve = EntityManager.GetComponentData<Curve>(exitStep.m_Lane).m_Bezier;
            float3 origin = MathUtils.Position(centerCurve, centerStep.m_CurvePosition.y);
            float3 forward = MathUtils.Tangent(centerCurve, centerStep.m_CurvePosition.y) * direction;
            float3 target = MathUtils.Position(exitCurve, exitStep.m_CurvePosition.y);
            float2 along = new float2(forward.x, forward.z);
            float2 aside = new float2(target.x - origin.x, target.z - origin.z);
            float scale = math.sqrt(math.lengthsq(along) * math.lengthsq(aside));
            if (scale < 0.01f) return false;
            float cross = (along.x * aside.y - along.y * aside.x) / scale;
            return cityConfiguration.leftHandTraffic ? cross < -0.2f : cross > 0.2f;
        }
    }
}
