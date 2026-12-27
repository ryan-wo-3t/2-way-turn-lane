using Game;
using Game.Simulation;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Vehicles;
using Twtl.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Only change the unconsumed portion of a native route. CarNavigationSystem
    // still creates navigation lanes and chooses movement targets itself.
    public partial class DrivewayRoutingSystem : GameSystemBase
    {
        private EntityQuery routed;
        private TurnLanePathSystem lanes = null!;
        private readonly TwtlOptions options = new TwtlOptions();

        protected override void OnCreate()
        {
            base.OnCreate();
            lanes = World.GetOrCreateSystemManaged<TurnLanePathSystem>();
            routed = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<CarCurrentLane>(),
                    ComponentType.ReadOnly<PathOwner>(), ComponentType.ReadWrite<PathElement>(),
                    ComponentType.ReadOnly<CarNavigationLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<Bicycle>() }
            });
        }

        protected override void OnUpdate()
        {
            if (lanes.DrivewayEntries.Count == 0 ||
                !lanes.HasCenterSnapshot(World.GetExistingSystemManaged<CitySystem>()?.City ?? Entity.Null)) return;
            long start = TrafficWindow.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            routed.CompleteDependency();
            var owners = GetComponentTypeHandle<PathOwner>(true);
            var entities = GetEntityTypeHandle();
            var paths = GetBufferTypeHandle<PathElement>(false);
            using (var chunks = routed.ToArchetypeChunkArray(Allocator.Temp))
            foreach (var chunk in chunks)
            {
                if (!chunk.DidChange(ref owners, LastSystemVersion) &&
                    !chunk.DidChange(ref paths, LastSystemVersion)) continue;
                var cursors = chunk.GetNativeArray(ref owners);
                var vehicles = chunk.GetNativeArray(entities);
                var buffers = chunk.GetBufferAccessor(ref paths);
                for (int i = 0; i < chunk.Count; i++)
                {
                    var owner = cursors[i];
                    if ((owner.m_State & (PathFlags.Pending | PathFlags.Scheduled | PathFlags.Obsolete |
                        PathFlags.Failed)) != 0 || owner.m_ElementIndex < 0) continue;
                    var path = buffers[i];
                    // Cover the next native fill, including its far boundary.
                    int limit = math.min(path.Length, owner.m_ElementIndex + 14);
                    for (int j = owner.m_ElementIndex; j < limit; j++)
                    {
                        if (!lanes.DrivewayEntries.TryGetValue(path[j].m_Target, out Entity entry) ||
                            entry == Entity.Null) continue;
                        // Preserve the game's replacement turn for just this
                        // vehicle and driveway until it leaves the approach.
                        if (lanes.NativeTurns.Count != 0 &&
                            lanes.NativeTurns.TryGetValue(vehicles[i], out var bypass) &&
                            bypass.Destination == path[j].m_Target) continue;
                        if (TryRoute(path, owner.m_ElementIndex, j, entry)) break;
                    }
                }
            }
            if (TrafficWindow.Enabled)
                lanes.Observations.RoutingTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }

        private bool TryRoute(DynamicBuffer<PathElement> path, int cursor, int index, Entity entry)
        {
            if (!EntityManager.HasComponent<TurnLaneRoadsideEntry>(entry) ||
                EntityManager.HasComponent<Deleted>(entry) || !EntityManager.HasComponent<LaneConnection>(entry))
                return false;
            var turn = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(entry);
            if (turn.Destination != path[index].m_Target || !lanes.FindDrivewayExit(turn, out Entity exit))
                return false;
            var movement = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
            bool leaving = turn.Departing;
            var from = EntityManager.GetComponentData<LaneConnection>(entry);
            var to = EntityManager.GetComponentData<LaneConnection>(exit);
            Entity road = leaving ? to.m_EndLane : turn.Source;
            Entity attached = turn.AttachedRoad == Entity.Null ? road : turn.AttachedRoad;
            int step = leaving ? 1 : -1;
            bool split = attached != road;
            if (!DrivewayRoute.TryWindow(cursor, path.Length, index, leaving, split,
                out int first, out int last)) return false;
            int neighbor = index + step;
            Entity planned = path[neighbor].m_Target;
            if (!lanes.SameLane(planned, attached))
            {
                // Ignore a vehicle that already has the generated movement.
                if (TrafficWindow.Enabled && planned != entry && planned != exit)
                    lanes.Observations.OtherApproach++;
                return false;
            }
            if (TrafficWindow.Enabled)
            {
                if (leaving) lanes.Observations.DeparturePlans++;
                else lanes.Observations.DirectPlans++;
            }
            int streetIndex = leaving ? last : first;
            if (!lanes.SameLane(path[streetIndex].m_Target, road)) return false;
            if (split && (!(leaving ? lanes.ContinuesOnEdge(attached, road, turn.Edge)
                                   : lanes.ContinuesOnEdge(road, attached, turn.Edge)) ||
                !OpenRoad(attached))) return false;
            var approach = path[first];
            var end = path[last];
            const PathElementFlags special = PathElementFlags.Secondary | PathElementFlags.Reverse |
                PathElementFlags.Action | PathElementFlags.Return | PathElementFlags.WaitPosition |
                PathElementFlags.Leader | PathElementFlags.Hangaround;
            for (int k = first; k <= last; k++)
            {
                var item = path[k];
                if ((item.m_Flags & special) != 0 || (k != first && (item.m_Flags & PathElementFlags.PathStart) != 0)
                    || !(item.m_TargetDelta.x < item.m_TargetDelta.y)) return false;
            }
            if (!OpenRoad(turn.Source) || !OpenRoad(turn.Center, allowJunctionCut: true) ||
                !OpenRoad(entry) || !OpenRoad(exit) || !lanes.ContainsCenter(turn.Center)) return false;
            bool parking = EntityManager.HasComponent<ParkingLane>(turn.Destination);
            Entity target = movement.PropertyEnd != Entity.Null ? movement.PropertyEnd : to.m_EndLane;
            if (!EntityManager.HasComponent<Curve>(target) || EntityManager.HasComponent<Deleted>(target))
                return false;
            if (!parking)
            {
                Entity property = leaving ? turn.Source : movement.PropertyEnd;
                if (!OpenRoad(turn.Destination) || !OpenRoad(target) ||
                    !EntityManager.HasComponent<TurnLaneDrivewayEnd>(property) ||
                    (EntityManager.GetComponentData<Game.Net.CarLane>(turn.Destination).m_Flags &
                        Game.Net.CarLaneFlags.SideConnection) == 0) return false;
                var piece = EntityManager.GetComponentData<TurnLaneDrivewayEnd>(property);
                if (piece.Access != turn.Destination || piece.Center != turn.Center ||
                    piece.Departing != leaving || piece.Edge != turn.Edge) return false;
            }

            // Industrial access often leads to several internal EdgeLane steps.
            // Reject a public-road shortcut in either direction, but preserve
            // the customer's route inside the property up to its parking stop.
            for (int k = index - step; !parking && k >= cursor && k < path.Length; k -= step)
            {
                Entity next = path[k].m_Target;
                if (EntityManager.HasComponent<ParkingLane>(next)) break;
                if (lanes.PublicRoad(next))
                {
                    if (TrafficWindow.Enabled) lanes.Observations.ThroughRejected++;
                    return false;
                }
            }
            var centerLane = EntityManager.GetComponentData<Game.Net.CarLane>(turn.Center);
            if (centerLane.m_BlockageStart <= centerLane.m_BlockageEnd &&
                math.max(from.m_EndPosition, to.m_StartPosition) * 255f >= centerLane.m_BlockageStart &&
                math.min(from.m_EndPosition, to.m_StartPosition) * 255f <= centerLane.m_BlockageEnd)
                return false;
            float length = EntityManager.GetComponentData<Curve>(turn.Center).m_Length;
            var native = path[index].m_TargetDelta;
            var street = path[streetIndex].m_TargetDelta;
            bool fits = parking
                ? !leaving && target == turn.Destination && to.m_EndLane == target &&
                    DrivewayRoute.CanJoin(street.x, street.y, from.m_StartPosition, from.m_EndPosition,
                        to.m_StartPosition, length, options.UrgentExitDistance, native.x, native.y, to.m_EndPosition)
                : (leaving ? from.m_StartLane == Entity.Null && from.m_StartPosition == 1f :
                    to.m_EndLane == Entity.Null && to.m_EndPosition == 0f) &&
                    DrivewayRoute.CanReplaceSide(native.x, native.y, leaving, street.x, street.y,
                        leaving ? to.m_EndPosition : from.m_StartPosition, from.m_EndPosition,
                        to.m_StartPosition, length, options.UrgentExitDistance);
            if (!fits || (!leaving && from.m_StartLane != turn.Source) ||
                from.m_EndLane != Entity.Null ||
                to.m_StartLane != (leaving ? Entity.Null : turn.Center))
            {
                if (TrafficWindow.Enabled) lanes.Observations.SpanRejected++;
                return false;
            }
            if (!lanes.VerifyDriveway(turn.Source, entry, turn.Center, target, exit, leaving))
            {
                if (TrafficWindow.Enabled) lanes.Observations.Unverified++;
                return false;
            }
            approach.m_TargetDelta.y = from.m_StartPosition;
            end.m_TargetDelta.x = to.m_EndPosition;
            if (leaving) approach.m_Target = turn.Source;
            else if (!parking) end.m_Target = target;
            path.EnsureCapacity(path.Length + 3);
            path[first] = approach;
            path[last] = end;
            if (split) path.RemoveAt(first + 1);
            path.Insert(first + 1, Step(exit, 0, 1));
            path.Insert(first + 1, Step(turn.Center, from.m_EndPosition, to.m_StartPosition));
            path.Insert(first + 1, Step(entry, 0, 1));
            if (TrafficWindow.Enabled)
            {
                if (leaving) lanes.Observations.MergeRoutes++;
                else lanes.Observations.Diverted++;
            }
            return true;
        }

        private bool OpenRoad(Entity lane, bool allowJunctionCut = false)
        {
            if (!EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                !EntityManager.HasComponent<Curve>(lane) || EntityManager.HasComponent<Deleted>(lane)) return false;
            var road = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            if ((road.m_Flags & Game.Net.CarLaneFlags.Forbidden) != 0) return false;
            if (road.m_BlockageStart > road.m_BlockageEnd) return true;
            if (!allowJunctionCut || !EntityManager.HasComponent<TurnLaneJunctionCut>(lane)) return false;
            var cut = EntityManager.GetComponentData<TurnLaneJunctionCut>(lane);
            return road.m_BlockageStart == cut.First && road.m_BlockageEnd == cut.Last;
        }

        private static PathElement Step(Entity lane, float start, float end) =>
            new PathElement { m_Target = lane, m_TargetDelta = new float2(start, end) };
    }
}
