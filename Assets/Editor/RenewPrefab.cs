using UnityEngine;
using UnityEditor;
using UnityEditorInternal;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

public class RenewPrefab : EditorWindow
{
    private Object targetObject = null;
    private GameObject referencePrefab = null;
    private DefaultAsset savePathAsset = null;
    private string savePath = string.Empty;
    private bool isFBX = false;

    private static readonly HashSet<System.Type> SkipComponentTypes = new HashSet<System.Type>
    {
        typeof(Transform),
        typeof(MeshFilter)
    };

    [MenuItem("Tools/Renew Prefab")]
    public static void ShowWindow()
    {
        GetWindow<RenewPrefab>("Renew Prefab");
    }

    void OnGUI()
    {
        GUILayout.Label("Renew Prefab Tool", EditorStyles.boldLabel);
        EditorGUILayout.Space();

        targetObject = EditorGUILayout.ObjectField("Target FBX", targetObject, typeof(GameObject), true);
        if (targetObject != null)
        {
            string _objectPath = AssetDatabase.GetAssetPath(targetObject);
            isFBX = AssetImporter.GetAtPath(_objectPath) as ModelImporter != null;
        }
        else { isFBX = false; }

        referencePrefab = (GameObject)EditorGUILayout.ObjectField("Reference Prefab", referencePrefab, typeof(GameObject), false);

        savePathAsset = (DefaultAsset)EditorGUILayout.ObjectField("Save Path", savePathAsset, typeof(DefaultAsset), false);
        if (savePathAsset != null)
        {
            string _filePath = AssetDatabase.GetAssetPath(savePathAsset);
            if (AssetDatabase.IsValidFolder(_filePath))
                savePath = _filePath;
            else
                Debug.LogWarning("Selected asset is not a valid folder.");
        }
        else { savePath = string.Empty; }

        GUILayout.Space(20);

        GUI.enabled = (targetObject != null) && (isFBX) && (referencePrefab != null) && (!string.IsNullOrEmpty(savePath));
        if (GUILayout.Button("Renew Prefab Process"))
        {
            ProcessRenewPrefab((GameObject)targetObject, referencePrefab, savePath);
        }
        GUI.enabled = true;
    }

    private void ProcessRenewPrefab(GameObject targetFBX, GameObject refPrefab, string destinationPath)
    {
        ApplyModelImporterSettings(targetFBX);

        GameObject targetInstance = EditorUtility.IsPersistent(targetFBX)
            ? (GameObject)PrefabUtility.InstantiatePrefab(targetFBX)
            : targetFBX;

        bool isInstantiated = EditorUtility.IsPersistent(targetFBX);

        if (PrefabUtility.IsPartOfPrefabInstance(targetInstance))
        {
            PrefabUtility.UnpackPrefabInstance(targetInstance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
        }

        List<string> missingLog = new List<string>();

        // 1. 타깃 본 맵 구성
        Dictionary<string, Transform> targetBoneMap = new Dictionary<string, Transform>();
        BuildBoneMap(targetInstance.transform, targetBoneMap);

        // 2. 레퍼런스 -> 타깃 트랜스폼 매핑 딕셔너리
        Dictionary<Transform, Transform> refToTargetTransMap = new Dictionary<Transform, Transform>();

        // 3. 계층 구조 동기화 (FBX에 없고 유니티 상에서 추가된 마지카 클로스/콜라이더 오브젝트 자동 생성)
        SyncHierarchyAndCreateMissing(refPrefab.transform, targetInstance.transform, targetBoneMap, refToTargetTransMap, missingLog);

        // 4. 머티리얼 및 마지카 클로스를 포함한 모든 컴포넌트 복사 & 참조 재매핑
        SyncAllComponentsAndMaterials(refPrefab.transform, targetBoneMap, refToTargetTransMap, missingLog);

        if (!AssetDatabase.IsValidFolder(destinationPath))
        {
            AssetDatabase.CreateFolder(Path.GetDirectoryName(destinationPath), Path.GetFileName(destinationPath));
        }

        string prefabPath = $"{destinationPath}/{targetInstance.name}.prefab";
        PrefabUtility.SaveAsPrefabAsset(targetInstance, prefabPath);
        Debug.Log($"[RenewPrefab] Prefab saved: {prefabPath}");

        if (missingLog.Count > 0)
        {
            string msg = "처리 중 경고 메시지:\n\n" + string.Join("\n", missingLog);
            EditorUtility.DisplayDialog("Renew Prefab 알림", msg, "OK");
        }
        else
        {
            EditorUtility.DisplayDialog("Renew Prefab 성공", "머티리얼 및 마지카 클로스를 포함한 모든 셋팅이 완벽하게 완료되었습니다.", "OK");
        }

        if (isInstantiated)
        {
            DestroyImmediate(targetInstance);
        }
    }

    private void ApplyModelImporterSettings(GameObject targetFBX)
    {
        string assetPath = AssetDatabase.GetAssetPath(targetFBX);
        if (string.IsNullOrEmpty(assetPath)) return;

        ModelImporter importer = AssetImporter.GetAtPath(assetPath) as ModelImporter;
        if (importer == null) return;

        importer.importCameras = false;
        importer.importLights = false;
        importer.meshCompression = ModelImporterMeshCompression.Off;
        importer.isReadable = true;
        importer.weldVertices = false;

        string propName = "legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes";
        PropertyInfo prop = importer.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (prop != null) prop.SetValue(importer, true);

        importer.importBlendShapeNormals = ModelImporterNormals.Import;
        importer.importNormals = ModelImporterNormals.Import;
        importer.normalCalculationMode = ModelImporterNormalCalculationMode.AreaAndAngleWeighted;

        SerializedObject so = new SerializedObject(importer);
        SerializedProperty smoothingAngleProp = so.FindProperty("m_SmoothingAngle");
        if (smoothingAngleProp != null) smoothingAngleProp.floatValue = 60f;

        SerializedProperty tangentModeProp = so.FindProperty("m_TangentCalculationMode");
        if (tangentModeProp != null) tangentModeProp.intValue = 1;

        so.ApplyModifiedProperties();

        importer.importAnimation = true;
        importer.resampleCurves = false;
        importer.SaveAndReimport();
    }

    private void BuildBoneMap(Transform current, Dictionary<string, Transform> map)
    {
        if (!map.ContainsKey(current.name))
        {
            map.Add(current.name, current);
        }

        foreach (Transform child in current)
        {
            BuildBoneMap(child, map);
        }
    }

    // FBX 본 구조 동기화 + FBX에 없고 유니티 씬/프리팹에서 추가 생성되었던 오브젝트(Magica Cloth, Capsule Collider 등) 자동 생성
    private void SyncHierarchyAndCreateMissing(Transform refRoot, Transform targetRoot, Dictionary<string, Transform> targetMap, Dictionary<Transform, Transform> refToTargetTransMap, List<string> missingLog)
    {
        refToTargetTransMap[refRoot] = targetRoot;

        Transform[] refChildren = refRoot.GetComponentsInChildren<Transform>(true);

        foreach (Transform refChild in refChildren)
        {
            if (refChild == refRoot) continue;

            if (targetMap.TryGetValue(refChild.name, out Transform targetChild))
            {
                if (refChild.parent != null && targetMap.TryGetValue(refChild.parent.name, out Transform targetParent))
                {
                    if (targetChild.parent != targetParent)
                    {
                        targetChild.SetParent(targetParent, true);
                        targetChild.SetSiblingIndex(refChild.GetSiblingIndex());
                    }
                }
                refToTargetTransMap[refChild] = targetChild;
            }
            else
            {
                // 타깃 FBX에 없는 유니티 생성 오브젝트를 부모 위치 하위에 새로 인스턴스화
                if (refChild.parent != null && refToTargetTransMap.TryGetValue(refChild.parent, out Transform targetParent))
                {
                    GameObject newGo = new GameObject(refChild.name);
                    Transform newTrans = newGo.transform;
                    newTrans.SetParent(targetParent, false);
                    newTrans.localPosition = refChild.localPosition;
                    newTrans.localRotation = refChild.localRotation;
                    newTrans.localScale = refChild.localScale;
                    newTrans.SetSiblingIndex(refChild.GetSiblingIndex());

                    targetMap[refChild.name] = newTrans;
                    refToTargetTransMap[refChild] = newTrans;
                }
                else
                {
                    missingLog.Add($"[Missing Parent] '{refChild.name}'의 부모 본을 타깃에서 찾을 수 없습니다.");
                }
            }
        }
    }

    private void SyncAllComponentsAndMaterials(Transform refRoot, Dictionary<string, Transform> targetBoneMap, Dictionary<Transform, Transform> refToTargetTransMap, List<string> missingLog)
    {
        Transform[] allRefTransforms = refRoot.GetComponentsInChildren<Transform>(true);
        List<Component> pastedComponents = new List<Component>();

        // 1차 패스: 머티리얼 복사 및 모든 컴포넌트 복사/붙여넣기
        foreach (Transform refTrans in allRefTransforms)
        {
            if (!refToTargetTransMap.TryGetValue(refTrans, out Transform targetTrans)) continue;

            // 1) 머티리얼 및 렌더러 옵션 동기화 (SkinnedMeshRenderer & MeshRenderer)
            SkinnedMeshRenderer srcSMR = refTrans.GetComponent<SkinnedMeshRenderer>();
            SkinnedMeshRenderer dstSMR = targetTrans.GetComponent<SkinnedMeshRenderer>();
            if (srcSMR != null && dstSMR != null)
            {
                dstSMR.sharedMaterials = srcSMR.sharedMaterials;
                dstSMR.quality = srcSMR.quality;
                dstSMR.updateWhenOffscreen = srcSMR.updateWhenOffscreen;
                dstSMR.skinnedMotionVectors = srcSMR.skinnedMotionVectors;
                dstSMR.reflectionProbeUsage = srcSMR.reflectionProbeUsage;
                dstSMR.shadowCastingMode = srcSMR.shadowCastingMode;
                dstSMR.receiveShadows = srcSMR.receiveShadows;
            }

            MeshRenderer srcMR = refTrans.GetComponent<MeshRenderer>();
            MeshRenderer dstMR = targetTrans.GetComponent<MeshRenderer>();
            if (srcMR != null && dstMR != null)
            {
                dstMR.sharedMaterials = srcMR.sharedMaterials;
                dstMR.shadowCastingMode = srcMR.shadowCastingMode;
                dstMR.receiveShadows = srcMR.receiveShadows;
            }

            // 2) 마지카 클로스, 콜라이더, 컨스트레인 등 모든 컴포넌트 복사
            Component[] srcComponents = refTrans.GetComponents<Component>();

            foreach (Component srcComp in srcComponents)
            {
                if (srcComp == null) continue;
                System.Type compType = srcComp.GetType();

                if (SkipComponentTypes.Contains(compType)) continue;
                if (compType == typeof(SkinnedMeshRenderer) || compType == typeof(MeshRenderer)) continue;

                if (!ComponentUtility.CopyComponent(srcComp)) continue;

                Component existingComp = targetTrans.GetComponent(compType);
                Component destComp;

                if (existingComp != null && IsSingleOnlyComponent(compType))
                {
                    ComponentUtility.PasteComponentValues(existingComp);
                    destComp = existingComp;
                }
                else
                {
                    ComponentUtility.PasteComponentAsNew(targetTrans.gameObject);
                    Component[] comps = targetTrans.GetComponents(compType);
                    destComp = comps[comps.Length - 1];
                }

                pastedComponents.Add(destComp);
            }
        }

        // 2차 패스: 모든 복사된 컴포넌트의 내부 참조(Transform, GameObject, Component/Renderer)를 새 FBX 오브젝트로 재매핑
        foreach (Component destComp in pastedComponents)
        {
            RemapSerializedReferences(destComp, refToTargetTransMap);
        }
    }

    private bool IsSingleOnlyComponent(System.Type type)
    {
        return type == typeof(Animator) || type == typeof(AudioSource);
    }

    private void RemapSerializedReferences(Component targetComp, Dictionary<Transform, Transform> refToTargetTransMap)
    {
        if (targetComp == null) return;

        SerializedObject so = new SerializedObject(targetComp);
        SerializedProperty sp = so.GetIterator();

        bool enterChildren = true;
        while (sp.Next(enterChildren))
        {
            enterChildren = true;

            if (sp.propertyType == SerializedPropertyType.ObjectReference && sp.objectReferenceValue != null)
            {
                Object refObj = sp.objectReferenceValue;

                if (refObj is Transform refTrans)
                {
                    if (refToTargetTransMap.TryGetValue(refTrans, out Transform mappedTrans))
                    {
                        sp.objectReferenceValue = mappedTrans;
                    }
                }
                else if (refObj is GameObject refGo)
                {
                    if (refToTargetTransMap.TryGetValue(refGo.transform, out Transform mappedTrans))
                    {
                        sp.objectReferenceValue = mappedTrans.gameObject;
                    }
                }
                else if (refObj is Component refComp)
                {
                    if (refToTargetTransMap.TryGetValue(refComp.transform, out Transform mappedTrans))
                    {
                        Component mappedComp = GetMatchingComponent(refComp, mappedTrans);
                        if (mappedComp != null)
                        {
                            sp.objectReferenceValue = mappedComp;
                        }
                    }
                }
            }
        }
        so.ApplyModifiedProperties();
    }

    private Component GetMatchingComponent(Component refComp, Transform targetTrans)
    {
        if (refComp == null || targetTrans == null) return null;

        System.Type compType = refComp.GetType();
        Component[] srcComps = refComp.transform.GetComponents(compType);
        Component[] dstComps = targetTrans.GetComponents(compType);

        if (dstComps.Length == 0) return null;
        if (dstComps.Length == 1) return dstComps[0];

        int index = System.Array.IndexOf(srcComps, refComp);
        if (index >= 0 && index < dstComps.Length)
        {
            return dstComps[index];
        }

        return dstComps[0];
    }
}