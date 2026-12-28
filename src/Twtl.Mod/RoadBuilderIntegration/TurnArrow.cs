using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using RoadBuilder.Utilities;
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
        private int delay;

        internal void Schedule(TurnLanePathSystem owner)
        {
            paths = owner;
            if (delay == 0) delay = 2;
        }

        protected override void OnUpdate()
        {
            if (delay == 0 || Game.SceneFlow.GameManager.instance.isGameLoading) return;
            if (paths == null || !paths.Enabled) return;
            if (--delay == 0) paths.RefreshArrows();
        }
    }

    public partial class TurnLanePathSystem
    {
        private readonly HashSet<Entity> pendingArrows = new HashSet<Entity>();

        private readonly struct ApproachArrow
        {
            internal readonly Entity Object;
            internal readonly BoundsMask Mask;
            internal readonly Game.Objects.Transform Pose;
            internal readonly string? Replacement;

            internal ApproachArrow(Entity obj, BoundsMask mask, Game.Objects.Transform pose, string? replacement)
            {
                Object = obj;
                Mask = mask;
                Pose = pose;
                Replacement = replacement;
            }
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
                    if (!centerLanes.Contains(lane) || !EntityManager.HasComponent<Owner>(lane) ||
                        !EntityManager.HasComponent<Game.Net.Curve>(lane)) continue;
                    if (paint.TryGetValue(lane, out var old)) RemovePaint(old);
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
                    if (EntityManager.HasBuffer<Game.Objects.SubObject>(edge))
                    {
                        foreach (var sub in EntityManager.GetBuffer<Game.Objects.SubObject>(edge, true))
                            FindArrow(item, sub.m_SubObject);
                    }
                    BuildPaint(item);
                    foreach (var arrow in item.Arrows)
                    {
                        if (arrow.Replacement != null) AddArrow(item, arrow.Pose, arrow.Replacement);
                    }
                    if (TrafficWindow.Enabled)
                        Mod.Log.Info($"[TWTL-PAINT] edge={edge} native={item.Marks.Count} replacedArrows={item.Arrows.Count}");
                }
                MaskOverlappingLines(prefabs);
            }
            catch (System.Exception error)
            {
                paintFailed = true;
                ClearPaint();
                Mod.Log.Warn("[TWTL-PAINT] Disabled surface paint: " + error.Message);
            }
            finally { pendingArrows.Clear(); }
        }

        private void FindArrow(PaintedLane item, Entity obj)
        {
            if (EntityManager.HasComponent<TurnLaneMarking>(obj) ||
                !EntityManager.HasComponent<Game.Objects.Transform>(obj) ||
                !EntityManager.HasComponent<PrefabRef>(obj) || !EntityManager.HasComponent<CullingInfo>(obj) ||
                EntityManager.HasComponent<Deleted>(obj) || EntityManager.HasComponent<Game.Tools.Temp>(obj) ||
                EntityManager.HasComponent<Game.Tools.Hidden>(obj)) return;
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
            if (math.abs(alignment) < .9f) return;
            bool start = alignment < 0;
            if (!(start ? item.StartExclusive : item.EndExclusive) ||
                (start ? t : 1f - t) * curve.m_Length > options.TransitionLength) return;
            float2 delta = (pose.m_Position - MathUtils.Position(curve.m_Bezier, t)).xz;
            float offset = axis.y * delta.x - axis.x * delta.y;
            if (offset * (item.LeftHand == start ? 1 : -1) <= item.Width * .5f) return;
            var mask = EntityManager.GetComponentData<CullingInfo>(obj).m_Mask;
            if (mask == 0) return;
            string? replacement = flags.m_Forward == LaneDirectionType.Straight ? "Forward" : null;
            if (other == LaneDirectionType.Square)
                replacement = (replacement == null ? "" : replacement + " ") + (item.LeftHand ? "Left90" : "Right90");
            item.Arrows.Add(new ApproachArrow(obj, mask, pose, replacement));
        }

        // Only the renderer's transient mask changes. The road keeps its
        // original prefab, lane connections and owned sign entities.
        private void SetMask(Entity obj, BoundsMask mask, bool line = false)
        {
            // Static decals also enter the camera through the object tree.
            // Preserve its spatial bounds and all non-rendering flags.
            Unity.Jobs.JobHandle dependencies;
            var tree = line ? World.GetExistingSystemManaged<Game.Net.SearchSystem>().GetLaneSearchTree(false, out dependencies)
                : World.GetExistingSystemManaged<Game.Objects.SearchSystem>().GetStaticSearchTree(false, out dependencies);
            dependencies.Complete();
            if (tree.TryGet(obj, out var bounds))
            {
                const BoundsMask layers = BoundsMask.AllLayers | BoundsMask.Debug;
                bounds.m_Mask = (bounds.m_Mask & ~layers) | (mask & layers);
                tree.Update(obj, bounds);
            }
            var info = EntityManager.GetComponentData<CullingInfo>(obj);
            info.m_Mask = mask;
            EntityManager.SetComponentData(obj, info);
            if (!EntityManager.HasComponent<BatchesUpdated>(obj)) EntityManager.AddComponent<BatchesUpdated>(obj);
        }

        private void RestoreArrows(PaintedLane item)
        {
            foreach (var line in item.Dividers)
                if (EntityManager.HasComponent<CullingInfo>(line.Key) &&
                    !EntityManager.HasComponent<Deleted>(line.Key) &&
                    EntityManager.GetComponentData<CullingInfo>(line.Key).m_Mask == 0)
                    SetMask(line.Key, line.Value, true);
            item.Dividers.Clear();
            foreach (var arrow in item.Arrows)
            {
                if (!EntityManager.HasComponent<CullingInfo>(arrow.Object) ||
                    EntityManager.HasComponent<Deleted>(arrow.Object)) continue;
                if (EntityManager.GetComponentData<CullingInfo>(arrow.Object).m_Mask == 0)
                    SetMask(arrow.Object, arrow.Mask);
            }
            item.Arrows.Clear();
        }

        // Other paint providers may create standalone median stripes outside
        // SubLane. Only mask the single yellow lines flanking this center.
        private void MaskOverlappingLines(PrefabSystem prefabs)
        {
            using var query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.LaneGeometry>(), ComponentType.ReadOnly<Owner>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<CullingInfo>(),
                    ComponentType.ReadOnly<Game.Net.Curve>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(),
                    ComponentType.ReadOnly<TurnLaneMarking>(), ComponentType.ReadOnly<Game.Net.CarLane>() }
            });
            using var entities = query.ToEntityArray(Allocator.Temp);
            foreach (var id in entities)
            {
                if (EntityManager.GetComponentData<PrefabRef>(id).m_Prefab != markingPrefabs[YellowLine]) continue;
                Entity edge = EntityManager.GetComponentData<Owner>(id).m_Owner;
                if (!centerEdges.Contains(edge)) continue;
                var line = EntityManager.GetComponentData<Game.Net.Curve>(id).m_Bezier;
                var point = MathUtils.Position(line, .5f);
                foreach (var lane in pendingArrows)
                {
                    if (!paint.TryGetValue(lane, out var item) || item.Edge != edge) continue;
                    float d = MathUtils.Distance(item.Curve.m_Bezier, point, out float t);
                    if (t <= 0 || t >= 1 || math.abs(d - item.Width * .5f) > .55f ||
                        math.abs(math.dot(math.normalizesafe(MathUtils.Tangent(line, .5f)),
                            math.normalizesafe(MathUtils.Tangent(item.Curve.m_Bezier, t)))) < .96f) continue;
                    var mask = EntityManager.GetComponentData<CullingInfo>(id).m_Mask;
                    if (mask != 0) item.Dividers[id] = mask;
                    break;
                }
            }
            foreach (var lane in pendingArrows)
                if (paint.TryGetValue(lane, out var item))
                {
                    foreach (var line in item.Dividers) SetMask(line.Key, 0, true);
                    foreach (var arrow in item.Arrows) SetMask(arrow.Object, 0);
                }
        }
    }
}
