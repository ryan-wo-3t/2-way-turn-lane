using System;
using System.Collections.Generic;
using Game;
using Game.Prefabs;
using RoadBuilder.Domain.Components.Prefabs;
using RoadBuilder.Domain.Enums;
using RoadBuilder.Systems;
using UnityEngine;

namespace Twtl.Mod.RoadBuilderIntegration
{
    /// <summary>
    /// Registers the shared Road Builder lane. The zero-width, non-road lane
    /// prevents the game from merging its bidirectional path edge into an
    /// adjacent one-way master lane. Legacy names/IDs keep Bonham loadable.
    /// </summary>
    public partial class TurnLanePrefabSystem : GameSystemBase
    {
        public const string PrefabName = "TWTL VIRTUAL-LANE GRAPH TEST 3m";
        private const string NativeSectionName = "Invisible Car Twoway Section 3";
        private const string NativeLaneName = "Invisible Car Twoway Lane 3";
        private const string VirtualLaneName = "TWTL ZERO-WIDTH NON-ROAD LANE GRAPH TEST";
        private const string VirtualPieceName = "TWTL ZERO-WIDTH NON-ROAD PIECE GRAPH TEST";
        private const string SideLaneName = "Car Drive Section 3";
        public const string DisplayName = "Two-Way Turn Lane (TWTL)";
        internal static string Icon = "coui://roadbuildericons/RB_ArrowBoth.svg";
        private bool registered;
        private bool failed;

        protected override void OnUpdate()
        {
            if (failed || registered) return;
            var catalogue = World.GetExistingSystemManaged<RoadBuilderGenerationDataSystem>();
            // Register during section discovery. Waiting for the finished road
            // catalogue lets Road Builder import saved roads without the lane.
            if (catalogue == null ||
                !catalogue.NetSections.TryGetValue(NativeSectionName, out var native) ||
                !catalogue.NetSections.TryGetValue(SideLaneName, out var drive) ||
                !catalogue.NetLanes.TryGetValue(NativeLaneName, out var expectedLane)) return;

            try
            {
                if ((native.m_SubSections?.Length ?? 0) != 0 ||
                    native.m_Pieces == null || native.m_Pieces.Length == 0)
                    throw new InvalidOperationException("Native center section has nested sections or no pieces.");
                int lanePieces = 0;
                foreach (var info in native.m_Pieces)
                {
                    var piece = info.m_Piece;
                    if (piece == null) throw new InvalidOperationException("Native center piece is missing.");
                    if (!piece.TryGet<NetPieceLanes>(out var lanes)) continue;
                    if (lanes.m_Lanes == null || lanes.m_Lanes.Length != 1 ||
                        lanes.m_Lanes[0].m_Lane != expectedLane)
                        throw new InvalidOperationException("Native center piece has an unexpected lane.");
                    lanePieces++;
                }
                if (lanePieces == 0 || !expectedLane.TryGet<CarLane>(out var car) ||
                    !car.m_Twoway || Math.Abs(car.m_Width - 3f) > 0.01f)
                    throw new InvalidOperationException("Native center is not the verified 3 m two-way lane.");
                if ((drive.m_SubSections?.Length ?? 0) != 0 ||
                    drive.m_Pieces == null || drive.m_Pieces.Length == 0)
                    throw new InvalidOperationException("Native asphalt section has unexpected pieces.");

                var prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
                var virtualLane = ScriptableObject.CreateInstance<NetLanePrefab>();
                virtualLane.name = VirtualLaneName;
                // No CarLane, TrackLane, PedestrianLane, ParkingLane or pathfind
                // component. Installed NetInitializeSystem gives this lane no
                // Road flag or drivable path edge.
                if (!prefabSystem.AddPrefab(virtualLane))
                    throw new InvalidOperationException("PrefabSystem rejected shared-lane separator.");

                var virtualPiece = ScriptableObject.CreateInstance<NetPiecePrefab>();
                virtualPiece.name = VirtualPieceName;
                virtualPiece.m_Width = 0f;
                virtualPiece.AddOrGetComponent<NetPieceLanes>().m_Lanes = new[]
                {
                    new NetLaneInfo { m_Lane = virtualLane }
                };
                if (!prefabSystem.AddPrefab(virtualPiece))
                    throw new InvalidOperationException("PrefabSystem rejected shared-lane separator piece.");

                var section = ScriptableObject.CreateInstance<NetSectionPrefab>();
                section.name = PrefabName;
                section.m_SubSections = Array.Empty<NetSubSectionInfo>();
                section.m_Pieces = new NetPieceInfo[native.m_Pieces.Length +
                    drive.m_Pieces.Length + 1];
                Array.Copy(native.m_Pieces, section.m_Pieces, native.m_Pieces.Length);
                for (int i = 0; i < drive.m_Pieces.Length; i++)
                {
                    NetPieceInfo surface = drive.m_Pieces[i];
                    if (surface.m_Piece == null)
                        throw new InvalidOperationException("Native asphalt piece is missing.");
                    var visual = surface.m_Piece.Clone("TWTL CENTER ASPHALT " + i)
                        as NetPiecePrefab;
                    if (visual == null)
                        throw new InvalidOperationException("Native asphalt piece could not be cloned.");
                    // The native two-way section already owns gameplay. A
                    // surface clone must not add lanes or inherit props.
                    for (int j = visual.components.Count - 1; j >= 0; j--)
                        if (visual.components[j] is NetPieceLanes ||
                            visual.components[j] is NetPieceObjects ||
                            visual.components[j] is PlaceableNetPiece)
                            visual.components.RemoveAt(j);
                    if (!prefabSystem.AddPrefab(visual))
                        throw new InvalidOperationException("PrefabSystem rejected center asphalt.");
                    section.m_Pieces[native.m_Pieces.Length + i] = new NetPieceInfo
                    {
                        m_Piece = visual,
                        m_Offset = surface.m_Offset,
                        m_RequireAll = surface.m_RequireAll,
                        m_RequireAny = surface.m_RequireAny,
                        m_RequireNone = surface.m_RequireNone
                    };
                }
                section.m_Pieces[section.m_Pieces.Length - 1] = new NetPieceInfo
                {
                    m_Piece = virtualPiece,
                    m_RequireAll = Array.Empty<NetPieceRequirements>(),
                    m_RequireAny = Array.Empty<NetPieceRequirements>(),
                    m_RequireNone = Array.Empty<NetPieceRequirements>()
                };
                var laneInfo = section.AddOrGetComponent<RoadBuilderLaneInfo>();
                laneInfo.RequireAll = RoadCategory.Road;
                laneInfo.RequireAny = RoadCategory.Road;
                laneInfo.RequireNone = RoadCategory.NonRoad;
                laneInfo.NoDirection = true;
                laneInfo.GroundTexture = LaneGroundType.Asphalt;
                laneInfo.FrontThumbnail = laneInfo.BackThumbnail = Icon;
                laneInfo.LaneThumbnails = new[] { "coui://roadbuildericons/Thumb_CarLane.svg" };
                section.AddOrGetComponent<UIObject>().m_Icon = Icon;
                if (!prefabSystem.AddPrefab(section))
                    throw new InvalidOperationException("PrefabSystem rejected the shared turn lane.");
                registered = true;
                Mod.Log.Info($"Registered Road Builder shared center as {DisplayName} (3 m).");
            }
            catch (Exception error)
            {
                failed = true;
                Mod.Log.Error(error, "Shared turn-lane section registration refused.");
            }
        }

        // Road Builder uses the asset name as its persistent section key.
        // Localize it in the palette without invalidating existing road files.
        internal sealed class LaneNames : Colossal.IDictionarySource
        {
            public IEnumerable<KeyValuePair<string, string>> ReadEntries(
                IList<Colossal.IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
            {
                yield return new KeyValuePair<string, string>("Assets.NAME[" + PrefabName + "]", DisplayName);
                yield return new KeyValuePair<string, string>("Assets.DESCRIPTION[" + PrefabName + "]",
                    "Place one 3 m shared turn lane between opposing car lanes. Keep the approaches clear of medians and barriers.");
            }

            public void Unload() { }
        }
    }
}
