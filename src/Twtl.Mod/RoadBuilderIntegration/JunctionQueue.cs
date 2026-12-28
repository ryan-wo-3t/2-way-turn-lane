using Colossal.Mathematics;
using Game.Net;
using Game.Prefabs;
using Game.Vehicles;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private float FollowingLimit(Candidate follower, Entity leader, float cap)
        {
            var entry = EntityManager.GetComponentData<TurnLaneEntry>(follower.Connector);
            if (entry.Center != follower.Center ||
                !EntityManager.HasComponent<LaneConnection>(follower.Connector) ||
                !EntityManager.HasComponent<Curve>(follower.Connector) ||
                !EntityManager.HasBuffer<CarNavigationLane>(leader)) return 0;
            var current = EntityManager.GetComponentData<CarCurrentLane>(leader);
            if (current.m_Lane != entry.Center || current.m_ChangeLane != Entity.Null) return 0;

            // Navigation normally drops the current lane from lookahead.
            // Require the next movement to leave this exact end of the center.
            var route = EntityManager.GetBuffer<CarNavigationLane>(leader, true);
            int i = 0;
            while (i < route.Length && route[i].m_Lane == entry.Center)
            {
                var span = route[i++].m_CurvePosition;
                if (!TransitCut.HeadsToJunction(entry.AtStart, span.x, span.y)) return 0;
            }
            if (i + 1 >= route.Length || IsCenter(route[i + 1].m_Lane)) return 0;
            var exit = route[i].m_Lane;
            if (!EntityManager.HasComponent<NodeLane>(exit) || !EntityManager.HasComponent<Lane>(exit) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(exit) ||
                EntityManager.HasComponent<Game.Common.Deleted>(exit)) return 0;
            var center = EntityManager.GetComponentData<Lane>(entry.Center);
            var end = entry.AtStart ? center.m_StartNode : center.m_EndNode;
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
            if (!EntityManager.GetComponentData<Lane>(exit).m_StartNode.Equals(end) ||
                !TurnLanePathSystem.IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic) ||
                (car.m_Flags & Game.Net.CarLaneFlags.Forbidden) != 0 || car.m_BlockageStart <= car.m_BlockageEnd)
                return 0;

            var link = EntityManager.GetComponentData<LaneConnection>(follower.Connector);
            if (link.m_EndLane != entry.Center || !VehicleSize(leader, out _, out float tail) ||
                !VehicleSize(follower.Vehicle, out float front, out float rear)) return 0;
            var prefab = EntityManager.GetComponentData<PrefabRef>(follower.Vehicle).m_Prefab;
            if (!EntityManager.HasComponent<CarData>(prefab)) return 0;
            float braking = EntityManager.GetComponentData<CarData>(prefab).m_Braking;
            var curve = EntityManager.GetComponentData<Curve>(entry.Center);
            float at = current.m_CurvePosition.x;
            float gap = PocketQueue.Gap(entry.AtStart, link.m_EndPosition * curve.m_Length,
                at * curve.m_Length) - tail;
            float length = EntityManager.GetComponentData<Curve>(follower.Connector).m_Length;
            float remaining = follower.Committed ? math.min(follower.Remaining, length) : length;
            return PocketQueue.SpeedLimit(TransitCut.HeadsToJunction(entry.AtStart, at, current.m_CurvePosition.z),
                gap, length, remaining, front, rear, (float)options.StandstillClearance, braking, cap);
        }

        // Count the entire vehicle, including trailers, when checking storage.
        private bool VehicleSize(Entity vehicle, out float front, out float rear)
        {
            front = rear = 0;
            if (!TryBounds(vehicle, out var bounds)) return false;
            front = bounds.max.z;
            rear = -bounds.min.z;
            if (EntityManager.HasBuffer<LayoutElement>(vehicle))
                foreach (var part in EntityManager.GetBuffer<LayoutElement>(vehicle, true))
                {
                    if (part.m_Vehicle == vehicle) continue;
                    if (!TryBounds(part.m_Vehicle, out var trailer)) return false;
                    rear += trailer.max.z - trailer.min.z;
                }
            return front > 0 && rear > 0 && math.isfinite(front + rear);
        }

        private bool TryBounds(Entity vehicle, out Bounds3 bounds)
        {
            bounds = default;
            if (!EntityManager.HasComponent<PrefabRef>(vehicle)) return false;
            var prefab = EntityManager.GetComponentData<PrefabRef>(vehicle).m_Prefab;
            if (!EntityManager.HasComponent<ObjectGeometryData>(prefab)) return false;
            bounds = EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Bounds;
            return bounds.max.z > bounds.min.z;
        }
    }
}
