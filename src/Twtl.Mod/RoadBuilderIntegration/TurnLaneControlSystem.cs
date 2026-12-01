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

        private EntityQuery cars;
        private EntityQuery occupants;
        private Entity city;
        private TurnLanePathSystem closure = null!;
        private readonly TwtlOptions options = new TwtlOptions();
        private CityConfigurationSystem cityConfiguration = null!;
        private readonly Dictionary<Entity, bool> centerCache = new Dictionary<Entity, bool>();
        private readonly Dictionary<Entity, List<Claim>> claims = new Dictionary<Entity, List<Claim>>();
        private readonly List<Entity> expired = new List<Entity>();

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
                centerCache.Clear();
                claims.Clear();
            }
            using (var vehicles = cars.ToEntityArray(Allocator.Temp))
            using (var occupiedVehicles = occupants.ToEntityArray(Allocator.Temp))
            {
                expired.Clear();
                foreach (var pair in claims)
                {
                    if (!EntityManager.Exists(pair.Key) ||
                        !EntityManager.HasComponent<Curve>(pair.Key))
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
                        if (claim.Entered ||
                            !EntityManager.HasBuffer<CarNavigationLane>(vehicle) ||
                            !PlansCenter(vehicle, pair.Key))
                        {
                            laneClaims.RemoveAt(i);
                            continue;
                        }
                        // An unentered car can replan while waiting. Its old
                        // reservation must not authorize a different turn.
                        var planned = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
                        int plannedIndex = FindCenter(planned, pair.Key);
                        if (plannedIndex < 0 ||
                            !TryGetTurnSpace(planned, plannedIndex, pair.Key,
                                out float nextMin, out float nextMax))
                        {
                            laneClaims.RemoveAt(i);
                            continue;
                        }
                        float plannedLength = EntityManager.GetComponentData<Curve>(pair.Key).m_Length;
                        claim.Min = Math.Max(0f, nextMin - ProtectionMeters);
                        claim.Max = Math.Min(plannedLength, nextMax + ProtectionMeters);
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

                // A route change or a loaded occupant can make previously
                // separate claims overlap. Keep physical occupants first;
                // among waiting cars, retain the earlier claim so one can
                // advance instead of stopping both indefinitely.
                foreach (List<Claim> laneClaims in claims.Values)
                    for (int i = laneClaims.Count - 1; i >= 0; i--)
                    {
                        Claim waiting = laneClaims[i];
                        if (waiting.Entered) continue;
                        for (int j = 0; j < laneClaims.Count; j++)
                        {
                            if (i == j) continue;
                            Claim other = laneClaims[j];
                            if ((other.Entered || j < i) &&
                                waiting.Min <= other.Max && other.Min <= waiting.Max)
                            {
                                laneClaims.RemoveAt(i);
                                break;
                            }
                        }
                    }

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
                        // A route can appear in lookahead long before the
                        // car reaches its turn pocket. Braking there would
                        // prevent it from ever reaching the admission zone.
                        bool imminent = current.m_ChangeLane == center ||
                            (centerIndex <= 2 && RemainingOnLane(current) <=
                                (float)options.UrgentExitDistance);
                        if (imminent)
                        {
                            var denied = EntityManager.GetComponentData<CarNavigation>(vehicle);
                            denied.m_MaxSpeed = 0f;
                            EntityManager.SetComponentData(vehicle, denied);
                        }
                        continue;
                    }

                    List<Claim> laneClaims = GetClaims(center);
                    bool admitted = HasClaim(laneClaims, vehicle) &&
                        !ConflictsWithOther(laneClaims, vehicle);
                    if (!admitted &&
                        TryGetTurnSpace(navigation, centerIndex, center, out float min, out float max))
                    {
                        float length = EntityManager.GetComponentData<Curve>(center).m_Length;
                        min = Math.Max(0f, min - ProtectionMeters);
                        max = Math.Min(length, max + ProtectionMeters);
                        if (!Conflicts(laneClaims, min, max))
                        {
                            laneClaims.Add(new Claim { Vehicle = vehicle, Min = min, Max = max });
                            admitted = true;
                        }
                    }

                    var speed = EntityManager.GetComponentData<CarNavigation>(vehicle);
                    // The native move system applies acceleration and braking
                    // limits to this command. Never force a teleport or lane swap.
                    speed.m_MaxSpeed = admitted ? Math.Min(speed.m_MaxSpeed, (float)options.SpeedLimit) : 0f;
                    EntityManager.SetComponentData(vehicle, speed);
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

        private static bool ConflictsWithOther(List<Claim> laneClaims, Entity vehicle)
        {
            Claim? own = null;
            foreach (Claim claim in laneClaims)
                if (claim.Vehicle == vehicle) { own = claim; break; }
            if (own == null) return false;
            foreach (Claim other in laneClaims)
                if (other.Vehicle != vehicle && own.Min <= other.Max && other.Min <= own.Max)
                    return true;
            return false;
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
            if (!centerCache.TryGetValue(lane, out bool result))
            {
                result = closure.IsDrivablePrototypeCenter(lane);
                // A newly generated lane may acquire its owner/prefab later.
                // Only positive matches are stable enough to cache.
                if (result) centerCache[lane] = true;
            }
            return result;
        }

        private bool PlansCenter(Entity vehicle, Entity center)
        {
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            if (current.m_ChangeLane == center) return true;
            var navigation = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
            for (int i = 0; i < navigation.Length; i++)
                if (navigation[i].m_Lane == center) return true;
            return false;
        }

        private bool CanApproachCenter(CarCurrentLane current,
            DynamicBuffer<CarNavigationLane> navigation, int centerIndex, Entity center)
        {
            if (centerIndex < 0 || centerIndex > 2) return false;
            bool onEntry = EntityManager.HasComponent<TurnLaneEntry>(current.m_Lane) &&
                EntityManager.GetComponentData<TurnLaneEntry>(current.m_Lane).Center == center;
            bool changingToEntry = current.m_ChangeLane != Entity.Null &&
                EntityManager.HasComponent<TurnLaneEntry>(current.m_ChangeLane) &&
                EntityManager.GetComponentData<TurnLaneEntry>(current.m_ChangeLane).Center == center &&
                EntityManager.GetComponentData<TurnLaneEntry>(current.m_ChangeLane).Source == current.m_Lane;
            bool hasEntry = onEntry || changingToEntry;
            for (int i = 0; i < centerIndex; i++)
            {
                Entity step = navigation[i].m_Lane;
                if (step == current.m_Lane) continue;
                if (!EntityManager.HasComponent<TurnLaneEntry>(step)) return false;
                var entry = EntityManager.GetComponentData<TurnLaneEntry>(step);
                if (entry.Center != center ||
                    (entry.Source != current.m_Lane && current.m_ChangeLane != step)) return false;
                hasEntry = true;
            }
            // A car may not enter laterally from an ordinary lane by naming
            // the center as its next lane. Require our short entry connector.
            if (!hasEntry) return false;
            // Native navigation removes a connector from its lookahead once
            // the vehicle occupies it. Preserve that car's admission while
            // it finishes the short approach.
            if (onEntry || changingToEntry) return true;
            return RemainingOnLane(current) <= (float)options.UrgentExitDistance ||
                current.m_ChangeLane != Entity.Null;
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
