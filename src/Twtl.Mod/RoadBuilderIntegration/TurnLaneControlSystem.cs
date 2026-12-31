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

        private struct Claim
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
        private readonly JunctionEntryWait<Entity> junctionWait = new();
        private Func<Entity, Entity, bool> awaitingJunctionRoute = null!;
        private readonly List<Candidate> candidates = new List<Candidate>();
        private long nextSelectedSample;
        private Entity lastSelected, lastLane, lastChange;
        private bool requestedSibling;

        protected override void OnCreate()
        {
            base.OnCreate();
            awaitingJunctionRoute = AwaitingJunctionRoute;
            divertDriver = TryPassBlockedTurn;
            followsDriver = FollowsOnRoad;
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
                ClearTraffic();
                closure.Observations.Reset(System.Diagnostics.Stopwatch.GetTimestamp());
            }
            bool idle = closure.HasNoCenters(currentCity);
            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            if (idle) ClearTraffic();
            else UpdateTraffic();
            if (!TrafficWindow.Enabled) return;
            if (!idle) ObserveApproach();
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!idle && now >= nextSelectedSample)
            {
                nextSelectedSample = now + 2L * System.Diagnostics.Stopwatch.Frequency;
                ObserveSelectedVehicle();
            }
            if (closure.Observations.Record(now, now - start, idle))
            {
                Mod.Log.Info($"[TWTL-OBS] {closure.Observations} cars={cars.CalculateEntityCount()}");
                closure.Observations.Reset(System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }

        private void ClearTraffic()
        {
            claims.Clear();
            crossingWait.Clear();
            junctionWait.Clear();
            gridlock.Clear();
            gapTicks = 0;
            turnBlockers.Clear();
            departureTargets.Clear();
            gridlockStep = 0;
            closure.NativeTurns.Clear();
            pendingHandoffs.Clear();
            throughChecks.Clear();
            lastSelected = lastLane = lastChange = Entity.Null;
            requestedSibling = false;
        }

        private void UpdateTraffic()
        {
            yieldingAtDriveway.Clear();
            if (++gridlockStep == GridlockInterval)
            {
                gridlockStep = 0;
                turnBlockers.Clear();
                departureTargets.Clear();
                gridlock.BeginSample();
            }
            crossingWait.BeginStep();
            junctionWait.BeginStep(awaitingJunctionRoute);
            if (closure.NativeTurns.Count > 0) ExpireNativeTurns();
            CollectTurnTraffic();
            RefreshClaims();
            RecordOccupants();
            CollectCandidates();
            ApplyAdmissions();
            if (gridlockStep == 0) CheckGridlock();
            MaintainDrivewayGap();
        }

        private void RefreshClaims()
        {
            if (TrafficWindow.Enabled && throughChecks.Count > 0) ObserveThroughRoutes();
            if (TrafficWindow.Enabled && pendingHandoffs.Count > 0) ObserveHandoffs();
            expired.Clear();
            foreach (var pair in claims)
            {
                // Waiting cars reapply every update. Reuse their list unless it stayed empty.
                if (pair.Value.Count == 0 || !EntityManager.Exists(pair.Key) ||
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
                        laneClaims[i] = OccupiedClaim(vehicle, current, claim);
                        continue;
                    }
                    if (TrafficWindow.Enabled && claim.Entered)
                        ObserveExit(vehicle, pair.Key, current.m_Lane);
                    // Waiting claims are rebuilt in road order below.
                    // Keeping one from an arbitrary entity iteration can
                    // stop the lead car behind a claimant farther back.
                    laneClaims.RemoveAt(i);
                }
            }
            foreach (Entity lane in expired) claims.Remove(lane);
        }

        private void RecordOccupants()
        {
            // Native occupancy is authoritative after a load or a route
            // change. Unknown travel claims the whole edge until it clears.
            foreach (Entity vehicle in centerOccupants)
            {
                var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
                Entity center = current.m_Lane;
                if (!IsCenter(center)) continue;
                List<Claim> laneClaims = GetClaims(center);
                if (HasClaim(laneClaims, vehicle)) continue;
                if (TrafficWindow.Enabled) closure.Observations.FoundInside++;
                laneClaims.Add(OccupiedClaim(vehicle, current));
            }
        }

        // A vehicle can appear here after loading or after an admission. Once it
        // enters, keep the entire area already reserved until the vehicle leaves.
        private Claim OccupiedClaim(Entity vehicle, CarCurrentLane current, Claim? previous = null)
        {
            Entity center = current.m_Lane;
            float length = EntityManager.GetComponentData<Curve>(center).m_Length;
            var occupied = new Claim { Vehicle = vehicle, Entered = true, Min = 0, Max = length };
            if (!EntityManager.HasBuffer<CarNavigationLane>(vehicle)) return occupied;

            var route = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
            int index = FindCenter(route, center);
            if (!TryGetTurnSpace(route, index, center, out float start, out float end, out _)) return occupied;

            float position = current.m_CurvePosition.x * length;
            occupied.Min = Math.Max(0f, Math.Min(position, start) - ProtectionMeters);
            occupied.Max = Math.Min(length, Math.Max(position, end) + ProtectionMeters);
            if (previous.HasValue)
            {
                occupied.Min = Math.Min(previous.Value.Min, occupied.Min);
                occupied.Max = Math.Max(previous.Value.Max, occupied.Max);
            }
            return occupied;
        }

        private void CollectCandidates()
        {
            candidates.Clear();
            foreach (Entity vehicle in approachingCars)
            {
                var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
                if (IsCenter(current.m_Lane))
                {
                    ControlCenterSpeed(vehicle, current);
                    continue;
                }

                // Only the first shared lane in the vehicle's route can be entered next.
                var route = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
                for (int index = 0; index < route.Length; index++)
                {
                    Entity center = route[index].m_Lane;
                    if (!IsCenter(center)) continue;
                    ConsiderApproach(vehicle, current, route, index, center);
                    break;
                }
            }
        }

        private void ControlCenterSpeed(Entity vehicle, CarCurrentLane current)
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
        }

        private void ConsiderApproach(Entity vehicle, CarCurrentLane current,
            DynamicBuffer<CarNavigationLane> navigation, int centerIndex, Entity center)
        {
            bool committed = IsOnEntry(current, center);
            if (!committed && EntersFromJunction(current, navigation, centerIndex))
            {
                RequestNewRoute(vehicle);
                return;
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
                // Cars on earlier road segments must keep moving toward the approach.
                return;
            }

            if (OutsideApproach(vehicle, current, center, connector, remaining)) return;
            bool hasTurnSpace = TryGetTurnSpace(navigation, centerIndex,
                center, out float min, out float max, out bool junctionTurn);
            if (hasTurnSpace && EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector))
            {
                var driveway = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector);
                hasTurnSpace = MatchesDriveway(driveway, connector, navigation, centerIndex, out var target);
                if (hasTurnSpace && driveway.Departing && !committed)
                {
                    // Route validation above includes the physical lane after the merge.
                    // Record it before a crossing hold can return early.
                    if (gridlockStep == 0 && target != Entity.Null && current.m_Lane == driveway.Source &&
                        current.m_ChangeLane == Entity.Null)
                        departureTargets[vehicle] = target;
                    if (!CrossingClear(vehicle, driveway.Edge, connector, true))
                    {
                        var waiting = EntityManager.GetComponentData<CarNavigation>(vehicle);
                        waiting.m_MaxSpeed = 0;
                        EntityManager.SetComponentData(vehicle, waiting);
                        if (TrafficWindow.Enabled) closure.Observations.YieldTicks++;
                        return;
                    }
                }
            }
            bool wrongWay = false;
            bool junction = EntityManager.HasComponent<TurnLaneEntry>(connector);
            if (junction)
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
                bool requested = occupyingEntry && junction
                    ? RecoverJunctionEntry(vehicle, current, wrongWay)
                    : (wrongWay || occupyingEntry || current.m_ChangeLane == connector) && RequestNewRoute(vehicle);
                if (requested && TrafficWindow.Enabled && wrongWay)
                    closure.Observations.ReversePlans++;
                if (!occupyingEntry) return;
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
                Committed = committed,
                HasTurnSpace = hasTurnSpace,
                JunctionTurn = junctionTurn
            });
        }

        private bool EntersFromJunction(CarCurrentLane current, DynamicBuffer<CarNavigationLane> route, int index)
        {
            var span = route[index].m_CurvePosition;
            Entity previous = index == 0 ? current.m_Lane : route[index - 1].m_Lane;
            return TransitCut.EntersFromJunction(span.x, span.y) &&
                EntityManager.HasComponent<NodeLane>(previous) &&
                EntityManager.HasComponent<Owner>(previous) &&
                EntityManager.HasComponent<Game.Net.Node>(EntityManager.GetComponentData<Owner>(previous).m_Owner);
        }

        private void ApplyAdmissions()
        {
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

        private bool AwaitingJunctionRoute(Entity vehicle, Entity entry) =>
            EntityManager.HasComponent<CarCurrentLane>(vehicle) &&
            EntityManager.GetComponentData<CarCurrentLane>(vehicle).m_Lane == entry &&
            EntityManager.HasBuffer<CarNavigationLane>(vehicle) &&
            EntityManager.GetBuffer<CarNavigationLane>(vehicle, true).Length == 0;

        private bool RecoverJunctionEntry(Entity vehicle, CarCurrentLane current, bool wrongWay)
        {
            if (!EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle)) return false;
            var owner = EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle);
            bool stopped = EntityManager.HasComponent<Game.Objects.Moving>(vehicle) &&
                math.lengthsq(EntityManager.GetComponentData<Game.Objects.Moving>(vehicle).m_Velocity) < .15f * .15f;
            bool ready = CanReplan(owner) && (owner.m_State & Game.Pathfind.PathFlags.Stuck) == 0 &&
                (current.m_LaneFlags & Game.Vehicles.CarLaneFlags.Obsolete) == 0;
            var action = junctionWait.Record(vehicle, current.m_Lane, stopped, ready, wrongWay);
            if (action == EntryAction.Wait) return false;

            if (action == EntryAction.Replan)
                InvalidatePath(vehicle, owner);
            else
            {
                // CS2 will discard the stale navigation, find the lane under the stopped
                // car and replan from there. Never assign a lane or move the vehicle.
                current.m_LaneFlags |= Game.Vehicles.CarLaneFlags.Obsolete;
                EntityManager.SetComponentData(vehicle, current);
            }
            if (TrafficWindow.Enabled) Mod.Log.Info($"[TWTL-RECOVERY] junctionEntry={action}");
            return true;
        }

        private static bool CanReplan(Game.Pathfind.PathOwner owner) =>
            (owner.m_State & (Game.Pathfind.PathFlags.Pending | Game.Pathfind.PathFlags.Scheduled |
                Game.Pathfind.PathFlags.Obsolete | Game.Pathfind.PathFlags.Append |
                Game.Pathfind.PathFlags.Failed | Game.Pathfind.PathFlags.Updated)) == 0;

        private bool RequestNewRoute(Entity vehicle)
        {
            if (!EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle)) return false;
            var owner = EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle);
            if (!CanReplan(owner)) return false;
            InvalidatePath(vehicle, owner);
            return true;
        }

        private void InvalidatePath(Entity vehicle, Game.Pathfind.PathOwner owner)
        {
            owner.m_State |= Game.Pathfind.PathFlags.Obsolete;
            EntityManager.SetComponentData(vehicle, owner);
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
                if (claim.Entered && candidate.JunctionTurn &&
                    EntityManager.HasComponent<TurnLaneEntry>(candidate.Connector))
                {
                    limit = FollowingLimit(candidate, claim.Vehicle, limit);
                    if (limit > 0) continue;
                }
                if (gridlockStep == 0) turnBlockers[candidate.Vehicle] = claim.Vehicle;
                return false;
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
                    if (!IsValidExit(navigation, i, center, direction, out junctionTurn)) return false;
                    min = start * length;
                    max = end * length;
                    return true;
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

        private bool IsValidExit(DynamicBuffer<CarNavigationLane> navigation, int i, Entity center,
            int direction, out bool junctionTurn)
        {
            junctionTurn = false;
            var step = navigation[i];
            if (EntityManager.HasComponent<TurnLaneRoadsideExit>(step.m_Lane))
            {
                var roadside = EntityManager.GetComponentData<TurnLaneRoadsideExit>(step.m_Lane);
                if (roadside.Center != center || i + 1 >= navigation.Length) return false;
                Entity after = navigation[i + 1].m_Lane;
                return roadside.Departing
                    ? EntityManager.HasComponent<LaneConnection>(step.m_Lane) &&
                        (roadside.InsideLane == Entity.Null || after == roadside.InsideLane) &&
                        closure.SameLane(after, EntityManager.GetComponentData<LaneConnection>(step.m_Lane).m_EndLane) &&
                        closure.PublicRoad(after) && !IsCenter(after)
                    : IsPropertyContinuation(roadside, after) &&
                        !HasRoadContinuation(navigation, i + 2);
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
                junctionTurn = exitPath.m_StartNode.Equals(direction < 0
                        ? centerPath.m_StartNode : centerPath.m_EndNode) &&
                    TurnLanePathSystem.IsNativeLeftExit(flags, cityConfiguration.leftHandTraffic) &&
                    // A left-turn flag alone does not make the next
                    // shared road piece a legal destination. Require
                    // the route to leave the shared corridor here.
                    i + 1 < navigation.Length &&
                    !IsCenter(navigation[i + 1].m_Lane);
                return junctionTurn;
            }
            if (!EntityManager.HasComponent<ConnectionLane>(step.m_Lane) ||
                !EntityManager.HasComponent<Owner>(step.m_Lane)) return false;
            var connection = EntityManager.GetComponentData<ConnectionLane>(step.m_Lane);
            Entity destination = EntityManager.GetComponentData<Owner>(step.m_Lane).m_Owner;
            return (connection.m_Flags & ConnectionLaneFlags.Road) != 0 &&
                EntityManager.Exists(destination) &&
                EntityManager.HasComponent<Game.Buildings.Building>(destination) &&
                IsLeftOfTravel(center, navigation[i - 1], step, direction);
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
