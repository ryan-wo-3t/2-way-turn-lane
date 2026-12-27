using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game.Net;
using Game.Rendering;
using RoadBuilder.Utilities;
using Twtl.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // A static surface mesh per center. No colliders, road entities, saved
    // components or per-frame rendering callback. Reuse meshes across refreshes.
    public partial class TurnLanePathSystem
    {
        private sealed class PaintedLane
        {
            internal Curve Curve;
            internal float Width;
            internal bool Start, End, LeftHand, NativeDivider;
            internal Entity StartArrow, EndArrow;
            internal GameObject Root = null!;
            internal Mesh Mesh = null!;
            internal LODGroup Lod = null!;

            internal void Destroy()
            {
                if (Root != null) Object.Destroy(Root);
                if (Mesh != null) Object.Destroy(Mesh);
            }
        }

        private readonly Dictionary<Entity, PaintedLane> paint = new Dictionary<Entity, PaintedLane>();
        private readonly List<Entity> oldPaint = new List<Entity>();
        private Material[]? paints;
        private TurnArrow? arrow, straight;
        private bool arrowChecked;
        private bool paintFailed;
        private int markingLod = -1;
        private float appliedDetail;
        private RenderingSystem? rendering;

        private void ClearPaint()
        {
            foreach (var lane in paint.Values) RemovePaint(lane);
            paint.Clear();
            arrow?.Dispose();
            arrow = null;
            straight?.Dispose();
            straight = null;
            arrowChecked = false;
            markingLod = -1;
            if (paints != null)
                foreach (var material in paints)
                    if (material != null) Object.Destroy(material);
            paints = null;
        }

        private void RefreshPaint()
        {
            if (paintFailed) return;
            try
            {
                oldPaint.Clear();
                foreach (var lane in paint.Keys)
                    if (!centerLanes.Contains(lane)) oldPaint.Add(lane);
                foreach (var lane in oldPaint)
                {
                    RemovePaint(paint[lane]);
                    paint.Remove(lane);
                }
                foreach (var lane in touchedCenters)
                {
                    bool start = wantedEntries.Contains(new EntryKey(lane, true));
                    bool end = wantedEntries.Contains(new EntryKey(lane, false));
                    bool left = cityConfiguration.leftHandTraffic;
                    var curve = EntityManager.GetComponentData<Curve>(lane);
                    var prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(lane);
                    var prefabs = World.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
                    float width = prefabs.TryGetSpecificPrefab<Game.Prefabs.NetLanePrefab>(prefab, out var physical)
                        && physical.name == TurnLanePrefabSystem.WideLane ? 4f : 3f;
                    bool nativeDivider = HasMarkedNeighbors(lane, prefabs);
                    if (markingLod < 0) markingLod = FindMarkingLod(prefabs);
                    if (!arrowChecked)
                    {
                        arrowChecked = true;
                        arrow = TurnArrow.Find(EntityManager, prefabs, left, markingLod);
                        straight = TurnArrow.Find(EntityManager, prefabs, left, markingLod, straight: true);
                    }
                    paint.TryGetValue(lane, out var old);
                    var startArrow = CombinedArrow(lane, curve, width, true, left, old?.StartArrow ?? Entity.Null);
                    var endArrow = CombinedArrow(lane, curve, width, false, left, old?.EndArrow ?? Entity.Null);
                    if (old != null)
                    {
                        if (old.Root != null && old.Width == width && old.Start == start && old.End == end &&
                            old.StartArrow == startArrow && old.EndArrow == endArrow &&
                            old.LeftHand == left && old.NativeDivider == nativeDivider && old.Curve.Equals(curve)) continue;
                        RemovePaint(old);
                    }
                    if (paints == null)
                    {
                        var shader = Shader.Find("HDRP/Lit");
                        if (shader == null || !shader.isSupported)
                            throw new InvalidOperationException("HDRP road paint shader unavailable.");
                        paints = new Material[2];
                        paints[0] = PaintMaterial(shader, new Color(1f, .73f, .07f));
                        paints[1] = PaintMaterial(shader, new Color(.94f, .94f, .89f));
                    }
                    var item = new PaintedLane { Curve = curve, Width = width, Start = start, End = end,
                        LeftHand = left, NativeDivider = nativeDivider };
                    paint[lane] = item;
                    item.Mesh = new Mesh { name = "TWTL paint", hideFlags = HideFlags.DontSave };
                    item.Root = new GameObject("TWTL paint") { hideFlags = HideFlags.DontSave };
                    item.Root.AddComponent<MeshFilter>().sharedMesh = item.Mesh;
                    var renderer = item.Root.AddComponent<MeshRenderer>();
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.sharedMaterials = paints;
                    var renderers = new List<Renderer> { renderer };
                    BuildPaint(item, (float)options.TransitionLength, renderers);
                    item.StartArrow = ReplaceCombined(item, startArrow, renderers);
                    item.EndArrow = ReplaceCombined(item, endArrow, renderers);
                    item.Lod = item.Root.AddComponent<LODGroup>();
                    item.Lod.SetLODs(new[] { new LOD(0.01f, renderers.ToArray()) });
                    item.Lod.localReferencePoint = item.Mesh.bounds.center;
                    item.Lod.size = PaintLodSize();
                }
            }
            catch (Exception error)
            {
                paintFailed = true;
                ClearPaint();
                Mod.Log.Warn("[TWTL-PAINT] Disabled surface paint: " + error.Message);
            }
        }

        // Vanilla chooses its decals before our graph verification. Only
        // replace a combined arrow beside a verified, exclusive turn pocket.
        private Entity CombinedArrow(Entity lane, Curve curve, float width, bool start, bool left, Entity previous)
        {
            if (arrow == null || straight == null || !exclusivePockets.Contains(new EntryKey(lane, start)))
                return Entity.Null;
            var edge = EntityManager.GetComponentData<Game.Common.Owner>(lane).m_Owner;
            if (!EntityManager.HasBuffer<Game.Objects.SubObject>(edge)) return Entity.Null;
            foreach (var sub in EntityManager.GetBuffer<Game.Objects.SubObject>(edge, true))
            {
                var obj = sub.m_SubObject;
                if (!EntityManager.HasComponent<Game.Objects.Transform>(obj) ||
                    !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(obj) ||
                    EntityManager.HasComponent<Game.Common.Deleted>(obj) || EntityManager.HasComponent<Game.Tools.Temp>(obj) ||
                    (obj != previous && EntityManager.HasComponent<Game.Tools.Hidden>(obj))) continue;
                var prefab = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(obj).m_Prefab;
                if (!EntityManager.HasComponent<Game.Prefabs.LaneDirectionData>(prefab)) continue;
                var flags = EntityManager.GetComponentData<Game.Prefabs.LaneDirectionData>(prefab);
                if (flags.m_Forward != Game.Prefabs.LaneDirectionType.Straight ||
                    (left ? flags.m_Right : flags.m_Left) != Game.Prefabs.LaneDirectionType.Square ||
                    (left ? flags.m_Left : flags.m_Right) != Game.Prefabs.LaneDirectionType.None) continue;
                var position = EntityManager.GetComponentData<Game.Objects.Transform>(obj).m_Position;
                MathUtils.Distance(curve.m_Bezier, position, out float t);
                if ((start ? t : 1f - t) * curve.m_Length > options.TransitionLength) continue;
                float2 delta = (position - MathUtils.Position(curve.m_Bezier, t)).xz;
                float2 axis = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, t).xz);
                float side = (axis.y * delta.x - axis.x * delta.y) * (left == start ? 1 : -1);
                if (math.abs(side - width * .5f - 1.5f) < .8f) return obj;
            }
            return Entity.Null;
        }

        private Entity ReplaceCombined(PaintedLane item, Entity obj, List<Renderer> renderers)
        {
            if (obj == Entity.Null || straight == null) return Entity.Null;
            var pose = EntityManager.GetComponentData<Game.Objects.Transform>(obj);
            var half = math.forward(pose.m_Rotation) * 2.5f;
            straight.Place(item.Root.transform, pose.m_Position - half, pose.m_Position + half, renderers);
            EntityManager.AddComponent<Game.Tools.Hidden>(obj);
            if (!EntityManager.HasComponent<Game.Common.BatchesUpdated>(obj))
                EntityManager.AddComponent<Game.Common.BatchesUpdated>(obj);
            return obj;
        }

        private void RemovePaint(PaintedLane item)
        {
            item.Destroy();
            Restore(item.StartArrow);
            Restore(item.EndArrow);

            void Restore(Entity obj)
            {
                if (obj == Entity.Null || !EntityManager.Exists(obj) ||
                    EntityManager.HasComponent<Game.Common.Deleted>(obj)) return;
                EntityManager.RemoveComponent<Game.Tools.Hidden>(obj);
                if (!EntityManager.HasComponent<Game.Common.BatchesUpdated>(obj))
                    EntityManager.AddComponent<Game.Common.BatchesUpdated>(obj);
            }
        }

        private bool HasMarkedNeighbors(Entity lane, Game.Prefabs.PrefabSystem prefabs)
        {
            var edge = EntityManager.GetComponentData<Game.Common.Owner>(lane).m_Owner;
            var roadRef = EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(edge);
            if (!prefabs.TryGetSpecificPrefab<Game.Prefabs.NetGeometryPrefab>(roadRef, out var road)) return false;
            var sections = road.m_Sections;
            for (int i = 0; i < sections.Length; i++)
                if (TurnLanePrefabSystem.IsSection(sections[i].m_Section.name))
                    return Marked(i, -1) && Marked(i, 1);
            return false;

            bool Marked(int index, int step)
            {
                for (int i = index + step; i >= 0 && i < sections.Length; i += step)
                {
                    string name = sections[i].m_Section.name;
                    if (name == "Road Median 0") continue;
                    return name.StartsWith("Car Drive Section ", StringComparison.Ordinal) ||
                        name.StartsWith("Highway Drive Section ", StringComparison.Ordinal);
                }
                return false;
            }
        }

        private int FindMarkingLod(Game.Prefabs.PrefabSystem prefabs)
        {
            // Sample mesh prefabs once per city, never the live road network.
            // Use the median so an unusual prop doesn't set every lane's cutoff.
            using var query = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<Game.Prefabs.MeshData>(), ComponentType.ReadOnly<Game.Prefabs.PrefabData>());
            using var meshes = query.ToEntityArray(Allocator.Temp);
            var limits = new List<int>();
            foreach (Entity mesh in meshes)
            {
                if (!prefabs.TryGetSpecificPrefab<Game.Prefabs.PrefabBase>(mesh, out var prefab)) continue;
                string name = prefab.name;
                if (name.IndexOf("marking", StringComparison.OrdinalIgnoreCase) < 0 ||
                    (name.IndexOf("road", StringComparison.OrdinalIgnoreCase) < 0 &&
                     name.IndexOf("lane", StringComparison.OrdinalIgnoreCase) < 0)) continue;
                int min = EntityManager.GetComponentData<Game.Prefabs.MeshData>(mesh).m_MinLod;
                if (min > 0 && min < 255) limits.Add(min);
            }
            limits.Sort();
            int cutoff = limits.Count == 0 ? RenderingUtils.CalculateLodLimit(.18f) : limits[limits.Count / 2];
            Mod.Log.Info($"[TWTL-PAINT] Road marking mesh samples={limits.Count} minLod={cutoff}.");
            return cutoff;
        }

        // Cities II's reference projection uses 540 / tan(half FOV).
        // Translate its cutoff to a Unity LODGroup with a 1% screen threshold.
        // The projected width of a line, not segment length, controls visibility.
        private float PaintLodSize()
        {
            rendering ??= World.GetExistingSystemManaged<RenderingSystem>();
            appliedDetail = math.max(.01f, rendering?.levelOfDetail ?? 1f) /
                math.max(.01f, QualitySettings.lodBias);
            return 10.8f * appliedDetail * RenderingUtils.CalculateDistanceFactor(markingLod);
        }

        private void CheckPaintDetail()
        {
            if (paint.Count == 0 || paintFailed) return;
            float previous = appliedDetail;
            float size = PaintLodSize();
            if (previous == appliedDetail) return;
            foreach (var lane in paint.Values)
                if (lane.Lod != null) lane.Lod.size = size;
        }

        private static Material PaintMaterial(Shader shader, Color color)
        {
            var material = new Material(shader) { hideFlags = HideFlags.DontSave };
            material.SetColor("_BaseColor", color);
            material.SetFloat("_Smoothness", .18f);
            return material;
        }

        private void BuildPaint(PaintedLane item, float approach, List<Renderer> renderers)
        {
            var vertices = new List<Vector3>();
            var yellow = new List<int>();
            var white = new List<int>();
            var curve = item.Curve;
            foreach (var mark in LanePaint.Plan(curve.m_Length, approach, item.Start, item.End,
                item.LeftHand, item.NativeDivider))
            {
                if (mark.Kind == PaintKind.TurnArrow)
                {
                    arrow?.Place(item.Root.transform, Point(mark.From, 0), Point(mark.To, 0), renderers);
                    continue;
                }
                bool dashed = mark.Kind == PaintKind.Dash;
                float offset = mark.LineOffset(item.Width, item.NativeDivider);
                float half = !dashed && item.NativeDivider ? .15f : .09f;
                int steps = (int)math.ceil((mark.To - mark.From) / 1.5f);
                var p = Point(mark.From, offset - half);
                var q = Point(mark.From, offset + half);
                for (int i = 1; i <= steps; i++)
                {
                    float x = math.lerp(mark.From, mark.To, (float)i / steps);
                    var r = Point(x, offset - half);
                    var s = Point(x, offset + half);
                    Quad(mark.Yellow ? yellow : white, p, q, r, s);
                    p = r;
                    q = s;
                }
            }
            var mesh = item.Mesh;
            if (vertices.Count >= 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(yellow, 0);
            mesh.SetTriangles(white, 1);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            Vector3 Point(float station, float side)
            {
                float t = math.saturate(station / curve.m_Length);
                float3 p = MathUtils.Position(curve.m_Bezier, t);
                float2 along = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, t).xz);
                return new Vector3(p.x + along.y * side, p.y + .025f, p.z - along.x * side);
            }

            void Quad(List<int> indices, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                Triangle(indices, a, b, c);
                Triangle(indices, c, b, d);
            }

            void Triangle(List<int> indices, Vector3 a, Vector3 b, Vector3 c)
            {
                int first = vertices.Count;
                vertices.Add(a);
                vertices.Add(b);
                vertices.Add(c);
                bool up = Vector3.Cross(b - a, c - a).y >= 0;
                indices.Add(first);
                indices.Add(first + (up ? 1 : 2));
                indices.Add(first + (up ? 2 : 1));
            }
        }
    }
}
