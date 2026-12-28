using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using RoadBuilder.Utilities;
using Twtl.Core;
using Hidden = Game.Tools.Hidden;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Register after the original signs have bounds and before the game
    // indexes newly created lanes and objects for camera visibility.
    public partial class TurnArrowSystem : GameSystemBase
    {
        private TurnLanePathSystem? paths;
        private EntityQuery deletedLanes, changedDecals;
        private int delay;

        protected override void OnCreate()
        {
            base.OnCreate();
            deletedLanes = GetEntityQuery(ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Game.Net.EdgeLane>(), ComponentType.Exclude<Game.Tools.Temp>());
            changedDecals = GetEntityQuery(Decals(ComponentType.ReadOnly<Game.Net.LaneGeometry>()),
                Decals(ComponentType.ReadOnly<Game.Objects.NetObject>()));
        }

        private static EntityQueryDesc Decals(ComponentType kind) => new EntityQueryDesc
        {
            All = new[] { kind, ComponentType.ReadOnly<Owner>(), ComponentType.ReadOnly<PrefabRef>() },
            Any = new[] { ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Updated>(),
                ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<BatchesUpdated>() },
            None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<TurnLaneMarking>(),
                ComponentType.ReadOnly<Game.Net.CarLane>() }
        };

        internal void Schedule(TurnLanePathSystem owner)
        {
            paths = owner;
            if (delay == 0) delay = 2;
        }

        protected override void OnUpdate()
        {
            if (paths == null || !paths.Enabled) return;
            if (Game.SceneFlow.GameManager.instance.isGameLoading) return;
            // The search systems remove deleted objects and lines in this
            // phase. Waiting for the route graph at ModificationEnd misses
            // that pass when a road edit replaces the center lane.
            if (!deletedLanes.IsEmptyIgnoreFilter)
            {
                using var removed = deletedLanes.ToEntityArray(Allocator.Temp);
                foreach (var lane in removed) paths.RetirePaint(lane);
            }
            if (delay > 0 && --delay == 0) paths.RefreshArrows();
            paths.CheckDecals(changedDecals);
        }
    }

    public partial class TurnLanePathSystem
    {
        private readonly HashSet<Entity> pendingArrows = new HashSet<Entity>();

        private readonly HashSet<Entity> changedPaintEdges = new HashSet<Entity>();
        private readonly HashSet<Entity> matchedDecals = new HashSet<Entity>();
        private readonly List<Entity> staleDecals = new List<Entity>();
        private int paintReviewDelay;

        private sealed class OriginalDecal
        {
            internal BoundsMask Layers;
            internal BoundsMask? TreeLayers;
            internal bool IsLine;
            internal Entity Replacement;
        }

        internal void RefreshArrows()
        {
            if (paintFailed) return;
            try
            {
                var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
                IndexMarkings(prefabs);
                foreach (var lane in pendingArrows)
                {
                    RetirePaint(lane);
                    if (!centerLanes.Contains(lane) || !EntityManager.HasComponent<Owner>(lane) ||
                        EntityManager.HasComponent<Deleted>(lane) ||
                        !EntityManager.HasComponent<Game.Net.Curve>(lane)) continue;
                    var edge = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    var prefab = EntityManager.GetComponentData<PrefabRef>(lane);
                    var start = new EntryKey(lane, true);
                    var end = new EntryKey(lane, false);
                    var item = new PaintedLane
                    {
                        Curve = EntityManager.GetComponentData<Game.Net.Curve>(lane),
                        Center = lane,
                        Edge = edge,
                        Width = prefabs.TryGetSpecificPrefab<NetLanePrefab>(prefab, out var physical)
                            && physical.name == TurnLanePrefabSystem.WideLane ? 4f : 3f,
                        Start = wantedEntries.Contains(start), End = wantedEntries.Contains(end),
                        LeftHand = cityConfiguration.leftHandTraffic,
                        StartExclusive = exclusivePockets.Contains(start),
                        EndExclusive = exclusivePockets.Contains(end)
                    };
                    paint[lane] = item;
                    BuildPaint(item);
                    changedPaintEdges.Add(edge);
                    if (paintReviewDelay == 0) paintReviewDelay = 120;
                }
            }
            catch (System.Exception error)
            {
                paintFailed = true;
                ClearPaint();
                Mod.Log.Warn("[TWTL-PAINT] Disabled surface paint: " + error.Message);
            }
            finally { pendingArrows.Clear(); }
        }

        // A paint provider can replace its decals long after the road graph settles.
        // Allow one update for the game's lane index and SubObject buffer to catch up.
        internal void CheckDecals(EntityQuery changes)
        {
            if (paintFailed || paint.Count == 0) return;
            try
            {
                // The first render can initialize bounds after the modification
                // events have cleared. Verify once after loading or rebuilding.
                bool review = paintReviewDelay > 0 && --paintReviewDelay == 0;
                if (review) changedPaintEdges.UnionWith(centerEdges);
                if (changedPaintEdges.Count != 0)
                {
                    ReconcileDecals(review);
                    changedPaintEdges.Clear();
                }
                if (changes.IsEmptyIgnoreFilter) return;
                using var owners = changes.ToComponentDataArray<Owner>(Allocator.Temp);
                foreach (var owner in owners)
                    if (centerEdges.Contains(owner.m_Owner)) changedPaintEdges.Add(owner.m_Owner);
            }
            catch (System.Exception error)
            {
                paintFailed = true;
                ClearPaint();
                Mod.Log.Warn("[TWTL-PAINT] Disabled surface paint: " + error.Message);
            }
        }

        private void ReconcileDecals(bool review)
        {
            int dividers = 0, arrows = 0, exclusive = 0;
            int visibleLines = 0, visibleArrows = 0;
            using var nearby = new NativeList<Entity>(Allocator.Temp);
            var search = World.GetExistingSystemManaged<Game.Net.SearchSystem>();
            var tree = search.GetLaneSearchTree(true, out var dependencies);
            dependencies.Complete();
            foreach (var item in paint.Values)
            {
                if (!changedPaintEdges.Contains(item.Edge) || EntityManager.HasComponent<Deleted>(item.Edge))
                    continue;
                matchedDecals.Clear();
                nearby.Clear();
                var query = new NearbyLines
                {
                    Area = MathUtils.Expand(MathUtils.Bounds(item.Curve.m_Bezier), new float3(item.Width)),
                    Lines = nearby
                };
                tree.Iterate(ref query);
                // Finish spatial iteration before editing any visibility layers.
                foreach (var line in nearby) CheckDivider(item, line);
                int lines = matchedDecals.Count;
                if (EntityManager.HasBuffer<Game.Objects.SubObject>(item.Edge))
                {
                    // A replacement can invalidate live ECS buffers.
                    using var signs = EntityManager.GetBuffer<Game.Objects.SubObject>(item.Edge, true)
                        .ToNativeArray(Allocator.Temp);
                    foreach (var sign in signs) CheckArrow(item, sign.m_SubObject);
                }
                staleDecals.Clear();
                foreach (var id in item.Replacements.Keys)
                    if (!matchedDecals.Contains(id)) staleDecals.Add(id);
                foreach (var id in staleDecals)
                {
                    var original = item.Replacements[id];
                    RestoreOriginal(id, original);
                    RemoveReplacement(item, original.Replacement);
                    item.Replacements.Remove(id);
                }
                dividers += lines;
                arrows += matchedDecals.Count - lines;
                foreach (var id in matchedDecals)
                {
                    var info = EntityManager.GetComponentData<CullingInfo>(id);
                    if (info.m_PassedCulling == 0) continue;
                    if (item.Replacements[id].IsLine) visibleLines++;
                    else visibleArrows++;
                }
                if (item.StartExclusive) exclusive++;
                if (item.EndExclusive) exclusive++;
                if (TrafficWindow.Enabled)
                    Mod.Log.Info($"[TWTL-PAINT] edge={item.Edge} native={item.Marks.Count} " +
                        $"dividers={lines} replacedArrows={matchedDecals.Count - lines} " +
                        $"exclusive={item.StartExclusive}/{item.EndExclusive}");
            }
            // Removing display layers prevents future tree hits, including the
            // hit that would normally retire an already visible static decal.
            // BatchesUpdated alone does not recheck static visibility. Request
            // one native verification for the whole batch only when needed.
            if (visibleLines != 0 || visibleArrows != 0)
            {
                World.GetExistingSystemManaged<PreCullingSystem>().ResetCulling();
                Mod.Log.Info($"[TWTL-PAINT] Rechecking visible originals: lines={visibleLines} arrows={visibleArrows}");
            }
            if (review)
                Mod.Log.Info($"[TWTL-PAINT] Reviewed {paint.Count} centers: suppressedDividers={dividers} " +
                    $"replacedArrows={arrows} exclusiveApproaches={exclusive} stillVisible={visibleLines + visibleArrows}");
        }

        private bool IsOriginal(PaintedLane item, Entity id) =>
            EntityManager.HasComponent<Owner>(id) && EntityManager.GetComponentData<Owner>(id).m_Owner == item.Edge &&
            !EntityManager.HasComponent<TurnLaneMarking>(id) && !EntityManager.HasComponent<Deleted>(id) &&
            !EntityManager.HasComponent<Game.Tools.Temp>(id) && EntityManager.HasComponent<PrefabRef>(id) &&
            EntityManager.HasComponent<CullingInfo>(id) && !EntityManager.HasComponent<Hidden>(id) &&
            !EntityManager.HasComponent<Overridden>(id);

        private void CheckArrow(PaintedLane item, Entity obj)
        {
            if (!IsOriginal(item, obj) || !EntityManager.HasComponent<Game.Objects.Transform>(obj)) return;
            var prefab = EntityManager.GetComponentData<PrefabRef>(obj).m_Prefab;
            if (!EntityManager.HasComponent<LaneDirectionData>(prefab)) return;
            var flags = EntityManager.GetComponentData<LaneDirectionData>(prefab);
            var turn = item.LeftHand ? flags.m_Right : flags.m_Left;
            var other = item.LeftHand ? flags.m_Left : flags.m_Right;
            if (turn != LaneDirectionType.Square ||
                (flags.m_Forward != LaneDirectionType.Straight && flags.m_Forward != LaneDirectionType.None) ||
                (other != LaneDirectionType.Square && other != LaneDirectionType.None)) return;

            var pose = EntityManager.GetComponentData<Game.Objects.Transform>(obj);
            var curve = item.Curve;
            MathUtils.Distance(curve.m_Bezier, pose.m_Position, out float t);
            float2 axis = math.normalizesafe(MathUtils.Tangent(curve.m_Bezier, t).xz);
            float alignment = math.dot(axis, math.forward(pose.m_Rotation).xz);
            float2 delta = (pose.m_Position - MathUtils.Position(curve.m_Bezier, t)).xz;
            float offset = axis.y * delta.x - axis.x * delta.y;
            if (!LanePaint.IsThroughArrow(item.LeftHand, item.StartExclusive, item.EndExclusive, item.Width,
                alignment, offset, t * curve.m_Length, curve.m_Length, (float)options.TransitionLength)) return;
            string? replacement = flags.m_Forward == LaneDirectionType.Straight ? "Forward" : null;
            if (other == LaneDirectionType.Square)
                replacement = (replacement == null ? "" : replacement + " ") + (item.LeftHand ? "Left90" : "Right90");
            if (replacement != null && !markingPrefabs.ContainsKey("NA RoadArrow " + replacement)) return;
            ReplaceOriginal(item, obj, pose, replacement);
        }

        // LaneHiddenSystem and SubObjectHiddenSystem reveal Hidden children of
        // visible roads. Leave preview flags to the tools and suppress only the
        // display layers, retaining the original entities and spatial bounds.
        private const BoundsMask DisplayLayers = BoundsMask.AllLayers | BoundsMask.Debug;

        private void ReplaceOriginal(PaintedLane item, Entity id, Game.Objects.Transform pose, string? arrow)
        {
            if (matchedDecals.Contains(id)) return;
            var info = EntityManager.GetComponentData<CullingInfo>(id);
            var layers = info.m_Mask & DisplayLayers;
            if (!item.Replacements.TryGetValue(id, out var original))
            {
                // Another provider may already own an invisible decal.
                if (layers == 0) return;
                original = new OriginalDecal { IsLine = EntityManager.HasComponent<Game.Net.Curve>(id) };
                item.Replacements.Add(id, original);
            }
            matchedDecals.Add(id);
            if (layers != 0)
            {
                original.Layers = layers;
                info.m_Mask &= ~DisplayLayers;
                EntityManager.SetComponentData(id, info);
                EntityManager.AddComponent<BatchesUpdated>(id);
            }
            SetTreeLayers(id, original, restore: false);
            var old = original.Replacement;
            if (arrow == null && old == Entity.Null) return;
            if (arrow != null && EntityManager.HasComponent<Game.Objects.Transform>(old) &&
                !EntityManager.HasComponent<Deleted>(old) &&
                EntityManager.GetComponentData<PrefabRef>(old).m_Prefab == markingPrefabs["NA RoadArrow " + arrow] &&
                EntityManager.GetComponentData<Game.Objects.Transform>(old).Equals(pose)) return;
            RemoveReplacement(item, old);
            original.Replacement = arrow == null ? Entity.Null : AddArrow(item, pose, arrow);
        }

        private void RemoveReplacement(PaintedLane item, Entity mark)
        {
            if (mark == Entity.Null) return;
            item.Marks.Remove(mark);
            if (EntityManager.HasComponent<TurnLaneMarking>(mark) && !EntityManager.HasComponent<Deleted>(mark))
                EntityManager.AddComponent<Deleted>(mark);
        }

        private void RestoreOriginal(Entity id, OriginalDecal original)
        {
            if (!EntityManager.HasComponent<CullingInfo>(id) || EntityManager.HasComponent<Deleted>(id)) return;
            var info = EntityManager.GetComponentData<CullingInfo>(id);
            if ((info.m_Mask & DisplayLayers) == 0)
            {
                info.m_Mask |= original.Layers;
                EntityManager.SetComponentData(id, info);
                EntityManager.AddComponent<BatchesUpdated>(id);
            }
            SetTreeLayers(id, original, restore: true);
        }

        // The search tree and CullingInfo are refreshed independently. Save
        // their layer bits separately and never recreate a deleted tree entry.
        private void SetTreeLayers(Entity id, OriginalDecal original, bool restore)
        {
            if (restore && !original.TreeLayers.HasValue) return;
            Unity.Jobs.JobHandle dependencies;
            var tree = original.IsLine
                ? World.GetExistingSystemManaged<Game.Net.SearchSystem>().GetLaneSearchTree(false, out dependencies)
                : World.GetExistingSystemManaged<Game.Objects.SearchSystem>().GetStaticSearchTree(false, out dependencies);
            dependencies.Complete();
            if (!tree.TryGet(id, out var bounds)) return;
            var layers = bounds.m_Mask & DisplayLayers;
            if (restore)
            {
                if (layers != 0) return;
                bounds.m_Mask |= original.TreeLayers.GetValueOrDefault();
            }
            else
            {
                if (layers == 0) return;
                original.TreeLayers = layers;
                bounds.m_Mask &= ~DisplayLayers;
            }
            tree.Update(id, bounds);
        }

        private struct NearbyLines : Colossal.Collections.INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
        {
            internal Bounds3 Area;
            internal NativeList<Entity> Lines;

            public bool Intersect(QuadTreeBoundsXZ bounds) =>
                math.all(bounds.m_Bounds.min.xz <= Area.max.xz) &&
                math.all(bounds.m_Bounds.max.xz >= Area.min.xz);

            public void Iterate(QuadTreeBoundsXZ bounds, Entity entity)
            {
                if (Intersect(bounds)) Lines.Add(entity);
            }
        }

        private void CheckDivider(PaintedLane item, Entity id)
        {
            if (!IsOriginal(item, id) || EntityManager.HasComponent<Game.Net.CarLane>(id) ||
                !EntityManager.HasComponent<Game.Net.Curve>(id) ||
                !yellowDividers.Contains(EntityManager.GetComponentData<PrefabRef>(id).m_Prefab)) return;

            var line = EntityManager.GetComponentData<Game.Net.Curve>(id).m_Bezier;
            // The midpoint can fall exactly on a seam between two center pieces.
            for (int i = 1; i <= 3; i++)
            {
                float u = i * .25f;
                float d = MathUtils.Distance(item.Curve.m_Bezier, MathUtils.Position(line, u), out float t);
                float alignment = math.dot(math.normalizesafe(MathUtils.Tangent(line, u)),
                    math.normalizesafe(MathUtils.Tangent(item.Curve.m_Bezier, t)));
                if (!LanePaint.IsDivider(item.Width, d, t, alignment)) continue;
                ReplaceOriginal(item, id, default, null);
                return;
            }
        }
    }
}
