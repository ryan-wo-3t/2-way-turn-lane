using System;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Vehicles;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;
using RoadFlags = Game.Net.CarLaneFlags;
using NavFlags = Game.Vehicles.CarLaneFlags;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLaneControlSystem
    {
        private const int GridlockInterval = 16;
        private int gridlockStep;
        private long nextGridlockReport;
        private Entity blockedDriver, receivingLane, downstreamDriver;
        private readonly GridlockWatch<Entity> gridlock = new();
        private readonly Dictionary<Entity, Entity> turnBlockers = new();
        private readonly Dictionary<Entity, Entity> departureTargets = new();
        private Func<Entity, bool> divertDriver = null!;
        private Func<Entity, Entity, bool> followsDriver = null!;

        private void CheckGridlock()
        {
            foreach (var root in centerOccupants)
                if (closure.ContainsCenter(EntityManager.GetComponentData<CarCurrentLane>(root).m_Lane) &&
                    TryReleaseQueue(root)) return;
            foreach (var root in departureTargets.Keys)
                if (TryReleaseQueue(root)) return;
        }

        // Native Blocker does not see the speed limits applied by our own
        // crossing and admission checks. Include those waits in the same chain.
        private bool TryReleaseQueue(Entity root)
        {
            Entity vehicle = root;
            for (int i = 0; i < GridlockWatch<Entity>.MaxVehicles && IsStopped(vehicle); i++)
            {
                var lane = EntityManager.GetComponentData<CarCurrentLane>(vehicle).m_Lane;
                var nav = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
                if (nav.Length == 0) break;
                Entity blocker = closure.ContainsCenter(lane) ? MergeObstruction(vehicle, nav) : Entity.Null;
                bool merge = blocker != Entity.Null;
                if (!merge && !turnBlockers.TryGetValue(vehicle, out blocker) &&
                    EntityManager.HasComponent<Blocker>(vehicle))
                    blocker = EntityManager.GetComponentData<Blocker>(vehicle).m_Blocker;
                blocker = Tractor(blocker);
                Entity turnBlocker = Entity.Null;
                if (!merge && vehicle != root && IsStopped(blocker) &&
                    EntityManager.GetComponentData<CarCurrentLane>(blocker).m_Lane != lane &&
                    TryFrontTurner(vehicle, lane, nav, out var ahead))
                {
                    turnBlocker = blocker;
                    blocker = ahead;
                }
                // A driveway can first appear partway through another queue.
                departureTargets.TryGetValue(vehicle, out var target);
                if (!gridlock.Stopped(vehicle, blocker, lane, nav[0].m_Lane, merge, target, turnBlocker)) break;
                if (TrafficWindow.Enabled && gridlock.SamplesFor(vehicle) == GridlockWatch<Entity>.RequiredSamples)
                    ObserveWait(root, vehicle, blocker, merge, nav);
                vehicle = blocker;
            }
            downstreamDriver = Entity.Null;
            if (gapTicks == 0 && departureTargets.TryGetValue(root, out var road) &&
                gridlock.CanLeaveGap(root, road)) FindStoppedFollower(root, road);
            if (gridlock.TryResolve(root, divertDriver, followsDriver)) return true;
            return downstreamDriver != Entity.Null && TryReleaseDownstream();
        }

        // The same terminal may have another entrance just past the junction.
        // Only consider the truck physically occupying the required space.
        // Do not chase an unrelated queue or keep walking across junctions.
        private bool TryReleaseDownstream()
        {
            Entity driver = downstreamDriver;
            if (!IsStopped(driver) || !EntityManager.HasComponent<Blocker>(driver) ||
                Destination(driver) == Entity.Null || Destination(driver) != Destination(blockedDriver))
                return false;
            var current = EntityManager.GetComponentData<CarCurrentLane>(driver);
            var nav = EntityManager.GetBuffer<CarNavigationLane>(driver, true);
            Entity blocker = Tractor(EntityManager.GetComponentData<Blocker>(driver).m_Blocker);
            if (current.m_Lane != receivingLane || nav.Length == 0 || !IsStopped(blocker) ||
                !gridlock.ReadyDownstream(blockedDriver, driver, blocker, receivingLane, nav[0].m_Lane))
                return false;
            if (TrafficWindow.Enabled && gridlock.SamplesFor(driver) == GridlockWatch<Entity>.RequiredSamples)
                ObserveWait(blockedDriver, driver, blocker, false, nav);
            if (!TryPassBlockedTurn(driver)) return false;
            gridlock.MarkReleased(driver);
            return true;
        }

        private Entity Destination(Entity vehicle) => EntityManager.HasComponent<Target>(vehicle)
            ? EntityManager.GetComponentData<Target>(vehicle).m_Target : Entity.Null;

        // CS2 follows the queue into the property. A second turn into the
        // same property can block the straight escape before the junction.
        private bool TryFrontTurner(Entity vehicle, Entity lane, DynamicBuffer<CarNavigationLane> nav,
            out Entity ahead)
        {
            ahead = Entity.Null;
            if (!closure.PublicRoad(lane) || closure.ContainsCenter(lane) ||
                !EntityManager.HasBuffer<LaneObject>(lane))
                return false;
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            if (current.m_CurvePosition.z >= 1f || !CanSkipTurn(lane, current.m_CurvePosition.z, nav)) return false;
            // Through traffic can be queued between the two entrances. Only
            // the front driver can go straight. A moving queue must settle first.
            float front = current.m_CurvePosition.x;
            foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
            {
                if (math.cmax(item.m_CurvePosition) <= current.m_CurvePosition.x) continue;
                Entity other = Tractor(item.m_LaneObject);
                if (other == vehicle) continue;
                if (!IsStopped(other)) return false;
                var driver = EntityManager.GetComponentData<CarCurrentLane>(other);
                if (driver.m_Lane != lane || driver.m_ChangeLane != Entity.Null) return false;
                if (driver.m_CurvePosition.x <= front) continue;
                ahead = other;
                front = driver.m_CurvePosition.x;
            }
            if (ahead == Entity.Null) return false;
            Entity destination = Destination(vehicle);
            var next = EntityManager.GetComponentData<CarCurrentLane>(ahead);
            var steps = EntityManager.GetBuffer<CarNavigationLane>(ahead, true);
            return destination != Entity.Null && Destination(ahead) == destination &&
                steps.Length > 0 && CanSkipTurn(lane, next.m_CurvePosition.z, steps);
        }

        private bool FollowsOnRoad(Entity follower, Entity leader)
        {
            var a = EntityManager.GetComponentData<CarCurrentLane>(follower);
            var b = EntityManager.GetComponentData<CarCurrentLane>(leader);
            if (!closure.PublicRoad(a.m_Lane) || !closure.PublicRoad(b.m_Lane) ||
                closure.ContainsCenter(b.m_Lane) || !EntityManager.HasComponent<Owner>(a.m_Lane) ||
                !EntityManager.HasComponent<Owner>(b.m_Lane) ||
                EntityManager.GetComponentData<Owner>(a.m_Lane).m_Owner !=
                EntityManager.GetComponentData<Owner>(b.m_Lane).m_Owner) return false;
            var from = EntityManager.GetComponentData<EdgeLane>(a.m_Lane).m_EdgeDelta;
            var to = EntityManager.GetComponentData<EdgeLane>(b.m_Lane).m_EdgeDelta;
            float direction = from.y - from.x;
            return direction * (to.y - to.x) > 0 &&
                direction * (math.lerp(to.x, to.y, b.m_CurvePosition.x) -
                             math.lerp(from.x, from.y, a.m_CurvePosition.x)) > 0;
        }

        private bool IsStopped(Entity vehicle) =>
            vehicle != Entity.Null && EntityManager.HasComponent<CarCurrentLane>(vehicle) &&
            !EntityManager.HasComponent<Deleted>(vehicle) && !EntityManager.HasComponent<Game.Tools.Temp>(vehicle) &&
            EntityManager.HasBuffer<CarNavigationLane>(vehicle) && EntityManager.HasComponent<Game.Objects.Moving>(vehicle) &&
            math.lengthsq(EntityManager.GetComponentData<Game.Objects.Moving>(vehicle).m_Velocity) < .15f * .15f;

        private Entity Tractor(Entity part)
        {
            if (part == Entity.Null || !EntityManager.HasComponent<Controller>(part)) return part;
            var owner = EntityManager.GetComponentData<Controller>(part).m_Controller;
            return owner == Entity.Null ? part : owner;
        }

        // CS2 may already have consumed the merge connector. In that case
        // the first road step still identifies the receiving lane and station.
        private Entity MergeObstruction(Entity vehicle, DynamicBuffer<CarNavigationLane> nav)
        {
            int i = EntityManager.HasComponent<TurnLaneRoadsideExit>(nav[0].m_Lane) ? 1 : 0;
            if (i == nav.Length) return Entity.Null;
            var target = nav[i];
            Entity lane = target.m_Lane;
            if (!closure.PublicRoad(lane) || closure.ContainsCenter(lane) ||
                !EntityManager.HasComponent<Curve>(lane) || !EntityManager.HasBuffer<LaneObject>(lane))
                return Entity.Null;
            float length = EntityManager.GetComponentData<Curve>(lane).m_Length;
            foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
            {
                Entity other = Tractor(item.m_LaneObject);
                if (other == vehicle || !IsStopped(other)) continue;
                var current = EntityManager.GetComponentData<CarCurrentLane>(other);
                if (current.m_Lane != lane || !VehicleSize(other, out float front, out float rear)) continue;
                float offset = (current.m_CurvePosition.x - target.m_CurvePosition.x) * length;
                if (GridlockWatch<Entity>.CoversMerge(offset, front, rear, (float)options.StandstillClearance))
                    return other;
            }
            return Entity.Null;
        }

        private bool TryPassBlockedTurn(Entity vehicle)
        {
            var current = EntityManager.GetComponentData<CarCurrentLane>(vehicle);
            Entity lane = current.m_Lane;
            if (current.m_ChangeLane != Entity.Null || closure.ContainsCenter(lane) ||
                closure.NativeTurns.ContainsKey(vehicle) || !closure.PublicRoad(lane) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(lane) || !EntityManager.HasComponent<Curve>(lane) ||
                !EntityManager.HasComponent<Lane>(lane) || !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(vehicle) ||
                EntityManager.HasComponent<Bicycle>(vehicle) || !EntityManager.HasComponent<Car>(vehicle) ||
                (EntityManager.GetComponentData<Car>(vehicle).m_Flags & (CarFlags.Emergency | CarFlags.Queueing)) != 0 ||
                !EntityManager.HasComponent<Game.Pathfind.PathOwner>(vehicle) ||
                (EntityManager.GetComponentData<Game.Pathfind.PathOwner>(vehicle).m_State & Game.Pathfind.PathFlags.Stuck) != 0 ||
                // ClearedForPathfind can persist on the current lane after
                // loading. CanReplan checks the actual pending path state.
                (current.m_LaneFlags & (NavFlags.Obsolete |
                    NavFlags.ParkingSpace | NavFlags.EndOfPath | NavFlags.Interruption)) != 0) return false;
            var nav = EntityManager.GetBuffer<CarNavigationLane>(vehicle, true);
            if (nav.Length == 0 || !CanSkipTurn(lane, current.m_CurvePosition.z, nav)) return false;

            float length = EntityManager.GetComponentData<Curve>(lane).m_Length;
            var road = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            float at = current.m_CurvePosition.x;
            float branch = current.m_CurvePosition.z;
            if (!VehicleSize(vehicle, out float front, out float rear) ||
                !GridlockWatch<Entity>.NearTurn(at, branch, length, front))
                return false;
            if (!TransitCut.IsSpanOpen(at, 1f, road.m_BlockageStart, road.m_BlockageEnd) ||
                !closure.TryThroughExit(lane, out var crossing, out var onward)) return Wait("connection");
            if (!ClearAhead(vehicle, lane, at)) return Wait("occupied");
            float gap = (float)options.StandstillClearance;
            if (!GridlockWatch<Entity>.HasRoom(at, branch, length, front, rear, gap))
            {
                float space = FreeLaneStart(onward, out Entity first);
                if (!GridlockWatch<Entity>.HasRoom(at, branch, length, front, rear, gap, math.max(space, 0f)))
                {
                    blockedDriver = vehicle;
                    receivingLane = onward;
                    downstreamDriver = first;
                    return Wait("downstream clearance");
                }
                if (!ClearAhead(vehicle, crossing, 0)) return Wait("crossing");
                if (!ReplanThrough(vehicle, crossing, onward, 0)) return Wait("routing");
            }
            else if (!ContinuePast(vehicle, current, EntityManager.GetComponentData<Game.Objects.Moving>(vehicle), branch))
                return Wait("routing");
            if (TrafficWindow.Enabled) Mod.Log.Info($"[TWTL-GRIDLOCK] Requested onward route for {vehicle} on {lane}");
            return true;

            bool Wait(string reason)
            {
                if (!TrafficWindow.Enabled) return false;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (now < nextGridlockReport) return false;
                nextGridlockReport = now + 10L * System.Diagnostics.Stopwatch.Frequency;
                Mod.Log.Info($"[TWTL-GRIDLOCK] Waiting for {reason} vehicle={vehicle.Index} " +
                    $"toTurn={(branch - at) * length:F1}m beyondTurn={(1f - branch) * length:F1}m");
                return false;
            }
        }

        // LaneObject may report just the cab position. Never count a trailer
        // overhanging the far crosswalk as available space.
        private float FreeLaneStart(Entity lane, out Entity first)
        {
            first = Entity.Null;
            if (!EntityManager.HasBuffer<LaneObject>(lane)) return 0;
            float length = EntityManager.GetComponentData<Curve>(lane).m_Length;
            float clear = length;
            foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
            {
                Entity other = Tractor(item.m_LaneObject);
                if (!VehicleSize(other, out _, out float rear))
                {
                    first = Entity.Null;
                    return 0;
                }
                float distance = math.cmin(item.m_CurvePosition) * length - rear;
                if (distance >= clear) continue;
                clear = distance;
                first = other;
            }
            return clear;
        }

        private bool CanSkipTurn(Entity lane, float branch, DynamicBuffer<CarNavigationLane> nav)
        {
            foreach (var step in nav)
            {
                if ((step.m_Flags & (NavFlags.Reserved | NavFlags.Interruption | NavFlags.ClearedForPathfind)) != 0)
                    return false;
            }
            int i = nav.Length > 1 && (nav[0].m_Flags & NavFlags.GroupTarget) != 0 &&
                nav[0].m_CurvePosition.x == nav[0].m_CurvePosition.y ? 1 : 0;
            Entity turn = nav[i].m_Lane;
            if (EntityManager.HasComponent<Deleted>(turn) || EntityManager.HasComponent<Game.Tools.Temp>(turn))
                return false;
            if (EntityManager.HasComponent<TurnLaneEntry>(turn) ||
                (EntityManager.HasComponent<TurnLaneRoadsideEntry>(turn) &&
                 !EntityManager.GetComponentData<TurnLaneRoadsideEntry>(turn).Departing))
            {
                if (!EntityManager.HasComponent<LaneConnection>(turn)) return false;
                var link = EntityManager.GetComponentData<LaneConnection>(turn);
                return closure.SameLane(lane, link.m_StartLane) && math.abs(branch - link.m_StartPosition) < .002f;
            }
            if (!EntityManager.HasComponent<Game.Net.CarLane>(turn) || !EntityManager.HasComponent<Lane>(turn) ||
                (EntityManager.GetComponentData<Game.Net.CarLane>(turn).m_Flags & RoadFlags.SideConnection) == 0)
                return false;
            var start = EntityManager.GetComponentData<Lane>(turn).m_StartNode;
            var graph = closure.GraphLane(lane);
            return start.EqualsIgnoreCurvePos(EntityManager.GetComponentData<Lane>(lane).m_MiddleNode) ||
                (EntityManager.HasComponent<Lane>(graph) &&
                 start.EqualsIgnoreCurvePos(EntityManager.GetComponentData<Lane>(graph).m_MiddleNode));
        }

        private bool ClearAhead(Entity vehicle, Entity lane, float at)
        {
            if (!EntityManager.HasBuffer<LaneObject>(lane)) return false;
            foreach (var item in EntityManager.GetBuffer<LaneObject>(lane, true))
                if (math.cmax(item.m_CurvePosition) >= at && Tractor(item.m_LaneObject) != vehicle)
                    return false;
            return true;
        }
    }
}
