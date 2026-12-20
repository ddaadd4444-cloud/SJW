// ============================================================================
// Script Name : RiggingSafeFBXPostprocessor.cs
// Version     : v1.0.0
// Created     : 2026-12-19
// Author      : Manho Yeom (염만호) | https://ta-yeom.github.io
// Description : FBX 리임포트 시 SkinnedMeshRenderer 본 인덱스 어긋남 및
//               프리팹 리깅 파손을 방지하는 Unity AssetPostprocessor 파이프라인
// ============================================================================

using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace RiggingSafePostprocessor
{
    /// <summary>
    /// FBX 덮어쓰기 및 리임포트 시 모델 임포트 설정을 정규화하고,
    /// 해당 FBX의 Mesh를 참조하는 프로젝트 내 프리팹들의 SkinnedMeshRenderer 본 매핑과
    /// Avatar 참조를 자동으로 동기화하는 3단계 AssetPostprocessor 파이프라인입니다.
    /// </summary>
    public class RiggingSafeFBXPostprocessor : AssetPostprocessor
    {
        private const string LogPrefix = "[RiggingSafeFBX]";
        private const float BoundsEpsilonSqr = 1e-6f;

        /// <summary>
        /// 리임포트 직전 기존 FBX의 메시 버텍스 수 및 본 목록을 임시 보관하는 스냅샷입니다.
        /// </summary>
        private sealed class PreImportSnapshot
        {
            public readonly Dictionary<string, int> MeshVertexCounts =
                new Dictionary<string, int>(StringComparer.Ordinal);

            public readonly HashSet<string> AllBoneNames =
                new HashSet<string>(StringComparer.Ordinal);
        }

        /// <summary>
        /// 새로 임포트된 FBX 내부 SkinnedMeshRenderer의 본 배열·계층·바운즈 정보입니다.
        /// </summary>
        private sealed class FbxSmrSnapshot
        {
            public string SmrName;
            public Mesh SharedMesh;
            public string[] BoneNames;
            public string[] BoneRelativePaths;
            public Vector3[] BoneLocalPositions;
            public Quaternion[] BoneLocalRotations;
            public Vector3[] BoneLocalScales;
            public string RootBoneName;
            public string RootBoneRelativePath;
            public Bounds LocalBounds;
        }

        /// <summary>
        /// 리임포트 전후 비교 및 프리팹 동기화 결과를 모으는 리포트 컨테이너입니다.
        /// </summary>
        private sealed class SyncReport
        {
            public string FbxPath;
            public int ScannedPrefabCount;
            public int UpdatedPrefabCount;
            public int UpdatedSmrCount;
            public int SyncedAvatarCount;
            public readonly List<string> AutoCreatedBones = new List<string>();
            public readonly List<string> MissingOrRenamedBones = new List<string>();
            public readonly List<string> MappingFailures = new List<string>();
            public readonly List<string> TopologyWarnings = new List<string>();

            public bool HasWarnings =>
                MissingOrRenamedBones.Count > 0 ||
                MappingFailures.Count > 0 ||
                TopologyWarnings.Count > 0;
        }

        // 리임포트 전 스냅샷 캐시 (Key: 정규화된 FBX 에셋 경로)
        private static readonly Dictionary<string, PreImportSnapshot> PreImportSnapshots =
            new Dictionary<string, PreImportSnapshot>(StringComparer.OrdinalIgnoreCase);

        // SaveAsPrefabAsset에 의한 중첩 콜백 재진입 방지 플래그
        private static bool _isProcessing;

        // ====================================================================
        // Stage 1. 임포트 규칙 정규화 및 리임포트 전 스냅샷 캐싱
        // ====================================================================
        private void OnPreprocessModel()
        {
            if (!IsFbxAsset(assetPath))
            {
                return;
            }

            FBXImportProfile profile = FBXImportProfile.FindActiveProfile();
            if (profile != null)
            {
                if (!profile.enableAutoSync || !profile.MatchesAssetPath(assetPath))
                {
                    return;
                }

                ModelImporter importer = assetImporter as ModelImporter;
                if (importer != null)
                {
                    // 프로파일이 존재하는 경우에만 ModelImporter 규칙 정규화 적용
                    importer.meshCompression = profile.meshCompression;
                    importer.weldVertices = profile.weldVertices;
                    importer.isReadable = profile.isReadable;
                    importer.importCameras = profile.importCameras;
                    importer.importLights = profile.importLights;
                }
            }

            // 리임포트 전 기존 메시 버텍스 수 및 본 목록 캐시 (토폴로지/계층 변경 감지용)
            CachePreImportSnapshot(assetPath);
        }

        // ====================================================================
        // Stage 2 & 3. 연결 프리팹 자동 탐색·본 재매핑 및 Diff 경고 리포트
        // ====================================================================
        private static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            if (_isProcessing || importedAssets == null || importedAssets.Length == 0)
            {
                return;
            }

            FBXImportProfile profile = FBXImportProfile.FindActiveProfile();
            // 프로파일이 명시적으로 비활성화된 경우에만 중단 (프로파일이 없으면 무설정 기본 모드로 자동 동작)
            if (profile != null && !profile.enableAutoSync)
            {
                return;
            }

            List<string> targetFbxPaths = null;
            for (int i = 0; i < importedAssets.Length; i++)
            {
                string path = importedAssets[i];
                if (IsFbxAsset(path) && (profile == null || profile.MatchesAssetPath(path)))
                {
                    if (targetFbxPaths == null)
                    {
                        targetFbxPaths = new List<string>();
                    }
                    targetFbxPaths.Add(path);
                }
            }

            if (targetFbxPaths == null || targetFbxPaths.Count == 0)
            {
                return;
            }

            _isProcessing = true;
            try
            {
                for (int i = 0; i < targetFbxPaths.Count; i++)
                {
                    ProcessReimportedFbx(targetFbxPaths[i], profile);
                }
            }
            finally
            {
                _isProcessing = false;
            }
        }

        private static void ProcessReimportedFbx(string fbxPath, FBXImportProfile profile)
        {
            string normalizedFbxPath = NormalizePath(fbxPath);
            PreImportSnapshots.TryGetValue(normalizedFbxPath, out PreImportSnapshot preSnapshot);
            PreImportSnapshots.Remove(normalizedFbxPath);

            UnityEngine.Object[] subAssets = AssetDatabase.LoadAllAssetsAtPath(fbxPath);
            GameObject fbxRoot = AssetDatabase.LoadAssetAtPath<GameObject>(fbxPath);
            if (fbxRoot == null || subAssets == null || subAssets.Length == 0)
            {
                return;
            }

            // 새로 임포트된 FBX의 Mesh, Avatar, SkinnedMeshRenderer 정보 수집
            Dictionary<string, int> newMeshVertexCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            HashSet<Mesh> fbxMeshes = new HashSet<Mesh>();
            Avatar fbxAvatar = null;

            for (int i = 0; i < subAssets.Length; i++)
            {
                UnityEngine.Object sub = subAssets[i];
                if (sub is Mesh mesh)
                {
                    fbxMeshes.Add(mesh);
                    newMeshVertexCounts[mesh.name] = mesh.vertexCount;
                }
                else if (sub is Avatar avatar && fbxAvatar == null)
                {
                    fbxAvatar = avatar;
                }
            }

            if (fbxMeshes.Count == 0)
            {
                return;
            }

            Dictionary<Mesh, FbxSmrSnapshot> smrSnapshotByMesh = new Dictionary<Mesh, FbxSmrSnapshot>();
            Dictionary<string, Transform> fbxTransformByPath = new Dictionary<string, Transform>(StringComparer.Ordinal);
            HashSet<string> newBoneNames = new HashSet<string>(StringComparer.Ordinal);

            BuildTransformPathMap(fbxRoot.transform, fbxTransformByPath);

            SkinnedMeshRenderer[] fbxSmrs = fbxRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < fbxSmrs.Length; i++)
            {
                SkinnedMeshRenderer smr = fbxSmrs[i];
                if (smr == null || smr.sharedMesh == null || !fbxMeshes.Contains(smr.sharedMesh))
                {
                    continue;
                }

                FbxSmrSnapshot snap = CaptureSmrSnapshot(fbxRoot.transform, smr, newBoneNames);
                if (!smrSnapshotByMesh.ContainsKey(smr.sharedMesh))
                {
                    smrSnapshotByMesh.Add(smr.sharedMesh, snap);
                }
            }

            SyncReport report = new SyncReport { FbxPath = fbxPath };

            bool syncAvatarOnReimport = profile == null || profile.syncAvatarOnReimport;
            bool warnOnTopologyChange = profile == null || profile.warnOnTopologyChange;

            // 리임포트 전 스냅샷과 비교해 토폴로지/누락 본 변경 감지
            if (preSnapshot != null)
            {
                if (warnOnTopologyChange)
                {
                    DetectTopologyChanges(preSnapshot, newMeshVertexCounts, report);
                }
                DetectMissingBones(preSnapshot, newBoneNames, report);
            }

            // 해당 FBX를 의존성으로 가지는 프로젝트 내 프리팹 탐색 및 안전 재매핑
            List<string> dependentPrefabs = FindDependentPrefabs(normalizedFbxPath);
            report.ScannedPrefabCount = dependentPrefabs.Count;

            for (int i = 0; i < dependentPrefabs.Count; i++)
            {
                SyncPrefab(
                    dependentPrefabs[i],
                    normalizedFbxPath,
                    fbxMeshes,
                    smrSnapshotByMesh,
                    fbxTransformByPath,
                    fbxAvatar,
                    syncAvatarOnReimport,
                    report);
            }

            EmitConsoleReport(report);
        }

        private static void SyncPrefab(
            string prefabPath,
            string normalizedFbxPath,
            HashSet<Mesh> fbxMeshes,
            Dictionary<Mesh, FbxSmrSnapshot> smrSnapshotByMesh,
            Dictionary<string, Transform> fbxTransformByPath,
            Avatar fbxAvatar,
            bool syncAvatarOnReimport,
            SyncReport report)
        {
            GameObject prefabRoot = null;
            try
            {
                prefabRoot = PrefabUtility.LoadPrefabContents(prefabPath);
                if (prefabRoot == null)
                {
                    return;
                }

                bool prefabModified = false;
                bool referencesTargetMesh = false;

                // 프리팹 내부 Transform 인덱스 구축 (경로 맵 + 이름 맵)
                Dictionary<string, Transform> prefabPathMap = new Dictionary<string, Transform>(StringComparer.Ordinal);
                Dictionary<string, List<Transform>> prefabNameMap = new Dictionary<string, List<Transform>>(StringComparer.Ordinal);
                BuildPrefabTransformMaps(prefabRoot.transform, prefabPathMap, prefabNameMap);

                // 1) SkinnedMeshRenderer 본 배열, rootBone, localBounds 재매핑
                //    (기존 머티리얼, Magica Cloth, 콜라이더, 커스텀 컴포넌트는 일절 건드리지 않음)
                SkinnedMeshRenderer[] prefabSmrs = prefabRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                for (int i = 0; i < prefabSmrs.Length; i++)
                {
                    SkinnedMeshRenderer prefabSmr = prefabSmrs[i];
                    if (prefabSmr == null || prefabSmr.sharedMesh == null)
                    {
                        continue;
                    }

                    if (!fbxMeshes.Contains(prefabSmr.sharedMesh))
                    {
                        continue;
                    }

                    referencesTargetMesh = true;

                    if (!smrSnapshotByMesh.TryGetValue(prefabSmr.sharedMesh, out FbxSmrSnapshot fbxSnap))
                    {
                        continue;
                    }

                    bool smrChanged = RemapSkinnedMeshRenderer(
                        prefabPath,
                        prefabRoot.transform,
                        prefabSmr,
                        fbxSnap,
                        fbxTransformByPath,
                        prefabPathMap,
                        prefabNameMap,
                        report);

                    if (smrChanged)
                    {
                        prefabModified = true;
                        report.UpdatedSmrCount++;
                    }
                }

                // 2) Animator.avatar 동기화
                if (syncAvatarOnReimport && fbxAvatar != null)
                {
                    Animator[] animators = prefabRoot.GetComponentsInChildren<Animator>(true);
                    for (int i = 0; i < animators.Length; i++)
                    {
                        Animator animator = animators[i];
                        if (animator == null)
                        {
                            continue;
                        }

                        bool shouldSyncAvatar = false;
                        if (animator.avatar != null)
                        {
                            string avatarPath = NormalizePath(AssetDatabase.GetAssetPath(animator.avatar));
                            if (avatarPath.Equals(normalizedFbxPath, StringComparison.OrdinalIgnoreCase) &&
                                animator.avatar != fbxAvatar)
                            {
                                shouldSyncAvatar = true;
                            }
                        }
                        else if (referencesTargetMesh && HasBrokenAvatarReference(animator))
                        {
                            shouldSyncAvatar = true;
                        }

                        if (shouldSyncAvatar)
                        {
                            animator.avatar = fbxAvatar;
                            prefabModified = true;
                            report.SyncedAvatarCount++;
                        }
                    }
                }

                if (prefabModified)
                {
                    PrefabUtility.SaveAsPrefabAsset(prefabRoot, prefabPath);
                    report.UpdatedPrefabCount++;
                }
            }
            catch (Exception ex)
            {
                report.MappingFailures.Add($"{prefabPath} — 프리팹 처리 중 예외 발생: {ex.Message}");
            }
            finally
            {
                if (prefabRoot != null)
                {
                    PrefabUtility.UnloadPrefabContents(prefabRoot);
                }
            }
        }

        private static bool RemapSkinnedMeshRenderer(
            string prefabPath,
            Transform prefabRootTransform,
            SkinnedMeshRenderer prefabSmr,
            FbxSmrSnapshot fbxSnap,
            Dictionary<string, Transform> fbxTransformByPath,
            Dictionary<string, Transform> prefabPathMap,
            Dictionary<string, List<Transform>> prefabNameMap,
            SyncReport report)
        {
            bool changed = false;

            // 1) SMR.bones 재매핑 (누락된 신규 본은 FBX 계층 기준 동일 부모 아래 자동 생성)
            int boneCount = fbxSnap.BoneNames.Length;
            Transform[] remappedBones = new Transform[boneCount];
            Transform[] currentBones = prefabSmr.bones;

            for (int b = 0; b < boneCount; b++)
            {
                string boneName = fbxSnap.BoneNames[b];
                string boneRelPath = fbxSnap.BoneRelativePaths[b];

                if (string.IsNullOrEmpty(boneName))
                {
                    continue;
                }

                Transform matched = FindMatchingBone(boneName, boneRelPath, prefabPathMap, prefabNameMap);
                if (matched == null)
                {
                    matched = TryCreateMissingBoneHierarchy(
                        prefabPath,
                        prefabRootTransform,
                        boneRelPath,
                        fbxTransformByPath,
                        prefabPathMap,
                        prefabNameMap,
                        report);
                }

                if (matched == null)
                {
                    report.MappingFailures.Add(
                        $"{prefabPath} [{prefabSmr.name}] — 본 '{boneName}' (경로: {boneRelPath}) 매핑 실패");
                }

                remappedBones[b] = matched;
            }

            if (!AreBoneArraysEqual(currentBones, remappedBones))
            {
                prefabSmr.bones = remappedBones;
                changed = true;
            }

            // 2) SMR.rootBone 재매핑
            if (!string.IsNullOrEmpty(fbxSnap.RootBoneName))
            {
                Transform matchedRoot = FindMatchingBone(
                    fbxSnap.RootBoneName,
                    fbxSnap.RootBoneRelativePath,
                    prefabPathMap,
                    prefabNameMap);

                if (matchedRoot == null)
                {
                    matchedRoot = TryCreateMissingBoneHierarchy(
                        prefabPath,
                        prefabRootTransform,
                        fbxSnap.RootBoneRelativePath,
                        fbxTransformByPath,
                        prefabPathMap,
                        prefabNameMap,
                        report);
                }

                if (matchedRoot != null)
                {
                    if (prefabSmr.rootBone != matchedRoot)
                    {
                        prefabSmr.rootBone = matchedRoot;
                        changed = true;
                    }
                }
                else
                {
                    report.MappingFailures.Add(
                        $"{prefabPath} [{prefabSmr.name}] — RootBone '{fbxSnap.RootBoneName}' 매핑 실패");
                }
            }

            // 3) SMR.localBounds 동기화
            if (!AreBoundsApproximatelyEqual(prefabSmr.localBounds, fbxSnap.LocalBounds))
            {
                prefabSmr.localBounds = fbxSnap.LocalBounds;
                changed = true;
            }

            return changed;
        }

        // ====================================================================
        // 신규 본 계층 자동 생성 유틸리티
        // ====================================================================
        private static Transform TryCreateMissingBoneHierarchy(
            string prefabPath,
            Transform prefabRootTransform,
            string fbxRelativePath,
            Dictionary<string, Transform> fbxTransformByPath,
            Dictionary<string, Transform> prefabPathMap,
            Dictionary<string, List<Transform>> prefabNameMap,
            SyncReport report)
        {
            if (string.IsNullOrEmpty(fbxRelativePath) ||
                !fbxTransformByPath.ContainsKey(fbxRelativePath))
            {
                return null;
            }

            string[] segments = fbxRelativePath.Split('/');
            if (segments.Length < 2)
            {
                // 최상위 루트 본 자체를 찾지 못한 경우 임의 생성하지 않고 경고로 위임
                return null;
            }

            // 상위 부모로 거슬러 올라가며 프리팹에 존재하는 가장 가까운 조상 본 탐색
            int anchorIndex = -1;
            Transform anchorPrefabTransform = null;

            for (int depth = segments.Length - 2; depth >= 0; depth--)
            {
                string ancestorPath = JoinSegments(segments, depth + 1);
                string ancestorName = segments[depth];

                Transform foundAncestor = FindMatchingBone(ancestorName, ancestorPath, prefabPathMap, prefabNameMap);
                if (foundAncestor != null)
                {
                    anchorIndex = depth;
                    anchorPrefabTransform = foundAncestor;
                    break;
                }
            }

            if (anchorPrefabTransform == null)
            {
                return null;
            }

            // 찾은 조상 아래로 누락된 신규 본 Transform들을 FBX 로컬 트랜스폼 기준으로 순차 생성
            Transform currentParent = anchorPrefabTransform;
            for (int depth = anchorIndex + 1; depth < segments.Length; depth++)
            {
                string stepFbxPath = JoinSegments(segments, depth + 1);
                string boneName = segments[depth];

                Transform existingChild = currentParent.Find(boneName);
                if (existingChild != null)
                {
                    currentParent = existingChild;
                    continue;
                }

                GameObject newBoneGo = new GameObject(boneName);
                Transform newBoneTr = newBoneGo.transform;
                newBoneTr.SetParent(currentParent, false);

                if (fbxTransformByPath.TryGetValue(stepFbxPath, out Transform sourceFbxTr) && sourceFbxTr != null)
                {
                    newBoneTr.localPosition = sourceFbxTr.localPosition;
                    newBoneTr.localRotation = sourceFbxTr.localRotation;
                    newBoneTr.localScale = sourceFbxTr.localScale;
                }

                RegisterTransformInMaps(prefabRootTransform, newBoneTr, prefabPathMap, prefabNameMap);
                report.AutoCreatedBones.Add($"{prefabPath} — 신규 본 자동 생성: {currentParent.name}/{boneName}");
                currentParent = newBoneTr;
            }

            return currentParent;
        }

        // ====================================================================
        // 스냅샷 수집, Diff 감지, 탐색 및 비교 헬퍼
        // ====================================================================
        private static void CachePreImportSnapshot(string fbxPath)
        {
            string normalizedPath = NormalizePath(fbxPath);
            UnityEngine.Object[] existingAssets;
            try
            {
                existingAssets = AssetDatabase.LoadAllAssetsAtPath(fbxPath);
            }
            catch
            {
                return;
            }

            if (existingAssets == null || existingAssets.Length == 0)
            {
                return;
            }

            PreImportSnapshot snapshot = new PreImportSnapshot();
            bool hasData = false;

            for (int i = 0; i < existingAssets.Length; i++)
            {
                UnityEngine.Object obj = existingAssets[i];
                if (obj is Mesh mesh)
                {
                    snapshot.MeshVertexCounts[mesh.name] = mesh.vertexCount;
                    hasData = true;
                }
                else if (obj is SkinnedMeshRenderer smr)
                {
                    Transform[] bones = smr.bones;
                    if (bones != null)
                    {
                        for (int b = 0; b < bones.Length; b++)
                        {
                            if (bones[b] != null)
                            {
                                snapshot.AllBoneNames.Add(bones[b].name);
                                hasData = true;
                            }
                        }
                    }
                }
            }

            if (hasData)
            {
                PreImportSnapshots[normalizedPath] = snapshot;
            }
        }

        private static FbxSmrSnapshot CaptureSmrSnapshot(
            Transform fbxRoot,
            SkinnedMeshRenderer smr,
            HashSet<string> collectedBoneNames)
        {
            Transform[] bones = smr.bones ?? Array.Empty<Transform>();
            int count = bones.Length;

            FbxSmrSnapshot snap = new FbxSmrSnapshot
            {
                SmrName = smr.name,
                SharedMesh = smr.sharedMesh,
                BoneNames = new string[count],
                BoneRelativePaths = new string[count],
                BoneLocalPositions = new Vector3[count],
                BoneLocalRotations = new Quaternion[count],
                BoneLocalScales = new Vector3[count],
                RootBoneName = smr.rootBone != null ? smr.rootBone.name : string.Empty,
                RootBoneRelativePath = smr.rootBone != null ? GetRelativePath(fbxRoot, smr.rootBone) : string.Empty,
                LocalBounds = smr.localBounds
            };

            for (int i = 0; i < count; i++)
            {
                Transform bone = bones[i];
                if (bone == null)
                {
                    continue;
                }

                snap.BoneNames[i] = bone.name;
                snap.BoneRelativePaths[i] = GetRelativePath(fbxRoot, bone);
                snap.BoneLocalPositions[i] = bone.localPosition;
                snap.BoneLocalRotations[i] = bone.localRotation;
                snap.BoneLocalScales[i] = bone.localScale;
                collectedBoneNames.Add(bone.name);
            }

            return snap;
        }

        private static void DetectTopologyChanges(
            PreImportSnapshot preSnapshot,
            Dictionary<string, int> newMeshVertexCounts,
            SyncReport report)
        {
            foreach (KeyValuePair<string, int> kv in preSnapshot.MeshVertexCounts)
            {
                if (newMeshVertexCounts.TryGetValue(kv.Key, out int newCount) && kv.Value != newCount)
                {
                    report.TopologyWarnings.Add(
                        $"메시 '{kv.Key}' 버텍스 수 변경 ({kv.Value} -> {newCount}) — Magica Cloth 2 Mesh Cloth 등 버텍스 인덱스 의존 컴포넌트 재빌드가 필요합니다.");
                }
            }
        }

        private static void DetectMissingBones(
            PreImportSnapshot preSnapshot,
            HashSet<string> newBoneNames,
            SyncReport report)
        {
            foreach (string oldBoneName in preSnapshot.AllBoneNames)
            {
                if (!newBoneNames.Contains(oldBoneName))
                {
                    report.MissingOrRenamedBones.Add(
                        $"기존 본 '{oldBoneName}'이(가) 새 FBX에서 사라졌습니다 (이름 변경 또는 삭제됨 — 수동 확인 필요).");
                }
            }
        }

        private static List<string> FindDependentPrefabs(string normalizedFbxPath)
        {
            List<string> results = new List<string>();
            string[] prefabGuids = AssetDatabase.FindAssets("t:Prefab");
            if (prefabGuids == null || prefabGuids.Length == 0)
            {
                return results;
            }

            for (int i = 0; i < prefabGuids.Length; i++)
            {
                string prefabPath = AssetDatabase.GUIDToAssetPath(prefabGuids[i]);
                if (string.IsNullOrEmpty(prefabPath) ||
                    !prefabPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                    !prefabPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] deps = AssetDatabase.GetDependencies(prefabPath, true);
                for (int d = 0; d < deps.Length; d++)
                {
                    if (NormalizePath(deps[d]).Equals(normalizedFbxPath, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(prefabPath);
                        break;
                    }
                }
            }

            // 베이스 프리팹이 베리언트 프리팹보다 먼저 갱신되도록 상속 깊이 오름차순 정렬
            results.Sort((a, b) => GetPrefabVariantDepth(a).CompareTo(GetPrefabVariantDepth(b)));

            return results;
        }

        private static int GetPrefabVariantDepth(string prefabPath)
        {
            int depth = 0;
            GameObject asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            while (asset != null && PrefabUtility.IsPartOfVariantPrefab(asset))
            {
                GameObject parent = PrefabUtility.GetCorrespondingObjectFromSource(asset);
                if (parent == null || parent == asset)
                {
                    break;
                }

                asset = parent;
                depth++;
                if (depth > 16)
                {
                    break;
                }
            }

            return depth;
        }

        private static void BuildTransformPathMap(Transform root, Dictionary<string, Transform> pathMap)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                string relPath = GetRelativePath(root, all[i]);
                if (!string.IsNullOrEmpty(relPath) && !pathMap.ContainsKey(relPath))
                {
                    pathMap.Add(relPath, all[i]);
                }
            }
        }

        private static void BuildPrefabTransformMaps(
            Transform root,
            Dictionary<string, Transform> pathMap,
            Dictionary<string, List<Transform>> nameMap)
        {
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform tr = all[i];
                string relPath = GetRelativePath(root, tr);
                if (!string.IsNullOrEmpty(relPath) && !pathMap.ContainsKey(relPath))
                {
                    pathMap.Add(relPath, tr);
                }

                if (!nameMap.TryGetValue(tr.name, out List<Transform> list))
                {
                    list = new List<Transform>();
                    nameMap.Add(tr.name, list);
                }
                list.Add(tr);
            }
        }

        private static void RegisterTransformInMaps(
            Transform root,
            Transform tr,
            Dictionary<string, Transform> pathMap,
            Dictionary<string, List<Transform>> nameMap)
        {
            string relPath = GetRelativePath(root, tr);
            if (!string.IsNullOrEmpty(relPath))
            {
                pathMap[relPath] = tr;
            }

            if (!nameMap.TryGetValue(tr.name, out List<Transform> list))
            {
                list = new List<Transform>();
                nameMap.Add(tr.name, list);
            }
            if (!list.Contains(tr))
            {
                list.Add(tr);
            }
        }

        private static Transform FindMatchingBone(
            string boneName,
            string fbxRelativePath,
            Dictionary<string, Transform> prefabPathMap,
            Dictionary<string, List<Transform>> prefabNameMap)
        {
            // 1순위: 루트 기준 상대 경로 완전 일치
            if (!string.IsNullOrEmpty(fbxRelativePath) &&
                prefabPathMap.TryGetValue(fbxRelativePath, out Transform exactMatch))
            {
                return exactMatch;
            }

            // 2순위: 본 이름 일치 (프리팹에 별도 래퍼 노드가 감싸고 있는 경우 대응)
            if (!prefabNameMap.TryGetValue(boneName, out List<Transform> candidates) || candidates.Count == 0)
            {
                return null;
            }

            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            // 동명 본이 여러 개인 경우 상위 부모 이름 일치 개수가 가장 많은 본 선택
            string[] targetSegments = string.IsNullOrEmpty(fbxRelativePath)
                ? Array.Empty<string>()
                : fbxRelativePath.Split('/');

            Transform best = candidates[0];
            int bestScore = -1;

            for (int i = 0; i < candidates.Count; i++)
            {
                Transform candidate = candidates[i];
                int score = ComputeSuffixMatchScore(candidate, targetSegments);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        private static int ComputeSuffixMatchScore(Transform candidate, string[] targetSegments)
        {
            int score = 0;
            Transform current = candidate;
            int idx = targetSegments.Length - 1;

            while (current != null && idx >= 0)
            {
                if (current.name.Equals(targetSegments[idx], StringComparison.Ordinal))
                {
                    score++;
                }
                else
                {
                    break;
                }

                current = current.parent;
                idx--;
            }

            return score;
        }

        private static bool HasBrokenAvatarReference(Animator animator)
        {
            using (SerializedObject so = new SerializedObject(animator))
            {
                SerializedProperty avatarProp = so.FindProperty("m_Avatar");
                if (avatarProp == null)
                {
                    return false;
                }

                // objectReferenceValue는 null이지만 instanceID가 0이 아닌 경우 깨진(Missing) 참조
                return avatarProp.objectReferenceValue == null && avatarProp.objectReferenceInstanceIDValue != 0;
            }
        }

        private static bool AreBoneArraysEqual(Transform[] a, Transform[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static bool AreBoundsApproximatelyEqual(Bounds a, Bounds b)
        {
            return (a.center - b.center).sqrMagnitude <= BoundsEpsilonSqr &&
                   (a.size - b.size).sqrMagnitude <= BoundsEpsilonSqr;
        }

        private static string GetRelativePath(Transform root, Transform target)
        {
            if (target == null || target == root)
            {
                return string.Empty;
            }

            Stack<string> stack = new Stack<string>();
            Transform current = target;
            while (current != null && current != root)
            {
                stack.Push(current.name);
                current = current.parent;
            }

            return string.Join("/", stack);
        }

        private static string JoinSegments(string[] segments, int count)
        {
            if (count <= 0)
            {
                return string.Empty;
            }

            return string.Join("/", segments, 0, count);
        }

        private static bool IsFbxAsset(string path)
        {
            return !string.IsNullOrEmpty(path) &&
                   path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePath(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/').Trim();
        }

        // ====================================================================
        // Stage 3. Unity 콘솔 Diff 경고 및 동기화 요약 리포트 출력
        // ====================================================================
        private static void EmitConsoleReport(SyncReport report)
        {
            if (report.HasWarnings)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"{LogPrefix} 리임포트 검증 경고 리포트 — {report.FbxPath}");
                sb.AppendLine(
                    $"  요약: 검사 프리팹 {report.ScannedPrefabCount}개 / 갱신 프리팹 {report.UpdatedPrefabCount}개 / " +
                    $"재매핑 SMR {report.UpdatedSmrCount}개 / 동기화 Avatar {report.SyncedAvatarCount}개");

                AppendSection(sb, "[토폴로지 / 버텍스 수 변경 경고]", report.TopologyWarnings);
                AppendSection(sb, "[누락 / 이름 변경 / 삭제된 본]", report.MissingOrRenamedBones);
                AppendSection(sb, "[프리팹 본 매핑 실패]", report.MappingFailures);
                AppendSection(sb, "[자동 생성된 신규 본]", report.AutoCreatedBones);

                Debug.LogWarning(sb.ToString());
                return;
            }

            if (report.UpdatedPrefabCount > 0 || report.AutoCreatedBones.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"{LogPrefix} 리임포트 자동 동기화 완료 — {report.FbxPath}");
                sb.AppendLine(
                    $"  요약: 검사 프리팹 {report.ScannedPrefabCount}개 / 갱신 프리팹 {report.UpdatedPrefabCount}개 / " +
                    $"재매핑 SMR {report.UpdatedSmrCount}개 / 동기화 Avatar {report.SyncedAvatarCount}개");
                AppendSection(sb, "[자동 생성된 신규 본]", report.AutoCreatedBones);

                Debug.Log(sb.ToString());
            }
        }

        private static void AppendSection(StringBuilder sb, string title, List<string> items)
        {
            if (items == null || items.Count == 0)
            {
                return;
            }

            sb.AppendLine($"  {title} ({items.Count}건)");
            for (int i = 0; i < items.Count; i++)
            {
                sb.AppendLine($"    - {items[i]}");
            }
        }
    }
}
