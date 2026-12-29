using System;
using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace Twtl.Mod.RoadBuilderIntegration
{
    public partial class TurnLanePathSystem
    {
        private void MarkPathChanged(Entity lane)
        {
            if (!EntityManager.HasComponent<Created>(lane) && !EntityManager.HasComponent<Updated>(lane) &&
                !EntityManager.HasComponent<PathfindUpdated>(lane))
                EntityManager.AddComponent<PathfindUpdated>(lane);
        }

        private Entity CreateConnector<T, TKey>(Dictionary<TKey, Entity> index, TKey key,
            Entity owner, PrefabRef prefab, T data) where T : unmanaged, IComponentData where TKey : struct
        {
            Entity lane = EntityManager.CreateEntity(ComponentType.ReadWrite<PrefabRef>(), ComponentType.ReadWrite<Owner>(),
                ComponentType.ReadWrite<NodeLane>(), ComponentType.ReadWrite<Lane>(), ComponentType.ReadWrite<Curve>(),
                ComponentType.ReadWrite<Game.Net.CarLane>(), ComponentType.ReadWrite<T>(), ComponentType.ReadWrite<Created>());
            EntityManager.SetComponentData(lane, prefab);
            EntityManager.SetComponentData(lane, new Owner { m_Owner = owner });
            EntityManager.SetComponentData(lane, data);
            index[key] = lane;
            pendingGraph = true;
            return lane;
        }

        private void IndexExistingConnectors()
        {
            IndexConnectors(generatedEntries, knownEntries, (TurnLaneEntry e) => ((e.Center, e.AtStart), e.Edge));
            IndexConnectors(generatedExits, knownExits, (TurnLaneExit e) => ((e.Center, e.OriginalTurn), e.Node));
            IndexConnectors(generatedRoadsideEntries, knownRoadsideEntries, (TurnLaneRoadsideEntry e) => ((e.Center, e.Destination), e.Edge));
            IndexConnectors(generatedRoadsideExits, knownRoadsideExits, (TurnLaneRoadsideExit e) => ((e.Center, e.Destination), e.Edge));
            IndexConnectors(generatedDrivewayEnds, knownDrivewayEnds, (TurnLaneDrivewayEnd e) => ((e.Center, e.Access), e.Edge));
        }

        private void IndexConnectors<T, TKey>(EntityQuery query, Dictionary<TKey, Entity> index,
            Func<T, (TKey Key, Entity Owner)> identify) where T : unmanaged, IComponentData where TKey : struct
        {
            index.Clear();
            using var lanes = query.ToEntityArray(Allocator.Temp);
            foreach (var lane in lanes)
            {
                var connector = identify(EntityManager.GetComponentData<T>(lane));
                if (index.ContainsKey(connector.Key)) RetireEntry(lane, connector.Owner);
                else index.Add(connector.Key, lane);
            }
        }

        private void RetireUnusedConnectors(bool scannedAll)
        {
            RetireUnused(knownEntries, wantedEntries, scannedAll, (TurnLaneEntry e) => e.Edge);
            RetireUnused(knownExits, wantedExits, scannedAll, (TurnLaneExit e) => e.Node);
            RetireUnused(knownRoadsideEntries, wantedRoadside, scannedAll, (TurnLaneRoadsideEntry e) => e.Edge);
            RetireUnused(knownRoadsideExits, wantedRoadside, scannedAll, (TurnLaneRoadsideExit e) => e.Edge);
            RetireUnused(knownDrivewayEnds, wantedRoadside, scannedAll, (TurnLaneDrivewayEnd e) => e.Edge);
        }

        private void RetireUnused<T, TDetail>(Dictionary<(Entity Center, TDetail Detail), Entity> known,
            HashSet<(Entity Center, TDetail Detail)> wanted, bool scannedAll, Func<T, Entity> owner)
            where T : unmanaged, IComponentData
        {
            foreach (var pair in known)
                if ((scannedAll || touchedCenters.Contains(pair.Key.Center)) &&
                    !wanted.Contains(pair.Key) && EntityManager.Exists(pair.Value))
                    RetireEntry(pair.Value, owner(EntityManager.GetComponentData<T>(pair.Value)));
        }

        private void RestoreUnusedTurnGates(bool scannedAll)
        {
            // A rebuilt or removed approach must give its original junction
            // turns back. Only reverse gates that this mod explicitly owns.
            using (var gates = gatedDirectConnections.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity connector in gates)
                {
                    var gate = EntityManager.GetComponentData<TurnLaneDirectGate>(connector);
                    if ((scannedAll || touchedCenters.Contains(gate.Center)) &&
                        !wantedDirectGates.Contains(connector))
                    {
                        if (EntityManager.HasComponent<Game.Net.CarLane>(connector))
                            ReopenLane(connector, clearForbidden: true);
                        EntityManager.RemoveComponent<TurnLaneDirectGate>(connector);
                    }
                }
            }
        }

        private void EnsureSubLane(Entity edge, Entity entry, Entity center)
        {
            // These connectors are created after the native lane builder.
            // Mirror CarLane.GetArchetypeComponents for a non-master lane.
            // Never replace buffers or reservations on an occupied connector.
            if (!EntityManager.HasBuffer<LaneObject>(entry)) EntityManager.AddBuffer<LaneObject>(entry);
            if (!EntityManager.HasBuffer<LaneOverlap>(entry)) EntityManager.AddBuffer<LaneOverlap>(entry);
            if (!EntityManager.HasComponent<LaneReservation>(entry))
                EntityManager.AddComponentData(entry, default(LaneReservation));
            if (!EntityManager.HasComponent<UpdateFrame>(entry))
                EntityManager.AddSharedComponent(entry, EntityManager.HasComponent<UpdateFrame>(center)
                    ? EntityManager.GetSharedComponent<UpdateFrame>(center) : default);
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge);
            for (int i = 0; i < lanes.Length; i++)
                if (lanes[i].m_SubLane == entry) return;
            lanes.Add(new Game.Net.SubLane { m_SubLane = entry, m_PathMethods = PathMethod.Road });
        }

        private void RemoveFromSubLanes(Entity edge, Entity entry)
        {
            if (!EntityManager.Exists(edge) || !EntityManager.HasBuffer<Game.Net.SubLane>(edge))
                return;
            var lanes = EntityManager.GetBuffer<Game.Net.SubLane>(edge);
            for (int i = lanes.Length - 1; i >= 0; i--)
                if (lanes[i].m_SubLane == entry) lanes.RemoveAt(i);
        }

        private void RetireEntry(Entity entry, Entity edge)
        {
            RemoveFromSubLanes(edge, entry);
            if (EntityManager.Exists(entry) && !EntityManager.HasComponent<Deleted>(entry))
            {
                routeClosures.RemoveConnector(entry);
                EntityManager.AddComponent<Deleted>(entry);
            }
        }
    }
}
