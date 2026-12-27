using System;
using System.Collections.Generic;
using Game.Prefabs;
using Game.Rendering;
using RoadBuilder.Utilities;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering;

namespace Twtl.Mod.RoadBuilderIntegration
{
    // Borrow stock direction decals once per city. No arrow entities in the
    // path graph or save, and no copies of game assets in the mod.
    internal sealed class TurnArrow : IDisposable
    {
        private readonly RenderPrefab prefab;
        private readonly Mesh mesh;
        private readonly Material material;
        private readonly MaterialPropertyBlock properties = new MaterialPropertyBlock();
        private readonly Quaternion rotation;

        private TurnArrow(RenderPrefab prefab, Mesh mesh, Material material, DecalProperties decal,
            Quaternion rotation, int lod)
        {
            this.prefab = prefab;
            this.mesh = mesh;
            this.material = material;
            this.rotation = rotation;
            var uv = decal.m_TextureArea;
            var size = mesh.bounds.size;
            properties.SetVector("colossal_TextureArea", new Vector4(uv.min.x, uv.min.y, uv.max.x, uv.max.y));
            properties.SetVector("colossal_MeshSize", new Vector4(size.x, size.y, size.z, mesh.bounds.center.y));
            properties.SetFloat("colossal_LodDistanceFactor", RenderingUtils.CalculateDistanceFactor(lod));
            properties.SetInt("colossal_DecalLayerMask", (int)DecalLayers.Roads);
        }

        internal static TurnArrow? Find(EntityManager manager, PrefabSystem prefabs, bool leftHand, int lod,
            bool straight = false)
        {
            try
            {
                using var query = manager.CreateEntityQuery(ComponentType.ReadOnly<LaneDirectionData>(),
                    ComponentType.ReadOnly<ObjectGeometryData>());
                using var candidates = query.ToEntityArray(Allocator.Temp);
                foreach (var entity in candidates)
                {
                    var turn = manager.GetComponentData<LaneDirectionData>(entity);
                    if (turn.m_Forward != (straight ? LaneDirectionType.Straight : LaneDirectionType.None) ||
                        turn.m_Left != (!straight && !leftHand ? LaneDirectionType.Square : LaneDirectionType.None) ||
                        turn.m_Right != (!straight && leftHand ? LaneDirectionType.Square : LaneDirectionType.None) ||
                        !prefabs.TryGetSpecificPrefab<StaticObjectPrefab>(entity, out var obj) ||
                        obj.m_Meshes == null) continue;
                    foreach (var part in obj.m_Meshes)
                    {
                        if (part.m_IsPlaceholder || !(part.m_Mesh is RenderPrefab render) ||
                            !render.TryGet<DecalProperties>(out var decal) ||
                            (decal.m_LayerMask & DecalLayers.Roads) == 0 ||
                            !render.hasGeometryAsset || render.materialCount != 1) continue;
                        var mesh = render.ObtainMesh(0, out _);
                        bool retained = false;
                        try
                        {
                            if (mesh == null || mesh.subMeshCount != 1) continue;
                            var material = render.ObtainMaterial(0, false);
                            if (material == null || !material.shader.isSupported) continue;
                            var arrow = new TurnArrow(render, mesh, material, decal, part.m_Rotation, lod);
                            Mod.Log.Info($"[TWTL-PAINT] Using stock direction arrow {obj.name} ({render.name}).");
                            retained = true;
                            return arrow;
                        }
                        finally
                        {
                            if (!retained) render.Release();
                        }
                    }
                }
                Mod.Log.Warn($"[TWTL-PAINT] No matching turn decal among {candidates.Length} direction prefabs.");
            }
            catch (Exception error)
            {
                Mod.Log.Warn("[TWTL-PAINT] Stock arrow unavailable: " + error.Message);
            }
            return null;
        }

        internal void Place(Transform parent, Vector3 tail, Vector3 head, List<Renderer> renderers)
        {
            var delta = head - tail;
            if (delta.sqrMagnitude < .01f) return;
            var obj = new GameObject("TWTL turn arrow") { hideFlags = HideFlags.DontSave };
            obj.transform.SetParent(parent, false);
            obj.transform.rotation = Quaternion.LookRotation(delta) * rotation;
            var size = mesh.bounds.size;
            float length = Mathf.Abs((rotation * Vector3.forward).z) > .5f ? size.z : size.x;
            if (length > 0) obj.transform.localScale = Vector3.one * (delta.magnitude / length);
            obj.transform.position = (head + tail) * .5f - obj.transform.TransformVector(mesh.bounds.center);
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = obj.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.sharedMaterial = material;
            renderer.SetPropertyBlock(properties);
            renderers.Add(renderer);
        }

        public void Dispose() => prefab.Release();
    }
}
