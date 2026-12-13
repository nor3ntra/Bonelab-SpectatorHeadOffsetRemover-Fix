using System;
using System.Collections;
using System.Text;
using MelonLoader;
using UnityEngine;
using UnityEngine.Rendering;
using BoneLib;
using BoneLib.BoneMenu;
using Il2CppSLZ.Marrow;
using Avatar = Il2CppSLZ.VRMK.Avatar;

[assembly: MelonInfo(typeof(OffsetRemover.Core), "Head Offset Remover", "1.0.0", "Hiiiiii :3")]
[assembly: MelonGame("Stress Level Zero", "BONELAB")]

namespace OffsetRemover
{
    sealed class BonePair { public Transform src; public Transform dst; public bool isHeadSubtree; public Vector3 headRestLocal; }
    sealed class RendererPair
    {
        public Renderer src;
        public Renderer dst;
        public bool forceDisable;
        public Transform[] sourceBonesSnapshot;
        public Transform[] cloneBonesSnapshot;
        public Transform sourceRootBoneSnapshot;
        public Transform cloneRootBoneSnapshot;
        public Mesh sourceMeshSnapshot;
        public Material[] sourceMaterialsSnapshot;
        public bool blendShapesCopiedForMesh;
        public bool rootBoneMappingResolved;
        public MeshFilter sourceMeshFilter;
        public MeshFilter cloneMeshFilter;
    }
    sealed class GameObjectPair { public GameObject src; public GameObject dst; }

    public class Core : MelonMod
    {
        public static GameObject headlessAvatarClone;
        public static Animator headlessAvatarCloneAnimator;

        public static bool IsEnabled = true;
        public static bool ignoreSpectator = true;

        private static BonePair[] bonePairsArr = new BonePair[0];
        private static int bonePairCount = 0;
        private static RendererPair[] rendererPairsArr = new RendererPair[0];
        private static int rendererPairCount = 0;
        private static GameObjectPair[] gameObjectPairsArr = new GameObjectPair[0];
        private static int gameObjectPairCount = 0;
        private static readonly System.Collections.Generic.Dictionary<Transform, Transform> sourceToCloneTransforms =
            new System.Collections.Generic.Dictionary<Transform, Transform>();
        private static int cloneLayoutSignature = 0;
        private static int pendingAvatarLayoutSignature = 0;
        private static int lastBindingMismatchRebuildSignature = 0;
        private static bool rendererBindingMismatchDetected = false;
        private static float layoutChangeStableSince = -999f;
        private const float LayoutChangeDebounceSeconds = 0.75f;
        private static float lastRendererPropertySyncTime = -999f;
        private const float RendererPropertySyncIntervalSeconds = 0.20f;
        private static float lastGameObjectStateSyncTime = -999f;
        private const float GameObjectStateSyncIntervalSeconds = 0.10f;

        private enum CameraKind { Headset, Spectator, Other }
        private static readonly System.Collections.Generic.Dictionary<int, CameraKind> cameraKindCache = new System.Collections.Generic.Dictionary<int, CameraKind>();
        private static readonly System.Collections.Generic.Dictionary<int, string> cameraRenderStateCache = new System.Collections.Generic.Dictionary<int, string>();

        private static CameraKind ClassifyCamera(Camera cam)
        {
            int id = cam.GetInstanceID();
            if (cameraKindCache.TryGetValue(id, out var kind)) return kind;
            if (cam.name == "Headset") kind = CameraKind.Headset;
            else if (cam.name == "Spectator Camera") kind = CameraKind.Spectator;
            else kind = CameraKind.Other;
            cameraKindCache[id] = kind;
            MelonLogger.Msg($"[OffsetRemover] Camera detected: name='{cam.name}', kind={kind}.");
            return kind;
        }

        private static Transform headBoneOnClone;
        private static Transform headBoneOnSource;
        private static Vector3 headLocalRestPosition;
        private static Quaternion headLocalRestRotation;
        private static bool hasHeadCorrection;

        private static System.Collections.Generic.List<Renderer> selfRenderers = new System.Collections.Generic.List<Renderer>(64);
        private static System.Collections.Generic.List<Renderer> cloneAvatarRenderers = new System.Collections.Generic.List<Renderer>(64);

        private static int cloneBuiltForAvatarId = 0;
        private static volatile bool buildInProgress = false;
        private static float lastBuildAttemptTime = -999f;
        private const float RetryCooldownSeconds = 3f;
        private const float MinAcceptableRendererFraction = 0.5f;

        private static float lastErrorLogTime = -999f;
        private const float ErrorLogCooldownSeconds = 5f;

        private static readonly StringBuilder pathSb = new StringBuilder(256);
        private static readonly string[] nameStack = new string[64];

        public override void OnInitializeMelon()
        {
            MelonLogger.Msg("[OffsetRemover] Community Patch loaded.");
            RenderPipelineManager.beginCameraRendering += (Action<ScriptableRenderContext, Camera>)OnBeginCameraRendering;
            Hooking.OnSwitchAvatarPostfix += avatar =>
            {
                lastBindingMismatchRebuildSignature = 0;
                if (IsEnabled) MelonCoroutines.Start(RebuildClone(Player.RigManager));
            };

            var page = Page.Root.CreatePage("OffsetRemover", Color.green, 0, true);
            page.CreateBool("Enable OffsetRemover", Color.white, IsEnabled, v =>
            {
                IsEnabled = v;
                if (!v) { DisableAndCleanUp(); ApplyVisibilityToAllCameras(); }
                else { ForceRebuild(); ApplyVisibilityToAllCameras(); }
            });
            page.CreateBool("Don't Fix Spectator Camera", Color.yellow, ignoreSpectator, v => { ignoreSpectator = v; ApplyVisibilityToAllCameras(); });
            page.CreateFunction("Rebuild Clone", Color.red, ForceRebuild);

            MelonCoroutines.Start(SelfHealLoop());
        }

        private static void DisableAndCleanUp()
        {
            var mgr = Player.RigManager;
            if (mgr != null && mgr.avatar)
            {
                var renderers = mgr.avatar.gameObject.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] == null) continue;
                    try { renderers[i].forceRenderingOff = false; } catch { }
                }
            }

            if (headlessAvatarClone != null) UnityEngine.Object.DestroyImmediate(headlessAvatarClone);
            ResetCloneState();
        }

        private static void ApplyVisibilityToAllCameras()
        {
            try
            {
                var cams = Camera.allCameras;
                foreach (var cam in cams) if (cam != null) CheckRenderLoop(ClassifyCamera(cam));
            }
            catch { }
        }

        private static void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            if (!IsEnabled) return;
            try
            {
                var kind = ClassifyCamera(cam);
                if (kind != CameraKind.Headset) SyncCloneIfNeeded();
                CheckRenderLoop(kind);
            }
            catch (Exception e)
            {
                if (Time.time - lastErrorLogTime > ErrorLogCooldownSeconds)
                {
                    lastErrorLogTime = Time.time;
                    MelonLogger.Error($"[OffsetRemover] Render hook error: {e}");
                }
            }
        }

        private static IEnumerator SelfHealLoop()
        {
            while (true)
            {
                yield return new WaitForSeconds(0.5f);
                if (!IsEnabled) continue;
                var mgr = Player.RigManager;
                if (mgr == null || !mgr.avatar) continue;
                int currentId = mgr.avatar.GetInstanceID();
                int currentSignature;
                try { currentSignature = ComputeAvatarLayoutSignature(mgr.avatar.gameObject); }
                catch { currentSignature = cloneLayoutSignature; }
                bool cloneExists = headlessAvatarClone != null;
                bool topologyChanged = cloneExists && cloneBuiltForAvatarId == currentId && cloneLayoutSignature != currentSignature;
                bool unmappedRendererBones = rendererBindingMismatchDetected &&
                                             lastBindingMismatchRebuildSignature != currentSignature;
                bool rebuildForTopology = false;

                if (topologyChanged || unmappedRendererBones)
                {
                    if (pendingAvatarLayoutSignature != currentSignature)
                    {
                        pendingAvatarLayoutSignature = currentSignature;
                        layoutChangeStableSince = Time.time;
                    }
                    rebuildForTopology = Time.time - layoutChangeStableSince >= LayoutChangeDebounceSeconds;
                }
                else
                {
                    pendingAvatarLayoutSignature = 0;
                    layoutChangeStableSince = -999f;
                }

                bool missingOrWrongAvatar = !cloneExists || cloneBuiltForAvatarId != currentId;
                if (!buildInProgress &&
                    (rebuildForTopology ||
                     (missingOrWrongAvatar && Time.time - lastBuildAttemptTime > RetryCooldownSeconds)))
                {
                    if (unmappedRendererBones) lastBindingMismatchRebuildSignature = currentSignature;
                    MelonCoroutines.Start(RebuildClone(mgr));
                }
            }
        }

        private static int lastSyncedFrame = -1;

        private static void SyncCloneIfNeeded()
        {
            if (headlessAvatarCloneAnimator == null) return;
            if (Time.frameCount == lastSyncedFrame) return;
            lastSyncedFrame = Time.frameCount;

            try
            {
                if (Time.time - lastGameObjectStateSyncTime >= GameObjectStateSyncIntervalSeconds)
                {
                    lastGameObjectStateSyncTime = Time.time;
                    var goArr = gameObjectPairsArr;
                    for (int i = 0; i < gameObjectPairCount; ++i)
                    {
                        var pair = goArr[i];
                        var sourceObject = pair.src;
                        var cloneObject = pair.dst;
                        if (sourceObject == null || cloneObject == null) continue;
                        bool shouldBeActive = sourceObject.activeSelf;
                        if (cloneObject.activeSelf != shouldBeActive) cloneObject.SetActive(shouldBeActive);
                    }
                }

                var bpArr = bonePairsArr;
                for (int i = 0; i < bonePairCount; ++i)
                {
                    var p = bpArr[i];
                    var s = p.src;
                    var d = p.dst;
                    if (s == null || d == null) continue;

                    if (p.isHeadSubtree)
                    {
                        d.localPosition = p.headRestLocal;
                        d.localRotation = s.localRotation;
                    }
                    else
                    {
                        d.SetPositionAndRotation(s.position, s.rotation);
                    }
                }

                if (Time.time - lastRendererPropertySyncTime >= RendererPropertySyncIntervalSeconds)
                {
                    lastRendererPropertySyncTime = Time.time;
                    var rpArr = rendererPairsArr;
                    for (int i = 0; i < rendererPairCount; ++i)
                    {
                        var pair = rpArr[i];
                        var sourceRenderer = pair.src;
                        var cloneRenderer = pair.dst;
                        if (sourceRenderer == null || cloneRenderer == null) continue;

                        if (pair.forceDisable)
                        {
                            cloneRenderer.forceRenderingOff = true;
                            continue;
                        }

                        cloneRenderer.forceRenderingOff = false;
                        cloneRenderer.enabled = sourceRenderer.enabled && sourceRenderer.gameObject.activeInHierarchy;
                        try { SyncRendererProperties(pair); }
                        catch (Exception rendererError)
                        {
                            if (Time.time - lastErrorLogTime > ErrorLogCooldownSeconds)
                            {
                                lastErrorLogTime = Time.time;
                                MelonLogger.Warning($"[OffsetRemover] Renderer sync failed for '{sourceRenderer.name}': {rendererError.Message}");
                            }
                        }
                    }
                }

                if (hasHeadCorrection && headBoneOnSource == null && headBoneOnClone != null)
                    headBoneOnClone.localRotation = headLocalRestRotation;
            }
            catch (Exception e)
            {
                if (Time.time - lastErrorLogTime > ErrorLogCooldownSeconds)
                {
                    lastErrorLogTime = Time.time;
                    MelonLogger.Warning($"[OffsetRemover] Clone sync failed, rebuilding: {e.Message}");
                }
                if (headlessAvatarClone != null) UnityEngine.Object.DestroyImmediate(headlessAvatarClone);
                ResetCloneState();
            }
        }

        private static readonly System.Collections.Generic.HashSet<string> ExcludedBoneNames = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void ForceRebuild()
        {
            if (!IsEnabled) { MelonLogger.Msg("[OffsetRemover] Rebuild ignored -- disabled."); return; }
            var mgr = Player.RigManager;
            if (mgr == null) { MelonLogger.Warning("[OffsetRemover] Rebuild: no RigManager."); return; }
            MelonCoroutines.Start(RebuildClone(mgr));
        }

        private static IEnumerator RebuildClone(RigManager manager)
        {
            if (buildInProgress) yield break;
            buildInProgress = true;
            lastBuildAttemptTime = Time.time;
            cameraKindCache.Clear();

            if (headlessAvatarClone != null) UnityEngine.Object.DestroyImmediate(headlessAvatarClone);
            ResetCloneState();

            float waitStart = Time.time;
            const float maxWait = 5f;
            while (manager == null || !manager.avatar || manager.avatar.animator == null ||
                   manager.avatar.gameObject.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length == 0)
            {
                if (Time.time - waitStart > maxWait) { buildInProgress = false; yield break; }
                yield return null;
            }

            selfRenderers.Clear();
            var srcR = manager.avatar.gameObject.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < srcR.Length; ++i) selfRenderers.Add(srcR[i]);

            GameObject clone = null;
            bool ok = true; string failReason = null;

            try
            {
                var disabledContainer = new GameObject("DISABLED CONTAINER");
                disabledContainer.SetActive(false);
                clone = UnityEngine.Object.Instantiate(manager.avatar.gameObject, disabledContainer.transform);
                CleanClone(clone);
                clone.transform.parent = null;
                UnityEngine.Object.Destroy(disabledContainer);
            }
            catch (Exception e)
            {
                ok = false; failReason = "instantiate/clean: " + e.Message;
            }

            if (!ok)
            {
                if (clone != null) UnityEngine.Object.DestroyImmediate(clone);
                ResetCloneState();
                buildInProgress = false;
                yield break;
            }

            cloneAvatarRenderers.Clear();
            var clnR = clone.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < clnR.Length; ++i) cloneAvatarRenderers.Add(clnR[i]);

            int sourceRendererCount = srcR.Length;
            var cloneAvatar = clone.GetComponentInChildren<Avatar>();
            Animator cloneAnim = cloneAvatar != null ? cloneAvatar.animator : null;

            try
            {
                BuildPairings(manager.avatar.animator, cloneAnim, manager.avatar.gameObject, clone);
            }
            catch (Exception e)
            {
                ok = false; failReason = "pairing: " + e.Message;
            }

            if (sourceRendererCount > 0 && cloneAvatarRenderers.Count < sourceRendererCount * MinAcceptableRendererFraction)
                ok = false;

            if (!ok)
            {
                if (clone != null) UnityEngine.Object.DestroyImmediate(clone);
                ResetCloneState();
                buildInProgress = false;
                yield break;
            }

            clone.name = "HEADFIX DISPLAY CLONE";
            headlessAvatarClone = clone;
            headlessAvatarCloneAnimator = cloneAnim;
            cloneBuiltForAvatarId = manager.avatar.GetInstanceID();
            try { cloneLayoutSignature = ComputeAvatarLayoutSignature(manager.avatar.gameObject); }
            catch (Exception e)
            {
                cloneLayoutSignature = 0;
                MelonLogger.Warning($"[OffsetRemover] Could not fingerprint avatar layout: {e.Message}");
            }
            pendingAvatarLayoutSignature = 0;
            layoutChangeStableSince = -999f;
            rendererBindingMismatchDetected = false;
            lastRendererPropertySyncTime = -999f;
            lastGameObjectStateSyncTime = -999f;
            buildInProgress = false;

            ApplyVisibilityToAllCameras();
            MelonLogger.Msg($"[OffsetRemover] Clone built -- bonePairs={bonePairCount}, renderers={cloneAvatarRenderers.Count}, headCorrection={(hasHeadCorrection ? "yes" : "no")}");
        }

        private static void BuildPairings(Animator srcAnim, Animator clnAnim, GameObject srcRoot, GameObject clnRoot)
        {
            headBoneOnClone = null; headBoneOnSource = null; hasHeadCorrection = false;
            headLocalRestPosition = Vector3.zero; headLocalRestRotation = Quaternion.identity;

            var srcTransforms = CollectSkinnedBones(srcRoot);
            var clnTransforms = CollectSkinnedBones(clnRoot);

            var srcPathMap = new System.Collections.Generic.Dictionary<string, Transform>(StringComparer.Ordinal);
            var clnPathMap = new System.Collections.Generic.Dictionary<string, Transform>(StringComparer.Ordinal);

            for (int i = 0; i < srcTransforms.Length; ++i)
            {
                var t = srcTransforms[i];
                if (t == null) continue;
                string p = GetRelativePathFast(t, srcRoot.transform);
                if (!srcPathMap.ContainsKey(p)) srcPathMap[p] = t;
            }
            for (int i = 0; i < clnTransforms.Length; ++i)
            {
                var t = clnTransforms[i];
                if (t == null) continue;
                string p = GetRelativePathFast(t, clnRoot.transform);
                if (!clnPathMap.ContainsKey(p)) clnPathMap[p] = t;
            }

            Transform srcHead = (srcAnim != null && srcAnim.isHuman) ? srcAnim.GetBoneTransform(HumanBodyBones.Head) : null;
            Transform clnHead = (clnAnim != null && clnAnim.isHuman) ? clnAnim.GetBoneTransform(HumanBodyBones.Head) : null;

            if (clnHead == null)
            {
                foreach (var kv in clnPathMap) { if (kv.Key.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0) { clnHead = kv.Value; break; } }
            }
            if (srcHead == null)
            {
                foreach (var kv in srcPathMap) { if (kv.Key.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0) { srcHead = kv.Value; break; } }
            }

            if (clnHead != null)
            {
                clnAnim?.Rebind(); clnAnim?.Update(0f);
                headBoneOnClone = clnHead;
                headBoneOnSource = srcHead;
                headLocalRestPosition = clnHead.localPosition;
                headLocalRestRotation = clnHead.localRotation;
                hasHeadCorrection = true;
            }

            EnsureBonePairCapacity(srcTransforms.Length);
            EnsureRendererPairCapacity(Math.Max(16, clnRendersCountEstimate(clnRoot)));

            bonePairCount = 0;
            rendererPairCount = 0;

            foreach (var kv in srcPathMap)
            {
                if (!clnPathMap.TryGetValue(kv.Key, out var clnT)) continue;

                bool inHeadSubtree = IsInHeadSubtreeCached(clnT);
                var bp = new BonePair
                {
                    src = kv.Value,
                    dst = clnT,
                    isHeadSubtree = inHeadSubtree,
                    headRestLocal = inHeadSubtree ? clnT.localPosition : Vector3.zero
                };
                bonePairsArr[bonePairCount++] = bp;
            }

            // The cloned hierarchy is structurally identical. Exact paths avoid pairing
            // duplicate bone names from unrelated accessory or clothing branches.
            BuildGameObjectPairs(srcRoot, clnRoot);

            var srcRenders = srcRoot.GetComponentsInChildren<Renderer>(true);
            var clnRenders = clnRoot.GetComponentsInChildren<Renderer>(true);
            var clnByPath = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<Renderer>>(StringComparer.Ordinal);
            for (int i = 0; i < clnRenders.Length; ++i)
            {
                var r = clnRenders[i];
                if (r == null) continue;
                string key = GetRendererPairKey(r, clnRoot.transform);
                if (!clnByPath.TryGetValue(key, out var list))
                {
                    list = new System.Collections.Generic.List<Renderer>(2);
                    clnByPath[key] = list;
                }
                list.Add(r);
            }

            var matchedClnR = new System.Collections.Generic.HashSet<Renderer>();
            for (int i = 0; i < srcRenders.Length; ++i)
            {
                var s = srcRenders[i];
                if (s == null) continue;
                string key = GetRendererPairKey(s, srcRoot.transform);
                if (!clnByPath.TryGetValue(key, out var candidates) || candidates.Count == 0) continue;

                Renderer chosen = null;
                for (int k = 0; k < candidates.Count; ++k)
                    if (!matchedClnR.Contains(candidates[k])) { chosen = candidates[k]; break; }
                if (chosen == null) chosen = candidates[0];
                if (chosen == null) continue;

                try { chosen.sharedMaterials = s.sharedMaterials; } catch { }
                var rp = new RendererPair
                {
                    src = s,
                    dst = chosen,
                    forceDisable = (s.sharedMaterial != null && s.sharedMaterial.shader != null &&
                                    s.sharedMaterial.shader.name == "SLZ/Icon Billboard"),
                    sourceMeshFilter = s.GetComponent<MeshFilter>(),
                    cloneMeshFilter = chosen.GetComponent<MeshFilter>()
                };
                rendererPairsArr[rendererPairCount++] = rp;
                matchedClnR.Add(chosen);
            }
        }

        private static readonly System.Collections.Generic.HashSet<Transform> boneCollectScratch = new System.Collections.Generic.HashSet<Transform>();

        private static Transform[] CollectSkinnedBones(GameObject root)
        {
            boneCollectScratch.Clear();
            var smrs = root.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < smrs.Length; ++i)
            {
                var bones = smrs[i].bones;
                if (bones == null) continue;
                for (int j = 0; j < bones.Length; ++j)
                    if (bones[j] != null) boneCollectScratch.Add(bones[j]);
            }
            var result = new Transform[boneCollectScratch.Count];
            boneCollectScratch.CopyTo(result);
            return result;
        }

        private static int clnRendersCountEstimate(GameObject clnRoot)
        {
            var r = clnRoot.GetComponentsInChildren<Renderer>(true);
            return r != null ? r.Length : 0;
        }

        private static bool IsInHeadSubtreeCached(Transform t)
        {
            if (!hasHeadCorrection || t == null || headBoneOnClone == null) return false;
            var cur = t;
            while (cur != null)
            {
                if (cur == headBoneOnClone) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static void EnsureBonePairCapacity(int needed)
        {
            if (bonePairsArr.Length >= needed) return;
            int newCap = Math.Max(needed, Math.Max(8, bonePairsArr.Length * 2));
            var newArr = new BonePair[newCap];
            for (int i = 0; i < bonePairsArr.Length; ++i) newArr[i] = bonePairsArr[i];
            bonePairsArr = newArr;
        }
        private static void EnsureRendererPairCapacity(int needed)
        {
            if (rendererPairsArr.Length >= needed) return;
            int newCap = Math.Max(needed, Math.Max(8, rendererPairsArr.Length * 2));
            var newArr = new RendererPair[newCap];
            for (int i = 0; i < rendererPairsArr.Length; ++i) newArr[i] = rendererPairsArr[i];
            rendererPairsArr = newArr;
        }

        private static void EnsureGameObjectPairCapacity(int needed)
        {
            if (gameObjectPairsArr.Length >= needed) return;
            int newCap = Math.Max(needed, Math.Max(8, gameObjectPairsArr.Length * 2));
            var newArr = new GameObjectPair[newCap];
            for (int i = 0; i < gameObjectPairsArr.Length; ++i) newArr[i] = gameObjectPairsArr[i];
            gameObjectPairsArr = newArr;
        }

        private static void BuildGameObjectPairs(GameObject srcRoot, GameObject clnRoot)
        {
            var srcTransforms = srcRoot.GetComponentsInChildren<Transform>(true);
            var clnTransforms = clnRoot.GetComponentsInChildren<Transform>(true);
            var cloneByPath = new System.Collections.Generic.Dictionary<string, Transform>(StringComparer.Ordinal);
            sourceToCloneTransforms.Clear();

            for (int i = 0; i < clnTransforms.Length; ++i)
            {
                var t = clnTransforms[i];
                if (t == null) continue;
                string path = GetRelativePathFast(t, clnRoot.transform);
                if (!cloneByPath.ContainsKey(path)) cloneByPath[path] = t;
            }

            EnsureGameObjectPairCapacity(srcTransforms.Length);
            gameObjectPairCount = 0;
            for (int i = 0; i < srcTransforms.Length; ++i)
            {
                var sourceTransform = srcTransforms[i];
                if (sourceTransform == null) continue;
                string path = GetRelativePathFast(sourceTransform, srcRoot.transform);
                if (!cloneByPath.TryGetValue(path, out var cloneTransform) || cloneTransform == null) continue;

                sourceToCloneTransforms[sourceTransform] = cloneTransform;
                gameObjectPairsArr[gameObjectPairCount++] = new GameObjectPair
                {
                    src = sourceTransform.gameObject,
                    dst = cloneTransform.gameObject
                };
            }
        }

        private static string GetRendererPairKey(Renderer renderer, Transform root)
        {
            return GetRelativePathFast(renderer.transform, root) + "|" + renderer.GetType().FullName;
        }

        private static void SyncRendererProperties(RendererPair pair)
        {
            var sourceRenderer = pair.src;
            var cloneRenderer = pair.dst;
            if (sourceRenderer == null || cloneRenderer == null) return;

            var sourceMaterials = sourceRenderer.sharedMaterials;
            bool materialsChanged = pair.sourceMaterialsSnapshot == null ||
                                    pair.sourceMaterialsSnapshot.Length != sourceMaterials.Length;
            if (!materialsChanged)
            {
                for (int i = 0; i < sourceMaterials.Length; ++i)
                {
                    if (pair.sourceMaterialsSnapshot[i] != sourceMaterials[i])
                    {
                        materialsChanged = true;
                        break;
                    }
                }
            }
            if (materialsChanged)
            {
                cloneRenderer.sharedMaterials = sourceMaterials;
                pair.sourceMaterialsSnapshot = sourceMaterials;
            }

            if (pair.sourceMeshFilter != null && pair.cloneMeshFilter != null)
            {
                var sourceMesh = pair.sourceMeshFilter.sharedMesh;
                if (pair.cloneMeshFilter.sharedMesh != sourceMesh)
                    pair.cloneMeshFilter.sharedMesh = sourceMesh;
            }

            var sourceSkinned = sourceRenderer as SkinnedMeshRenderer;
            var cloneSkinned = cloneRenderer as SkinnedMeshRenderer;
            if (sourceSkinned == null || cloneSkinned == null) return;

            var currentMesh = sourceSkinned.sharedMesh;
            bool meshChanged = pair.sourceMeshSnapshot != currentMesh;
            if (cloneSkinned.sharedMesh != currentMesh)
                cloneSkinned.sharedMesh = currentMesh;

            if (meshChanged)
            {
                pair.sourceMeshSnapshot = currentMesh;
                pair.sourceBonesSnapshot = null;
                pair.cloneBonesSnapshot = null;
                pair.sourceRootBoneSnapshot = null;
                pair.cloneRootBoneSnapshot = null;
                pair.rootBoneMappingResolved = false;
                pair.blendShapesCopiedForMesh = false;
            }

            var sourceRootBone = sourceSkinned.rootBone;
            if (pair.sourceRootBoneSnapshot != sourceRootBone || !pair.rootBoneMappingResolved)
            {
                pair.sourceRootBoneSnapshot = sourceRootBone;
                if (sourceRootBone == null)
                {
                    pair.cloneRootBoneSnapshot = null;
                    pair.rootBoneMappingResolved = true;
                }
                else if (sourceToCloneTransforms.TryGetValue(sourceRootBone, out var mappedRootBone))
                {
                    pair.cloneRootBoneSnapshot = mappedRootBone;
                    pair.rootBoneMappingResolved = true;
                }
                else
                {
                    // Never attach a clone renderer to the live avatar's skeleton.
                    pair.rootBoneMappingResolved = false;
                    rendererBindingMismatchDetected = true;
                    LogUnmappedRendererBone(sourceRenderer, sourceRootBone);
                }
            }
            if (pair.rootBoneMappingResolved && cloneSkinned.rootBone != pair.cloneRootBoneSnapshot)
                cloneSkinned.rootBone = pair.cloneRootBoneSnapshot;

            var sourceBones = sourceSkinned.bones;
            bool bonesChanged = pair.sourceBonesSnapshot == null ||
                                pair.cloneBonesSnapshot == null ||
                                pair.sourceBonesSnapshot.Length != sourceBones.Length ||
                                pair.cloneBonesSnapshot.Length != sourceBones.Length;
            if (!bonesChanged)
            {
                for (int i = 0; i < sourceBones.Length; ++i)
                {
                    if (pair.sourceBonesSnapshot[i] != sourceBones[i])
                    {
                        bonesChanged = true;
                        break;
                    }
                    Transform expectedCloneBone = sourceBones[i];
                    if (sourceBones[i] != null && sourceToCloneTransforms.TryGetValue(sourceBones[i], out var mappedBone))
                        expectedCloneBone = mappedBone;
                    if (pair.cloneBonesSnapshot[i] != expectedCloneBone)
                    {
                        bonesChanged = true;
                        break;
                    }
                }
            }

            if (bonesChanged)
            {
                var mappedBones = new Transform[sourceBones.Length];
                bool allBonesMapped = true;
                for (int i = 0; i < sourceBones.Length; ++i)
                {
                    var sourceBone = sourceBones[i];
                    if (sourceBone == null) continue;
                    if (!sourceToCloneTransforms.TryGetValue(sourceBone, out mappedBones[i]))
                    {
                        allBonesMapped = false;
                        rendererBindingMismatchDetected = true;
                        LogUnmappedRendererBone(sourceRenderer, sourceBone);
                    }
                }

                if (allBonesMapped)
                {
                    cloneSkinned.bones = mappedBones;
                    pair.sourceBonesSnapshot = sourceBones;
                    pair.cloneBonesSnapshot = mappedBones;
                }
            }

            if (cloneSkinned.localBounds != sourceSkinned.localBounds)
                cloneSkinned.localBounds = sourceSkinned.localBounds;

            // Blendshapes are copied only when the selector swaps the mesh. This avoids
            // iterating hundreds of blendshapes on every rendered frame.
            if (meshChanged && currentMesh != null)
                CopyBlendShapeWeights(sourceSkinned, cloneSkinned, currentMesh);
        }

        private static void CopyBlendShapeWeights(SkinnedMeshRenderer source, SkinnedMeshRenderer clone, Mesh mesh)
        {
            int blendShapeCount = mesh.blendShapeCount;
            for (int i = 0; i < blendShapeCount; ++i)
            {
                float weight = source.GetBlendShapeWeight(i);
                if (Mathf.Abs(clone.GetBlendShapeWeight(i) - weight) > 0.001f)
                    clone.SetBlendShapeWeight(i, weight);
            }
        }

        private static void LogUnmappedRendererBone(Renderer sourceRenderer, Transform sourceBone)
        {
            if (Time.time - lastErrorLogTime <= ErrorLogCooldownSeconds) return;
            lastErrorLogTime = Time.time;
            MelonLogger.Warning(
                $"[OffsetRemover] Skinned renderer '{sourceRenderer.name}' uses bone '{sourceBone.name}' " +
                "that is not in the cloned avatar hierarchy. The clone will be rebuilt once.");
        }

        private static int ComputeAvatarLayoutSignature(GameObject root)
        {
            if (root == null) return 0;

            unchecked
            {
                int hash = 17;
                var transforms = root.GetComponentsInChildren<Transform>(true);
                hash = hash * 31 + transforms.Length;
                for (int i = 0; i < transforms.Length; ++i)
                {
                    var t = transforms[i];
                    if (t == null) continue;
                    hash = hash * 31 + t.GetInstanceID();
                    hash = hash * 31 + (t.parent != null ? t.parent.GetInstanceID() : 0);
                    hash = hash * 31 + t.GetSiblingIndex();
                    hash = hash * 31 + (t.name != null ? t.name.GetHashCode() : 0);
                }

                var renderers = root.GetComponentsInChildren<Renderer>(true);
                hash = hash * 31 + renderers.Length;
                for (int i = 0; i < renderers.Length; ++i)
                {
                    var r = renderers[i];
                    if (r == null) continue;
                    hash = hash * 31 + r.GetInstanceID();
                    string typeName = r.GetType().FullName;
                    hash = hash * 31 + (typeName != null ? typeName.GetHashCode() : 0);

                    var materials = r.sharedMaterials;
                    hash = hash * 31 + (materials != null ? materials.Length : 0);
                    if (materials != null)
                    {
                        for (int j = 0; j < materials.Length; ++j)
                            hash = hash * 31 + (materials[j] != null ? materials[j].GetInstanceID() : 0);
                    }

                    var skinned = r as SkinnedMeshRenderer;
                    if (skinned != null)
                    {
                        hash = hash * 31 + (skinned.sharedMesh != null ? skinned.sharedMesh.GetInstanceID() : 0);
                        hash = hash * 31 + (skinned.rootBone != null ? skinned.rootBone.GetInstanceID() : 0);
                        var bones = skinned.bones;
                        hash = hash * 31 + (bones != null ? bones.Length : 0);
                        if (bones != null)
                        {
                            for (int j = 0; j < bones.Length; ++j)
                                hash = hash * 31 + (bones[j] != null ? bones[j].GetInstanceID() : 0);
                        }
                    }

                    var meshFilter = r.GetComponent<MeshFilter>();
                    if (meshFilter != null)
                        hash = hash * 31 + (meshFilter.sharedMesh != null ? meshFilter.sharedMesh.GetInstanceID() : 0);
                }

                return hash;
            }
        }

        private static void ResetCloneState()
        {
            headlessAvatarClone = null;
            headlessAvatarCloneAnimator = null;
            headBoneOnClone = null;
            headBoneOnSource = null;
            hasHeadCorrection = false;
            headLocalRestPosition = Vector3.zero;
            headLocalRestRotation = Quaternion.identity;
            bonePairCount = 0;
            rendererPairCount = 0;
            gameObjectPairCount = 0;
            sourceToCloneTransforms.Clear();
            cloneBuiltForAvatarId = 0;
            cloneLayoutSignature = 0;
            pendingAvatarLayoutSignature = 0;
            layoutChangeStableSince = -999f;
            rendererBindingMismatchDetected = false;
            lastRendererPropertySyncTime = -999f;
            lastGameObjectStateSyncTime = -999f;
            lastSyncedFrame = -1;
            selfRenderers.Clear();
            cloneAvatarRenderers.Clear();
        }

        private static void CleanClone(GameObject clone)
        {
            try { SafeDestroyAll<ConfigurableJoint>(clone.GetComponentsInChildren<ConfigurableJoint>(true)); } catch { }
            try { SafeDestroyAll<Collider>(clone.GetComponentsInChildren<Collider>(true)); } catch { }
            try { SafeDestroyAll<Rigidbody>(clone.GetComponentsInChildren<Rigidbody>(true)); } catch { }
            try { SafeDestroyAll<InteractableHost>(clone.GetComponentsInChildren<InteractableHost>(true)); } catch { }

            var monos = clone.GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < monos.Length; ++i)
            {
                var mb = monos[i];
                if (mb == null) continue;
                if (mb.TryCast<Avatar>() != null) continue;
                var pa = mb.TryCast<PlayerAvatarArt>();
                if (pa != null) { pa.enabled = false; continue; }
                try { UnityEngine.Object.DestroyImmediate(mb); } catch { }
            }
        }

        private static void SafeDestroyAll<T>(T[] comps) where T : UnityEngine.Object
        {
            for (int i = 0; i < comps.Length; ++i) { var c = comps[i]; if (c == null) continue; try { UnityEngine.Object.DestroyImmediate(c); } catch { } }
        }

        private static string GetRelativePathFast(Transform t, Transform root)
        {
            if (t == root) return "";
            int depth = 0;
            var cur = t;
            while (cur != null && cur != root && depth < nameStack.Length)
            {
                nameStack[depth++] = cur.name + "[" + cur.GetSiblingIndex() + "]";
                cur = cur.parent;
            }
            pathSb.Clear();
            for (int i = depth - 1; i >= 0; --i)
            {
                pathSb.Append(nameStack[i]);
                if (i > 0) pathSb.Append('/');
            }
            return pathSb.ToString();
        }

        private static void CheckRenderLoop(CameraKind kind)
        {
            if (!Player.HandsExist || !Player.Avatar) return;

            bool showSelf;
            if (kind == CameraKind.Headset) showSelf = true;
            else if (kind == CameraKind.Spectator) showSelf = ignoreSpectator;
            else showSelf = false;

            bool cloneReady = headlessAvatarClone != null && cloneAvatarRenderers.Count > 0;
            bool runtimeReady = Player.HandsExist && Player.Avatar;
            string renderState = $"{kind}|sourceVisible={showSelf}|cloneReady={cloneReady}|playerReady={runtimeReady}";
            int cameraId = (int)kind;
            // Report only when the selected render path changes, to keep logs readable.
            if (!cameraRenderStateCache.TryGetValue(cameraId, out var previousState) || previousState != renderState)
            {
                cameraRenderStateCache[cameraId] = renderState;
                MelonLogger.Msg($"[OffsetRemover] Render selection: {renderState}");
            }

            if (showSelf || !cloneReady)
            {
                ToggleAvatarVisibility(selfRenderers, true);
                if (headlessAvatarClone != null) ToggleAvatarVisibility(cloneAvatarRenderers, false);
            }
            else
            {
                ToggleAvatarVisibility(selfRenderers, false);
                ToggleAvatarVisibility(cloneAvatarRenderers, true);
            }
        }

        private static void ToggleAvatarVisibility(System.Collections.Generic.List<Renderer> renderers, bool visible)
        {
            for (int i = 0; i < renderers.Count; ++i)
            {
                var r = renderers[i];
                if (r == null) continue;
                try { r.forceRenderingOff = !visible; } catch { }
            }
        }
    }
}
