using System;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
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

        private void ObserveExit(Entity vehicle, Entity center, Entity lane)
        {
            if (!EntityManager.Exists(lane)) return;
            if (EntityManager.HasComponent<TurnLaneRoadsideExit>(lane))
            {
                var exit = EntityManager.GetComponentData<TurnLaneRoadsideExit>(lane);
                if (exit.Center == center)
                {
                    if (exit.Departing) closure.Observations.MergeExits++;
                    else closure.Observations.PropertyExits++;
                    pendingHandoffs[vehicle] = lane;
                    return;
                }
            }
            if (EntityManager.HasComponent<NodeLane>(lane) && EntityManager.HasComponent<Game.Net.CarLane>(lane) &&
                TurnLanePathSystem.IsNativeLeftExit(EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags,
                    cityConfiguration.leftHandTraffic))
                closure.Observations.JunctionExits++;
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
    }
}
