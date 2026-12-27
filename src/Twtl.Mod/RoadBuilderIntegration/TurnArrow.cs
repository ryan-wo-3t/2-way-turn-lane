using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Road signs are generated after the lane graph. Wait for their first
    // culling pass before reading the render masks, including on a city load.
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
            if (--delay == 0 && paths != null && paths.Enabled) paths.RefreshArrows();
        }
    }

    public partial class TurnLanePathSystem
    {
        private readonly HashSet<Entity> pendingArrows = new HashSet<Entity>();

        private readonly struct ApproachArrow
        {
            internal readonly Entity Object;
            internal readonly BoundsMask Mask;
            internal readonly float Station, Offset;
            internal readonly int Direction;
            internal readonly bool Straight, Turn;

            internal ApproachArrow(Entity obj, BoundsMask mask, float station, float offset,
                int direction, bool straight, bool turn)
            {
                Object = obj;
                Mask = mask;
                Station = station;
                Offset = offset;
                Direction = direction;
                Straight = straight;
                Turn = turn;
            }
        }

        internal void RefreshArrows()
        {
            if (paintFailed) return;
            try
            {
                foreach (var lane in pendingArrows)
                {
                    if (!paint.TryGetValue(lane, out var item) || !EntityManager.HasComponent<Owner>(lane)) continue;
                    bool hadArrows = item.Arrows.Count != 0;
                    RestoreArrows(item);
                    var edge = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                    if (EntityManager.HasBuffer<Game.Objects.SubObject>(edge))
                    {
                        foreach (var sub in EntityManager.GetBuffer<Game.Objects.SubObject>(edge, true))
                            FindArrow(item, sub.m_SubObject);
                    }
                    if (!hadArrows && item.Arrows.Count == 0) continue;
                    BuildPaint(item, (float)options.TransitionLength);
                    foreach (var arrow in item.Arrows) SetMask(arrow.Object, 0);
                    if (TrafficWindow.Enabled)
                        Mod.Log.Info($"[TWTL-PAINT] edge={edge} replacedArrows={item.Arrows.Count}");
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

        private void FindArrow(PaintedLane item, Entity obj)
        {
            if (!EntityManager.HasComponent<Game.Objects.Transform>(obj) ||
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
            item.Arrows.Add(new ApproachArrow(obj, mask, t * curve.m_Length, offset, start ? -1 : 1,
                flags.m_Forward == LaneDirectionType.Straight, other == LaneDirectionType.Square));
        }

        // Only the renderer's transient mask changes. The road keeps its
        // original prefab, lane connections and owned sign entities.
        private void SetMask(Entity obj, BoundsMask mask)
        {
            // Static decals also enter the camera through the object tree.
            // Preserve its spatial bounds and all non-rendering flags.
            var search = World.GetExistingSystemManaged<Game.Objects.SearchSystem>();
            var tree = search.GetStaticSearchTree(false, out var dependencies);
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
            foreach (var arrow in item.Arrows)
            {
                if (!EntityManager.HasComponent<CullingInfo>(arrow.Object) ||
                    EntityManager.HasComponent<Deleted>(arrow.Object)) continue;
                if (EntityManager.GetComponentData<CullingInfo>(arrow.Object).m_Mask == 0)
                    SetMask(arrow.Object, arrow.Mask);
            }
            item.Arrows.Clear();
        }
    }
}
