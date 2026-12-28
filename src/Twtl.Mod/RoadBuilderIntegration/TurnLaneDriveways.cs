using Colossal.Mathematics;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Twtl.Core;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLanePathSystem
    {
        // Native paths name the group, whereas the car actually occupies
        // one of its physical lanes. Never match by carriageway number alone.
        internal Entity GraphLane(Entity lane)
        {
            if (!EntityManager.HasComponent<SlaveLane>(lane)) return lane;
            if (!EntityManager.HasComponent<Owner>(lane)) return Entity.Null;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(owner)) return Entity.Null;
            var sub = EntityManager.GetBuffer<Game.Net.SubLane>(owner, true);
            int index = EntityManager.GetComponentData<SlaveLane>(lane).m_MasterIndex;
            if ((uint)index >= (uint)sub.Length) return Entity.Null;
            Entity master = sub[index].m_SubLane;
            return EntityManager.HasComponent<MasterLane>(master) ? master : Entity.Null;
        }

        internal bool SameLane(Entity physical, Entity planned) =>
            planned != Entity.Null && (physical == planned || GraphLane(physical) == planned);

        internal bool PublicRoad(Entity lane)
        {
            if (!EntityManager.HasComponent<EdgeLane>(lane)) return false;
            if (!EntityManager.HasComponent<Owner>(lane)) return true;
            Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            return !IsBuildingOwned(owner);
        }

        private bool StreetLane(Entity lane)
        {
            if (!EntityManager.HasComponent<EdgeLane>(lane) || !EntityManager.HasComponent<Lane>(lane) ||
                !EntityManager.HasComponent<Game.Net.CarLane>(lane) ||
                !EntityManager.HasComponent<Curve>(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                EntityManager.HasComponent<Game.Tools.Temp>(lane) || !SupportsCars(lane)) return false;
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
            return (car.m_Flags & (CarLaneFlags.Forbidden | CarLaneFlags.Roundabout |
                CarLaneFlags.SideConnection | CarLaneFlags.Twoway)) == 0;
        }

        private Entity AttachedStreet(Entity edge, PathNode node)
        {
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(edge)) return Entity.Null;
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(edge, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.HasComponent<EdgeLane>(lane) || !EntityManager.HasComponent<Lane>(lane) ||
                    !EntityManager.GetComponentData<Lane>(lane).m_MiddleNode.EqualsIgnoreCurvePos(node) ||
                    !StreetLane(lane)) continue;
                Entity graph = GraphLane(lane);
                if (graph != Entity.Null && StreetLane(graph)) return graph;
            }
            return Entity.Null;
        }

        internal bool ContinuesOnEdge(Entity first, Entity second, Entity edge)
        {
            if (!StreetLane(first) || !StreetLane(second) || first == second ||
                !EntityManager.HasComponent<Owner>(first) || !EntityManager.HasComponent<Owner>(second) ||
                EntityManager.GetComponentData<Owner>(first).m_Owner != edge ||
                EntityManager.GetComponentData<Owner>(second).m_Owner != edge) return false;
            return EntityManager.GetComponentData<Lane>(first).m_EndNode.Equals(
                EntityManager.GetComponentData<Lane>(second).m_StartNode);
        }

        // Both ends of a driveway maneuver need a physical lane even though
        // the path graph connects to the whole carriageway group.
        private Entity InsideStreetLane(Entity edge, Entity road, Curve shared, float roadT)
        {
            if (!EntityManager.HasComponent<MasterLane>(road) ||
                !EntityManager.HasBuffer<Game.Net.SubLane>(edge)) return Entity.Null;
            Entity best = Entity.Null;
            float nearest = float.PositiveInfinity;
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(edge, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.HasComponent<SlaveLane>(lane) || !SameLane(lane, road) ||
                    !StreetLane(lane)) continue;
                if ((EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags &
                    CarLaneFlags.PublicOnly) != 0) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                float distance = MathUtils.Distance(shared.m_Bezier,
                    MathUtils.Position(curve, roadT), out _);
                if (!math.isfinite(distance)) continue;
                if (distance >= nearest) continue;
                nearest = distance;
                best = lane;
            }
            return best;
        }

        private readonly List<float> leftAccesses = new List<float>();
        private readonly List<float> rightAccesses = new List<float>();

        // Index once per rebuilt edge. Positions are measured on the shared
        // curve so the next opposing driveway can be found on bends too.
        private void IndexApproaches(Entity edge, Curve shared, List<Entity> sides)
        {
            leftAccesses.Clear();
            rightAccesses.Clear();
            foreach (var other in sides)
            {
                if (!EntityManager.HasComponent<Lane>(other) ||
                    !EntityManager.HasComponent<Curve>(other) || EntityManager.HasComponent<Deleted>(other) ||
                    EntityManager.GetComponentData<Lane>(other).m_EndNode.GetOwnerIndex() == edge.Index) continue;
                var curve = EntityManager.GetComponentData<Curve>(other).m_Bezier;
                float3 mouth = MathUtils.Position(curve, 1f);
                if (MathUtils.Distance(shared.m_Bezier, mouth, out float t) > 40f) continue;
                float3 nearest = MathUtils.Position(shared.m_Bezier, t);
                float2 axis = math.normalizesafe(MathUtils.Tangent(shared.m_Bezier, t).xz);
                float2 left = new float2(-axis.y, axis.x);
                float side = math.dot(mouth.xz - nearest.xz, left);
                float origin = math.dot(MathUtils.Position(curve, 0f).xz - nearest.xz, left);
                if (math.abs(mouth.y - nearest.y) > 6f || side * origin >= 0 || math.abs(side) <= 2) continue;
                float station = t * shared.m_Length + math.dot(mouth.xz - nearest.xz, axis);
                (side > 0 ? leftAccesses : rightAccesses).Add(station);
            }
            leftAccesses.Sort();
            rightAccesses.Sort();
        }

        private bool EnsureDirectedDriveway(Entity center, Entity edge, Curve shared, Entity access)
        {
            if (!EntityManager.HasComponent<Lane>(access) || EntityManager.HasComponent<Deleted>(access) ||
                !EntityManager.HasComponent<PrefabRef>(access)) return false;
            var side = EntityManager.GetComponentData<Lane>(access);
            bool departing = side.m_EndNode.GetOwnerIndex() == edge.Index;
            var anchor = departing ? side.m_EndNode : side.m_StartNode;
            Entity attached = AttachedStreet(edge, anchor);
            if (attached == Entity.Null)
            {
                if (TrafficWindow.Enabled) Observations.NoSource++;
                return false;
            }
            var street = EntityManager.GetComponentData<Curve>(attached);
            var driveway = EntityManager.GetComponentData<Curve>(access);
            var curve = driveway.m_Bezier;
            float3 building = MathUtils.Position(curve, departing ? 0f : 1f);
            float3 road = MathUtils.Position(curve, departing ? 1f : 0f);
            float roadDistance = MathUtils.Distance(street.m_Bezier, road, out float at);
            if (roadDistance > 5f || driveway.m_Length < 3f || driveway.m_Length > 60f)
                return RejectDrivewayGeometry();
            float2 travel = math.normalizesafe(MathUtils.Tangent(street.m_Bezier, at).xz);
            // The public-road end of the native turn is usually several metres
            // upstream/downstream of the actual driveway mouth.
            if (MathUtils.Distance(shared.m_Bezier, building, out float t) > 40f) return false;
            float3 nearest = MathUtils.Position(shared.m_Bezier, t);
            float2 axis = math.normalizesafe(MathUtils.Tangent(shared.m_Bezier, t).xz);
            float alignment = math.dot(axis, travel);
            if (math.abs(alignment) < .8f || math.abs(nearest.y - building.y) > 6) return false;
            int direction = alignment > 0 ? 1 : -1;
            float2 left = new float2(-travel.y, travel.x);
            if (!DrivewayRoute.CrossesCenter(math.dot(left, road.xz - nearest.xz),
                math.dot(left, building.xz - nearest.xz), cityConfiguration.leftHandTraffic)) return false;
            float projection = t * shared.m_Length + math.dot(building.xz - nearest.xz, axis);
            if (!DrivewayRoute.TrySpan(shared.m_Length, projection, direction, departing,
                (float)options.TransitionLength, out float enter, out float leave))
            {
                if (TrafficWindow.Enabled) Observations.TooShort++;
                return false;
            }
            if (!departing)
            {
                var opposite = (direction > 0) == cityConfiguration.leftHandTraffic ? leftAccesses : rightAccesses;
                enter = DrivewayRoute.LaterEntry(enter, leave, shared.m_Length,
                    DrivewayRoute.PreviousAccess(opposite, projection, direction));
            }
            float3 a = MathUtils.Position(shared.m_Bezier, enter);
            float3 b = MathUtils.Position(shared.m_Bezier, leave);
            float3 ta = math.normalizesafe(MathUtils.Tangent(shared.m_Bezier, enter)) * direction;
            float3 tb = math.normalizesafe(MathUtils.Tangent(shared.m_Bezier, leave)) * direction;
            float far = departing ? leave : enter;
            float remaining = ((direction > 0) == departing ? 1f - far : far) * shared.m_Length;
            float taper = math.min(8f, remaining - 2.5f);
            float3 transition = departing ? b + tb * taper : a - ta * taper;
            Entity ordinary = attached;
            float distance = MathUtils.Distance(street.m_Bezier, transition, out float roadT);
            if (roadT < .02f || roadT > .98f || distance > 7f)
            {
                // A split inside a single road edge has no junction. Allow one
                // adjacent piece only if both road lanes share the same node.
                ordinary = Entity.Null;
                foreach (var sub in EntityManager.GetBuffer<Game.Net.SubLane>(edge, true))
                {
                    Entity other = sub.m_SubLane;
                    if (EntityManager.HasComponent<SlaveLane>(other) ||
                        !(departing ? ContinuesOnEdge(attached, other, edge)
                                    : ContinuesOnEdge(other, attached, edge))) continue;
                    var candidate = EntityManager.GetComponentData<Curve>(other);
                    if (MathUtils.Distance(candidate.m_Bezier, transition, out float pos) > 7f ||
                        pos < .02f || pos > .98f) continue;
                    if (ordinary != Entity.Null) return false;
                    ordinary = other;
                    street = candidate;
                    roadT = pos;
                }
                if (ordinary == Entity.Null) return false;
            }
            // Keep the property-facing part of the native turn for delivery,
            // parking and building service. Never bend back into the travel lane.
            float sideT = DrivewayRoute.PropertyJoin(departing);
            float3 join = MathUtils.Position(curve, sideT);
            if (math.dot(left, join.xz - nearest.xz) * (cityConfiguration.leftHandTraffic ? -1 : 1) < .5f)
                return RejectDrivewayGeometry();
            Entity inside = InsideStreetLane(edge, ordinary, shared, roadT);
            if (inside == Entity.Null && EntityManager.HasComponent<MasterLane>(ordinary))
                return RejectDrivewayGeometry();
            // Sample the same parameter navigation uses for the handoff.
            var physical = inside == Entity.Null ? street : EntityManager.GetComponentData<Curve>(inside);
            float3 point = MathUtils.Position(physical.m_Bezier, roadT);
            float3 tangent = math.normalizesafe(MathUtils.Tangent(physical.m_Bezier, roadT));
            float3 sideTangent = math.normalizesafe(MathUtils.Tangent(curve, sideT));
            if (math.dot(tangent.xz, travel) < .8f ||
                !FitDriveway(departing ? join : point, departing ? sideTangent : tangent,
                    a, ta, out Curve approach) ||
                !FitDriveway(b, tb, departing ? point : join, departing ? tangent : sideTangent,
                    out Curve exitCurve)) return RejectDrivewayGeometry();
            var key = new RoadsideKey(center, access);
            var centerLane = EntityManager.GetComponentData<Lane>(center);
            var tail = new Curve { m_Bezier = MathUtils.Cut(curve,
                departing ? new float2(0f, sideT) : new float2(sideT, 1f)) };
            tail.m_Length = MathUtils.Length(tail.m_Bezier);
            if (!(tail.m_Length >= 1f)) return RejectDrivewayGeometry();
            Entity property = EnsureDrivewayEnd(key, edge, side, tail, departing);
            Entity origin = departing ? property : ordinary;
            Entity destination = departing ? ordinary : property;
            var destinationPath = EntityManager.GetComponentData<Lane>(destination);
            var target = new RoadsideTarget(destination, road, building, departing ? point : join,
                departing ? tangent : sideTangent, departing ? roadT : 0f,
                departing ? new PathNode(destinationPath.m_MiddleNode, roadT) : destinationPath.m_StartNode,
                EntityManager.GetComponentData<PrefabRef>(center),
                EntityManager.GetComponentData<Game.Net.CarLane>(destination).m_CarriagewayGroup);
            EnsureRoadsideEntry(key, edge, origin, access,
                departing ? 1f : roadT, enter, approach, attached, departing, departing ? Entity.Null : inside);
            EnsureRoadsideExit(key, edge, centerLane, leave, target, exitCurve, departing,
                departing ? Entity.Null : property, departing ? inside : Entity.Null);
            wantedRoadside.Add(key);
            drivewaySpans.Add(new Interval(math.min(enter, leave) * shared.m_Length,
                math.max(enter, leave) * shared.m_Length));
            if (TrafficWindow.Enabled)
            {
                if (departing) Observations.MergeConnections++;
                else Observations.Connected++;
            }
            return true;
        }

        // Native SideConnection lanes are Unsafe, so the graph normally cannot
        // branch midway along them. Give the property quarter its own endpoint
        // without editing the original turn or changing its access permissions.
        private Entity EnsureDrivewayEnd(RoadsideKey key, Entity edge, Lane side, Curve curve, bool departing)
        {
            var prefab = EntityManager.GetComponentData<PrefabRef>(key.Destination);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(key.Destination);
            car.m_Flags |= CarLaneFlags.ForbidPassing | CarLaneFlags.ForbidBicycles;
            car.m_SpeedLimit = math.min(car.m_SpeedLimit, (float)options.SpeedLimit);
            if (!knownDrivewayEnds.TryGetValue(key, out Entity end) ||
                !EntityManager.Exists(end) || EntityManager.HasComponent<Deleted>(end))
            {
                end = EntityManager.CreateEntity();
                EntityManager.AddComponentData(end, prefab);
                EntityManager.AddComponentData(end, new Owner { m_Owner = edge });
                EntityManager.AddComponentData(end, default(NodeLane));
                EntityManager.AddComponentData(end, default(Lane));
                EntityManager.AddComponentData(end, default(TurnLaneDrivewayEnd));
                EntityManager.AddComponentData(end, default(Curve));
                EntityManager.AddComponentData(end, default(Game.Net.CarLane));
                EntityManager.AddComponent<Created>(end);
                knownDrivewayEnds[key] = end;
                pendingGraph = true;
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneDrivewayEnd>(end);
                if (old.Edge != edge)
                {
                    RemoveFromSubLanes(old.Edge, end);
                    EntityManager.SetComponentData(end, new Owner { m_Owner = edge });
                }
                EntityManager.SetComponentData(end, prefab);
            }
            EntityManager.SetComponentData(end, new TurnLaneDrivewayEnd
            {
                Center = key.Center, Access = key.Destination, Edge = edge, Departing = departing
            });
            var joint = new PathNode(end, (ushort)1);
            EntityManager.SetComponentData(end, new Lane
            {
                m_StartNode = departing ? side.m_StartNode : joint,
                m_MiddleNode = new PathNode(end, (ushort)0),
                m_EndNode = departing ? joint : side.m_EndNode
            });
            EntityManager.SetComponentData(end, curve);
            EntityManager.SetComponentData(end, car);
            if (!EntityManager.HasComponent<Created>(end) && !EntityManager.HasComponent<Updated>(end) &&
                !EntityManager.HasComponent<PathfindUpdated>(end))
                EntityManager.AddComponent<PathfindUpdated>(end);
            EnsureSubLane(edge, end, key.Center);
            return end;
        }

        private static bool FitDriveway(float3 from, float3 forward, float3 to, float3 next, out Curve result)
        {
            result = default;
            if (math.lengthsq(forward) < .5f || math.lengthsq(next) < .5f ||
                math.distance(from, to) > 35f || math.dot(to - from, forward) < -.5f ||
                math.dot(to - from, next) < -.5f) return false;
            result.m_Bezier = NetUtils.FitCurve(from, forward, -next, to);
            result.m_Length = MathUtils.Length(result.m_Bezier);
            return result.m_Length >= 2f && result.m_Length <= 40f;
        }
    }
}
