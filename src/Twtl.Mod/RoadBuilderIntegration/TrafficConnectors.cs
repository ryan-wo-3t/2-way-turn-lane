using System;
using System.Collections.Generic;
using System.Reflection;
using Game.Common;
using Unity.Collections;
using Unity.Entities;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Traffic is optional. Bind its ECS types once, without loading a second
    // copy of its assembly or making it a dependency of saved TWTL roads.
    internal abstract class TrafficConnectors : IDisposable
    {
        internal abstract void ExposeSources(HashSet<(Entity Node, Entity Edge, int Index)> endpoints);
        internal abstract bool HasOverride(Entity node, Entity edge, int index);
        public abstract void Dispose();

        internal static TrafficConnectors? TryCreate(EntityManager manager)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = assembly.GetName();
                if (name.Name != "Traffic") continue;
                if (name.Version != new Version(0, 2, 14, 2))
                {
                    Mod.Log.Warn($"Lane Connector integration unavailable for Traffic {name.Version}.");
                    return null;
                }
                const string prefix = "Traffic.Components.LaneConnections.";
                Type Component(string type) => assembly.GetType(prefix + type, true);
                var bridge = typeof(Adapter<,,>).MakeGenericType(Component("Connector"),
                    Component("LaneConnection"), Component("ModifiedLaneConnections"));
                return (TrafficConnectors)Activator.CreateInstance(bridge, manager);
            }
            return null;
        }

        private sealed class Adapter<TPort, TLink, TEdit> : TrafficConnectors
            where TPort : unmanaged, IComponentData
            where TLink : unmanaged, IBufferElementData
            where TEdit : unmanaged, IBufferElementData
        {
            private readonly EntityManager manager;
            private readonly EntityQuery created;
            private readonly FieldInfo node = Field<TPort>("node");
            private readonly FieldInfo edge = Field<TPort>("edge");
            private readonly FieldInfo index = Field<TPort>("laneIndex");
            private readonly FieldInfo role = Field<TPort>("connectorType");
            private readonly FieldInfo vehicles = Field<TPort>("vehicleGroup");
            private readonly FieldInfo editEdge = Field<TEdit>("edgeEntity");
            private readonly FieldInfo editIndex = Field<TEdit>("laneIndex");
            private readonly object twoWay, source, car;

            private static FieldInfo Field<T>(string name) => typeof(T).GetField(name)
                ?? throw new MissingFieldException(typeof(T).Name, name);

            public Adapter(EntityManager manager)
            {
                this.manager = manager;
                twoWay = Enum.Parse(role.FieldType, "TwoWay");
                source = Enum.Parse(role.FieldType, "Source");
                car = Enum.Parse(vehicles.FieldType, "Car");
                created = manager.CreateEntityQuery(ComponentType.ReadWrite<TPort>(),
                    ComponentType.ReadOnly<TLink>(), ComponentType.ReadOnly<Updated>(),
                    ComponentType.Exclude<Deleted>());
                Mod.Log.Info("Traffic Lane Connector support enabled for TWTL exits.");
            }

            public override void Dispose() => created.Dispose();

            internal override bool HasOverride(Entity junction, Entity road, int lane)
            {
                if (!manager.HasBuffer<TEdit>(junction)) return false;
                foreach (var edit in manager.GetBuffer<TEdit>(junction, true))
                    if ((Entity)editEdge.GetValue(edit) == road && (int)editIndex.GetValue(edit) == lane)
                        return true;
                return false;
            }

            internal override void ExposeSources(HashSet<(Entity Node, Entity Edge, int Index)> endpoints)
            {
                if (endpoints.Count == 0 || created.IsEmptyIgnoreFilter) return;
                // Traffic creates two coincident TwoWay handles. Promote only
                // the one carrying outgoing links. Leave the duplicate hidden.
                var chosen = new Dictionary<(Entity, Entity, int), Entity>();
                var active = new HashSet<(Entity, Entity, int)>();
                using var handles = created.ToEntityArray(Allocator.Temp);
                foreach (var handle in handles)
                {
                    object port = manager.GetComponentData<TPort>(handle);
                    var key = ((Entity)node.GetValue(port), (Entity)edge.GetValue(port), (int)index.GetValue(port));
                    if (!endpoints.Contains(key)) continue;
                    object kind = role.GetValue(port);
                    if (source.Equals(kind)) active.Add(key);
                    if (!twoWay.Equals(kind)) continue;
                    if (!chosen.TryGetValue(key, out var previous) ||
                        manager.GetBuffer<TLink>(handle, true).Length > manager.GetBuffer<TLink>(previous, true).Length)
                        chosen[key] = handle;
                }
                foreach (var key in active) chosen.Remove(key);
                foreach (var handle in chosen.Values)
                {
                    object port = manager.GetComponentData<TPort>(handle);
                    role.SetValue(port, source);
                    vehicles.SetValue(port, car);
                    manager.SetComponentData(handle, (TPort)port);
                }
                if (TrafficWindow.Enabled && chosen.Count != 0)
                    Mod.Log.Info($"[TWTL-OBS] Enabled {chosen.Count} outgoing Lane Connector handles.");
            }
        }
    }
}
