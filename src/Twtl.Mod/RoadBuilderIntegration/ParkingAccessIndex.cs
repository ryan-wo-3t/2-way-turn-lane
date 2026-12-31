using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLanePathSystem
    {
        // Occupancy and path costs can change every frame. Only the shape
        // and attachment of the stall affect a generated driveway.
        private readonly struct ParkingLink
        {
            private readonly Entity lane, owner, sourceOwner;
            private readonly Lane source;
            private readonly float position;
            private readonly PathNode middle;
            private readonly Bezier4x3 curve;

            public ParkingLink(EntityManager manager, Entity parking, LaneConnection link,
                Entity sourceOwner, in Lane source)
            {
                this.sourceOwner = sourceOwner;
                this.source = source;
                lane = link.m_StartLane;
                position = link.m_StartPosition;
                owner = manager.GetComponentData<Owner>(parking).m_Owner;
                middle = manager.GetComponentData<Lane>(parking).m_MiddleNode;
                curve = manager.GetComponentData<Curve>(parking).m_Bezier;
            }

            public bool Matches(in ParkingLink other) =>
                sourceOwner == other.sourceOwner &&
                source.m_StartNode.Equals(other.source.m_StartNode) &&
                source.m_MiddleNode.Equals(other.source.m_MiddleNode) &&
                source.m_EndNode.Equals(other.source.m_EndNode) &&
                lane == other.lane && position.Equals(other.position) && owner == other.owner &&
                middle.Equals(other.middle) && curve.a.Equals(other.curve.a) &&
                curve.b.Equals(other.curve.b) && curve.c.Equals(other.curve.c) &&
                curve.d.Equals(other.curve.d);
        }

        private bool TryParkingSource(Entity lane, out Entity owner, out bool direct, out Lane path)
        {
            owner = Entity.Null;
            direct = false;
            path = default;
            if (!EntityManager.HasComponent<Owner>(lane)) return false;
            owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            direct = EntityManager.HasComponent<EdgeLane>(lane) &&
                EntityManager.HasComponent<Game.Net.Edge>(owner);
            if (direct ? !centerEdges.Contains(owner) : accessNodes.Count == 0) return false;
            if (!EntityManager.HasComponent<Lane>(lane)) return false;
            path = EntityManager.GetComponentData<Lane>(lane);
            return direct || TouchesAccess(path);
        }

        private readonly struct ParkingAccess
        {
            public readonly Entity Parking;
            public readonly Entity Side;
            public readonly float3 RoadPoint;
            public readonly float DistanceToParking;

            public ParkingAccess(Entity parking, Entity side, float3 roadPoint,
                float distanceToParking)
            {
                Parking = parking;
                Side = side;
                RoadPoint = roadPoint;
                DistanceToParking = distanceToParking;
            }
        }

        private readonly struct SideAccess
        {
            public readonly bool Departing;
            public readonly Entity Edge;
            public readonly Entity Lane;
            public readonly PathNode Target;
            public readonly float3 RoadPoint;
            public readonly float3 TargetPoint;

            public SideAccess(Entity edge, Entity lane, PathNode target,
                float3 roadPoint, float3 targetPoint, bool departing)
            {
                Departing = departing;
                Edge = edge;
                Lane = lane;
                Target = target;
                RoadPoint = roadPoint;
                TargetPoint = targetPoint;
            }
        }

        private void IndexBuildingParking()
        {
            parkingByEdge.Clear();
            buildingSidesByEdge.Clear();
            accessNodes.Clear();
            parkingLinks.Clear();
            var sidesByTarget = new Dictionary<int, List<SideAccess>>();
            // Discard unrelated roads before doing per-entity lookups. Keep the
            // original node-owner test below, including indirect building owners.
            sideConnections.CompleteDependency();
            var ownerType = GetComponentTypeHandle<Owner>(true);
            var entityType = GetEntityTypeHandle();
            using (var chunks = sideConnections.ToArchetypeChunkArray(Allocator.Temp))
            foreach (var chunk in chunks)
            {
                var owners = chunk.GetNativeArray(ref ownerType);
                var sides = chunk.GetNativeArray(entityType);
                for (int i = 0; i < sides.Length; i++)
                {
                    Entity edge = owners[i].m_Owner;
                    if (!centerEdges.Contains(edge)) continue;
                    Entity side = sides[i];
                    if (EntityManager.HasComponent<TurnLaneRoadsideExit>(side) ||
                        EntityManager.HasComponent<TurnLaneDrivewayEnd>(side)) continue;
                    var car = EntityManager.GetComponentData<Game.Net.CarLane>(side);
                    if ((car.m_Flags & CarLaneFlags.SideConnection) == 0 || !SupportsCars(side) ||
                        (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue))
                        continue;
                    if (!EntityManager.Exists(edge) ||
                        !EntityManager.HasComponent<Game.Net.Edge>(edge)) continue;
                    var path = EntityManager.GetComponentData<Lane>(side);
                    bool departing = path.m_EndNode.GetOwnerIndex() == edge.Index;
                    if ((path.m_StartNode.GetOwnerIndex() == edge.Index) == departing ||
                        EntityManager.HasComponent<SlaveLane>(side)) continue;
                    var curve = EntityManager.GetComponentData<Curve>(side).m_Bezier;
                    PathNode property = departing ? path.m_StartNode : path.m_EndNode;
                    var candidate = new SideAccess(edge, side, property,
                        MathUtils.Position(curve, departing ? 1f : 0f),
                        MathUtils.Position(curve, departing ? 0f : 1f), departing);
                    int targetIndex = property.GetOwnerIndex();
                    if (targetIndex > 0) accessNodes.Add(targetIndex);
                    if (!sidesByTarget.TryGetValue(targetIndex, out List<SideAccess> list))
                        sidesByTarget.Add(targetIndex, list = new List<SideAccess>());
                    list.Add(candidate);
                }
            }
            IndexBuildingSides(sidesByTarget);
            using (var lanes = parkingLanes.ToEntityArray(Allocator.Temp))
                foreach (Entity parking in lanes)
                {
                    var access = EntityManager.GetComponentData<LaneConnection>(parking);
                    Entity roadLane = access.m_StartLane;
                    if (!TryParkingSource(roadLane, out var roadOwner, out var direct, out var sourcePath))
                        continue;
                    parkingLinks[parking] = new ParkingLink(EntityManager, parking, access, roadOwner, sourcePath);
                    if (!EntityManager.HasComponent<Game.Net.CarLane>(roadLane) ||
                        !EntityManager.HasComponent<Curve>(roadLane) || !SupportsCars(roadLane) ||
                        !IsBuildingOwned(EntityManager.GetComponentData<Owner>(parking).m_Owner)) continue;
                    var road = EntityManager.GetComponentData<Game.Net.CarLane>(roadLane);
                    if ((road.m_Flags & (CarLaneFlags.Twoway | CarLaneFlags.Forbidden |
                        CarLaneFlags.SideConnection)) != 0) continue;
                    if (direct)
                    {
                        var roadCurve = EntityManager.GetComponentData<Curve>(roadLane).m_Bezier;
                        AddParkingAccess(roadOwner, parking, Entity.Null,
                            MathUtils.Position(roadCurve,
                                math.clamp(access.m_StartPosition, 0f, 1f)), 0f);
                        continue;
                    }
                    var parkingCurve = EntityManager.GetComponentData<Curve>(parking).m_Bezier;
                    float3 parkingStart = MathUtils.Position(parkingCurve, 0f);
                    foreach (PathNode node in new[] { sourcePath.m_StartNode,
                        sourcePath.m_MiddleNode, sourcePath.m_EndNode })
                    {
                        if (!sidesByTarget.TryGetValue(node.GetOwnerIndex(),
                            out List<SideAccess> candidates)) continue;
                        foreach (var side in candidates)
                            if (!side.Departing && side.Target.OwnerEquals(node))
                            {
                                float distance = math.distance(side.TargetPoint, parkingStart);
                                if (distance < 40f)
                                    AddParkingAccess(side.Edge, parking, side.Lane,
                                        side.RoadPoint, distance);
                            }
                    }
                }
            // A parking stall can establish ownership even when the internal
            // approach lane itself has no building in its owner chain.
            foreach (var group in parkingByEdge)
                foreach (var access in group.Value)
                    if (access.Side != Entity.Null) AddBuildingSide(group.Key, access.Side);
            if (graphRetryFrames == 0)
            {
                int count = 0;
                foreach (var group in parkingByEdge.Values) count += group.Count;
                int sides = 0;
                foreach (var group in buildingSidesByEdge.Values) sides += group.Count;
                if (count != lastIndexedParkingCount || sides != lastIndexedSideCount)
                {
                    Mod.Log.Info($"[TURN-LANE] Across {centerEdges.Count} shared road edges: {count} parking accesses, {sides} building connectors in both directions.");
                    lastIndexedParkingCount = count;
                    lastIndexedSideCount = sides;
                }
            }
        }

        private void AddBuildingSide(Entity edge, Entity side)
        {
            if (!buildingSidesByEdge.TryGetValue(edge, out List<Entity> list))
                buildingSidesByEdge.Add(edge, list = new List<Entity>());
            if (!list.Contains(side)) list.Add(side);
        }

        private void IndexBuildingSides(Dictionary<int, List<SideAccess>> sidesByTarget)
        {
            if (sidesByTarget.Count == 0) return;
            // Only walk an ownership chain if a lane actually touches a candidate
            // node. Resolve each target once, regardless of the number of stalls.
            var pending = new HashSet<int>(sidesByTarget.Keys);
            pending.RemoveWhere(index => index <= 0);
            buildingOwnedLanes.CompleteDependency();
            var laneType = GetComponentTypeHandle<Lane>(true);
            var ownerType = GetComponentTypeHandle<Owner>(true);
            using (var chunks = buildingOwnedLanes.ToArchetypeChunkArray(Allocator.Temp))
            foreach (var chunk in chunks)
            {
                var lanes = chunk.GetNativeArray(ref laneType);
                var owners = chunk.GetNativeArray(ref ownerType);
                for (int i = 0; i < lanes.Length; i++)
                {
                    if (pending.Count == 0) return;
                    var path = lanes[i];
                    int a = path.m_StartNode.GetOwnerIndex();
                    int b = path.m_MiddleNode.GetOwnerIndex();
                    int c = path.m_EndNode.GetOwnerIndex();
                    if (!pending.Contains(a) && !pending.Contains(b) && !pending.Contains(c)) continue;
                    if (!IsBuildingOwned(owners[i].m_Owner)) continue;
                    Resolve(a);
                    Resolve(b);
                    Resolve(c);
                }
            }

            void Resolve(int index)
            {
                if (!pending.Remove(index)) return;
                foreach (var side in sidesByTarget[index])
                {
                    AddBuildingSide(side.Edge, side.Lane);
                }
            }
        }

        internal bool IsBuildingOwned(Entity owner)
        {
            int depth = 0;
            while (EntityManager.Exists(owner) &&
                !EntityManager.HasComponent<Game.Buildings.Building>(owner) &&
                EntityManager.HasComponent<Owner>(owner) && depth++ < 8)
                owner = EntityManager.GetComponentData<Owner>(owner).m_Owner;
            return EntityManager.Exists(owner) &&
                EntityManager.HasComponent<Game.Buildings.Building>(owner);
        }

        private void AddParkingAccess(Entity edge, Entity parking, Entity side,
            float3 roadPoint, float distanceToParking)
        {
            if (!parkingByEdge.TryGetValue(edge, out List<ParkingAccess> list))
                parkingByEdge.Add(edge, list = new List<ParkingAccess>());
            for (int i = 0; i < list.Count; i++)
                if (list[i].Parking == parking)
                {
                    if (distanceToParking < list[i].DistanceToParking)
                        list[i] = new ParkingAccess(parking, side, roadPoint,
                            distanceToParking);
                    return;
                }
            list.Add(new ParkingAccess(parking, side, roadPoint,
                distanceToParking));
        }
    }
}
