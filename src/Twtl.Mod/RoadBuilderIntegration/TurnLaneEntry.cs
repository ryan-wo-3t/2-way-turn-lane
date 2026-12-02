using Unity.Entities;

namespace Twtl.Mod.RoadBuilderIntegration
{
    /// <summary>
    /// A generated, short connection from an ordinary inner lane to the
    /// physical shared center. Its endpoints are rebuilt when the road changes.
    /// </summary>
    public struct TurnLaneEntry : IComponentData
    {
        public Entity Center;
        public Entity Source;
        public Entity Edge;
        public bool AtStart;
    }

    /// <summary>Remembers an ordinary turn connector closed by this mod.</summary>
    public struct TurnLaneDirectGate : IComponentData
    {
        public Entity Center;
    }

    /// <summary>A generated exit following an existing legal junction turn.</summary>
    public struct TurnLaneExit : IComponentData
    {
        public Entity Center;
        public Entity OriginalTurn;
        public Entity Node;
    }

    /// <summary>A short approach to a verified building parking entrance.</summary>
    public struct TurnLaneRoadsideEntry : IComponentData
    {
        public Entity Center;
        public Entity Source;
        public Entity Parking;
        public Entity Edge;
    }

    /// <summary>A center-to-property turn ending at a native parking access node.</summary>
    public struct TurnLaneRoadsideExit : IComponentData
    {
        public Entity Center;
        public Entity Parking;
        public Entity Edge;
    }
}
