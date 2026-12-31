using Game.Net;
using Game.Vehicles;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;
using NavFlags = Game.Vehicles.CarLaneFlags;
using RoadFlags = Game.Net.CarLaneFlags;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private void CheckShortTurn(Entity vehicle, DynamicBuffer<CarNavigationLane> nav, int roadIndex,
            float remaining)
        {
            if (remaining > DrivewayRoute.ShortTurnDistance || roadIndex + 1 >= nav.Length) return;
            var road = nav[roadIndex];
            if (road.m_CurvePosition.y < .999f || !EntityManager.HasComponent<SlaveLane>(road.m_Lane) ||
                !EntityManager.HasComponent<Lane>(road.m_Lane)) return;

            int i = roadIndex + 1;
            if ((nav[i].m_Flags & NavFlags.GroupTarget) != 0 &&
                nav[i].m_CurvePosition.x == nav[i].m_CurvePosition.y) i++;
            if (i >= nav.Length) return;
            Entity turn = nav[i].m_Lane;
            if (!EntityManager.HasComponent<NodeLane>(turn) || !EntityManager.HasComponent<Lane>(turn) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(turn)) return;
            var flags = EntityManager.GetComponentData<Game.Net.CarLane>(turn).m_Flags;
            if ((flags & (RoadFlags.UTurnLeft | RoadFlags.UTurnRight | RoadFlags.Roundabout |
                RoadFlags.SideConnection | RoadFlags.Forward)) != 0) return;

            var end = EntityManager.GetComponentData<Lane>(road.m_Lane).m_EndNode;
            bool connected = EntityManager.GetComponentData<Lane>(turn).m_StartNode.Equals(end) &&
                (flags & (RoadFlags.Forbidden | RoadFlags.Unsafe)) == 0;
            if (!DrivewayRoute.NeedsThroughRoute(remaining, cityConfiguration.leftHandTraffic,
                (flags & (RoadFlags.TurnLeft | RoadFlags.GentleTurnLeft)) != 0,
                (flags & (RoadFlags.TurnRight | RoadFlags.GentleTurnRight)) != 0, connected)) return;
            if (closure.TryThroughExit(road.m_Lane, out Entity crossing, out Entity onward))
                ReplanThrough(vehicle, crossing, onward, roadIndex + 1);
        }

        private bool FitsThroughRoute(Entity vehicle, Entity crossing, Entity onward)
        {
            if (!EntityManager.HasComponent<PrefabRef>(vehicle)) return false;
            var prefab = EntityManager.GetComponentData<PrefabRef>(vehicle).m_Prefab;
            if (!EntityManager.HasComponent<Game.Prefabs.CarData>(prefab)) return false;
            var methods = VehicleUtils.GetPathMethods(EntityManager.GetComponentData<Game.Prefabs.CarData>(prefab));
            return Fits(crossing) && Fits(onward);

            bool Fits(Entity lane)
            {
                var type = EntityManager.GetComponentData<PrefabRef>(lane).m_Prefab;
                return VehicleUtils.CanUseLane(methods, Game.Net.RoadTypes.Car,
                    EntityManager.GetComponentData<Game.Prefabs.CarLaneData>(type));
            }
        }

        // Retain the existing merge, if any, and give CS2 a pathfinding origin
        // on the far side. The native controller still owns signals and gaps.
        private bool ReplanThrough(Entity vehicle, Entity crossing, Entity onward, int keep)
        {
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            if (current.m_ChangeLane != Entity.Null || !EntityManager.HasComponent<Car>(vehicle) ||
                (EntityManager.GetComponentData<Car>(vehicle).m_Flags & (CarFlags.Emergency | CarFlags.Queueing)) != 0 ||
                !EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle) ||
                (EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle).m_State & Game.Pathfind.PathFlags.Stuck) != 0 ||
                (current.m_LaneFlags & (NavFlags.Obsolete | NavFlags.EndOfPath | NavFlags.Interruption)) != 0)
                return false;

            var nav = EntityManager.GetBuffer<CarNavigationLane>(vehicle);
            for (int i = keep; i < nav.Length; i++)
                if ((nav[i].m_Flags & (NavFlags.Reserved | NavFlags.ClearedForPathfind |
                    NavFlags.Interruption)) != 0) return false;
            float length = EntityManager.GetComponentData<Curve>(onward).m_Length;
            if (!(length > 3f) || !math.isfinite(length) || !FitsThroughRoute(vehicle, crossing, onward) ||
                !RequestNewRoute(vehicle)) return false;

            const NavFlags planned = NavFlags.FixedLane | NavFlags.ClearedForPathfind;
            nav.RemoveRange(keep, nav.Length - keep);
            if (keep == 0)
            {
                current.m_CurvePosition.z = 1f;
                current.m_LaneFlags &= ~(NavFlags.TurnLeft | NavFlags.TurnRight);
            }
            for (int i = 0; i < keep; i++)
            {
                var step = nav[i];
                step.m_Flags |= NavFlags.ClearedForPathfind;
                if (i == keep - 1) step.m_Flags |= NavFlags.FixedLane;
                nav[i] = step;
            }
            nav.Add(new CarNavigationLane { m_Lane = crossing, m_CurvePosition = new float2(0, 1), m_Flags = planned });
            nav.Add(new CarNavigationLane { m_Lane = onward, m_CurvePosition = new float2(0, 3f / length), m_Flags = planned });
            current.m_LaneFlags |= NavFlags.ClearedForPathfind | NavFlags.UpdateOptimalLane;
            EntityManager.SetComponentData(vehicle, current);
            if (TrafficWindow.Enabled)
            {
                throughChecks[vehicle] = (crossing, onward, Destination(vehicle),
                    System.Diagnostics.Stopwatch.GetTimestamp() + 120L * System.Diagnostics.Stopwatch.Frequency);
                Mod.Log.Info($"[TWTL-THROUGH] vehicle={vehicle.Index} reason={(keep == 0 ? "gridlock" : "shortTurn")} " +
                    $"crossing={crossing.Index} onward={onward.Index}");
            }
            return true;
        }
    }
}
