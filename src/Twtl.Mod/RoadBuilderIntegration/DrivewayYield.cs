using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Vehicles;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;
using NavigationFlags = Game.Vehicles.CarLaneFlags;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private void CheckMissedEntry(Entity vehicle, CarCurrentLane current,
            DynamicBuffer<CarNavigationLane> nav, int centerIndex, Entity connector)
        {
            if (centerIndex < 1 || connector == Entity.Null || current.m_ChangeLane != Entity.Null ||
                closure.NativeTurns.ContainsKey(vehicle) ||
                !EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector) ||
                !EntityManager.HasComponent<LaneConnection>(connector) ||
                !EntityManager.HasComponent<Curve>(current.m_Lane) ||
                !EntityManager.HasComponent<Game.Objects.Transform>(vehicle)) return;
            var turn = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector);
            var link = EntityManager.GetComponentData<LaneConnection>(connector);
            if (turn.Departing || turn.AttachedRoad == Entity.Null || turn.Center != nav[centerIndex].m_Lane ||
                !closure.SameLane(current.m_Lane, turn.Source) ||
                current.m_CurvePosition.x <= link.m_StartPosition ||
                !MatchesDriveway(turn, connector, nav, centerIndex, out _)) return;
            var road = EntityManager.GetComponentData<Curve>(current.m_Lane);
            var position = EntityManager.GetComponentData<Game.Objects.Transform>(vehicle).m_Position;
            MathUtils.Distance(road.m_Bezier, position, out float station);
            if (!DrivewayRoute.PassedEntry(current.m_CurvePosition.x, station, link.m_StartPosition, road.m_Length) ||
                !RequestNewRoute(vehicle)) return;
            closure.NativeTurns.Add(vehicle, turn);
            if (TrafficWindow.Enabled) closure.Observations.MissedEntries++;
        }

        private Entity EntryLane(Entity connector, Entity center)
        {
            if (EntityManager.HasComponent<TurnLaneEntry>(connector))
            {
                var junction = EntityManager.GetComponentData<TurnLaneEntry>(connector);
                return junction.Center == center ? junction.InsideLane : Entity.Null;
            }
            if (!EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector)) return Entity.Null;
            var turn = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector);
            return turn.Center == center && !turn.Departing ? turn.InsideLane : Entity.Null;
        }

        // Use the same zero-length GroupTarget that native navigation uses
        // to request a particular lane in a group. Only the game initiates
        // the lateral movement and manages the lane change and its clearance.
        private bool RequestInside(Entity vehicle, CarCurrentLane current,
            DynamicBuffer<CarNavigationLane> nav, int centerIndex, Entity center)
        {
            if (centerIndex < 1 || nav.Length >= 12) return false;
            int at = centerIndex - 1;
            Entity connector = nav[at].m_Lane;
            Entity inside = EntryLane(connector, center);
            if (inside == Entity.Null ||
                !EntityManager.HasComponent<SlaveLane>(inside) ||
                EntityManager.HasComponent<Deleted>(inside) ||
                !EntityManager.HasComponent<LaneConnection>(connector)) return false;
            var link = EntityManager.GetComponentData<LaneConnection>(connector);
            Entity road = at == 0 ? current.m_Lane : nav[at - 1].m_Lane;
            var flags = at == 0 ? current.m_LaneFlags : nav[at - 1].m_Flags;
            var extent = at == 0 ? current.m_CurvePosition.xz : nav[at - 1].m_CurvePosition;
            // On the approach itself, allow at least 1.5 seconds before
            // the branch. A future approach can be selected before entering it.
            float speed = at == 0 && EntityManager.HasComponent<Game.Objects.Moving>(vehicle)
                ? math.length(EntityManager.GetComponentData<Game.Objects.Moving>(vehicle).m_Velocity) : 0f;
            if (!EntityManager.HasComponent<SlaveLane>(road) || !closure.SameLane(road, link.m_StartLane) ||
                !closure.SameLane(inside, link.m_StartLane) || !EntityManager.HasComponent<Curve>(road) ||
                math.abs(extent.y - link.m_StartPosition) > .002f ||
                !DrivewayRoute.CanRequestInside(nav.Length, extent.x, extent.y,
                    EntityManager.GetComponentData<Curve>(road).m_Length,
                    (flags & Game.Vehicles.CarLaneFlags.FixedLane) != 0,
                    (flags & Game.Vehicles.CarLaneFlags.GroupTarget) != 0, speed)) return false;
            if (EntityManager.HasComponent<TurnLaneRoadsideEntry>(connector) &&
                !MatchesDriveway(EntityManager.GetComponentData<TurnLaneRoadsideEntry>(connector),
                    connector, nav, centerIndex, out _)) return false;
            EntityManager.GetBuffer<CarNavigationLane>(vehicle).Insert(at, new CarNavigationLane
            {
                m_Lane = inside,
                m_CurvePosition = new float2(extent.y),
                m_Flags = Game.Vehicles.CarLaneFlags.FixedLane | Game.Vehicles.CarLaneFlags.GroupTarget
            });
            current.m_LaneFlags |= Game.Vehicles.CarLaneFlags.UpdateOptimalLane;
            EntityManager.SetComponentData(vehicle, current);
            if (TrafficWindow.Enabled) closure.Observations.InsideRequests++;
            return true;
        }

        // The target is a hint on the existing street, not another edge.
        // Keep conflict checks active while the native lane change is in progress.
        private bool IsInsideTarget(Entity current, CarNavigationLane hint, Entity entry, Entity center)
        {
            if ((hint.m_Flags & Game.Vehicles.CarLaneFlags.GroupTarget) == 0 ||
                hint.m_CurvePosition.x != hint.m_CurvePosition.y ||
                !EntityManager.HasComponent<LaneConnection>(entry)) return false;
            return hint.m_Lane != Entity.Null && EntryLane(entry, center) == hint.m_Lane &&
                closure.SameLane(current, EntityManager.GetComponentData<LaneConnection>(entry).m_StartLane);
        }

        // A driver outside the receiving lane must finish the lane change
        // before committing. If it is too late, continue on the current
        // street and let pathfinding choose a legal return to the destination.
        private bool OutsideApproach(Entity vehicle, CarCurrentLane current, Entity center,
            Entity connector, float remaining)
        {
            Entity inside = EntryLane(connector, center);
            if (inside == Entity.Null || current.m_Lane == connector ||
                !EntityManager.HasComponent<LaneConnection>(connector)) return false;
            var link = EntityManager.GetComponentData<LaneConnection>(connector);
            if (!closure.SameLane(current.m_Lane, link.m_StartLane) ||
                !EntityManager.HasComponent<Curve>(current.m_Lane)) return false;
            if (float.IsPositiveInfinity(remaining))
            {
                if (current.m_CurvePosition.x <= link.m_StartPosition) return false;
                remaining = 0f;
            }
            if (current.m_Lane == inside && (current.m_ChangeLane == Entity.Null ||
                current.m_ChangeLane == connector)) return false;
            if (!EntityManager.HasComponent<Game.Objects.Moving>(vehicle) ||
                !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(vehicle)) return true;
            var moving = EntityManager.GetComponentData<Game.Objects.Moving>(vehicle);
            if (!DrivewayRoute.MissedInsideLane(remaining, math.length(moving.m_Velocity),
                current.m_ChangeLane == inside)) return true;
            if (ContinuePast(vehicle, current, moving, link.m_StartPosition) && TrafficWindow.Enabled)
                closure.Observations.MissedEntries++;
            return true;
        }

        // Start the replacement path beyond the branch. Marking a path
        // obsolete at the stop point alone can select the same turn again.
        private bool ContinuePast(Entity vehicle, CarCurrentLane current, Game.Objects.Moving moving,
            float branch)
        {
            var prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(vehicle).m_Prefab;
            if (!EntityManager.HasComponent<Game.Prefabs.CarData>(prefab) || !RequestNewRoute(vehicle)) return false;
            var nav = EntityManager.GetBuffer<CarNavigationLane>(vehicle);
            nav.Clear();
            current.m_CurvePosition.z = 1f;
            var cars = GetComponentLookup<Game.Net.CarLane>(true);
            var pedestrians = GetComponentLookup<Game.Net.PedestrianLane>(true);
            var curves = GetComponentLookup<Curve>(true);
            VehicleUtils.ClearNavigationForPathfind(moving, EntityManager.GetComponentData<Game.Prefabs.CarData>(prefab),
                false, ref current, nav, ref cars, ref pedestrians, ref curves);
            float length = curves[current.m_Lane].m_Length;
            current.m_CurvePosition.z = math.max(current.m_CurvePosition.z,
                math.saturate(branch + 3f / math.max(1f, length)));
            EntityManager.SetComponentData(vehicle, current);
            return true;
        }

        private bool MatchesDriveway(TurnLaneRoadsideEntry movement, Entity entry,
            DynamicBuffer<CarNavigationLane> nav, int index, out Entity departureTarget)
        {
            departureTarget = Entity.Null;
            if (!closure.FindDrivewayExit(movement, out Entity exit) ||
                !EntityManager.HasComponent<LaneConnection>(entry)) return false;
            int i = index;
            while (i < nav.Length && nav[i].m_Lane == movement.Center) i++;
            if (i == nav.Length || nav[i].m_Lane != exit) return false;
            if (movement.Departing && i + 1 < nav.Length) departureTarget = nav[i + 1].m_Lane;
            var a = EntityManager.GetComponentData<LaneConnection>(entry);
            var b = EntityManager.GetComponentData<LaneConnection>(exit);
            return math.abs(nav[index].m_CurvePosition.x - a.m_EndPosition) < .002f &&
                math.abs(nav[i - 1].m_CurvePosition.y - b.m_StartPosition) < .002f;
        }

        // The current curve target leads the vehicle. Use the straight-line
        // distance from that target to the branch as a conservative bound,
        // including on curved lanes and in the reverse center direction.
        private float ApproachLimit(Entity vehicle, CarCurrentLane current, Entity connector,
            float nativeCap)
        {
            if (!EntityManager.HasComponent<LaneConnection>(connector) ||
                !EntityManager.HasComponent<Curve>(current.m_Lane) ||
                !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(vehicle)) return 0;
            var link = EntityManager.GetComponentData<LaneConnection>(connector);
            if (!closure.SameLane(current.m_Lane, link.m_StartLane) ||
                math.abs(current.m_CurvePosition.z - link.m_StartPosition) > .002f) return 0;
            var prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(vehicle).m_Prefab;
            if (!EntityManager.HasComponent<Game.Prefabs.ObjectGeometryData>(prefab) ||
                !EntityManager.HasComponent<Game.Prefabs.CarData>(prefab)) return 0;
            var curve = EntityManager.GetComponentData<Curve>(current.m_Lane).m_Bezier;
            float remaining = math.distance(MathUtils.Position(curve, current.m_CurvePosition.x),
                MathUtils.Position(curve, link.m_StartPosition));
            float front = EntityManager.GetComponentData<Game.Prefabs.ObjectGeometryData>(prefab).m_Bounds.max.z;
            float braking = EntityManager.GetComponentData<Game.Prefabs.CarData>(prefab).m_Braking;
            return DrivewayRoute.YieldSpeed(math.min(nativeCap, (float)options.SpeedLimit), remaining,
                front, (float)options.StandstillClearance, braking);
        }

        // The path names a physical lane, which CS2 initially fixes for
        // the whole step. Constrain only the join so normal lane selection
        // can resume on the street. Never move an existing reservation.
        private bool PrepareMerge(DynamicBuffer<CarNavigationLane> nav, int index,
            Entity inside, LaneConnection merge)
        {
            if (inside == Entity.Null) return !EntityManager.HasComponent<MasterLane>(merge.m_EndLane);
            if (!EntityManager.HasComponent<SlaveLane>(inside) ||
                EntityManager.HasComponent<Deleted>(inside) || !closure.SameLane(inside, merge.m_EndLane) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(inside)) return false;
            var step = nav[index];
            var road = EntityManager.GetComponentData<Game.Net.CarLane>(inside);
            if ((road.m_Flags & (Game.Net.CarLaneFlags.Forbidden | Game.Net.CarLaneFlags.PublicOnly)) != 0 ||
                !DrivewayRoute.MatchesMergeStart(merge.m_EndPosition, step.m_CurvePosition.x,
                    step.m_CurvePosition.y, step.m_Lane == inside,
                    road.m_BlockageStart, road.m_BlockageEnd)) return false;

            const NavigationFlags committed = NavigationFlags.Reserved | NavigationFlags.GroupTarget |
                NavigationFlags.Interruption;
            if ((step.m_Flags & committed) == 0 && (step.m_Flags & NavigationFlags.FixedStart) == 0)
            {
                step.m_Flags = (step.m_Flags & ~NavigationFlags.FixedLane) | NavigationFlags.FixedStart;
                nav[index] = step;
            }
            return true;
        }

        private bool ShouldYieldAtExit(Entity vehicle, Entity center, DynamicBuffer<CarNavigationLane> nav,
            out Entity inboundExit)
        {
            inboundExit = Entity.Null;
            int i = 0;
            while (i < nav.Length && nav[i].m_Lane == center) i++;
            if (i == nav.Length) return false;
            Entity exit = nav[i].m_Lane;
            if (!EntityManager.HasComponent<TurnLaneRoadsideExit>(exit)) return false;
            var turn = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
            if (turn.Center != center) return false;
            if (!turn.Departing)
            {
                inboundExit = exit;
                return !CrossingClear(vehicle, turn.Edge, exit, false);
            }
            if (!EntityManager.HasComponent<LaneConnection>(exit)) return false;
            var merge = EntityManager.GetComponentData<LaneConnection>(exit);
            if (i + 1 >= nav.Length || !closure.SameLane(nav[i + 1].m_Lane, merge.m_EndLane))
                return false; // Native navigation owns recovery from a changed route.
            if (!PrepareMerge(nav, i + 1, turn.InsideLane, merge))
            {
                RequestNewRoute(vehicle);
                return true;
            }
            Entity target = nav[i + 1].m_Lane;
            if (!EntityManager.HasComponent<Curve>(target)) return false;
            var receiving = EntityManager.GetComponentData<Curve>(target);
            if (!GapOnLane(vehicle, target, merge.m_EndPosition * receiving.m_Length)) return true;
            CheckShortTurn(vehicle, nav, i + 1, (1f - merge.m_EndPosition) * receiving.m_Length);
            // Cars approaching the same merge may still be on the previous
            // half of the edge. Include that half in the rear gap.
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(turn.Edge)) return false;
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(turn.Edge, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.HasComponent<EdgeLane>(lane) ||
                    EntityManager.HasComponent<MasterLane>(lane) ||
                    !closure.ContinuesOnEdge(lane, target, turn.Edge)) continue;
                float distance = EntityManager.GetComponentData<Curve>(lane).m_Length +
                    merge.m_EndPosition * receiving.m_Length;
                if (!GapOnLane(vehicle, lane, distance)) return true;
            }
            return false;
        }

        // Before crossing the opposing carriageway, examine only physical
        // lanes of this edge. The connector's center end gives travel direction.
        private bool CrossingClear(Entity vehicle, Entity edge, Entity connector, bool departing)
        {
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(edge) ||
                !EntityManager.HasComponent<Curve>(connector)) return false;
            var curve = EntityManager.GetComponentData<Curve>(connector).m_Bezier;
            float2 travel = math.normalizesafe(MathUtils.Tangent(curve, departing ? 1 : 0).xz);
            float3 crossing = MathUtils.Position(curve, .5f);
            foreach (var sub in EntityManager.GetBuffer<Game.Net.SubLane>(edge, true))
            {
                Entity lane = sub.m_SubLane;
                if (!EntityManager.HasComponent<EdgeLane>(lane) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                    EntityManager.HasComponent<MasterLane>(lane) ||
                    !EntityManager.HasComponent<Curve>(lane) || closure.ContainsCenter(lane) ||
                    EntityManager.HasComponent<Deleted>(lane)) continue;
                var other = EntityManager.GetComponentData<Curve>(lane);
                if (MathUtils.Distance(other.m_Bezier, crossing, out float t) > 45) continue;
                float2 along = math.normalizesafe(MathUtils.Tangent(other.m_Bezier, t).xz);
                if (math.dot(travel, along) > -.6f) continue;
                float station = t * other.m_Length +
                    math.dot(crossing.xz - MathUtils.Position(other.m_Bezier, t).xz, along);
                if (station < -2f || station > other.m_Length + 45f) continue;
                if (!GapOnLane(vehicle, lane, station)) return false;
            }
            return true;
        }

        private bool GapOnLane(Entity vehicle, Entity lane, float station)
        {
            if (!EntityManager.HasBuffer<LaneObject>(lane)) return false;
            float length = EntityManager.GetComponentData<Curve>(lane).m_Length;
            foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
            {
                Entity other = item.m_LaneObject;
                if (other == vehicle || !EntityManager.Exists(other) ||
                    EntityManager.HasComponent<Deleted>(other)) continue;
                var positions = item.m_CurvePosition * length - station;
                float speed = EntityManager.HasComponent<Game.Objects.Moving>(other)
                    ? math.length(EntityManager.GetComponentData<Game.Objects.Moving>(other).m_Velocity) : 0;
                if (DrivewayRoute.MergeGap(math.cmin(positions), math.cmax(positions), speed,
                    (float)options.StandstillClearance, (float)options.ReactionSeconds)) continue;
                if (gridlockStep == 0) turnBlockers[vehicle] = other;
                return false;
            }
            return true;
        }
    }
}
