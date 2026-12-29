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
        private sealed class PaintedLane
        {
            internal Curve Curve;
            internal Entity Center;
            internal Entity Edge;
            internal float Width;
            internal bool Start, End, LeftHand;
            internal bool StartExclusive, EndExclusive;
            internal readonly Dictionary<Entity, OriginalDecal> Replacements = new Dictionary<Entity, OriginalDecal>();
            internal readonly List<Entity> Marks = new List<Entity>();
        }

        private readonly Dictionary<Entity, PaintedLane> paint = new();
        private readonly Dictionary<Entity, PaintedLane?> pendingPaint = new();
        private readonly Dictionary<string, Entity> markingPrefabs = new Dictionary<string, Entity>();
        private readonly HashSet<Entity> yellowDividers = new HashSet<Entity>();
        private const string YellowLine = "NA Car Center Line - Single Lane";
        private const string WhiteLine = "NA Highway Edge Line";
        private bool paintFailed;

        private void ClearPaint()
        {
            foreach (var lane in paint.Values) RemovePaint(lane);
            paint.Clear();
            pendingPaint.Clear();
            changedPaintEdges.Clear();
            paintReviewDelay = 0;
            yellowDividers.Clear();
            markingPrefabs.Clear();
        }

        private void RemovePaint(PaintedLane item)
        {
            foreach (var pair in item.Replacements) RestoreOriginal(pair.Key, pair.Value);
            item.Replacements.Clear();
            foreach (Entity mark in item.Marks)
                if (EntityManager.HasComponent<TurnLaneMarking>(mark) && !EntityManager.HasComponent<Deleted>(mark))
                    EntityManager.AddComponent<Deleted>(mark);
            item.Marks.Clear();
        }

        internal void RetirePaint(Entity lane)
        {
            if (!paint.TryGetValue(lane, out var item)) return;
            RemovePaint(item);
            paint.Remove(lane);
        }

        private void RefreshPaint()
        {
            if (paintFailed) return;
            // A lane may lose its shared role without being destroyed.
            // Queue those removals with the replacements for Modification5.
            foreach (var lane in paint.Keys)
                if (!centerLanes.Contains(lane)) pendingPaint[lane] = null;

            // Rendering runs later. A second graph refresh can clear the turn decisions
            // for a different road before its markings have been applied.
            foreach (var lane in touchedCenters)
            {
                pendingPaint[lane] = new PaintedLane
                {
                    Center = lane,
                    LeftHand = cityConfiguration.leftHandTraffic,
                    Start = wantedEntries.Contains((lane, true)),
                    End = wantedEntries.Contains((lane, false)),
                    StartExclusive = exclusivePockets.Contains((lane, true)),
                    EndExclusive = exclusivePockets.Contains((lane, false))
                };
            }
            if (pendingPaint.Count != 0) World.GetExistingSystemManaged<TurnArrowSystem>().Schedule(this);
        }

        // Resolve by prefab name once per city. The lane and object archetypes
        // supply the game's own decal materials, curve projection and LOD.
        private void IndexMarkings(PrefabSystem prefabs)
        {
            if (markingPrefabs.Count != 0) return;
            using var query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<PrefabData>() },
                Any = new[] { ComponentType.ReadOnly<SecondaryLaneData>(), ComponentType.ReadOnly<LaneDirectionData>() }
            });
            using var entities = query.ToEntityArray(Allocator.Temp);
            foreach (var entity in entities)
            {
                string name = prefabs.GetPrefabName(entity);
                if (name == YellowLine || name == "NA Car Center Line - Multi Lane" ||
                    name == "NA Highway Center Line" || name == "MGR Yellow Paint EU Car Center Line - Multi Lane" ||
                    name == "MGR Yellow Paint EU Highway Center Line")
                    yellowDividers.Add(entity);
                if (name == YellowLine || name == WhiteLine || name.StartsWith("NA RoadArrow ", StringComparison.Ordinal))
                    markingPrefabs[name] = entity;
            }
            foreach (var name in new[] { YellowLine, WhiteLine, "NA RoadArrow Left90", "NA RoadArrow Right90" })
                if (!markingPrefabs.ContainsKey(name)) throw new InvalidOperationException("Missing marking " + name);
        }

        private void BuildPaint(PaintedLane item)
        {
            var curve = item.Curve;
            float length = curve.m_Length;
            var geometry = EntityManager.GetComponentData<EdgeGeometry>(item.Edge);
            var road = EntityManager.GetComponentData<Composition>(item.Edge).m_Edge;
            var composition = EntityManager.GetComponentData<NetCompositionData>(road);
            foreach (var mark in LanePaint.Plan(length, (float)options.TransitionLength,
                item.Start, item.End, item.LeftHand))
            {
                if (mark.Kind == PaintKind.TurnArrow)
                {
                    float t = (mark.From + mark.To) * .5f / length;
                    float3 direction = MathUtils.Tangent(curve.m_Bezier, t) * math.sign(mark.To - mark.From);
                    var pose = new Game.Objects.Transform(Point(t * length, 0),
                        quaternion.LookRotationSafe(direction, math.up()));
                    AddArrow(item, pose, item.LeftHand ? "Right90" : "Left90");
                    continue;
                }
                float side = mark.LineOffset(item.Width);
                if (mark.Yellow)
                {
                    Line(mark.From, side, mark.To, side, true);
                    continue;
                }

                // Measure from the stop line back toward the shared part.
                float origin = mark.From == 0 ? 0 : length;
                float sign = mark.From == 0 ? 1 : -1;
                float storage = mark.StorageLength;
                float taper = mark.To - mark.From - storage;
                float Station(float t) => origin + sign * (storage + t * taper);
                Line(origin, side, Station(0), side, false);
                float inner = mark.TaperOffset(item.Width, 0);
                Line(origin, inner, Station(0), inner, true);
                if (taper < .2f) continue;
                // Follow the connector with a smooth yellow boundary. The
                // diagonals stop at its edge, out of the turning path.
                for (int i = 0; i < 8; i++)
                {
                    float t = i / 8f, next = (i + 1) / 8f;
                    Line(Station(t), mark.TaperOffset(item.Width, t),
                        Station(next), mark.TaperOffset(item.Width, next), true);
                }
                for (int i = 1; i <= 3; i++)
                {
                    float t = i * .25f;
                    float offset = mark.TaperOffset(item.Width, t);
                    float run = math.min(math.abs(offset + side), (1 - t) * taper);
                    Line(Station(t), offset, Station(t) + sign * run, -side, true);
                }
            }

            float3 Point(float station, float offset)
            {
                float t = math.saturate(station / length);
                var p = MathUtils.Position(curve.m_Bezier, t);
                var tangent = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, t).xz);
                p.xz += new float2(tangent.y, -tangent.x) * offset;
                var pieces = EntityManager.GetBuffer<NetCompositionPiece>(road, true);
                var pieceData = GetComponentLookup<NetPieceData>(true);
                if (NetUtils.TryGetSurfaceHeight(geometry, composition, pieces, ref pieceData, p, out float y)
                    && math.isfinite(y)) p.y = y + .01f;
                return p;
            }

            void Line(float from, float a, float to, float b, bool yellow)
            {
                if (math.abs(to - from) < .1f) return;
                float3 start = Point(from, a), end = Point(to, b);
                float3 Mid(float t) => Point(math.lerp(from, to, t), math.lerp(a, b, t));
                // Interpolate the offset path at thirds, including elevation.
                float3 u = 27 * Mid(1f / 3) - 8 * start - end;
                float3 v = 27 * Mid(2f / 3) - start - 8 * end;
                var path = new Bezier4x3(start, (2 * u - v) / 18, (2 * v - u) / 18, end);
                AddLine(item, markingPrefabs[yellow ? YellowLine : WhiteLine], path);
            }
        }

        private void AddLine(PaintedLane item, Entity prefab, Bezier4x3 path)
        {
            var archetype = EntityManager.GetComponentData<NetLaneArchetypeData>(prefab).m_LaneArchetype;
            var entity = CreateMark(item, prefab, archetype);
            EntityManager.RemoveComponent<Game.Net.SecondaryLane>(entity);
            EntityManager.SetComponentData(entity, new Curve { m_Bezier = path, m_Length = MathUtils.Length(path) });
            EntityManager.AddComponentData(entity, default(Game.Net.Elevation));
            EntityManager.SetComponentData(entity, new Lane
            {
                m_StartNode = new PathNode(new PathNode(entity, (ushort)0), true),
                m_MiddleNode = new PathNode(new PathNode(entity, (ushort)1), true),
                m_EndNode = new PathNode(new PathNode(entity, (ushort)2), true)
            });
        }

        private Entity AddArrow(PaintedLane item, Game.Objects.Transform pose, string name)
        {
            Entity prefab = markingPrefabs["NA RoadArrow " + name];
            var entity = CreateMark(item, prefab, EntityManager.GetComponentData<ObjectData>(prefab).m_Archetype);
            EntityManager.SetComponentData(entity, pose);
            return entity;
        }

        private Entity CreateMark(PaintedLane item, Entity prefab, EntityArchetype archetype)
        {
            var entity = EntityManager.CreateEntity(archetype: archetype);
            EntityManager.AddComponent<TurnLaneMarking>(entity);
            item.Marks.Add(entity);
            EntityManager.SetComponentData(entity, new PrefabRef(prefab));
            // These markings describe one center lane. Edge-owned line
            // decals are treated as replaceable dividers by road paint mods.
            EntityManager.AddComponentData(entity, new Owner(item.Center));
            EntityManager.AddComponent<Created>(entity);
            EntityManager.AddComponent<Updated>(entity);
            EntityManager.AddComponent<BatchesUpdated>(entity);
            return entity;
        }
    }
}
