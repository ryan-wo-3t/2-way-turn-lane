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
            internal bool StartExclusive, EndExclusive;
            internal readonly List<ApproachArrow> Arrows = new List<ApproachArrow>();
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
        private bool paintFailed;
        private int markingLod = -1;
        private float appliedDetail;
        private RenderingSystem? rendering;

        private void ClearPaint()
        {
            foreach (var lane in paint.Values) RemovePaint(lane);
            paint.Clear();
            pendingArrows.Clear();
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
                    bool startExclusive = start && exclusivePockets.Contains(new EntryKey(lane, true));
                    bool endExclusive = end && exclusivePockets.Contains(new EntryKey(lane, false));
                    if (startExclusive || endExclusive) pendingArrows.Add(lane);
                    if (paint.TryGetValue(lane, out var old))
                    {
                        if (old.Root != null && old.Width == width && old.Start == start && old.End == end &&
                            old.StartExclusive == startExclusive && old.EndExclusive == endExclusive &&
                            old.LeftHand == left && old.NativeDivider == nativeDivider && old.Curve.Equals(curve)) continue;
                        RemovePaint(old);
                    }
                    if (paints == null)
                    {
                        var shader = Shader.Find("HDRP/Lit");
                        if (shader == null || !shader.isSupported)
                            throw new InvalidOperationException("HDRP road paint shader unavailable.");
                        paints = new Material[2];
                        paints[0] = PaintMaterial(shader, new Color(.79f, .57f, .045f));
                        paints[1] = PaintMaterial(shader, new Color(.76f, .74f, .66f));
                        // Keep the native yellow road decal off the white approach stripe.
                        paints[1].SetFloat("colossal_DecalLayerMask", math.asfloat((int)DecalLayers.Other));
                    }
                    var item = new PaintedLane { Curve = curve, Width = width, Start = start, End = end,
                        StartExclusive = startExclusive, EndExclusive = endExclusive,
                        LeftHand = left, NativeDivider = nativeDivider };
                    paint[lane] = item;
                    item.Mesh = new Mesh { name = "TWTL paint", hideFlags = HideFlags.DontSave };
                    item.Root = new GameObject("TWTL paint") { hideFlags = HideFlags.DontSave };
                    item.Root.AddComponent<MeshFilter>().sharedMesh = item.Mesh;
                    var renderer = item.Root.AddComponent<MeshRenderer>();
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.renderingLayerMask = 1u | ((uint)DecalLayers.Other << 8);
                    renderer.sharedMaterials = paints;
                    BuildPaint(item, (float)options.TransitionLength);
                    item.Lod = item.Root.AddComponent<LODGroup>();
                    item.Lod.SetLODs(new[] { new LOD(0.01f, new Renderer[] { renderer }) });
                    item.Lod.localReferencePoint = item.Mesh.bounds.center;
                    item.Lod.size = PaintLodSize();
                }
                if (pendingArrows.Count != 0) World.GetExistingSystemManaged<TurnArrowSystem>().Schedule(this);
            }
            catch (Exception error)
            {
                paintFailed = true;
                ClearPaint();
                Mod.Log.Warn("[TWTL-PAINT] Disabled surface paint: " + error.Message);
            }
        }

        private void RemovePaint(PaintedLane item)
        {
            RestoreArrows(item);
            item.Destroy();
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
            float detail = math.max(.01f, rendering?.levelOfDetail ?? 1f);
            float limit = detail * RenderingUtils.CalculateDistanceFactor(markingLod);
            // Native decals filter out at distance. A thin mesh instead leaves
            // isolated pixels once its 18 cm dashes project below a quarter pixel.
            const float maxMetersPerPixel = .18f / .25f;
            appliedDetail = math.min(limit, maxMetersPerPixel) / math.max(.01f, QualitySettings.lodBias);
            return 10.8f * appliedDetail;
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

        private static void BuildPaint(PaintedLane item, float approach)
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
                    PaintTurn(mark.From, mark.To, mark.Side, 0f);
                    continue;
                }
                bool dashed = mark.Kind == PaintKind.Dash;
                float offset = mark.LineOffset(item.Width, item.NativeDivider);
                float half = !dashed && item.NativeDivider ? .13f : .09f;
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
            foreach (var arrow in item.Arrows) PaintAdjacent(arrow);
            var mesh = item.Mesh;
            mesh.Clear();
            if (vertices.Count >= 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(vertices);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(yellow, 0);
            mesh.SetTriangles(white, 1);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            // Stock decals need the game's decal pass. Draw the bend on the
            // same surface and LOD as the stripes, mirrored for left-hand traffic.
            void PaintTurn(float from, float to, int side, float center)
            {
                const float half = .16f, radius = .74f, bend = 3.56f;
                const int segments = 16;
                Vector3 At(float along, float across) =>
                    Point(math.lerp(from, to, along / 5f), center + across * side);
                Vector3 Arc(float angle, float r) =>
                    At(bend + math.sin(angle) * r, .22f - math.cos(angle) * r);

                var outer = Arc(0, radius + half);
                var inner = Arc(0, radius - half);
                Quad(white, At(0, -.52f - half), At(0, -.52f + half), outer, inner);
                for (int i = 1; i <= segments; i++)
                {
                    float angle = math.PI * .5f * i / segments;
                    var nextOuter = Arc(angle, radius + half);
                    var nextInner = Arc(angle, radius - half);
                    Quad(white, outer, inner, nextOuter, nextInner);
                    outer = nextOuter;
                    inner = nextInner;
                }
                var a = At(4.3f + half, .46f);
                var b = At(4.3f - half, .46f);
                var tip = At(4.3f, 1.12f);
                Quad(white, outer, inner, a, b);
                Triangle(white, a, b, tip);
                Triangle(white, a, tip, At(5, .34f));
                Triangle(white, b, tip, At(3.6f, .34f));
            }

            void PaintAdjacent(ApproachArrow arrow)
            {
                int direction = arrow.Direction;
                if (arrow.Turn)
                {
                    int side = item.LeftHand ? -direction : direction;
                    PaintTurn(arrow.Station - direction * 2.5f, arrow.Station + direction * 2.5f,
                        side, arrow.Offset + (arrow.Straight ? side * .52f : 0f));
                }
                if (!arrow.Straight) return;
                Vector3 At(float along, float across) =>
                    Point(arrow.Station + direction * along, arrow.Offset + across);
                Quad(white, At(-2.8f, -.19f), At(-2.8f, .19f), At(.6f, -.19f), At(.6f, .19f));
                Triangle(white, At(.6f, -.54f), At(.6f, .54f), At(2.8f, 0));
            }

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
