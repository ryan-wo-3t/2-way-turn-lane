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
    /// Admission for disjoint turn movements on one physical shared lane.
    /// Runs after native route selection and before car movement. This uses the
    /// game's own speed command, so denied cars brake through normal movement.
    /// Only an explicit short left-turn exit can receive an admission.
    /// </summary>
    public partial class TurnLaneControlSystem : GameSystemBase
    {
        // At the capped 30 km/h, this includes a car body, a braking envelope
        // and position uncertainty. Short pockets still serialize naturally.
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
            public float Min;
            public float Max;
            public float Remaining;
            public bool Committed;
            public bool HasTurnSpace;
        }

        private EntityQuery cars;
        private EntityQuery occupants;
        private Entity city;
        private TurnLanePathSystem closure = null!;
        private readonly TwtlOptions options = new TwtlOptions();
        private CityConfigurationSystem cityConfiguration = null!;
        private readonly Dictionary<Entity, List<Claim>> claims = new Dictionary<Entity, List<Claim>>();
        private readonly List<Entity> expired = new List<Entity>();
        private readonly List<Candidate> candidates = new List<Candidate>();

        protected override void OnCreate()
        {
            base.OnCreate();
            closure = World.GetOrCreateSystemManaged<TurnLanePathSystem>();
            cityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            cars = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(),
                    ComponentType.ReadOnly<CarCurrentLane>(),
                    ComponentType.ReadWrite<CarNavigation>(),
                    ComponentType.ReadOnly<CarNavigationLane>() },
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
            }
            using (var vehicles = cars.ToEntityArray(Allocator.Temp))
            using (var occupiedVehicles = occupants.ToEntityArray(Allocator.Temp))
            {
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
                    if (!CanApproachCenter(current, navigation, centerIndex, center))
                    {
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

                    bool hasTurnSpace = TryGetTurnSpace(navigation, centerIndex,
                        center, out float min, out float max);
                    if (!hasTurnSpace)
                    {
                        // A graph node at a building access can also reach an
                        // ordinary lane. Never stop a through vehicle on the
                        // main road because it planned that invalid shortcut.
                        // Only a car already committed to our short connector
                        // needs to wait while native pathfinding replaces it.
                        if (!IsOnEntry(current, center)) continue;
                        if (EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle))
                        {
                            var owner = EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle);
                            owner.m_State |= Game.Pathfind.PathFlags.Obsolete;
                            EntityManager.SetComponentData(vehicle, owner);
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
                        Min = min,
                        Max = max,
                        Remaining = RemainingOnLane(current),
                        Committed = IsOnEntry(current, center),
                        HasTurnSpace = hasTurnSpace
                    });
                }

                candidates.Sort(CompareCandidates);
                foreach (Candidate candidate in candidates)
                {
                    bool admitted = false;
                    if (candidate.HasTurnSpace)
                    {
                        List<Claim> laneClaims = GetClaims(candidate.Center);
                        if (!Conflicts(laneClaims, candidate.Min, candidate.Max))
                        {
                            laneClaims.Add(new Claim
                            {
                                Vehicle = candidate.Vehicle,
                                Min = candidate.Min,
                                Max = candidate.Max
                            });
                            admitted = true;
                        }
                    }

                    var speed = EntityManager.GetComponentData<CarNavigation>(candidate.Vehicle);
                    // The native move system applies acceleration and braking
                    // limits to this command. Never force a teleport or lane swap.
                    speed.m_MaxSpeed = admitted ? Math.Min(speed.m_MaxSpeed, (float)options.SpeedLimit) : 0f;
                    EntityManager.SetComponentData(candidate.Vehicle, speed);
                }
            }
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

        private static bool Conflicts(List<Claim> laneClaims, float min, float max)
        {
            foreach (Claim claim in laneClaims)
                if (min <= claim.Max && claim.Min <= max) return true;
            return false;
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
            if (lane == Entity.Null || !EntityManager.Exists(lane) ||
                !EntityManager.HasComponent<EdgeLane>(lane) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(lane)) return false;
            return closure.IsDrivablePrototypeCenter(lane);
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
            DynamicBuffer<CarNavigationLane> navigation, int centerIndex, Entity center)
        {
            if (centerIndex < 0 || centerIndex > 2) return false;
            bool onEntry = TryGetEntrySource(current.m_Lane, center, out _);
            bool changingToEntry = current.m_ChangeLane != Entity.Null &&
                TryGetEntrySource(current.m_ChangeLane, center, out Entity changingSource) &&
                changingSource == current.m_Lane;
            bool hasEntry = onEntry || changingToEntry;
            for (int i = 0; i < centerIndex; i++)
            {
                Entity step = navigation[i].m_Lane;
                if (step == current.m_Lane) continue;
                if (!TryGetEntrySource(step, center, out Entity source) ||
                    (source != current.m_Lane && current.m_ChangeLane != step)) return false;
                hasEntry = true;
            }
            // A car may not enter laterally from an ordinary lane by naming
            // the center as its next lane. Require our short entry connector.
            if (!hasEntry) return false;
            // Native navigation removes a connector from its lookahead once
            // the vehicle occupies it. Preserve that car's admission while
            // it finishes the short approach.
            if (onEntry || changingToEntry) return true;
            return RemainingOnLane(current) <= (float)options.UrgentExitDistance;
        }

        private float RemainingOnLane(CarCurrentLane current)
        {
            if (!EntityManager.HasComponent<Curve>(current.m_Lane)) return 0f;
            return Math.Max(0f, (1f - current.m_CurvePosition.x) *
                EntityManager.GetComponentData<Curve>(current.m_Lane).m_Length);
        }

        private bool TryGetTurnSpace(DynamicBuffer<CarNavigationLane> navigation,
            int centerIndex, Entity center, out float min, out float max)
        {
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
                        bool valid = roadside.Center == center &&
                            i + 1 < navigation.Length &&
                            IsPropertyContinuation(roadside.Destination,
                                navigation[i + 1].m_Lane);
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
                        bool valid = (exitPath.m_StartNode.Equals(centerPath.m_StartNode) ||
                                      exitPath.m_StartNode.Equals(centerPath.m_EndNode)) &&
                            TurnLanePathSystem.IsNativeLeftExit(flags, cityConfiguration.leftHandTraffic);
                        if (valid) { min = start * length; max = end * length; }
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

        private bool IsPropertyContinuation(Entity destination, Entity next)
        {
            if (!EntityManager.Exists(destination) || !EntityManager.Exists(next))
                return false;
            if (EntityManager.HasComponent<ParkingLane>(destination))
                return next == destination;
            if (!EntityManager.HasComponent<Game.Net.CarLane>(destination) ||
                !EntityManager.HasComponent<Lane>(destination) ||
                !EntityManager.HasComponent<Lane>(next) ||
                !EntityManager.HasComponent<Owner>(next)) return false;
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(destination);
            if ((car.m_Flags & Game.Net.CarLaneFlags.SideConnection) == 0 ||
                !IsBuildingOwned(EntityManager.GetComponentData<Owner>(next).m_Owner))
                return false;
            var access = EntityManager.GetComponentData<Lane>(destination);
            var target = EntityManager.GetComponentData<Lane>(next);
            return target.m_StartNode.OwnerEquals(access.m_EndNode) ||
                target.m_MiddleNode.OwnerEquals(access.m_EndNode);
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
