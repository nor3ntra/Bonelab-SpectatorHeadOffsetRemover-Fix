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
        public Mesh sourceMeshSnapshot;
        public Transform sourceRootBoneSnapshot;
        public Transform[] sourceBonesSnapshot;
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
        private static readonly System.Collections.Generic.Dictionary<string, Transform> cloneTransformPathMap =
            new System.Collections.Generic.Dictionary<string, Transform>(StringComparer.Ordinal);
        private static Transform sourceBindingRoot;
        private static int cloneLayoutSignature = 0;
        private static int pendingAvatarLayoutSignature = 0;
        private static float layoutChangeStableSince = -999f;
        private const float LayoutChangeDebounceSeconds = 0.60f;
        private static float lastDynamicStateSyncTime = -999f;
        private const float DynamicStateSyncIntervalSeconds = 0.35f;
        private static float lastRendererAssetSyncTime = -999f;
        private const float RendererAssetSyncIntervalSeconds = 1.0f;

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
                // Keep the structural scan infrequent: some avatars expose very large modular
                // hierarchies, and this scan allocates arrays and reads renderer metadata.
                // Simple outfit active-state changes are handled by the lightweight sync.
                yield return new WaitForSeconds(3.0f);
                if (!IsEnabled) continue;
                var mgr = Player.RigManager;
                if (mgr == null || !mgr.avatar) continue;
                int currentId = mgr.avatar.GetInstanceID();
                int currentSignature;
                try { currentSignature = ComputeAvatarLayoutSignature(mgr.avatar.gameObject); }
                catch { currentSignature = cloneLayoutSignature; }
                bool cloneExists = headlessAvatarClone != null;
                bool topologyChanged = cloneExists && cloneBuiltForAvatarId == currentId && cloneLayoutSignature != currentSignature;
                bool rebuildForTopology = false;

                if (topologyChanged)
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
                    MelonCoroutines.Start(RebuildClone(mgr));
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
                // Menus commonly toggle many GameObjects at once. Check their states
                // periodically rather than walking the entire avatar hierarchy every frame.
                if (Time.time - lastDynamicStateSyncTime >= DynamicStateSyncIntervalSeconds)
                {
                    lastDynamicStateSyncTime = Time.time;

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

                    var rpArr = rendererPairsArr;
                    for (int i = 0; i < rendererPairCount; ++i)
                    {
                        var pair = rpArr[i];
                        var sourceRenderer = pair.src;
                        var cloneRenderer = pair.dst;
                        if (sourceRenderer == null || cloneRenderer == null) continue;
                        cloneRenderer.forceRenderingOff = pair.forceDisable;
                        if (!pair.forceDisable)
                            cloneRenderer.enabled = sourceRenderer.enabled && sourceRenderer.gameObject.activeInHierarchy;
                    }
                }

                // Modular avatars can replace a clothing renderer's mesh and its
                // bone array together. Copying only sharedMesh leaves the clone bound to
                // stale bones; map the source bindings onto the cloned hierarchy atomically.
                if (Time.time - lastRendererAssetSyncTime >= RendererAssetSyncIntervalSeconds)
                {
                    lastRendererAssetSyncTime = Time.time;
                    var rpArr = rendererPairsArr;
                    for (int i = 0; i < rendererPairCount; ++i)
                    {
                        var pair = rpArr[i];
                        var sourceRenderer = pair.src;
                        var cloneRenderer = pair.dst;
                        if (sourceRenderer == null || cloneRenderer == null || pair.forceDisable) continue;

                        try
                        {
                            var sourceMaterials = sourceRenderer.sharedMaterials;
                            var cloneMaterials = cloneRenderer.sharedMaterials;
                            bool materialsDiffer = sourceMaterials.Length != cloneMaterials.Length;
                            if (!materialsDiffer)
                            {
                                for (int m = 0; m < sourceMaterials.Length; ++m)
                                {
                                    if (sourceMaterials[m] != cloneMaterials[m])
                                    {
                                        materialsDiffer = true;
                                        break;
                                    }
                                }
                            }
                            if (materialsDiffer) cloneRenderer.sharedMaterials = sourceMaterials;

                            var sourceSkinned = sourceRenderer as SkinnedMeshRenderer;
                            var cloneSkinned = cloneRenderer as SkinnedMeshRenderer;
                            if (sourceSkinned != null && cloneSkinned != null)
                            {
                                var sourceBones = sourceSkinned.bones;
                                bool bonesChanged = !SameTransformArray(sourceBones, pair.sourceBonesSnapshot);
                                bool rootChanged = sourceSkinned.rootBone != pair.sourceRootBoneSnapshot;
                                bool meshChanged = sourceSkinned.sharedMesh != pair.sourceMeshSnapshot ||
                                                   cloneSkinned.sharedMesh != sourceSkinned.sharedMesh;

                                if (bonesChanged || rootChanged || meshChanged)
                                {
                                    var mappedBones = new Transform[sourceBones != null ? sourceBones.Length : 0];
                                    bool bindingsMapped = true;
                                    for (int b = 0; b < mappedBones.Length; ++b)
                                    {
                                        var sourceBone = sourceBones[b];
                                        if (sourceBone == null) continue;
                                        if (!TryMapSourceTransformToClone(sourceBone, out var cloneBone))
                                        {
                                            bindingsMapped = false;
                                            break;
                                        }
                                        mappedBones[b] = cloneBone;
                                    }

                                    Transform mappedRoot = null;
                                    if (bindingsMapped && sourceSkinned.rootBone != null &&
                                        !TryMapSourceTransformToClone(sourceSkinned.rootBone, out mappedRoot))
                                        bindingsMapped = false;

                                    // Never point the display clone back at the live avatar's
                                    // skeleton. If any transform cannot be mapped, retain its
                                    // previous valid bindings and retry on the next interval.
                                    if (bindingsMapped)
                                    {
                                        if (meshChanged) cloneSkinned.sharedMesh = sourceSkinned.sharedMesh;
                                        cloneSkinned.bones = mappedBones;
                                        cloneSkinned.rootBone = mappedRoot;

                                        for (int b = 0; b < mappedBones.Length; ++b)
                                        {
                                            if (sourceBones[b] != null && mappedBones[b] != null)
                                                EnsureBonePair(sourceBones[b], mappedBones[b]);
                                        }
                                        if (sourceSkinned.rootBone != null && mappedRoot != null)
                                            EnsureBonePair(sourceSkinned.rootBone, mappedRoot);

                                        pair.sourceMeshSnapshot = sourceSkinned.sharedMesh;
                                        pair.sourceRootBoneSnapshot = sourceSkinned.rootBone;
                                        pair.sourceBonesSnapshot = sourceBones;
                                    }
                                }
                            }

                            var sourceFilter = sourceRenderer.GetComponent<MeshFilter>();
                            var cloneFilter = cloneRenderer.GetComponent<MeshFilter>();
                            if (sourceFilter != null && cloneFilter != null &&
                                cloneFilter.sharedMesh != sourceFilter.sharedMesh)
                                cloneFilter.sharedMesh = sourceFilter.sharedMesh;
                        }
                        catch { }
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
            lastDynamicStateSyncTime = -999f;
            lastRendererAssetSyncTime = -999f;
            buildInProgress = false;

            ApplyVisibilityToAllCameras();
            MelonLogger.Msg($"[OffsetRemover] Clone built -- bonePairs={bonePairCount}, renderers={cloneAvatarRenderers.Count}, headCorrection={(hasHeadCorrection ? "yes" : "no")}; blendshape mirroring disabled.");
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
            cloneTransformPathMap.Clear();
            sourceBindingRoot = srcRoot.transform;
            var allCloneTransforms = clnRoot.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < allCloneTransforms.Length; ++i)
            {
                var t = allCloneTransforms[i];
                if (t == null) continue;
                string p = GetRelativePathFast(t, clnRoot.transform);
                if (!cloneTransformPathMap.ContainsKey(p)) cloneTransformPathMap[p] = t;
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
                                    s.sharedMaterial.shader.name == "SLZ/Icon Billboard")
                };
                var initialSkinned = s as SkinnedMeshRenderer;
                if (initialSkinned != null)
                {
                    rp.sourceMeshSnapshot = initialSkinned.sharedMesh;
                    rp.sourceRootBoneSnapshot = initialSkinned.rootBone;
                    rp.sourceBonesSnapshot = initialSkinned.bones;
                }
                rendererPairsArr[rendererPairCount++] = rp;
                matchedClnR.Add(chosen);
            }
        }

        private static bool SameTransformArray(Transform[] a, Transform[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static bool TryMapSourceTransformToClone(Transform source, out Transform clone)
        {
            clone = null;
            if (source == null || sourceBindingRoot == null) return false;
            string path = GetRelativePathFast(source, sourceBindingRoot);
            return cloneTransformPathMap.TryGetValue(path, out clone) && clone != null;
        }

        private static void EnsureBonePair(Transform source, Transform clone)
        {
            if (source == null || clone == null) return;
            for (int i = 0; i < bonePairCount; ++i)
                if (bonePairsArr[i] != null && bonePairsArr[i].src == source) return;

            EnsureBonePairCapacity(bonePairCount + 1);
            bool inHeadSubtree = IsInHeadSubtreeCached(clone);
            bonePairsArr[bonePairCount++] = new BonePair
            {
                src = source,
                dst = clone,
                isHeadSubtree = inHeadSubtree,
                headRestLocal = inHeadSubtree ? clone.localPosition : Vector3.zero
            };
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

            // Outfit selectors can disable a parent object that also contains shared rig
            // bones. Do not mirror SetActive(false) onto the clone for skeleton nodes or
            // their ancestors: that can deactivate the head/spine and break the whole clone.
            var protectedSkeletonObjects = new System.Collections.Generic.HashSet<Transform>();
            var skinnedRenderers = srcRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < skinnedRenderers.Length; ++i)
            {
                var renderer = skinnedRenderers[i];
                if (renderer == null) continue;
                var bones = renderer.bones;
                if (bones == null) continue;

                for (int j = 0; j < bones.Length; ++j)
                {
                    var bone = bones[j];
                    while (bone != null && bone != srcRoot.transform)
                    {
                        protectedSkeletonObjects.Add(bone);
                        bone = bone.parent;
                    }
                }
            }

            var avatarComponent = srcRoot.GetComponentInChildren<Avatar>(true);
            var sourceAnimator = avatarComponent != null ? avatarComponent.animator : null;
            if (sourceAnimator != null && sourceAnimator.isHuman)
            {
                for (int i = 0; i < (int)HumanBodyBones.LastBone; ++i)
                {
                    var bone = sourceAnimator.GetBoneTransform((HumanBodyBones)i);
                    while (bone != null && bone != srcRoot.transform)
                    {
                        protectedSkeletonObjects.Add(bone);
                        bone = bone.parent;
                    }
                }
            }

            for (int i = 0; i < clnTransforms.Length; ++i)
            {
                var t = clnTransforms[i];
                if (t == null) continue;
                string path = GetRelativePathFast(t, clnRoot.transform);
                if (!cloneByPath.ContainsKey(path)) cloneByPath[path] = t;
            }

            EnsureGameObjectPairCapacity(srcTransforms.Length);
            gameObjectPairCount = 0;
            int protectedCount = 0;
            for (int i = 0; i < srcTransforms.Length; ++i)
            {
                var sourceTransform = srcTransforms[i];
                if (sourceTransform == null) continue;
                string path = GetRelativePathFast(sourceTransform, srcRoot.transform);
                if (!cloneByPath.TryGetValue(path, out var cloneTransform) || cloneTransform == null) continue;

                if (protectedSkeletonObjects.Contains(sourceTransform))
                {
                    protectedCount++;
                    // Instantiate preserves inactive states. Reactivate the clone's rig so
                    // renderers can be selectively hidden via Renderer.enabled instead.
                    if (!cloneTransform.gameObject.activeSelf)
                        cloneTransform.gameObject.SetActive(true);
                    continue;
                }

                gameObjectPairsArr[gameObjectPairCount++] = new GameObjectPair
                {
                    src = sourceTransform.gameObject,
                    dst = cloneTransform.gameObject
                };
            }

            MelonLogger.Msg($"[OffsetRemover] Preserved {protectedCount} skeleton objects; syncing {gameObjectPairCount} outfit objects.");
        }

        private static string GetRendererPairKey(Renderer renderer, Transform root)
        {
            return GetRelativePathFast(renderer.transform, root) + "|" + renderer.GetType().FullName;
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
            cloneTransformPathMap.Clear();
            sourceBindingRoot = null;
            cloneBuiltForAvatarId = 0;
            cloneLayoutSignature = 0;
            pendingAvatarLayoutSignature = 0;
            layoutChangeStableSince = -999f;
            lastDynamicStateSyncTime = -999f;
            lastRendererAssetSyncTime = -999f;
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
