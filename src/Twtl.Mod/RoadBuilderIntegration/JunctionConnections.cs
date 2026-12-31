using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Twtl.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLanePathSystem
    {
        private struct JunctionGateResult
        {
            public int Closed;
            public bool StartTurnExit;
            public bool EndTurnExit;
        }

        private void AddConnectorEnd(Game.Net.Edge road, Entity owner, PathNode endpoint, float position)
        {
            // Traffic keys a lane end by its low byte and its owning road.
            // An interior split of an edge has no intersection handle.
            if (position != 0 && position != 1) return;
            connectorEnds.Add((position == 0 ? road.m_Start : road.m_End, owner,
                endpoint.GetLaneIndex() & 255));
        }

        private JunctionGateResult GateJunctionConnections(Entity centerEntity, HashSet<Entity> visited)
        {
            var result = new JunctionGateResult();
            Entity owner = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            if (!EntityManager.HasComponent<Game.Net.Edge>(owner) ||
                !EntityManager.HasComponent<Lane>(centerEntity)) return result;
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(owner);
            var center = EntityManager.GetComponentData<Lane>(centerEntity);
            GateNode(edge.m_Start, center, visited, ref result);
            if (edge.m_End != edge.m_Start) GateNode(edge.m_End, center, visited, ref result);
            return result;
        }

        private void GateNode(Entity node, Lane center, HashSet<Entity> visited, ref JunctionGateResult result)
        {
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node)) return;
            // Adding a path refresh marker can invalidate the live sublane buffer.
            using var subLanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true)
                .ToNativeArray(Allocator.Temp);
            for (int i = 0; i < subLanes.Length; i++)
            {
                Entity connector = subLanes[i].m_SubLane;
                if (!EntityManager.Exists(connector) ||
                    !EntityManager.HasComponent<NodeLane>(connector) ||
                    !EntityManager.HasComponent<Lane>(connector) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(connector) ||
                    EntityManager.HasComponent<TurnLaneExit>(connector) ||
                    EntityManager.HasComponent<Deleted>(connector) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(connector)) continue;
                var path = EntityManager.GetComponentData<Lane>(connector);
                bool fromStart = path.m_StartNode.Equals(center.m_StartNode);
                bool fromEnd = path.m_StartNode.Equals(center.m_EndNode);
                bool incomingHere = path.m_EndNode.Equals(center.m_StartNode) ||
                    path.m_EndNode.Equals(center.m_EndNode);
                if ((!fromStart && !fromEnd && !incomingHere) || !visited.Add(connector)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(connector);
                bool incoming = centerEndpoints.Contains(path.m_EndNode);
                if (SupportsCars(connector) && TransitCut.AllowsJunctionExit(fromStart || fromEnd, incoming,
                    (car.m_Flags & CarLaneFlags.Twoway) != 0,
                    IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic)))
                {
                    ExcludeBicycles(connector);
                    OpenTurnExit(connector);
                    result.StartTurnExit |= fromStart;
                    result.EndTurnExit |= fromEnd;
                    continue;
                }
                if (CloseLane(connector, incoming))
                {
                    result.Closed++;
                    routeClosures.CloseTurn(connector);
                }
            }
        }

        private bool EnsureEntry(Entity centerEntity, bool atStart, bool bothEnds)
        {
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float approach = (float)options.TransitionLength;
            if (centerCurve.m_Length < (bothEnds ? 2f * approach + 10f : approach + 15f))
                return false;
            Entity edge = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity source = FindInnerApproach(edge, centerEntity, atStart, approach);
            if (source == Entity.Null) return false;

            var sourceCurve = EntityManager.GetComponentData<Curve>(source);
            float sourcePosition = math.clamp(1f - approach / sourceCurve.m_Length, 0.05f, 0.95f);
            Entity inside = InsideStreetLane(edge, source, centerCurve, sourcePosition);
            if (inside != Entity.Null) sourceCurve = EntityManager.GetComponentData<Curve>(inside);
            else if (EntityManager.HasComponent<MasterLane>(source)) return false;
            float centerPosition = atStart
                ? 0.6f * approach / centerCurve.m_Length
                : 1f - 0.6f * approach / centerCurve.m_Length;
            float3 from = MathUtils.Position(sourceCurve.m_Bezier, sourcePosition);
            float3 to = MathUtils.Position(centerCurve.m_Bezier, centerPosition);
            float3 fromTangent = math.normalizesafe(MathUtils.Tangent(sourceCurve.m_Bezier, sourcePosition));
            float3 toTangent = math.normalizesafe(MathUtils.Tangent(centerCurve.m_Bezier, centerPosition)) *
                (atStart ? -1f : 1f);
            if (math.lengthsq(fromTangent) < 0.5f || math.lengthsq(toTangent) < 0.5f ||
                math.distance(from, to) > 25f) return false;

            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            var sourcePath = EntityManager.GetComponentData<Lane>(source);
            var curve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(from, fromTangent, -toTangent, to)
            };
            curve.m_Length = MathUtils.Length(curve.m_Bezier);
            if (curve.m_Length < 5f || curve.m_Length > 35f) return false;

            var key = (centerEntity, atStart);
            var connectorData = new TurnLaneEntry
            {
                InsideLane = inside,
                Center = centerEntity,
                Source = source,
                Edge = edge,
                AtStart = atStart
            };
            if (!knownEntries.TryGetValue(key, out Entity entry) ||
                !EntityManager.Exists(entry) || EntityManager.HasComponent<Deleted>(entry))
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(centerEntity);
                entry = CreateConnector(knownEntries, key, edge, prefab, connectorData);
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneEntry>(entry);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, entry);
                EntityManager.SetComponentData(entry, connectorData);
            }

            EntityManager.SetComponentData(entry, new Lane
            {
                m_StartNode = new PathNode(sourcePath.m_MiddleNode, sourcePosition),
                m_MiddleNode = new PathNode(entry, (ushort)0),
                m_EndNode = new PathNode(centerPath.m_MiddleNode, centerPosition)
            });
            EntityManager.SetComponentData(entry, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(entry);
            car.m_Flags = CarLaneFlags.ForbidPassing | CarLaneFlags.Unsafe | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = (float)options.SpeedLimit;
            car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = EntityManager.GetComponentData<Game.Net.CarLane>(source)
                .m_CarriagewayGroup;
            EntityManager.SetComponentData(entry, car);
            SetLaneConnection(entry, source, sourcePosition,
                centerEntity, centerPosition);
            MarkPathChanged(entry);
            EnsureSubLane(edge, entry, centerEntity);
            wantedEntries.Add(key);
            return true;
        }

        // A gap beside a driveway is useless if this physical lane ends in
        // a turn-only pocket. Check the actual outgoing node connections.
        internal bool TryThroughExit(Entity lane, out Entity crossing, out Entity nextLane)
        {
            crossing = nextLane = Entity.Null;
            if (!StreetLane(lane) || EntityManager.HasComponent<MasterLane>(lane) ||
                !EntityManager.HasComponent<Owner>(lane) ||
                (EntityManager.GetComponentData<Game.Net.CarLane>(lane).m_Flags & CarLaneFlags.PublicOnly) != 0)
                return false;
            var edge = EntityManager.GetComponentData<Owner>(lane).m_Owner;
            if (!EntityManager.HasComponent<Game.Net.Edge>(edge)) return false;
            Entity node = JunctionNode(lane, edge, false);
            if (!EntityManager.HasBuffer<Game.Net.SubLane>(node) ||
                !EntityManager.HasBuffer<ConnectedEdge>(node)) return false;
            var end = EntityManager.GetComponentData<Lane>(lane).m_EndNode;
            const CarLaneFlags excluded = CarLaneFlags.Forbidden | CarLaneFlags.PublicOnly |
                CarLaneFlags.Unsafe | CarLaneFlags.SideConnection | CarLaneFlags.Roundabout;
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(node, true))
            {
                Entity exit = item.m_SubLane;
                if (!EntityManager.HasComponent<NodeLane>(exit) || !EntityManager.HasComponent<Lane>(exit) ||
                    !EntityManager.GetComponentData<Lane>(exit).m_StartNode.Equals(end) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(exit) || !EntityManager.HasComponent<Curve>(exit) ||
                    EntityManager.HasComponent<MasterLane>(exit) ||
                    EntityManager.HasComponent<Deleted>(exit) || EntityManager.HasComponent<Game.Tools.Temp>(exit) ||
                    !SupportsCars(exit)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
                if ((car.m_Flags & (excluded | CarLaneFlags.Forward)) != CarLaneFlags.Forward ||
                    car.m_BlockageStart <= car.m_BlockageEnd) continue;
                var destination = EntityManager.GetComponentData<Lane>(exit).m_EndNode;
                foreach (var link in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                {
                    Entity onward = link.m_Edge;
                    if (onward == edge || onward.Index != destination.GetOwnerIndex() ||
                        !EntityManager.HasBuffer<Game.Net.SubLane>(onward) ||
                        EntityManager.HasComponent<Deleted>(onward) || EntityManager.HasComponent<Game.Tools.Temp>(onward))
                        continue;
                    nextLane = FindReceivingLane(onward, destination);
                    if (nextLane == Entity.Null) continue;
                    crossing = exit;
                    return true;
                }
            }
            return false;
        }

        private Entity FindReceivingLane(Entity edge, PathNode start)
        {
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(edge, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.HasComponent<Lane>(lane) ||
                    !EntityManager.GetComponentData<Lane>(lane).m_StartNode.Equals(start) ||
                    EntityManager.HasComponent<MasterLane>(lane) || ContainsCenter(lane) ||
                    !StreetLane(lane) || !PublicRoad(lane)) continue;
                var road = EntityManager.GetComponentData<Game.Net.CarLane>(lane);
                if ((road.m_Flags & CarLaneFlags.PublicOnly) == 0 &&
                    road.m_BlockageStart > road.m_BlockageEnd) return lane;
            }
            return Entity.Null;
        }

        private Entity JunctionNode(Entity lane, Entity owner, bool atStart)
        {
            var delta = EntityManager.GetComponentData<EdgeLane>(lane).m_EdgeDelta;
            var edge = EntityManager.GetComponentData<Game.Net.Edge>(owner);
            int end = TransitCut.JunctionEnd(delta.x, delta.y, atStart);
            return end == 0 ? edge.m_Start : end == 1 ? edge.m_End : Entity.Null;
        }

        private bool EnsureMissingExits(Entity centerEntity, bool atStart)
        {
            Entity edgeEntity = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity node = JunctionNode(centerEntity, edgeEntity, atStart);
            if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<Game.Net.SubLane>(node))
                return false;
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity).m_Bezier;
            // An explicit disconnect is intentional. Do not recreate it from
            // the ordinary lane's left turn on the following graph update.
            var endpoint = atStart ? centerPath.m_StartNode : centerPath.m_EndNode;
            try
            {
                if (traffic?.HasOverride(node, edgeEntity, endpoint.GetLaneIndex() & 255) == true)
                    return false;
            }
            catch (Exception error)
            {
                DisableTrafficBridge(error);
                return false;
            }
            Entity source = FindInnerApproach(edgeEntity, centerEntity, atStart,
                (float)options.TransitionLength);
            if (source == Entity.Null) return false;
            PathNode sourceEnd = EntityManager.GetComponentData<Lane>(source).m_EndNode;
            float3 from = MathUtils.Position(centerCurve, atStart ? 0f : 1f);
            float3 fromTangent = math.normalizesafe(MathUtils.Tangent(centerCurve,
                atStart ? 0f : 1f)) * (atStart ? -1f : 1f);
            if (math.lengthsq(fromTangent) < 0.5f) return false;

            // Creating connectors invalidates live buffers. Keep the original turns
            // so every permitted destination retains its native priority.
            bool created = false;
            using var turns = EntityManager.GetBuffer<Game.Net.SubLane>(node, true).ToNativeArray(Allocator.Temp);
            foreach (var turn in turns)
            {
                Entity original = turn.m_SubLane;
                if (!EntityManager.Exists(original) ||
                    !EntityManager.HasComponent<NodeLane>(original) ||
                    !EntityManager.HasComponent<Lane>(original) ||
                    !EntityManager.HasComponent<Curve>(original) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(original) ||
                    !EntityManager.HasComponent<PrefabRef>(original) ||
                    EntityManager.HasComponent<TurnLaneExit>(original) ||
                    EntityManager.HasComponent<Deleted>(original)) continue;
                var path = EntityManager.GetComponentData<Lane>(original);
                if (path.m_StartNode.Equals(atStart ? centerPath.m_StartNode : centerPath.m_EndNode))
                    continue;
                // Do not synthesize a replacement turn that would simply
                // hand traffic to the next shared center road piece.
                if (centerEndpoints.Contains(path.m_EndNode)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(original);
                if (!SupportsCars(original) || !IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                    continue;
                if (EntityManager.HasComponent<TurnLaneDirectGate>(original))
                    car.m_Flags &= ~CarLaneFlags.Forbidden;
                else if ((car.m_Flags & CarLaneFlags.Forbidden) != 0 ||
                    (car.m_BlockageStart == 0 && car.m_BlockageEnd == byte.MaxValue)) continue;
                var originalCurve = EntityManager.GetComponentData<Curve>(original).m_Bezier;
                // A native permitted turn is the authority for this junction.
                // Its own start geometry identifies the matching approach even
                // when Road Builder splits or offsets the ordinary edge lane.
                float2 approach = math.normalizesafe(MathUtils.Tangent(originalCurve, 0f).xz);
                float2 travel = math.normalizesafe(fromTangent.xz);
                float2 offset = MathUtils.Position(originalCurve, 0f).xz - from.xz;
                float side = travel.x * offset.y - travel.y * offset.x;
                bool sameApproach = path.m_StartNode.Equals(sourceEnd);
                if (math.length(offset) > 40f ||
                    (!sameApproach &&
                     ((cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f) ||
                      math.dot(travel, approach) < 0.5f)))
                    continue;
                float3 to = MathUtils.Position(originalCurve, 1f);
                float3 toTangent = math.normalizesafe(MathUtils.Tangent(originalCurve, 1f));
                if (math.distance(from, to) > 60f || math.lengthsq(toTangent) < 0.5f)
                    continue;
                var curve = new Curve
                {
                    m_Bezier = NetUtils.FitCurve(from, fromTangent, -toTangent, to)
                };
                curve.m_Length = MathUtils.Length(curve.m_Bezier);
                if (curve.m_Length < 5f || curve.m_Length > 80f) continue;

                var key = (centerEntity, original);
                if (!knownExits.TryGetValue(key, out Entity exit) ||
                    !EntityManager.Exists(exit) || EntityManager.HasComponent<Deleted>(exit))
                {
                    exit = CreateConnector(knownExits, key, node, EntityManager.GetComponentData<PrefabRef>(original), new TurnLaneExit
                    {
                        Center = centerEntity,
                        OriginalTurn = original,
                        Node = node
                    });
                }
                EntityManager.SetComponentData(exit, new Lane
                {
                    m_StartNode = atStart ? centerPath.m_StartNode : centerPath.m_EndNode,
                    m_MiddleNode = new PathNode(exit, (ushort)0),
                    m_EndNode = path.m_EndNode
                });
                EntityManager.SetComponentData(exit, curve);
                car.m_Flags |= CarLaneFlags.ForbidBicycles;
                car.m_BlockageStart = byte.MaxValue;
                car.m_BlockageEnd = 0;
                car.m_SpeedLimit = math.min(car.m_SpeedLimit, (float)options.SpeedLimit);
                EntityManager.SetComponentData(exit, car);
                MarkPathChanged(exit);
                EnsureSubLane(node, exit, centerEntity);
                wantedExits.Add(key);
                created = true;
            }
            return created;
        }

        private Entity FindInnerApproach(Entity edge, Entity centerEntity, bool atStart, float approach)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasBuffer<Game.Net.SubLane>(edge))
                return Entity.Null;
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float3 junction = MathUtils.Position(centerCurve.m_Bezier, atStart ? 0f : 1f);
            float3 forward = MathUtils.Tangent(centerCurve.m_Bezier, atStart ? 0f : 1f) *
                (atStart ? -1f : 1f);
            float2 travel = math.normalizesafe(new float2(forward.x, forward.z));
            float best = 7f;
            Entity bestLane = Entity.Null;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
            foreach (var subLane in lanes)
            {
                Entity candidate = subLane.m_SubLane;
                if (candidate == centerEntity || !IsApproachLane(candidate)) continue;
                var curve = EntityManager.GetComponentData<Curve>(candidate);
                if (curve.m_Length < approach + 15f) continue;
                float3 end = MathUtils.Position(curve.m_Bezier, 1f);
                float2 offset = new float2(end.x - junction.x, end.z - junction.z);
                float side = travel.x * offset.y - travel.y * offset.x;
                if (cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f)
                    continue;
                float2 tangent = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, 1f).xz);
                if (math.dot(travel, tangent) < 0.7f) continue;
                float distance = math.length(offset);
                if (distance >= best) continue;
                best = distance;
                bestLane = candidate;
            }
            return bestLane;
        }

        private int GateDirectLeftTurns(Entity centerEntity, bool atStart)
        {
            var key = (centerEntity, atStart);
            if (!knownEntries.TryGetValue(key, out Entity entry)) return 0;
            var queue = World.GetExistingSystemManaged<PathfindQueueSystem>();
            if (queue == null) return 0;
            var graph = queue.GetDataContainer(out var graphHandle);
            graphHandle.Complete();
            if (!graph.GetEdge(entry, out _) || !graph.GetEdge(centerEntity, out _))
            {
                pendingGraph = true;
                return 0;
            }
            Entity source = EntityManager.GetComponentData<TurnLaneEntry>(entry).Source;
            if (!graph.GetEdge(source, out _))
            {
                pendingGraph = true;
                return 0;
            }
            Entity edgeEntity = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            Entity node = JunctionNode(centerEntity, edgeEntity, atStart);
            if (node == Entity.Null || !EntityManager.HasBuffer<Game.Net.SubLane>(node)) return 0;
            PathNode centerEnd = atStart
                ? EntityManager.GetComponentData<Lane>(centerEntity).m_StartNode
                : EntityManager.GetComponentData<Lane>(centerEntity).m_EndNode;
            // The pathfinder uses the master lane. The visible connectors
            // and vehicle navigation can instead refer to its physical lanes.
            var approachEnds = new HashSet<PathNode> { EntityManager.GetComponentData<Lane>(source).m_EndNode };
            if (EntityManager.HasComponent<MasterLane>(source) && EntityManager.HasBuffer<Game.Net.SubLane>(edgeEntity))
                foreach (var sub in EntityManager.GetBuffer<Game.Net.SubLane>(edgeEntity, true))
                {
                    Entity physical = sub.m_SubLane;
                    if (EntityManager.HasComponent<SlaveLane>(physical) && StreetLane(physical) &&
                        SameLane(physical, source))
                        approachEnds.Add(EntityManager.GetComponentData<Lane>(physical).m_EndNode);
                }
            // A Traffic edit to a physical lane also affects its routing
            // master. Never close the entire group underneath a manual turn.
            try
            {
                foreach (var endpoint in approachEnds)
                    if (traffic?.HasOverride(node, edgeEntity, endpoint.GetLaneIndex() & 255) == true)
                        return 0;
            }
            catch (Exception error)
            {
                DisableTrafficBridge(error);
                return 0;
            }
            int closed = 0, matched = 0, verified = 0, alreadyClosed = 0;
            var routeCache = new Dictionary<Entity, bool>();
            bool hasGate = false, hasOtherTurn = false;
            using var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(node, true).ToNativeArray(Allocator.Temp);
            foreach (var subLane in lanes)
            {
                Entity connector = subLane.m_SubLane;
                if (!EntityManager.Exists(connector) ||
                    !EntityManager.HasComponent<NodeLane>(connector) ||
                    !EntityManager.HasComponent<Lane>(connector) ||
                    !EntityManager.HasComponent<Game.Net.CarLane>(connector) ||
                    EntityManager.HasComponent<Deleted>(connector)) continue;
                var path = EntityManager.GetComponentData<Lane>(connector);
                if (centerEndpoints.Contains(path.m_StartNode) || centerEndpoints.Contains(path.m_EndNode) ||
                    EntityManager.HasComponent<Game.Tools.Temp>(connector)) continue;
                var car = EntityManager.GetComponentData<Game.Net.CarLane>(connector);
                if (!SupportsCars(connector) || !IsNativeLeftExit(car.m_Flags, cityConfiguration.leftHandTraffic))
                    continue;
                if (!approachEnds.Contains(path.m_StartNode))
                {
                    // Split road pieces can use a different curve position
                    // for the same endpoint. Keep owner, lane and segment.
                    bool sameLane = false;
                    foreach (var endpoint in approachEnds)
                        if (endpoint.EqualsIgnoreCurvePos(path.m_StartNode)) { sameLane = true; break; }
                    if (!sameLane) continue;
                }
                matched++;
                bool owned = EntityManager.HasComponent<TurnLaneDirectGate>(connector);
                bool forbidden = (car.m_Flags & CarLaneFlags.Forbidden) != 0;
                bool savedClosure = !owned && forbidden && car.m_BlockageStart == 0 &&
                    car.m_BlockageEnd == byte.MaxValue;
                if (!owned && !savedClosure && (forbidden || car.m_BlockageStart <= car.m_BlockageEnd))
                {
                    hasOtherTurn |= !forbidden;
                    continue;
                }
                bool routed = false;
                foreach (var junctionLane in lanes)
                {
                    Entity exit = junctionLane.m_SubLane;
                    if (exit == connector || !EntityManager.Exists(exit) ||
                        !EntityManager.HasComponent<NodeLane>(exit) ||
                        !EntityManager.HasComponent<Lane>(exit) ||
                        !EntityManager.HasComponent<Game.Net.CarLane>(exit) ||
                        EntityManager.HasComponent<Deleted>(exit)) continue;
                    var exitPath = EntityManager.GetComponentData<Lane>(exit);
                    if (!exitPath.m_StartNode.Equals(centerEnd) || centerEndpoints.Contains(exitPath.m_EndNode) ||
                        EntityManager.HasComponent<Game.Tools.Temp>(exit) ||
                        !TransitCut.SameTurnDestination(exitPath.m_EndNode.Equals(path.m_EndNode),
                            edgeEntity.Index, path.m_EndNode.GetOwnerIndex(), exitPath.m_EndNode.GetOwnerIndex()))
                        continue;
                    var exitCar = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
                    if (!SupportsCars(exit) || !IsNativeLeftExit(exitCar.m_Flags, cityConfiguration.leftHandTraffic) ||
                        (exitCar.m_Flags & CarLaneFlags.Forbidden) != 0 ||
                        exitCar.m_BlockageStart <= exitCar.m_BlockageEnd)
                        continue;
                    if (!routeCache.TryGetValue(exit, out bool ready))
                    {
                        ready = RouteThroughCenter(graph, source, entry, centerEntity, exit);
                        routeCache.Add(exit, ready);
                    }
                    routed |= ready;
                    if (routed) break;
                }
                if (!routed)
                {
                    hasOtherTurn = true;
                    pendingGraph = true;
                    continue;
                }
                verified++;
                // Full blockages can survive a save without our ownership
                // marker. Recheck stale routes once, but never claim or undo
                // another mod's closure.
                if (savedClosure)
                {
                    if (observedClosedTurns.Add(connector)) routeClosures.CloseTurn(connector);
                    alreadyClosed++;
                    hasGate = true;
                    continue;
                }
                bool changed = CloseLane(connector, forbid: true);
                if (!changed && !owned) continue;
                wantedDirectGates.Add(connector);
                hasGate = true;
                if (changed)
                {
                    closed++;
                    routeClosures.CloseTurn(connector);
                }
                if (!owned)
                    EntityManager.AddComponentData(connector,
                        new TurnLaneDirectGate { Center = centerEntity });
            }
            if (hasGate && !hasOtherTurn) exclusivePockets.Add(key);
            if (TrafficWindow.Enabled && observedApproaches.Add(entry))
                Mod.Log.Info($"[TWTL-JUNCTION] approachLanes={approachEnds.Count} matched={matched} " +
                    $"verified={verified} alreadyClosed={alreadyClosed} newlyClosed={closed}");
            return closed;
        }
    }
}
