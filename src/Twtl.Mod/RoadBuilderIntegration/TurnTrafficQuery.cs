using System.Collections.Generic;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private readonly List<Entity> centerOccupants = new List<Entity>();
        private readonly List<Entity> approachingCars = new List<Entity>();

        // Read occupants and upcoming movements together, before changing any navigation
        // buffers. A car without navigation can still occupy the center after a reload.
        private void CollectTurnTraffic()
        {
            centerOccupants.Clear();
            approachingCars.Clear();
            occupants.CompleteDependency();
            cars.CompleteDependency();

            var entityType = GetEntityTypeHandle();
            var currentLaneType = GetComponentTypeHandle<CarCurrentLane>(true);
            var navigationType = GetComponentTypeHandle<CarNavigation>(true);
            var routeType = GetBufferTypeHandle<CarNavigationLane>(true);
            bool indexed = closure.HasCenterSnapshot(city);

            using var chunks = occupants.ToArchetypeChunkArray(Allocator.Temp);
            foreach (var chunk in chunks)
            {
                var entities = chunk.GetNativeArray(entityType);
                var lanes = chunk.GetNativeArray(ref currentLaneType);
                bool canNavigate = chunk.Has(ref navigationType) && chunk.Has(ref routeType);
                var routes = canNavigate ? chunk.GetBufferAccessor(ref routeType) : default;
                for (int i = 0; i < entities.Length; i++)
                {
                    // Before the first complete graph pass the regular per-lane
                    // checks must also see centers missing from the index.
                    bool onCenter = !indexed || closure.ContainsCenter(lanes[i].m_Lane);
                    if (onCenter) centerOccupants.Add(entities[i]);
                    if (canNavigate && (onCenter || closure.ContainsCenter(lanes[i].m_ChangeLane) ||
                        RouteUsesCenter(routes[i])))
                        approachingCars.Add(entities[i]);
                }
            }
        }

        private bool RouteUsesCenter(DynamicBuffer<CarNavigationLane> route)
        {
            for (int i = 0; i < route.Length; i++)
                if (closure.ContainsCenter(route[i].m_Lane)) return true;
            return false;
        }
    }
}
