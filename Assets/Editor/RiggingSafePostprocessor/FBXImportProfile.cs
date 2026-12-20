// ============================================================================
// Script Name : FBXImportProfile.cs
// Version     : v1.0.0
// Created     : 2026-12-19
// Author      : Manho Yeom (염만호) | https://ta-yeom.github.io
// Description : FBX 리임포트 시 SkinnedMeshRenderer 본 인덱스 어긋남 및
//               프리팹 리깅 파손을 방지하는 Unity AssetPostprocessor 파이프라인
// ============================================================================

using System;
using UnityEditor;
using UnityEngine;

namespace RiggingSafePostprocessor
{
    /// <summary>
    /// 프로젝트별 FBX 임포트 정규화 및 프리팹 리깅 보호 동작을 제어하는 ScriptableObject 프로파일입니다.
    /// 코드 수정 없이 Inspector에서 규칙을 켜고 끄거나 대상 폴더를 지정할 수 있습니다.
    /// </summary>
    [CreateAssetMenu(
        fileName = "FBXImportProfile",
        menuName = "TA Pipeline/Rigging-Safe FBX Import Profile",
        order = 100)]
    public class FBXImportProfile : ScriptableObject
    {
        [Header("Pipeline Control")]
        [Tooltip("활성화 시 대상 폴더의 FBX 리임포트에 임포트 규칙 적용 및 프리팹 본 자동 재매핑을 수행합니다.")]
        public bool enableAutoSync = true;

        [Tooltip("규칙을 적용할 폴더 경로 목록입니다 (예: Assets/Characters). 비어 있으면 프로젝트 내 모든 FBX에 적용됩니다.")]
        public string[] targetFolderPaths = Array.Empty<string>();

        [Header("Model Importer Normalization")]
        [Tooltip("메시 압축 수준입니다. 버텍스/웨이트 정밀도 유지 및 리깅 안정성을 위해 Off를 권장합니다.")]
        public ModelImporterMeshCompression meshCompression = ModelImporterMeshCompression.Off;

        [Tooltip("버텍스 병합 여부입니다. false로 유지해야 리임포트 시 버텍스 인덱스 변경을 방지할 수 있습니다.")]
        public bool weldVertices = false;

        [Tooltip("메시 Read/Write 활성화 여부입니다. 런타임/물리 시뮬레이션(Mesh Cloth 등) 참조에 필요합니다.")]
        public bool isReadable = true;

        [Tooltip("FBX 내 카메라 임포트 여부입니다.")]
        public bool importCameras = false;

        [Tooltip("FBX 내 라이트 임포트 여부입니다.")]
        public bool importLights = false;

        [Header("Prefab Rigging Sync & Safety")]
        [Tooltip("프리팹의 Animator가 해당 FBX의 Avatar를 참조 중인 경우 갱신된 Avatar 서브에셋으로 자동 동기화합니다.")]
        public bool syncAvatarOnReimport = true;

        [Tooltip("리임포트 전후 메시 버텍스 수(토폴로지) 변경이 감지되면 Magica Cloth 등 버텍스 의존 컴포넌트 경고 리포트를 출력합니다.")]
        public bool warnOnTopologyChange = true;

        /// <summary>
        /// 전달된 FBX 에셋 경로가 프로파일의 대상 폴더 조건에 해당하는지 판별합니다.
        /// targetFolderPaths가 비어 있으면 전체 프로젝트 FBX에 적용합니다.
        /// </summary>
        public bool MatchesAssetPath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
            {
                return false;
            }

            if (targetFolderPaths == null || targetFolderPaths.Length == 0)
            {
                return true;
            }

            string normalizedAssetPath = NormalizePath(assetPath);
            bool hasValidFilter = false;

            for (int i = 0; i < targetFolderPaths.Length; i++)
            {
                string rawFolder = targetFolderPaths[i];
                if (string.IsNullOrWhiteSpace(rawFolder))
                {
                    continue;
                }

                hasValidFilter = true;
                string normalizedFolder = NormalizePath(rawFolder).TrimEnd('/');

                if (normalizedAssetPath.Equals(normalizedFolder, StringComparison.OrdinalIgnoreCase) ||
                    normalizedAssetPath.StartsWith(normalizedFolder + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 필터 배열에 공백 문자열만 들어 있는 경우 전체 적용으로 간주
            return !hasValidFilter;
        }

        /// <summary>
        /// 프로젝트 내에서 첫 번째 유효한 FBXImportProfile 에셋을 검색해 반환합니다.
        /// </summary>
        public static FBXImportProfile FindActiveProfile()
        {
            string[] guids = AssetDatabase.FindAssets("t:FBXImportProfile");
            if (guids == null || guids.Length == 0)
            {
                return null;
            }

            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                FBXImportProfile profile = AssetDatabase.LoadAssetAtPath<FBXImportProfile>(path);
                if (profile != null)
                {
                    return profile;
                }
            }

            return null;
        }

        /// <summary>
        /// Unity 상단 메뉴에서 프로파일을 바로 선택하거나 기본 경로에 생성하는 편의 기능입니다.
        /// </summary>
        [MenuItem("Tools/Rigging-Safe FBX/Select or Create Import Profile")]
        private static void SelectOrCreateProfileMenu()
        {
            FBXImportProfile existing = FindActiveProfile();
            if (existing != null)
            {
                Selection.activeObject = existing;
                EditorGUIUtility.PingObject(existing);
                return;
            }

            const string defaultAssetPath = "Assets/FBXImportProfile.asset";
            string uniquePath = AssetDatabase.GenerateUniqueAssetPath(defaultAssetPath);

            FBXImportProfile created = CreateInstance<FBXImportProfile>();
            AssetDatabase.CreateAsset(created, uniquePath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Selection.activeObject = created;
            EditorGUIUtility.PingObject(created);
            Debug.Log($"[RiggingSafeFBX] 기본 FBXImportProfile을 생성했습니다: {uniquePath}");
        }

        private static string NormalizePath(string path)
        {
            return path.Replace('\\', '/').Trim();
        }
    }
}
