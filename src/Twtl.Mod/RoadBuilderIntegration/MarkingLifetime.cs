using Game;
using Game.Tools;
using Unity.Entities;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Stock decals are generated afresh from the road on load. The game
    // serializes entities with PrefabRef, even when their tag is transient.
    internal struct TurnLaneMarking : IComponentData { }

    // Use the serializer's own Temp exclusion only during serialization.
    // Leaving Temp on a live marking would make it part of the road tool.
    public partial class ExcludeMarkingsSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            var markings = GetEntityQuery(ComponentType.ReadOnly<TurnLaneMarking>(),
                ComponentType.Exclude<Temp>());
            EntityManager.AddComponent<Temp>(markings);
        }
    }

    public partial class RestoreMarkingsSystem : GameSystemBase
    {
        protected override void OnUpdate()
        {
            var markings = GetEntityQuery(ComponentType.ReadOnly<TurnLaneMarking>(),
                ComponentType.ReadOnly<Temp>());
            EntityManager.RemoveComponent<Temp>(markings);
        }
    }
}
