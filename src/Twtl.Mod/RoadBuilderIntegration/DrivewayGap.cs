using Colossal.Mathematics;
using Game.Net;
using Game.Vehicles;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private Entity gapDriver, gapLane, gapDeparture, gapTarget;
        private int gapTicks;

        // A diverted turner opens space, but the next truck can immediately
        // fill it. Let one already stopped driver wait behind the driveway.
        private void FindStoppedFollower(Entity departure, Entity target)
        {
            var current = EntityManager.GetComponentData<CarCurrentLane>(departure);
            if (!EntityManager.HasComponent<TurnLaneDrivewayEnd>(current.m_Lane) ||
                !EntityManager.HasComponent<Curve>(current.m_Lane) ||
                !EntityManager.HasComponent<Curve>(target) || !closure.PublicRoad(target)) return;
            var piece = EntityManager.GetComponentData<TurnLaneDrivewayEnd>(current.m_Lane);
            if (!piece.Departing || !EntityManager.HasBuffer<Game.Net.SubLane>(piece.Edge)) return;
            var mouth = EntityManager.GetComponentData<Curve>(current.m_Lane).m_Bezier.d;
            float closest = 32f;
            Entity driver = Entity.Null;
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(piece.Edge, true))
            {
                Entity lane = item.m_SubLane;
                if (EntityManager.HasComponent<MasterLane>(lane) ||
                    !EntityManager.HasBuffer<LaneObject>(lane) || !EntityManager.HasComponent<Curve>(lane) ||
                    (lane != target && !closure.ContinuesOnEdge(lane, target, piece.Edge))) continue;
                var road = EntityManager.GetComponentData<Curve>(lane);
                MathUtils.Distance(road.m_Bezier, mouth, out float t);
                float station = t * road.m_Length + math.dot(mouth - MathUtils.Position(road.m_Bezier, t),
                    math.normalizesafe(MathUtils.Tangent(road.m_Bezier, t)));
                foreach (var obj in EntityManager.GetBuffer<LaneObject>(lane, true))
                {
                    Entity car = obj.m_LaneObject;
                    if (!IsStopped(car) || !VehicleSize(car, out float front, out _) ||
                        !EntityManager.HasComponent<CarNavigation>(car) || !EntityManager.HasComponent<Car>(car))
                        continue;
                    var follower = EntityManager.GetComponentData<CarCurrentLane>(car);
                    if (follower.m_Lane != lane || follower.m_ChangeLane != Entity.Null) continue;
                    float distance = station - follower.m_CurvePosition.x * road.m_Length - front;
                    if (distance < 3f || distance >= closest) continue;
                    closest = distance;
                    driver = car;
                    gapLane = lane;
                }
            }
            if (driver == Entity.Null) return;
            gapDriver = driver;
            gapDeparture = departure;
            gapTarget = target;
            gapTicks = GridlockInterval * GridlockWatch<Entity>.MergeSamples;
            if (TrafficWindow.Enabled)
                Mod.Log.Info($"[TWTL-GAP] waiting={driver.Index} departure={departure.Index} distance={closest:F1}m");
        }

        private void MaintainDrivewayGap()
        {
            if (gapTicks == 0) return;
            if (gapTicks < 0) { gapTicks++; return; }
            if (--gapTicks == 0 || !IsStopped(gapDriver) || !EntityManager.HasComponent<Car>(gapDriver) ||
                !EntityManager.HasComponent<CarNavigation>(gapDriver) ||
                (EntityManager.GetComponentData<Car>(gapDriver).m_Flags & (CarFlags.Emergency | CarFlags.Queueing)) != 0 ||
                !EntityManager.HasComponent<CarCurrentLane>(gapDeparture) ||
                !StillMerging() || !StillWaiting())
            {
                gapTicks = -GridlockInterval * GridlockWatch<Entity>.RequiredSamples;
                return;
            }
            var speed = EntityManager.GetComponentData<CarNavigation>(gapDriver);
            speed.m_MaxSpeed = 0;
            EntityManager.SetComponentData(gapDriver, speed);

            bool StillWaiting()
            {
                var car = EntityManager.GetComponentData<CarCurrentLane>(gapDriver);
                return car.m_Lane == gapLane && car.m_ChangeLane == Entity.Null;
            }

            bool StillMerging()
            {
                if (!EntityManager.HasBuffer<CarNavigationLane>(gapDeparture)) return false;
                var nav = EntityManager.GetBuffer<CarNavigationLane>(gapDeparture, true);
                for (int i = 0; i < nav.Length && i <= 5; i++)
                    if (nav[i].m_Lane == gapTarget) return true;
                return false;
            }
        }
    }
}
