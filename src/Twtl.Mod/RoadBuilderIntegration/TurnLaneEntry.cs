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
        public Entity InsideLane;
        public Entity Edge;
        public bool AtStart;
    }

    /// <summary>Remembers an ordinary turn connector closed by this mod.</summary>
    public struct TurnLaneDirectGate : IComponentData
    {
        public Entity Center;
    }

    public struct TurnLaneJunctionCut : IComponentData
    {
        public byte First;
        public byte Last;
    }

    /// <summary>A generated exit following an existing legal junction turn.</summary>
    public struct TurnLaneExit : IComponentData
    {
        public Entity Center;
        public Entity OriginalTurn;
        public Entity Node;
    }

    /// <summary>The property end of a turn, sharing the original building node.</summary>
    public struct TurnLaneDrivewayEnd : IComponentData
    {
        public Entity Center;
        public Entity Access;
        public Entity Edge;
        public bool Departing;
    }

    /// <summary>A short approach to a verified building access.</summary>
    public struct TurnLaneRoadsideEntry : IComponentData
    {
        public Entity Center;
        public Entity Source;
        // Destination is the stable native access key in either direction.
        public Entity Destination;
        public Entity Edge;
        public Entity AttachedRoad;
        public Entity InsideLane;
        public bool Departing;
    }

    /// <summary>A center-to-property turn or a merge into a travel lane.</summary>
    public struct TurnLaneRoadsideExit : IComponentData
    {
        public Entity Center;
        public Entity Destination;
        public Entity PropertyEnd;
        public Entity InsideLane;
        public Entity Edge;
        public bool Departing;
    }
}
