using System;
using System.Collections.Generic;
using Game;
using Game.Prefabs;
using RoadBuilder.Domain.Components.Prefabs;
using RoadBuilder.Domain.Enums;
using RoadBuilder.Domain.Prefabs;
using RoadBuilder.Systems;
using RoadBuilder.Utilities;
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
        internal const string WideSection = "TWTL Shared Turn Section 4m";
        internal const string GroupName = "TWTL Shared Turn Lane";
        internal const string WideLane = "TWTL Shared Car Lane 4m";
        private const string WidthOption = "Lane Width";
        internal static bool IsSection(string? name) => name == PrefabName || name == WideSection;
        internal static bool IsCenterLane(string name) => name == NativeLaneName || name == WideLane;
        private const string NativeSectionName = "Invisible Car Twoway Section 3";
        private const string NativeLaneName = "Invisible Car Twoway Lane 3";
        private const string VirtualLaneName = "TWTL ZERO-WIDTH NON-ROAD LANE GRAPH TEST";
        private const string VirtualPieceName = "TWTL ZERO-WIDTH NON-ROAD PIECE GRAPH TEST";
        private const string SideLaneName = "Car Drive Section 3";
        private const string WideSurfaceName = "Highway Drive Section 4";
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
                !catalogue.NetSections.TryGetValue(WideSurfaceName, out var wideDrive) ||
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
                foreach (var surface in new[] { drive, wideDrive })
                    if ((surface.m_SubSections?.Length ?? 0) != 0 ||
                        surface.m_Pieces == null || surface.m_Pieces.Length == 0)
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

                var group = ScriptableObject.CreateInstance<LaneGroupPrefab>();
                group.name = GroupName;
                group.Options = new[]
                {
                    new RoadBuilderLaneOption
                    {
                        Name = WidthOption, Type = LaneOptionType.LaneWidth, DefaultValue = "3m",
                        Options = new[] { new RoadBuilderLaneOptionValue { Value = "3m" },
                            new RoadBuilderLaneOptionValue { Value = "4m" } }
                    }
                };
                SetPresentation(group);
                RegisterSection(false, native, drive, expectedLane, virtualPiece, group, prefabSystem);
                RegisterSection(true, native, wideDrive, expectedLane, virtualPiece, group, prefabSystem);
                if (!prefabSystem.AddPrefab(group))
                    throw new InvalidOperationException("PrefabSystem rejected the TWTL width group.");
                registered = true;
                Mod.Log.Info($"Registered Road Builder shared center as {DisplayName} (3 m and 4 m).");
            }
            catch (Exception error)
            {
                failed = true;
                Mod.Log.Error(error, "Shared turn-lane section registration refused.");
            }
        }

        private static void RegisterSection(bool wide, NetSectionPrefab native, NetSectionPrefab drive,
            NetLanePrefab expectedLane, NetPiecePrefab virtualPiece, LaneGroupPrefab group, PrefabSystem prefabSystem)
        {
            var section = ScriptableObject.CreateInstance<NetSectionPrefab>();
            section.name = wide ? WideSection : PrefabName;
            section.m_SubSections = Array.Empty<NetSubSectionInfo>();
            section.m_Pieces = new NetPieceInfo[native.m_Pieces.Length +
                drive.m_Pieces.Length + 1];
            if (!wide) Array.Copy(native.m_Pieces, section.m_Pieces, native.m_Pieces.Length);
            else
            {
                // Clone the lane and its carriers. Mutating the native prefab would
                // also change existing 3 m roads and other invisible vehicle paths.
                var lane = expectedLane.Clone(WideLane) as NetLanePrefab;
                if (lane == null || !lane.TryGet<CarLane>(out var car) ||
                    !expectedLane.TryGet<CarLane>(out var original) || ReferenceEquals(car, original))
                    throw new InvalidOperationException("Could not isolate the 4 m car lane.");
                car.m_Width = 4f;
                // The original name remains owned by the game's 3 m lane.
                lane.components.RemoveAll(component => component is ObsoleteIdentifiers);
                if (!prefabSystem.AddPrefab(lane))
                    throw new InvalidOperationException("PrefabSystem rejected the wide lane.");
                for (int i = 0; i < native.m_Pieces.Length; i++)
                {
                    var info = native.m_Pieces[i];
                    var piece = info.m_Piece.Clone("TWTL 4m Center Piece " + i) as NetPiecePrefab;
                    if (piece == null) throw new InvalidOperationException("Missing center piece clone.");
                    if (piece.m_Width > 0) piece.m_Width = 4f;
                    if (info.m_Piece.TryGet<NetPieceLanes>(out var source))
                    {
                        var target = piece.AddOrGetComponent<NetPieceLanes>();
                        if (ReferenceEquals(target, source)) throw new InvalidOperationException("Shared lane carrier.");
                        var slot = source.m_Lanes[0];
                        target.m_Lanes = new[] { new NetLaneInfo { m_Lane = lane,
                            m_Position = slot.m_Position, m_FindAnchor = slot.m_FindAnchor } };
                    }
                    if (!prefabSystem.AddPrefab(piece))
                        throw new InvalidOperationException("PrefabSystem rejected a wide lane piece.");
                    section.m_Pieces[i] = WithPiece(info, piece);
                }
            }
            for (int i = 0; i < drive.m_Pieces.Length; i++)
            {
                NetPieceInfo surface = drive.m_Pieces[i];
                if (surface.m_Piece == null)
                    throw new InvalidOperationException("Native asphalt piece is missing.");
                var visual = surface.m_Piece.Clone((wide ? "TWTL 4m ASPHALT " : "TWTL CENTER ASPHALT ") + i)
                    as NetPiecePrefab;
                if (visual == null)
                    throw new InvalidOperationException("Native asphalt piece could not be cloned.");
                // Changing m_Width alone leaves the actual asphalt mesh and
                // its junction transitions at the donor's original width.
                // The native two-way section already owns gameplay. A
                // surface clone must not add lanes or inherit props.
                for (int j = visual.components.Count - 1; j >= 0; j--)
                    if (visual.components[j] is NetPieceLanes ||
                        visual.components[j] is NetPieceObjects ||
                        visual.components[j] is PlaceableNetPiece)
                        visual.components.RemoveAt(j);
                if (!prefabSystem.AddPrefab(visual))
                    throw new InvalidOperationException("PrefabSystem rejected center asphalt.");
                section.m_Pieces[native.m_Pieces.Length + i] = WithPiece(surface, visual);
            }
            section.m_Pieces[section.m_Pieces.Length - 1] = new NetPieceInfo
            {
                m_Piece = virtualPiece,
                m_RequireAll = Array.Empty<NetPieceRequirements>(),
                m_RequireAny = Array.Empty<NetPieceRequirements>(),
                m_RequireNone = Array.Empty<NetPieceRequirements>()
            };
            SetPresentation(section);
            var variant = section.AddOrGetComponent<RoadBuilderLaneGroup>();
            variant.GroupPrefab = group;
            variant.Combination = new[] { new LaneOptionCombination
                { OptionName = WidthOption, Value = wide ? "4m" : "3m" } };
            if (Math.Abs(section.CalculateWidth() - (wide ? 4f : 3f)) > .01f ||
                !prefabSystem.AddPrefab(section))
                throw new InvalidOperationException("Could not register " + section.name);
        }

        private static NetPieceInfo WithPiece(NetPieceInfo from, NetPiecePrefab piece) => new NetPieceInfo
        {
            m_Piece = piece, m_Offset = from.m_Offset, m_RequireAll = from.m_RequireAll,
            m_RequireAny = from.m_RequireAny, m_RequireNone = from.m_RequireNone
        };

        private static void SetPresentation(PrefabBase section)
        {
            var laneInfo = section.AddOrGetComponent<RoadBuilderLaneInfo>();
            laneInfo.RequireAll = RoadCategory.Road;
            laneInfo.RequireAny = RoadCategory.Road;
            laneInfo.RequireNone = RoadCategory.NonRoad;
            laneInfo.NoDirection = true;
            laneInfo.GroundTexture = LaneGroundType.Asphalt;
            laneInfo.FrontThumbnail = laneInfo.BackThumbnail = Icon;
            laneInfo.LaneThumbnails = new[] { "coui://roadbuildericons/Thumb_CarLane.svg" };
            section.AddOrGetComponent<UIObject>().m_Icon = Icon;
        }

        // Road Builder uses the asset name as its persistent section key.
        // Localize it in the palette without invalidating existing road files.
        internal sealed class LaneNames : Colossal.IDictionarySource
        {
            public IEnumerable<KeyValuePair<string, string>> ReadEntries(
                IList<Colossal.IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
            {
                yield return new KeyValuePair<string, string>("Assets.NAME[" + PrefabName + "]", DisplayName);
                yield return new KeyValuePair<string, string>("Assets.NAME[" + WideSection + "]", DisplayName + " 4 m");
                yield return new KeyValuePair<string, string>("Assets.NAME[" + GroupName + "]", DisplayName);
                yield return new KeyValuePair<string, string>("Assets.DESCRIPTION[" + GroupName + "]",
                    "Choose 3 m or 4 m under Lane Width. Place one shared turn lane between opposing car lanes.");
                yield return new KeyValuePair<string, string>("Assets.DESCRIPTION[" + WideSection + "]",
                    "Place one 4 m shared turn lane between opposing car lanes.");
                yield return new KeyValuePair<string, string>("Assets.DESCRIPTION[" + PrefabName + "]",
                    "Place one 3 m shared turn lane between opposing car lanes. Keep the approaches clear of medians and barriers.");
            }

            public void Unload() { }
        }
    }
}
