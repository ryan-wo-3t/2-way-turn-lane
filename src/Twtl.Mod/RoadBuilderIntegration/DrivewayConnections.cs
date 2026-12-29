using System.Collections.Generic;
using Colossal.Mathematics;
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
        private readonly struct RoadsideTarget
        {
            public readonly Entity Destination;
            public readonly float3 RoadPoint;
            public readonly float3 BuildingPoint;
            public readonly float3 ExitPoint;
            public readonly float3 ExitTangent;
            public readonly float JoinPosition;
            public readonly PathNode ExitNode;
            public readonly PrefabRef Prefab;
            public readonly ushort CarriagewayGroup;

            public RoadsideTarget(Entity destination, float3 roadPoint,
                float3 buildingPoint, float3 exitPoint, float3 exitTangent,
                float joinPosition, PathNode exitNode, PrefabRef prefab,
                ushort carriagewayGroup)
            {
                Destination = destination;
                RoadPoint = roadPoint;
                BuildingPoint = buildingPoint;
                ExitPoint = exitPoint;
                ExitTangent = exitTangent;
                JoinPosition = joinPosition;
                ExitNode = exitNode;
                Prefab = prefab;
                CarriagewayGroup = carriagewayGroup;
            }
        }

        private int EnsureRoadsideTurns(Entity centerEntity)
        {
            // Join an inbound lane before its shared property node. Joining
            // the node itself can give through traffic a new road shortcut.
            Entity edge = EntityManager.GetComponentData<Owner>(centerEntity).m_Owner;
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            if (centerCurve.m_Length < 25f)
            {
                if (TrafficWindow.Enabled) Observations.TooShort++;
                return 0;
            }
            if (TrafficWindow.Enabled && !parkingByEdge.ContainsKey(edge) &&
                !buildingSidesByEdge.ContainsKey(edge)) Observations.NoAccess++;
            int count = 0;
            if (parkingByEdge.TryGetValue(edge, out List<ParkingAccess> parkingLanesOnEdge))
                foreach (var parkingAccess in parkingLanesOnEdge)
                {
                    Entity parking = parkingAccess.Parking;
                    var access = EntityManager.GetComponentData<LaneConnection>(parking);
                    Entity nativeSource = access.m_StartLane;
                    if (!EntityManager.Exists(nativeSource) ||
                        !EntityManager.HasComponent<Lane>(nativeSource)) continue;
                    var parkingCurve = EntityManager.GetComponentData<Curve>(parking).m_Bezier;
                    var parkingPath = EntityManager.GetComponentData<Lane>(parking);
                    const float parkingJoin = 0.1f;
                    var roadCar = EntityManager.GetComponentData<Game.Net.CarLane>(nativeSource);
                    // Indirect parking uses the directed property connector
                    // indexed below. Do not also create a competing entrance.
                    if (parkingAccess.Side != Entity.Null) continue;
                    var target = new RoadsideTarget(parking, parkingAccess.RoadPoint,
                        MathUtils.Position(parkingCurve, 0.5f),
                        MathUtils.Position(parkingCurve, parkingJoin),
                        math.normalizesafe(MathUtils.Tangent(parkingCurve, parkingJoin)),
                        parkingJoin, new PathNode(parkingPath.m_MiddleNode, parkingJoin),
                        EntityManager.GetComponentData<PrefabRef>(centerEntity),
                        roadCar.m_CarriagewayGroup);
                    if (EnsureRoadsideTurn(centerEntity, edge, centerCurve, target)) count++;
                }
            if (buildingSidesByEdge.TryGetValue(edge, out List<Entity> sides))
            {
                IndexApproaches(edge, centerCurve, sides);
                foreach (Entity side in sides)
                    if (EnsureDirectedDriveway(centerEntity, edge, centerCurve, side)) count++;
            }
            return count;
        }

        private bool EnsureRoadsideTurn(Entity centerEntity, Entity edge,
            Curve centerCurve, RoadsideTarget target)
        {
            float distance = MathUtils.Distance(centerCurve.m_Bezier,
                target.RoadPoint, out float centerExitPosition);
            if (distance > 25f || centerExitPosition < 0.08f ||
                centerExitPosition > 0.92f)
            {
                if (TrafficWindow.Enabled) Observations.Outside++;
                return false;
            }
            float3 centerPoint = MathUtils.Position(centerCurve.m_Bezier, centerExitPosition);
            float2 along = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition).xz);
            float2 aside = target.BuildingPoint.xz - centerPoint.xz;
            if (math.lengthsq(along) < 0.5f || math.length(aside) > 40f)
                return RejectDrivewayGeometry();
            float cross = along.x * aside.y - along.y * aside.x;
            if (math.abs(cross) < 2f) return RejectDrivewayGeometry();
            int direction = (cityConfiguration.leftHandTraffic ? cross < 0f : cross > 0f)
                ? 1 : -1;
            float upstream = (direction > 0 ? centerExitPosition :
                1f - centerExitPosition) * centerCurve.m_Length;
            // Short road pieces cannot fit the full junction approach.
            // Keep at least 12 m, while leaving room before the edge end.
            float approach = math.min(25f,
                math.min((float)options.TransitionLength, upstream * 0.8f));
            if (approach < 12f)
            {
                if (TrafficWindow.Enabled) Observations.TooShort++;
                return false;
            }
            Entity source = FindInnerRoadsideApproach(edge, centerEntity,
                centerExitPosition, direction, approach);
            if (source == Entity.Null)
            {
                if (TrafficWindow.Enabled) Observations.NoSource++;
                return false;
            }
            var sourceCurve = EntityManager.GetComponentData<Curve>(source);
            MathUtils.Distance(sourceCurve.m_Bezier, centerPoint,
                out float sourceAtExit);
            float sourceEntryPosition = sourceAtExit - approach / sourceCurve.m_Length;
            float centerEntryPosition = centerExitPosition -
                direction * 0.6f * approach / centerCurve.m_Length;
            if (sourceEntryPosition < 0.05f || sourceEntryPosition > 0.95f ||
                centerEntryPosition < 0.05f || centerEntryPosition > 0.95f)
                return RejectDrivewayGeometry();

            Entity inside = InsideStreetLane(edge, source, centerCurve, sourceEntryPosition);
            if (inside != Entity.Null) sourceCurve = EntityManager.GetComponentData<Curve>(inside);
            else if (EntityManager.HasComponent<MasterLane>(source)) return RejectDrivewayGeometry();
            float3 from = MathUtils.Position(sourceCurve.m_Bezier, sourceEntryPosition);
            float3 centerEntry = MathUtils.Position(centerCurve.m_Bezier,
                centerEntryPosition);
            float3 fromTangent = math.normalizesafe(
                MathUtils.Tangent(sourceCurve.m_Bezier, sourceEntryPosition));
            float3 entryTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerEntryPosition)) * direction;
            if (math.lengthsq(fromTangent) < 0.5f ||
                math.lengthsq(entryTangent) < 0.5f ||
                math.distance(from, centerEntry) > 30f) return RejectDrivewayGeometry();
            var entryCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(from, fromTangent,
                    -entryTangent, centerEntry)
            };
            entryCurve.m_Length = MathUtils.Length(entryCurve.m_Bezier);
            if (entryCurve.m_Length < 5f || entryCurve.m_Length > 40f) return RejectDrivewayGeometry();

            float3 exitTangent = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerExitPosition)) * direction;
            if (math.lengthsq(target.ExitTangent) < 0.5f ||
                math.distance(centerPoint, target.ExitPoint) > 45f) return RejectDrivewayGeometry();
            var exitCurve = new Curve
            {
                m_Bezier = NetUtils.FitCurve(centerPoint, exitTangent,
                    -target.ExitTangent, target.ExitPoint)
            };
            exitCurve.m_Length = MathUtils.Length(exitCurve.m_Bezier);
            if (exitCurve.m_Length < 3f || exitCurve.m_Length > 60f) return RejectDrivewayGeometry();

            var key = (centerEntity, target.Destination);
            var centerPath = EntityManager.GetComponentData<Lane>(centerEntity);
            Entity entry = EnsureRoadsideEntry(key, edge, source, target.Destination,
                sourceEntryPosition, centerEntryPosition, entryCurve, insideLane: inside);
            Entity exit = EnsureRoadsideExit(key, edge, centerPath,
                centerExitPosition, target, exitCurve);
            if (entry == Entity.Null || exit == Entity.Null) return false;
            wantedRoadside.Add(key);
            drivewaySpans.Add(new Interval(
                math.min(centerEntryPosition, centerExitPosition) * centerCurve.m_Length,
                math.max(centerEntryPosition, centerExitPosition) * centerCurve.m_Length));
            if (TrafficWindow.Enabled) Observations.Connected++;
            return true;
        }

        private bool RejectDrivewayGeometry()
        {
            if (TrafficWindow.Enabled) Observations.Geometry++;
            return false;
        }

        private Entity FindInnerRoadsideApproach(Entity edge, Entity centerEntity,
            float centerPosition, int direction, float approach)
        {
            var centerCurve = EntityManager.GetComponentData<Curve>(centerEntity);
            float3 point = MathUtils.Position(centerCurve.m_Bezier, centerPosition);
            float2 travel = math.normalizesafe(
                MathUtils.Tangent(centerCurve.m_Bezier, centerPosition).xz) * direction;
            float bestDistance = 7f;
            Entity best = Entity.Null;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge, true);
            foreach (var sub in lanes)
            {
                Entity lane = sub.m_SubLane;
                if (lane == centerEntity || !IsApproachLane(lane)) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane);
                if (curve.m_Length < approach + 10f) continue;
                float distance = MathUtils.Distance(curve.m_Bezier, point,
                    out float position);
                if (distance >= bestDistance ||
                    position < approach / curve.m_Length + 0.05f) continue;
                float2 tangent = math.normalizesafe(
                    MathUtils.Tangent(curve.m_Bezier, position).xz);
                if (math.dot(travel, tangent) < 0.7f) continue;
                float3 at = MathUtils.Position(curve.m_Bezier, position);
                float2 offset = at.xz - point.xz;
                float side = travel.x * offset.y - travel.y * offset.x;
                if (cityConfiguration.leftHandTraffic ? side < 0.5f : side > -0.5f)
                    continue;
                best = lane;
                bestDistance = distance;
            }
            return best;
        }

        private Entity EnsureRoadsideEntry((Entity Center, Entity Destination) key, Entity edge, Entity source,
            Entity destination, float sourcePosition,
            float centerPosition, Curve curve, Entity attachedRoad = default, bool departing = false,
            Entity insideLane = default)
        {
            var connectorData = new TurnLaneRoadsideEntry
            {
                InsideLane = insideLane,
                Departing = departing,
                AttachedRoad = attachedRoad,
                Center = key.Center,
                Source = source,
                Destination = destination,
                Edge = edge
            };
            if (!knownRoadsideEntries.TryGetValue(key, out Entity entry) ||
                !EntityManager.Exists(entry) || EntityManager.HasComponent<Deleted>(entry))
            {
                entry = CreateConnector(knownRoadsideEntries, key, edge, EntityManager.GetComponentData<PrefabRef>(key.Center), connectorData);
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneRoadsideEntry>(entry);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, entry);
                EntityManager.SetComponentData(entry, connectorData);
            }
            var sourcePath = EntityManager.GetComponentData<Lane>(source);
            EntityManager.SetComponentData(entry, new Lane
            {
                m_StartNode = departing ? sourcePath.m_EndNode : new PathNode(sourcePath.m_MiddleNode, sourcePosition),
                m_MiddleNode = new PathNode(entry, (ushort)0),
                // A driveway is never a public shortcut to a junction. Only
                // the matched native trip receives the private center step.
                m_EndNode = new PathNode(entry, (ushort)1)
            });
            EntityManager.SetComponentData(entry, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(entry);
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = EntityManager.GetComponentData<Game.Net.CarLane>(source)
                .m_CarriagewayGroup;
            if (departing) car.m_Flags |= CarLaneFlags.Yield;
            EntityManager.SetComponentData(entry, car);
            // A non-null LaneConnection rewrites the corresponding node to
            // a mid-lane connection during the game's graph refresh.
            SetLaneConnection(entry, departing ? Entity.Null : source, sourcePosition,
                Entity.Null, centerPosition);
            MarkPathChanged(entry);
            EnsureSubLane(edge, entry, key.Center);
            return entry;
        }

        private Entity EnsureRoadsideExit((Entity Center, Entity Destination) key, Entity edge,
            Lane centerPath, float centerPosition, RoadsideTarget target, Curve curve, bool departing = false,
            Entity propertyEnd = default, Entity insideLane = default)
        {
            bool created = false;
            var connectorData = new TurnLaneRoadsideExit
            {
                InsideLane = insideLane,
                PropertyEnd = propertyEnd,
                Departing = departing,
                Center = key.Center,
                Destination = key.Destination,
                Edge = edge
            };
            if (!knownRoadsideExits.TryGetValue(key, out Entity exit) ||
                !EntityManager.Exists(exit) || EntityManager.HasComponent<Deleted>(exit))
            {
                exit = CreateConnector(knownRoadsideExits, key, edge, target.Prefab, connectorData);
                created = true;
            }
            else
            {
                var old = EntityManager.GetComponentData<TurnLaneRoadsideExit>(exit);
                if (old.Edge != edge) RemoveFromSubLanes(old.Edge, exit);
                EntityManager.SetComponentData(exit, connectorData);
            }
            EntityManager.SetComponentData(exit, new Lane
            {
                m_StartNode = departing ? new PathNode(exit, (ushort)1) :
                    new PathNode(centerPath.m_MiddleNode, centerPosition),
                m_MiddleNode = new PathNode(exit, (ushort)0),
                m_EndNode = target.ExitNode
            });
            EntityManager.SetComponentData(exit, curve);
            var car = EntityManager.GetComponentData<Game.Net.CarLane>(exit);
            // The native property access lane is already a SideConnection.
            // PathfindJobs rejects two consecutive SingleOnly edges, and
            // PathUtils maps SideConnection to SingleOnly. Keep our crossing
            // unsafe, but let it lead into the native access lane.
            car.m_Flags = CarLaneFlags.Unsafe | CarLaneFlags.ForbidPassing | CarLaneFlags.ForbidBicycles |
                (cityConfiguration.leftHandTraffic ? CarLaneFlags.TurnRight : CarLaneFlags.TurnLeft);
            car.m_SpeedLimit = car.m_DefaultSpeedLimit = (float)options.SpeedLimit;
            car.m_BlockageStart = byte.MaxValue;
            car.m_BlockageEnd = 0;
            car.m_CarriagewayGroup = target.CarriagewayGroup;
            // The two center-facing ends of a departure are private nodes.
            // Only the matched vehicle gets this pair in its future path.
            // Ordinary route searches cannot see a new center-to-road shortcut.
            if (departing)
            {
                car.m_Flags &= ~(CarLaneFlags.TurnLeft | CarLaneFlags.TurnRight);
                car.m_Flags |= CarLaneFlags.Yield | (cityConfiguration.leftHandTraffic
                    ? CarLaneFlags.GentleTurnLeft : CarLaneFlags.GentleTurnRight);
            }
            EntityManager.SetComponentData(exit, car);
            SetLaneConnection(exit, departing ? Entity.Null : key.Center, centerPosition,
                propertyEnd != Entity.Null ? Entity.Null : target.Destination, target.JoinPosition);
            MarkPathChanged(exit);
            EnsureSubLane(edge, exit, key.Center);
            if (created)
                Mod.Log.Info($"[TURN-LANE] Created {(departing ? "driveway merge" : "building left-turn exit")} {exit} from center {key.Center} to {target.Destination}.");
            return exit;
        }
    }
}
