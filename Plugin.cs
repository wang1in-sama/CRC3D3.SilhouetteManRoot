using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D3.SilhouetteManRoot
{
    /// <summary>
    /// 男角色剪影显示时，仅让阴茎保持正常渲染（身体其余部分仍为剪影）。
    ///
    /// 原版机制（反编译 Assembly-CSharp 得到）：
    ///   TBody.LateUpdate → TBody.UpdatePlayerSilhouette()
    ///     → TBody.ApplyPlayerSilhouetteToSlots(enable)
    ///       → MaterialMgr.UpdatePlayerSilhouette(bool)
    ///   游戏把男角色所有槽位材质的 shader 换成 "MyURP/MyURPPlayerSilhouette"（queue 3990），
    ///   原 shader/queue 存进 MaterialMgr.m_silhouetteBackup。
    ///
    /// 男身体是单一渲染器 + 单一材质（如 crc_mrbody001/mbody + crc_mrskin），
    /// 阴茎与身体共用同一子网格/材质，无法用材质槽区分。因此：
    ///
    /// 方案（按识别方式分两路）：
    ///   A. 渲染器/材质名含 dan/chinko 词根（独立男根物品）→ 直接把该渲染器材质槽
    ///      替换为原 shader 的克隆材质（关闭剪影时还原）。
    ///   B. 子网格顶点绑定 chinko*/tama* 骨骼（男身体混合网格）→ 不动原渲染器，
    ///      另建"叠加"SkinnedMeshRenderer：只含阴茎三角形、顶点沿法线外扩一点点防
    ///      深度冲突，用原 shader 克隆材质渲染。剪影开启时启用，关闭时销毁。
    ///      叠加层每帧与游戏 TMorphSkin.m_nSubMeshTmpTri 同步三角形遮罩
    ///      （しまう 等状态隐藏阴茎三角形时，叠加层同步隐藏）。
    /// </summary>
    [BepInPlugin(Guid, Name, Version)]
    public sealed class SilhouetteManRootPlugin : BaseUnityPlugin
    {
        public const string Guid = "crc3d3.silhouettemanroot";
        public const string Name = "CRC3D3 Silhouette ManRoot";
        public const string Version = "1.2.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> DebugLog;
        internal static ConfigEntry<float> OverlayOffset;

        private Harmony _harmony;

        private void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true,
                "男角色剪影显示时，仅让阴茎以正常材质渲染。设为 false 恢复原版行为。");
            DebugLog = Config.Bind("General", "DebugLog", true,
                "输出识别/应用诊断日志（确认正常后可关闭）。");
            OverlayOffset = Config.Bind("General", "OverlayOffset", 0.0003f,
                new ConfigDescription("叠加阴茎网格沿法线外扩的距离（防与剪影身体深度冲突）。",
                    new AcceptableValueRange<float>(0f, 0.02f)));

            _harmony = new Harmony(Guid);
            var target = AccessTools.Method(typeof(TBody), "UpdatePlayerSilhouette");
            if (target == null)
            {
                Log.LogError("未找到 TBody.UpdatePlayerSilhouette，插件无法工作（游戏更新导致类型变化？）");
                return;
            }
            _harmony.Patch(target,
                postfix: new HarmonyMethod(typeof(SilhouetteHooks), nameof(SilhouetteHooks.TBodyPostfix)));
            Log.LogInfo($"已加载 v{Version}，补丁目标 = {target.FullDescription()}");
        }

        private void OnDestroy()
        {
            SilhouetteHooks.RevertAll();
            _harmony?.UnpatchSelf();
        }
    }

    internal static class SilhouetteHooks
    {
        private const string SilhouetteShaderName = "MyURP/MyURPPlayerSilhouette";
        private const int SilhouetteRenderQueue = 3990;
        private const float DanVertWeightThreshold = 0.12f;

        private enum DanMode
        {
            WholeRenderer,    // 整个渲染器都是男根 → 直接替换材质
            DanSubmeshOverlay // 男根混在身体网格里 → 叠加渲染器
        }

        // ---------- 状态 ----------
        private sealed class RendererState
        {
            public Renderer renderer;
            public DanMode mode;

            // WholeRenderer 用
            public Material[] originalMats;
            public int[] danIndices;
            public Material[] appliedClones;
            public bool loggedApplied;

            // DanSubmeshOverlay 用
            public bool[] danVertFlags;      // 每顶点是否为男根蒙皮（按权重阈值）
            public int subMeshCount;
            public int danPrimarySubmesh;    // 首个含男根三角形的子网格（取其材质作为克隆来源）
            public GameObject overlayGo;
            public SkinnedMeshRenderer overlaySmr;
            public Mesh overlayMesh;
            public int[] lastTriLens;        // 每子网格当前三角形数量缓存（检测游戏遮挡变化）
        }

        private sealed class SlotState
        {
            public GameObject obj;
            public readonly List<RendererState> renderers = new List<RendererState>();
        }

        private sealed class BodyState
        {
            public readonly List<RendererState> entries = new List<RendererState>();
            public readonly Dictionary<Material, Material> cloneMap = new Dictionary<Material, Material>();
        }

        private static readonly ConditionalWeakTable<TBody, BodyState> s_bodyStates =
            new ConditionalWeakTable<TBody, BodyState>();
        private static readonly ConditionalWeakTable<TBodySkin, SlotState> s_slotStates =
            new ConditionalWeakTable<TBodySkin, SlotState>();
        private static readonly List<TBody> s_trackedBodies = new List<TBody>();

        // 反射：MaterialMgr.m_silhouetteBackup（Dictionary<Material, SilhouetteBackup>）
        private static readonly FieldInfo s_backupDictField =
            AccessTools.Field(typeof(MaterialMgr), "m_silhouetteBackup");
        private static readonly FieldInfo s_backupShaderField =
            AccessTools.Field(AccessTools.Inner(typeof(MaterialMgr), "SilhouetteBackup"), "shader");
        private static readonly FieldInfo s_backupQueueField =
            AccessTools.Field(AccessTools.Inner(typeof(MaterialMgr), "SilhouetteBackup"), "renderQueue");

        private static int s_errorCount;
        private static bool s_warnedNoBackup;

        // ---------- Harmony 后缀 ----------
        public static void TBodyPostfix(TBody __instance)
        {
            try
            {
                if (__instance == null) return;

                bool active = SilhouetteManRootPlugin.Enabled.Value
                              && __instance.boMAN
                              && __instance.IsPlayerSilhouette;

                if (active) ApplyForBody(__instance);
                else RevertForBody(__instance);
            }
            catch (Exception e)
            {
                if (++s_errorCount <= 5)
                    SilhouetteManRootPlugin.Log.LogError("TBodyPostfix 异常: " + e);
            }
        }

        // ---------- 应用 ----------
        private static void ApplyForBody(TBody body)
        {
            BodyState bs = s_bodyStates.GetOrCreateValue(body);
            if (!s_trackedBodies.Contains(body)) s_trackedBodies.Add(body);

            var slot = body.goSlot;
            if (slot == null) return;

            int rows = slot.Count;
            for (int i = 0; i < rows; i++)
            {
                int children = slot.CountChildren(i);
                for (int j = 0; j < children; j++)
                {
                    TBodySkin skin = slot[i, j];
                    if (skin == null) continue;

                    SlotState ss;
                    if (!s_slotStates.TryGetValue(skin, out ss) || ss.obj != skin.obj)
                    {
                        ss = Classify(skin);
                        s_slotStates.Remove(skin);
                        s_slotStates.Add(skin, ss);
                        if (SilhouetteManRootPlugin.DebugLog.Value && ss.obj != null && ss.renderers.Count == 0)
                            SilhouetteManRootPlugin.Log.LogInfo($"[识别] 槽位 {skin.SlotId}#{skin.m_subNo} 未发现阴茎相关渲染器");
                    }
                    if (ss.obj == null) continue;

                    for (int k = 0; k < ss.renderers.Count; k++)
                    {
                        if (ss.renderers[k].mode == DanMode.WholeRenderer)
                            EnsureMaterialApplied(bs, ss.renderers[k], skin);
                        else
                            EnsureOverlay(bs, ss.renderers[k], skin);
                        if (!bs.entries.Contains(ss.renderers[k]))
                            bs.entries.Add(ss.renderers[k]);
                    }
                }
            }

            SyncCloneProps(bs);
        }

        // ---------- 阴茎渲染器识别 ----------
        private static SlotState Classify(TBodySkin skin)
        {
            var st = new SlotState();
            GameObject obj = skin.obj;
            st.obj = obj;
            if (obj == null) return st;

            Renderer[] renderers = obj.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null) continue;

                RendererState rs = null;
                if (IsDanTransform(r.transform, obj.transform) || HasDanMaterialName(r.sharedMaterials))
                {
                    int len = r.sharedMaterials.Length;
                    var indices = new int[len];
                    for (int t = 0; t < len; t++) indices[t] = t;
                    rs = new RendererState { renderer = r, mode = DanMode.WholeRenderer, originalMats = r.sharedMaterials, danIndices = indices };
                }
                else
                {
                    var smr = r as SkinnedMeshRenderer;
                    if (smr != null)
                        rs = ClassifyByBones(smr);
                }

                if (rs == null) continue;
                st.renderers.Add(rs);

                if (SilhouetteManRootPlugin.DebugLog.Value)
                {
                    if (rs.mode == DanMode.WholeRenderer)
                    {
                        SilhouetteManRootPlugin.Log.LogInfo(
                            $"[识别·整体] {GetPath(r.transform)} → 材质槽[{string.Join(",", rs.danIndices)}]");
                    }
                    else
                    {
                        int danVerts = 0;
                        for (int v = 0; v < rs.danVertFlags.Length; v++) if (rs.danVertFlags[v]) danVerts++;
                        SilhouetteManRootPlugin.Log.LogInfo(
                            $"[识别·叠加] {GetPath(r.transform)} → 男根蒙皮顶点 {danVerts}/{rs.danVertFlags.Length}，" +
                            $"克隆来源材质={GetMatName(r, rs.danPrimarySubmesh)}");
                    }
                }
            }
            return st;
        }

        /// <summary>骨骼权重扫描：男根三角形的主体网格用叠加渲染器方案。</summary>
        private static RendererState ClassifyByBones(SkinnedMeshRenderer smr)
        {
            Mesh mesh = smr.sharedMesh;
            if (mesh == null) return null;

            Transform[] bones = smr.bones;
            if (bones == null || bones.Length == 0) return null;

            var danBones = new HashSet<int>();
            for (int i = 0; i < bones.Length; i++)
            {
                var b = bones[i];
                if (b != null && !string.IsNullOrEmpty(b.name) && IsDanBoneName(b.name))
                    danBones.Add(i);
            }
            if (danBones.Count == 0) return null;

            BoneWeight[] weights = mesh.boneWeights;
            int vc = weights.Length;
            var danVertFlags = new bool[vc];
            bool any = false;
            for (int v = 0; v < vc; v++)
            {
                BoneWeight w = weights[v];
                float sum = 0f;
                if (danBones.Contains(w.boneIndex0)) sum += w.weight0;
                if (danBones.Contains(w.boneIndex1)) sum += w.weight1;
                if (danBones.Contains(w.boneIndex2)) sum += w.weight2;
                if (danBones.Contains(w.boneIndex3)) sum += w.weight3;
                if (sum >= DanVertWeightThreshold) { danVertFlags[v] = true; any = true; }
            }
            if (!any) return null;

            // 找出含男根三角形的子网格
            int subCount = mesh.subMeshCount;
            int primary = -1;
            for (int s = 0; s < subCount; s++)
            {
                int[] tris = mesh.GetTriangles(s);
                for (int t = 0; t < tris.Length; t += 3)
                {
                    if (danVertFlags[tris[t]] || danVertFlags[tris[t + 1]] || danVertFlags[tris[t + 2]])
                    {
                        if (primary < 0) primary = s;
                        break;
                    }
                }
            }
            if (primary < 0) return null;

            return new RendererState
            {
                renderer = smr,
                mode = DanMode.DanSubmeshOverlay,
                danVertFlags = danVertFlags,
                subMeshCount = subCount,
                danPrimarySubmesh = primary
            };
        }

        private static bool IsDanBoneName(string name)
        {
            string n = name.ToLowerInvariant();
            return n.StartsWith("chinko") || n.StartsWith("tama") || n.StartsWith("dan");
        }

        private static bool IsDanTransform(Transform t, Transform root)
        {
            while (t != null)
            {
                if (IsDanTokenName(t.name)) return true;
                if (t == root) break;
                t = t.parent;
            }
            return false;
        }

        private static bool HasDanMaterialName(Material[] mats)
        {
            if (mats == null) return false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] != null && IsDanTokenName(mats[i].name)) return true;
            }
            return false;
        }

        /// <summary>按非字母数字切词，命中 "dan"/"dan+数字"/"chinko*" 词根即认为与男根相关。</summary>
        private static bool IsDanTokenName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string lower = name.ToLowerInvariant();
            int len = lower.Length;
            for (int i = 0; i < len;)
            {
                if (!char.IsLetterOrDigit(lower[i])) { i++; continue; }
                int start = i;
                while (i < len && char.IsLetterOrDigit(lower[i])) i++;
                string token = lower.Substring(start, i - start);
                if (token == "dan") return true;
                if (token.StartsWith("chinko")) return true;
                if (token.Length > 3 && token[0] == 'd' && token[1] == 'a' && token[2] == 'n' && char.IsDigit(token[3]))
                    return true; // dan3 之类
            }
            return false;
        }

        // ---------- 方案A：整个渲染器替换材质 ----------
        private static void EnsureMaterialApplied(BodyState bs, RendererState rs, TBodySkin skin)
        {
            Renderer r = rs.renderer;
            if (r == null) return;

            Material[] cur = r.sharedMaterials;
            if (cur == null || cur.Length == 0) return;

            bool ok = rs.appliedClones != null && cur.Length == rs.originalMats.Length;
            if (ok)
            {
                for (int k = 0; k < rs.danIndices.Length; k++)
                {
                    int idx = rs.danIndices[k];
                    if (idx >= cur.Length || cur[idx] != rs.appliedClones[k]) { ok = false; break; }
                }
            }
            if (ok) return;

            bool anyChanged = false;
            var clones = new Material[rs.danIndices.Length];
            for (int k = 0; k < rs.danIndices.Length; k++)
            {
                int idx = rs.danIndices[k];
                if (idx >= cur.Length) continue;

                Material src;
                Material curMat = cur[idx];
                if (curMat != null && curMat.shader != null && curMat.shader.name == SilhouetteShaderName)
                    src = (idx < rs.originalMats.Length) ? rs.originalMats[idx] : null;
                else
                {
                    src = curMat;
                    if (idx < rs.originalMats.Length && rs.originalMats[idx] != curMat)
                        rs.originalMats[idx] = curMat;
                }

                Material clone = GetOrCreateClone(bs, src, skin.MaterialMgr);
                if (clone == null) continue;

                if (!ReferenceEquals(cur[idx], clone)) { cur[idx] = clone; anyChanged = true; }
                clones[k] = clone;
            }

            if (anyChanged || rs.appliedClones == null)
            {
                r.sharedMaterials = cur;
                rs.appliedClones = clones;
            }

            if (SilhouetteManRootPlugin.DebugLog.Value && !rs.loggedApplied && rs.appliedClones != null)
            {
                rs.loggedApplied = true;
                SilhouetteManRootPlugin.Log.LogInfo($"[应用·整体] {GetPath(r.transform)} → 已替换为原shader克隆材质");
            }
        }

        // ---------- 方案B：叠加渲染器 ----------
        private static void EnsureOverlay(BodyState bs, RendererState rs, TBodySkin skin)
        {
            var smr = rs.renderer as SkinnedMeshRenderer;
            if (smr == null) return;

            if (rs.overlaySmr == null)
                BuildOverlay(bs, rs, skin, smr);
            if (rs.overlaySmr == null) return;

            rs.overlaySmr.enabled = smr.enabled;
            SyncOverlayTriangles(rs, skin, force: false);
        }

        private static void BuildOverlay(BodyState bs, RendererState rs, TBodySkin skin, SkinnedMeshRenderer smr)
        {
            Mesh src = smr.sharedMesh;
            if (src == null) return;

            int[] triLens;
            List<int> danTris = CollectDanTriangles(rs, skin, out triLens);
            if (danTris.Count == 0)
            {
                rs.lastTriLens = triLens;
                if (SilhouetteManRootPlugin.DebugLog.Value && !rs.loggedApplied)
                {
                    rs.loggedApplied = true;
                    SilhouetteManRootPlugin.Log.LogInfo($"[叠加] {GetPath(smr.transform)} 当前无可见男根三角形（已被游戏遮挡）");
                }
                return;
            }

            Mesh om = new Mesh { name = src.name + "_ManRootOverlay" };
            om.indexFormat = src.indexFormat;

            float off = SilhouetteManRootPlugin.OverlayOffset.Value;
            om.vertices = OffsetVertices(src, off);
            if (src.HasVertexAttribute(VertexAttribute.Normal)) om.normals = src.normals;
            if (src.HasVertexAttribute(VertexAttribute.Tangent)) om.tangents = src.tangents;
            for (int u = 0; u < 8; u++)
            {
                var attr = VertexAttribute.TexCoord0 + u;
                if (src.HasVertexAttribute(attr))
                {
                    var uvs = new List<Vector4>();
                    src.GetUVs(u, uvs);
                    om.SetUVs(u, uvs);
                }
            }
            if (src.HasVertexAttribute(VertexAttribute.Color)) om.colors = src.colors;
            om.boneWeights = src.boneWeights;
            om.bindposes = src.bindposes;
            om.bounds = src.bounds;
            om.SetTriangles(danTris, 0, false);

            var go = new GameObject("SilhouetteManRootOverlay");
            go.transform.SetParent(smr.transform, false);
            go.layer = smr.gameObject.layer;
            var osmr = go.AddComponent<SkinnedMeshRenderer>();
            osmr.sharedMesh = om;
            osmr.bones = smr.bones;
            osmr.rootBone = smr.rootBone;
            osmr.quality = smr.quality;
            osmr.localBounds = smr.localBounds;
            osmr.updateWhenOffscreen = smr.updateWhenOffscreen;
            osmr.shadowCastingMode = smr.shadowCastingMode;
            osmr.receiveShadows = smr.receiveShadows;

            Material[] srcMats = smr.sharedMaterials;
            int srcIdx = Mathf.Min(rs.danPrimarySubmesh, srcMats.Length - 1);
            Material clone = GetOrCreateClone(bs, srcMats[srcIdx], skin.MaterialMgr);
            if (clone == null)
            {
                UnityEngine.Object.Destroy(go);
                UnityEngine.Object.Destroy(om);
                rs.lastTriLens = triLens;
                return;
            }
            osmr.sharedMaterials = new[] { clone };

            rs.overlayGo = go;
            rs.overlaySmr = osmr;
            rs.overlayMesh = om;
            rs.lastTriLens = triLens;

            if (SilhouetteManRootPlugin.DebugLog.Value && !rs.loggedApplied)
            {
                rs.loggedApplied = true;
                SilhouetteManRootPlugin.Log.LogInfo(
                    $"[叠加] {GetPath(smr.transform)} → 男根叠加层已创建（三角形 {danTris.Count / 3}，材质 '{clone.name}'，法线外扩 {off:F4}）");
            }
        }

        private static Vector3[] OffsetVertices(Mesh src, float off)
        {
            Vector3[] verts = src.vertices;
            if (off <= 0f || !src.HasVertexAttribute(VertexAttribute.Normal)) return verts;
            Vector3[] normals = src.normals;
            for (int i = 0; i < verts.Length; i++)
                verts[i] += normals[i] * off;
            return verts;
        }

        /// <summary>收集当前可见的男根三角形。优先使用 TMorphSkin.m_nSubMeshTmpTri（与游戏渲染一致）。</summary>
        private static List<int> CollectDanTriangles(RendererState rs, TBodySkin skin, out int[] triLens)
        {
            var smr = rs.renderer as SkinnedMeshRenderer;
            Mesh src = smr != null ? smr.sharedMesh : null;
            int subCount = rs.subMeshCount;
            var lens = new int[subCount];
            var acc = new List<int>();

            TMorphSkin morph = skin.morph;
            int[][] tmp = morph != null ? morph.m_nSubMeshTmpTri : null;

            for (int s = 0; s < subCount; s++)
            {
                int[] tris = null;
                if (tmp != null && s < tmp.Length && tmp[s] != null && tmp[s].Length % 3 == 0)
                    tris = tmp[s];
                else if (src != null && s < src.subMeshCount)
                    tris = src.GetTriangles(s);

                lens[s] = tris != null ? tris.Length : 0;
                if (tris == null) continue;

                var flags = rs.danVertFlags;
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    if (flags[tris[t]] || flags[tris[t + 1]] || flags[tris[t + 2]])
                    {
                        acc.Add(tris[t]);
                        acc.Add(tris[t + 1]);
                        acc.Add(tris[t + 2]);
                    }
                }
            }
            triLens = lens;
            return acc;
        }

        /// <summary>检测游戏三角形遮罩变化（しまう 状态等），变化时重建叠加层三角形。</summary>
        private static void SyncOverlayTriangles(RendererState rs, TBodySkin skin, bool force)
        {
            if (rs.overlayMesh == null || rs.lastTriLens == null) return;

            TMorphSkin morph = skin.morph;
            int[][] tmp = morph != null ? morph.m_nSubMeshTmpTri : null;
            if (tmp == null || tmp.Length != rs.subMeshCount) return;

            bool changed = force;
            for (int s = 0; s < rs.subMeshCount; s++)
            {
                var arr = tmp[s];
                int len = (arr != null && arr.Length % 3 == 0) ? arr.Length : 0;
                if (len != rs.lastTriLens[s]) { changed = true; rs.lastTriLens[s] = len; }
            }
            if (!changed) return;

            int[] lens;
            List<int> danTris = CollectDanTriangles(rs, skin, out lens);
            rs.lastTriLens = lens;
            rs.overlayMesh.SetTriangles(danTris, 0, false);

            if (SilhouetteManRootPlugin.DebugLog.Value)
                SilhouetteManRootPlugin.Log.LogInfo(
                    $"[叠加] 三角形遮罩变化 → 重建男根叠加层（当前 {danTris.Count / 3} 个三角形）");
        }

        // ---------- 材质克隆 ----------
        private static Material GetOrCreateClone(BodyState bs, Material src, MaterialMgr mm)
        {
            if (src == null || src.shader == null) return null;

            Material c;
            if (bs.cloneMap.TryGetValue(src, out c) && c != null) return c;
            if (c == null) bs.cloneMap.Remove(src);

            if (src.shader.name == SilhouetteShaderName)
            {
                // 材质已被剪影化：需要从游戏的备份字典恢复原 shader/queue
                int queue;
                Shader origShader;
                if (!TryGetSilhouetteBackup(mm, src, out origShader, out queue))
                {
                    if (!s_warnedNoBackup)
                    {
                        s_warnedNoBackup = true;
                        SilhouetteManRootPlugin.Log.LogWarning(
                            "材质 '" + src.name + "' 已是剪影着色器但找不到原shader备份，跳过该材质槽");
                    }
                    return null;
                }
                c = new Material(src);
                c.shader = origShader;
                c.renderQueue = queue;
            }
            else
            {
                c = new Material(src);
            }

            bs.cloneMap[src] = c;
            if (SilhouetteManRootPlugin.DebugLog.Value)
                SilhouetteManRootPlugin.Log.LogInfo(
                    $"[克隆] '{src.name}' → shader '{c.shader.name}' queue={c.renderQueue}");
            return c;
        }

        private static bool TryGetSilhouetteBackup(MaterialMgr mm, Material src, out Shader shader, out int queue)
        {
            shader = null;
            queue = 0;
            if (mm == null) return false;
            var dict = s_backupDictField != null ? s_backupDictField.GetValue(mm) as System.Collections.IDictionary : null;
            if (dict == null || !dict.Contains(src)) return false;
            object backup = dict[src];
            if (backup == null) return false;
            shader = s_backupShaderField != null ? s_backupShaderField.GetValue(backup) as Shader : null;
            if (shader == null) return false;
            object q = s_backupQueueField != null ? s_backupQueueField.GetValue(backup) : null;
            queue = q is int ? (int)q : SilhouetteRenderQueue;
            return true;
        }

        /// <summary>克隆材质与源头材质保持关键动态属性同步（男肤色/男透明度）。</summary>
        private static void SyncCloneProps(BodyState bs)
        {
            foreach (var kv in bs.cloneMap)
            {
                Material src = kv.Key;
                Material clone = kv.Value;
                if (src == null || clone == null) continue;
                if (clone.HasProperty("_Color") && src.HasProperty("_Color"))
                    clone.SetColor("_Color", src.GetColor("_Color"));
                if (clone.HasProperty("_FloatValue2") && src.HasProperty("_FloatValue2"))
                    clone.SetFloat("_FloatValue2", src.GetFloat("_FloatValue2"));
            }
        }

        // ---------- 还原 ----------
        private static void RevertForBody(TBody body)
        {
            BodyState bs;
            if (!s_bodyStates.TryGetValue(body, out bs)) return;
            s_bodyStates.Remove(body);
            s_trackedBodies.Remove(body);

            bool any = false;
            for (int i = 0; i < bs.entries.Count; i++)
            {
                RendererState rs = bs.entries[i];
                if (rs.mode == DanMode.WholeRenderer)
                {
                    Renderer r = rs.renderer;
                    if (r == null || rs.originalMats == null) continue;

                    Material[] cur = r.sharedMaterials;
                    if (cur == null) continue;

                    if (cur.Length == rs.originalMats.Length)
                    {
                        r.sharedMaterials = rs.originalMats;
                    }
                    else
                    {
                        for (int k = 0; k < rs.danIndices.Length; k++)
                        {
                            int idx = rs.danIndices[k];
                            if (idx < cur.Length && idx < rs.originalMats.Length)
                                cur[idx] = rs.originalMats[idx];
                        }
                        r.sharedMaterials = cur;
                    }
                    rs.appliedClones = null;
                    rs.loggedApplied = false;
                    any = true;
                }
                else
                {
                    DestroyOverlay(rs);
                    any = true;
                }
            }

            foreach (var clone in bs.cloneMap.Values)
            {
                if (clone != null) UnityEngine.Object.Destroy(clone);
            }
            bs.cloneMap.Clear();
            bs.entries.Clear();

            if (any && SilhouetteManRootPlugin.DebugLog.Value)
                SilhouetteManRootPlugin.Log.LogInfo("[还原] 男角色剪影关闭，已移除男根叠加层/恢复材质");
        }

        private static void DestroyOverlay(RendererState rs)
        {
            if (rs.overlayGo != null)
            {
                UnityEngine.Object.Destroy(rs.overlayGo);
                rs.overlayGo = null;
                rs.overlaySmr = null;
            }
            if (rs.overlayMesh != null)
            {
                UnityEngine.Object.Destroy(rs.overlayMesh);
                rs.overlayMesh = null;
            }
            rs.lastTriLens = null;
            rs.loggedApplied = false;
        }

        public static void RevertAll()
        {
            for (int i = s_trackedBodies.Count - 1; i >= 0; i--)
            {
                TBody b = s_trackedBodies[i];
                if (b != null) RevertForBody(b);
            }
            s_trackedBodies.Clear();
        }

        private static string GetMatName(Renderer r, int submesh)
        {
            var mats = r.sharedMaterials;
            int idx = Mathf.Min(submesh, mats.Length - 1);
            return idx >= 0 && mats[idx] != null ? mats[idx].name : "<null>";
        }

        private static string GetPath(Transform t)
        {
            var sb = new System.Text.StringBuilder();
            while (t != null)
            {
                sb.Insert(0, t.name);
                sb.Insert(0, "/");
                t = t.parent;
            }
            return sb.ToString();
        }
    }
}
