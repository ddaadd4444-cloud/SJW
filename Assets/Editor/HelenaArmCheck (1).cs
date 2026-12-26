#if UNITY_EDITOR
// SJW v2 • Unity 2022.3 / Animation Rigging 1.2.1. Save in Assets/Editor.
// Snapshot only. No writes to the Animator, transforms, mesh, scene or rig.
using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations.Rigging;

namespace SJW.Diagnostics
{
    public sealed class HelenaArmCheck : EditorWindow
    {
        [SerializeField] Animator actor;
        [SerializeField] string report = "";
        readonly Plot[] plots = new Plot[2];
        int side;
        float view;
        Vector2 scroll;

        [MenuItem("Tools/SJW/Helena Arm Check")]
        static void ShowWindow()
        {
            var w = GetWindow<HelenaArmCheck>("Helena Arm Check");
            w.minSize = new Vector2(410, 460);
            w.UseSelection();
            w.Show();
        }

        void UseSelection()
        {
            var go = Selection.activeGameObject;
            if (!go) return;
            var a = go.GetComponentInParent<Animator>(true);
            if (a && a.gameObject.scene.IsValid()) actor = a;
        }

        void OnGUI()
        {
            EditorGUILayout.HelpBox("v2  •  Hierarchy의 Helena_Variant를 선택하세요. 문제 포즈에서 일시 정지한 뒤 검사합니다. 아래 결과는 버튼을 누른 순간의 기록입니다.", MessageType.Info);
            EditorGUILayout.BeginHorizontal();
            actor = (Animator)EditorGUILayout.ObjectField("캐릭터", actor, typeof(Animator), true);
            if (GUILayout.Button("선택 가져오기", GUILayout.Width(104))) UseSelection();
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!actor || !actor.gameObject.scene.IsValid()))
                if (GUILayout.Button("현재 포즈 검사", GUILayout.Height(27))) Capture();
            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(report)))
                if (GUILayout.Button("결과 복사", GUILayout.Height(27))) EditorGUIUtility.systemCopyBuffer = report;
            EditorGUILayout.EndHorizontal();
            if (string.IsNullOrEmpty(report)) return;
            scroll = EditorGUILayout.BeginScrollView(scroll);
            if (plots[0] != null || plots[1] != null)
            {
                side = GUILayout.Toolbar(side, new[] {"왼팔 L", "오른팔 R"});
                var p = plots[side];
                if (p != null)
                {
                    view = EditorGUILayout.Slider("팔 둘레 시점", view, -180, 180);
                    p.Draw(false, view);
                    p.Draw(true, view);
                    EditorGUILayout.HelpBox("위는 현재 본, 아래는 표시된 조건으로만 계산한 시험입니다. 두 그림 모두 Body의 선형 스키닝 추정치이며 손의 굽힘은 유지합니다. 액세서리·천 시뮬레이션·블렌드셰이프·실행 중 영향 본 수 제한은 재현하지 않습니다. 씬에는 적용되지 않습니다.", MessageType.None);
                }
                else EditorGUILayout.LabelField("이쪽은 미리보기를 만들 수 없습니다. 아래 결과를 확인하세요.");
            }
            var style = new GUIStyle(EditorStyles.textArea) {wordWrap = true};
            float h = style.CalcHeight(new GUIContent(report), Mathf.Max(240, position.width - 45)) + 30;
            EditorGUILayout.SelectableLabel(report, style, GUILayout.Height(h));
            EditorGUILayout.EndScrollView();
        }

        static string PathOf(Transform t)
        {
            if (!t) return "(비어 있음)";
            string s = t.name;
            while (t.parent) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        void Capture()
        {
            plots[0] = plots[1] = null;
            scroll = Vector2.zero;
            var log = new StringBuilder();
            log.AppendLine($"SJW v2 | {Application.unityVersion} | {PathOf(actor.transform)} | Play={Application.isPlaying}, Pause={EditorApplication.isPaused}, frame={Time.frameCount}");
            try
            {
                var bodyList = Array.FindAll(actor.GetComponentsInChildren<SkinnedMeshRenderer>(true),
                    s => s.name.Equals("Body", StringComparison.OrdinalIgnoreCase) && s.sharedMesh);
                if (bodyList.Length != 1) throw new InvalidOperationException($"Body 렌더러 {bodyList.Length}개. 캐릭터 하나의 Animator를 지정하세요.");
                var body = bodyList[0];
                var bones = body.bones;
                var mesh = body.sharedMesh;
                log.AppendLine($"Body | {mesh.name} | 본 {bones.Length}개 | quality={body.quality}, global={QualitySettings.skinWeights}");
                try { RigInfo(log, bones); }
                catch (Exception e) { log.AppendLine("Rig 조회 제한 | " + e.Message); }
                log.AppendLine("\n[현재 본] 아래 값은 로컬 쿼터니언이며 본끼리 직접 뺄 수 없습니다.");
                RawArm(log, bones, "L");
                RawArm(log, bones, "R");
                bool original = false;
                try { mesh = ReferenceMesh(body, ref bones, log, out original); }
                catch (Exception e) { log.AppendLine("원본 조회 제한 | " + e.Message); original = false; }
                if (original && !CompareModel(log, mesh, bones))
                {
                    log.AppendLine("원본 인덱스 불일치. 정점 분석을 제외하고 현재 메시의 각도만 확인합니다.");
                    original = false;
                    bones = body.bones;
                    mesh = body.sharedMesh;
                }
                var bind = mesh.bindposes;
                if (bind.Length == 0) throw new InvalidOperationException("바인드 행렬이 없어 위의 로컬 회전만 기록했습니다.");
                if (bind.Length != bones.Length || Array.Exists(bones, t => !t))
                {
                    log.AppendLine($"본 {bones.Length}개, 바인드 행렬 {bind.Length}개. 유효한 팔의 각도만 표시합니다.");
                    original = false;
                }
                var skin = new Matrix4x4[bones.Length];
                for (int i = 0; i < Math.Min(bind.Length,bones.Length); i++)
                    if (bones[i]) skin[i] = bones[i].localToWorldMatrix * bind[i];
                for (int k = 0; k < 2; k++)
                {
                    log.AppendLine(k == 0 ? "\n[왼팔 L]" : "\n[오른팔 R]");
                    try { plots[k] = Analyze(log, k == 0, mesh, bones, skin, bind, original); }
                    catch (Exception ex) { log.AppendLine("검사 제한 | " + ex.Message); }
                }
            }
            catch (Exception ex) { log.AppendLine("검사 중지 | " + ex.Message); }
            report = log.ToString();
        }

        void RigInfo(StringBuilder log, Transform[] bones)
        {
            var rb = actor.GetComponent<RigBuilder>();
            var collected = new HashSet<TwistCorrection>();
            if (rb)
            {
                log.AppendLine($"RigBuilder enabled={rb.isActiveAndEnabled}, layers={rb.layers.Count}");
                var graph = rb.graph;
                log.AppendLine("내장 그래프 | " + (!graph.IsValid() ? "없음 (외부 그래프는 별도)" : graph.IsPlaying() ? "재생" : "정지"));
                foreach (var layer in rb.layers)
                {
                    if (layer == null || !layer.rig) { log.AppendLine("주의 | 빈 Rig Layer"); continue; }
                    var r = layer.rig;
                    log.AppendLine($"Rig | {PathOf(r.transform)} | active={layer.active}, weight={r.weight:F2}, initialized={layer.isInitialized}");
                    if (layer.constraints != null)
                        foreach (var c in layer.constraints)
                            if (c is TwistCorrection t) collected.Add(t);
                }
            }
            else log.AppendLine("주의 | Animator 루트에 RigBuilder가 없습니다.");
            if (EditorApplication.isPaused) log.AppendLine("일시 정지 중에는 표시된 그래프 상태만으로 재생 중 평가 여부를 판단할 수 없습니다.");
            var all = actor.GetComponentsInChildren<TwistCorrection>(true);
            log.AppendLine($"\n하위 Twist Correction {all.Length}개. 초기화된 레이어에서 찾은 수 {collected.Count}개. 등록 여부만으로 실제 평가를 보장하지 않습니다.");
            if (actor.gameObject.scene.isLoaded)
            {
                foreach (var root in actor.gameObject.scene.GetRootGameObjects())
                {
                    if (root.transform == actor.transform.root) continue;
                    int outside = 0, linked = 0, missing = 0;
                    foreach (var ext in root.GetComponentsInChildren<TwistCorrection>(true))
                    {
                        var source = ext.data.sourceObject;
                        bool related = source && source.IsChildOf(actor.transform);
                        if (root.name != "Rig" && !related) continue;
                        outside++;
                        if (related) linked++;
                        if (!ext.IsValid() || ext.data.twistNodes.Count == 0) missing++;
                    }
                    if (outside > 0)
                        log.AppendLine($"별도 루트 /{root.name} | 제약 {outside}개, 이 캐릭터를 Source로 참조 {linked}개, 참조 누락·빈 목록 {missing}개. 귀속과 실행 여부 확인 필요.");
                }
            }
            foreach (var t in all)
            {
                var d = t.data;
                var nodes = d.twistNodes;
                string registered = Application.isPlaying ? (collected.Contains(t) ? "등록" : "미등록 확인 필요") : "편집 중";
                log.AppendLine($"{t.name} | {registered} | enabled={t.isActiveAndEnabled}, valid={t.IsValid()}, nodes={nodes.Count}, Weight={t.weight:F2}, axis={d.twistAxis}");
                log.AppendLine("  Source " + PathOf(d.sourceObject));
                for (int i = 0; i < nodes.Count; i++)
                {
                    var n = nodes[i];
                    int j = n.transform ? Array.IndexOf(bones, n.transform) : -1;
                    log.AppendLine($"  {i}  {(n.transform ? n.transform.name : "비어 있음")}  {n.weight:F3}  " +
                        (j < 0 ? "Body 참조 없음 | " + PathOf(n.transform) : $"Body[{j}]"));
                }
            }
        }

        static bool CompareModel(StringBuilder log, Mesh mesh, Transform[] bones)
        {
            string path = AssetDatabase.GetAssetPath(mesh);
            log.AppendLine("\n기준 메시 | " + (string.IsNullOrEmpty(path) ? "런타임 메시" : path));
            var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var original = asset ? Array.Find(asset.GetComponentsInChildren<SkinnedMeshRenderer>(true),
                                               s => s.sharedMesh == mesh) : null;
            if (!original)
            {
                log.AppendLine("FBX와 본 순서를 대조할 수 없습니다. 현재 메시에 한정한 결과입니다.");
                return true;
            }
            var src = original.bones;
            int mismatch = 0, diff = 0;
            for (int i = 0; i < src.Length; i++)
            {
                if (!src[i] || i >= bones.Length || !bones[i] || src[i].name != bones[i].name)
                {
                    mismatch++;
                    if (mismatch <= 6) log.AppendLine($"본 불일치 [{i}] 원본 {PathOf(src[i])} / 현재 " + (i < bones.Length ? PathOf(bones[i]) : "없음"));
                }
                else if (bones[i].parent && src[i].parent && bones[i].parent.name != src[i].parent.name)
                {
                    diff++;
                    if (diff <= 10) log.AppendLine($"부모 차이 | {bones[i].name} | FBX {src[i].parent.name} / 현재 {bones[i].parent.name}");
                }
            }
            log.AppendLine($"FBX 본 {src.Length}개 | 인덱스별 이름 불일치 {mismatch}개, 직접 부모 이름 차이 {diff}개. 부모 차이만으로 오류 판정은 어렵습니다.");
            return mismatch == 0 && src.Length <= bones.Length;
        }

        // In SJW, Magica Cloth preserves the original bone prefix and appends root and renderer.
        // Compare candidates before using their *vertex* information. Never resize body.bones.
        static bool Matches(Mesh source, Transform[] sourceBones, SkinnedMeshRenderer body,
                            Transform[] liveBones, Matrix4x4[] liveBind, out string reason)
        {
            reason = "";
            if (!source || !EditorUtility.IsPersistent(source)) { reason = "영구 에셋이 아님"; return false; }
            if (!source.isReadable) { reason = "원본 정점 읽기 불가"; return false; }
            if (source.vertexCount != body.sharedMesh.vertexCount) { reason = "정점 수 차이"; return false; }
            var bind = source.bindposes;
            int n = bind.Length;
            if (n == 0 || n > liveBind.Length || n > liveBones.Length || sourceBones == null || sourceBones.Length < n)
            { reason = "본 또는 바인드 행렬 수 차이"; return false; }
            for (int i = 0; i < n; i++)
            {
                if (!sourceBones[i] || !liveBones[i] || sourceBones[i].name != liveBones[i].name)
                { reason = $"본 이름 또는 순서 차이 [{i}]"; return false; }
                for (int j = 0; j < 16; j++)
                {
                    float diff = Mathf.Abs(bind[i][j] - liveBind[i][j]);
                    if (float.IsNaN(diff) || diff > .0001f)
                    { reason = $"바인드 행렬 차이 [{i}]"; return false; }
                }
            }
            return true;
        }

        static Mesh ClothOriginal(Animator root, SkinnedMeshRenderer body, StringBuilder log)
        {
            // No compile-time dependency on Magica Cloth. A missing property only skips this route.
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (!mb || mb.GetType().Name != "MagicaCloth") continue;
                using (var obj = new SerializedObject(mb))
                {
                    var list = obj.FindProperty("serializeData2.initData.clothSetupDataList");
                    if (list == null || !list.isArray) continue;
                    for (int i = 0; i < list.arraySize; i++)
                    {
                        var row = list.GetArrayElementAtIndex(i);
                        var op = row.FindPropertyRelative("originalMesh");
                        var refs = row.FindPropertyRelative("transformArray");
                        var index = row.FindPropertyRelative("renderTransformIndex");
                        if (op == null || refs == null || !refs.isArray || index == null ||
                            index.intValue < 0 || index.intValue >= refs.arraySize) continue;
                        var rendererRef = refs.GetArrayElementAtIndex(index.intValue).objectReferenceValue;
                        if (rendererRef != body.transform) continue;
                        var m = op.objectReferenceValue as Mesh;
                        if (m && EditorUtility.IsPersistent(m))
                        {
                            log.AppendLine($"Magica Cloth | {mb.name} → {m.name}, 정점 {m.vertexCount}개");
                            return m;
                        }
                    }
                }
            }
            return null;
        }

        Mesh ReferenceMesh(SkinnedMeshRenderer body, ref Transform[] bones, StringBuilder log, out bool original)
        {
            Mesh live = body.sharedMesh;
            original = false;
            var liveBind = live.bindposes;
            log.AppendLine($"\n원본 검사 | 현재 정점 {live.vertexCount}, 행렬 {liveBind.Length}, 본 {bones.Length}");
            if (EditorUtility.IsPersistent(live) && liveBind.Length == bones.Length)
            { original = true; return live; }

            var sources = new List<SkinnedMeshRenderer>();
            var paths = new List<string>();
            Mesh fromCloth = null;
            try { fromCloth = ClothOriginal(actor, body, log); }
            catch (Exception e) { log.AppendLine("천 설정 조회 생략 | " + e.Message); }
            if (fromCloth) paths.Add(AssetDatabase.GetAssetPath(fromCloth));
            if (EditorUtility.IsPersistent(live)) paths.Add(AssetDatabase.GetAssetPath(live));
            if (actor.avatar) paths.Add(AssetDatabase.GetAssetPath(actor.avatar));
            paths.Add(AssetDatabase.GUIDToAssetPath("720aadb0ea1a16b429c16d0c3af07371"));
            paths.Add("Assets/Avatar/fbx/Helena.fbx");
            paths.Add("Assets/Avatar/Helena.prefab");
            paths.Add("Assets/Avatar/Helena_Variant.prefab");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (!asset) continue;
                foreach (var smr in asset.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    if (smr.sharedMesh && (smr.sharedMesh == fromCloth ||
                        string.Equals(smr.name, body.name, StringComparison.OrdinalIgnoreCase))) sources.Add(smr);
            }
            try
            {
                var src = PrefabUtility.GetCorrespondingObjectFromSource(body);
                if (src && !sources.Contains(src)) sources.Add(src);
            }
            catch (Exception e) { log.AppendLine("프리팹 조회 생략 | " + e.Message); }

            foreach (var src in sources)
            {
                Mesh m = src.sharedMesh;
                if (!m || (fromCloth && m != fromCloth)) continue;
                if (!Matches(m, src.bones, body, bones, liveBind, out string why))
                { log.AppendLine($"후보 제외 | {AssetDatabase.GetAssetPath(m)} | {why}"); continue; }
                int n = m.bindposes.Length;
                if (bones.Length == n + 2)
                {
                    bool tail = bones[n] == (body.rootBone ? body.rootBone : body.transform) && bones[n+1] == body.transform;
                    log.AppendLine($"추가 항목 | [{n}] 루트와 [{n+1}] Body Transform 일치={tail}");
                }
                log.AppendLine($"원본 확인 | {m.name} 정점 {m.vertexCount}개, 앞 {n}개 본 이름·순서·바인드 행렬 일치. 추가 {bones.Length-n}개는 계산에서만 제외.");
                Array.Resize(ref bones, n);
                original = true;
                return m;
            }
            log.AppendLine("원본 미확인 | 현재 메시의 바인드 행렬로 각도만 추정합니다. 원본 정점·가중치 판단은 보류합니다.");
            return live;
        }

        static void RawArm(StringBuilder log, Transform[] bones, string side)
        {
            string prefix = "Bip001 " + side + " ";
            foreach (string part in new[] {"ForeTwist", "ForeTwist1", "ForeTwist2", "Hand"})
            {
                var t = Array.Find(bones, x => x && x.name == prefix + part);
                if (!t) { log.AppendLine("Body 참조 없음 | " + prefix + part); continue; }
                var q = t.localRotation;
                log.AppendLine($"로컬 회전 | {t.name} ← {(t.parent ? t.parent.name : "-")} | xyzw {q.x:F4} {q.y:F4} {q.z:F4} {q.w:F4}");
            }
        }

        // Read value fields only. Do not touch job-owned NativeArrays or run the animator.
        // Simulates Animation Rigging 1.2.1 at full Rig and constraint weight.
        bool HandTest(StringBuilder log, Transform[] bones, int[] ids, Matrix4x4[] bind,
                      Matrix4x4[] trial, Transform fore, Transform hand)
        {
            var builder = actor.GetComponent<RigBuilder>();
            if (!builder || !Application.isPlaying) return false;
            foreach (var layer in builder.layers)
            {
                if (layer == null || !layer.rig || !layer.isInitialized || !layer.active) continue;
                var list = layer.constraints;
                var jobs = layer.jobs;
                if (list == null || jobs == null) continue;
                for (int k = 0; k < Math.Min(list.Length, jobs.Length); k++)
                {
                    var tc = list[k] as TwistCorrection;
                    if (!tc || tc.data.sourceObject != hand || !(jobs[k] is TwistCorrectionJob job)) continue;
                    var nodes = tc.data.twistNodes;
                    if (nodes.Count != 3 || nodes[0].transform != bones[ids[0]] ||
                        nodes[1].transform != bones[ids[1]] || nodes[2].transform != bones[ids[2]]) continue;
                    if (job.axisMask.x < .999f || tc.data.twistAxis != TwistCorrectionData.Axis.X) continue;
                    Quaternion delta = job.sourceInverseBindRotation * hand.localRotation;
                    Quaternion twist = new Quaternion(delta.x, 0, 0, delta.w);
                    if (delta.x*delta.x + delta.w*delta.w < 1e-6f) return false;
                    float sourceRoll = Mathf.DeltaAngle(0f, 2f*Mathf.Atan2(delta.x,delta.w)*Mathf.Rad2Deg);
                    float maxError = 0;
                    Matrix4x4 parent = fore.localToWorldMatrix;
                    for (int i = 0; i < 3; i++)
                    {
                        int j = ids[i];
                        Transform bone = bones[j];
                        float w = Mathf.Clamp(nodes[i].weight,-1f,1f);
                        var expected = Quaternion.Lerp(Quaternion.identity, w < 0 ? Quaternion.Inverse(twist) : twist, Mathf.Abs(w));
                        maxError = Mathf.Max(maxError, Quaternion.Angle(expected, bone.localRotation));
                        var local = Quaternion.Lerp(Quaternion.identity, twist, i == 0 ? 0f : .5f);
                        parent = parent * Matrix4x4.TRS(bone.localPosition, local, bone.localScale);
                        trial[j] = parent * bind[j];
                    }
                    log.AppendLine($"Hand X 시험 | 설정 0 / 0.5 / 0.5, Rig·제약 Weight 1 가정. 그래프 생성 시 기준 대비 손의 X 회전 {sourceRoll:F1}°");
                    if (Mathf.Approximately(layer.rig.weight,1f) && Mathf.Approximately(tc.weight,1f))
                        log.AppendLine($"현재 설정으로 계산한 로컬 회전과 관측값의 최대 차이 {maxError:F1}°. 차이가 크면 재생 전 Source 설정, 그래프 평가, 추가 제어를 확인하세요.");
                    log.AppendLine("시험은 현재 Source가 그래프 생성 때와 같다고 가정합니다. 실제 적용 여부나 최적값을 뜻하지 않습니다.");
                    return true;
                }
            }
            return false;
        }

        static float Roll(Matrix4x4 a, Matrix4x4 b, Vector3 axis)
        {
            Quaternion q = b.rotation * Quaternion.Inverse(a.rotation);
            float z = Vector3.Dot(axis, new Vector3(q.x, q.y, q.z));
            if (q.w * q.w + z * z < 1e-6f) throw new InvalidOperationException("회전축 계산이 불안정한 포즈입니다. 인접 프레임에서 다시 확인하세요.");
            return Mathf.DeltaAngle(0f, 2f * Mathf.Atan2(z, q.w) * Mathf.Rad2Deg);
        }

        static bool IsRegular(Matrix4x4 m)
        {
            Vector3 x = m.GetColumn(0), y = m.GetColumn(1), z = m.GetColumn(2);
            float scale = x.magnitude;
            return scale > 1e-7f && Mathf.Abs(y.magnitude / scale - 1) < .01f &&
                   Mathf.Abs(z.magnitude / scale - 1) < .01f &&
                   Vector3.Dot(Vector3.Cross(x.normalized, y.normalized), z.normalized) > .999f;
        }

        Plot Analyze(StringBuilder log, bool left, Mesh mesh, Transform[] bones, Matrix4x4[] skin, Matrix4x4[] bind, bool original)
        {
            string s = left ? "L" : "R", prefix = "Bip001 " + s;
            string[] names = {prefix+" ForeTwist",prefix+" ForeTwist1",prefix+" ForeTwist2",prefix+" Hand",
                              prefix+"UpArmTwist",prefix+"UpArmTwist1",prefix+"UpArmTwist2","Bone "+s+" elbow"};
            int[] ids = Array.ConvertAll(names, n => Array.FindIndex(bones, b => b && b.name == n));
            for (int i = 0; i < ids.Length; i++)
            {
                int j = ids[i];
                if (j < 0) { log.AppendLine("Body 미포함 | " + names[i]); continue; }
                if (Array.FindLastIndex(bones, b => b && b.name == names[i]) != j)
                    throw new InvalidOperationException("동일 이름의 본이 여러 개입니다. " + names[i]);
                log.AppendLine($"Body[{j}] {names[i]} ← {(bones[j].parent ? bones[j].parent.name : "부모 없음")}");
            }
            int a = ids[0], b1 = ids[1], c = ids[2], h = ids[3];
            if (a < 0 || b1 < 0 || c < 0 || h < 0) throw new InvalidOperationException("필요한 손 또는 트위스트 본이 없습니다.");
            Transform hand = bones[h], fore = hand.parent;
            bool serial = fore && fore.name == prefix+" Forearm" && bones[a].parent == fore &&
                          bones[b1].parent == bones[a] && bones[c].parent == bones[b1];
            log.AppendLine("Hand 경로 | " + PathOf(hand));
            log.AppendLine("ForeTwist2 경로 | " + PathOf(bones[c]));
            if (actor.avatar && actor.avatar.isValid && actor.isHuman)
            {
                var fh = actor.GetBoneTransform(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
                var fa = actor.GetBoneTransform(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
                log.AppendLine($"Humanoid 매핑 일치 | Hand={fh == hand}, LowerArm=Hand.parent {fa == fore}");
                if (fh != hand || fa != fore) log.AppendLine("Avatar | " + PathOf(fa) + " / " + PathOf(fh));
            }
            if (!serial) throw new InvalidOperationException("SJW의 직렬 구조와 다릅니다. 실제 계층에 맞춰 점검하세요.");
            Vector3 arm = hand.position - fore.position;
            float length = arm.magnitude;
            if (length < 1e-5f) throw new InvalidOperationException("전완 길이가 0에 가깝습니다.");
            Vector3 axis = arm / length;
            log.AppendLine($"전완 방향과 Forearm 로컬 X의 평행도 {Mathf.Abs(Vector3.Dot(axis,fore.right)):F3} (평행하면 1)");
            for (int i = 0; i < 4; i++)
                if (!IsRegular(skin[ids[i]])) throw new InvalidOperationException("비균일 스케일·반사·전단 변형 가능성이 있어 회전 추정을 중단했습니다.");
            float roll1 = Roll(skin[a], skin[b1], axis), roll2 = Roll(skin[a], skin[c], axis);
            float target = Roll(skin[a], skin[h], axis);
            log.AppendLine($"첫 본 기준 축 회전 | ForeTwist1 {roll1:F1}°, ForeTwist2 {roll2:F1}°, Hand {target:F1}°");
            log.AppendLine($"손목 | ForeTwist2 → Hand 축 회전 {Roll(skin[c],skin[h],axis):F1}°, 굽힘 포함 전체 차이 {Quaternion.Angle(skin[c].rotation,skin[h].rotation):F1}°");
            if (Mathf.Abs(target) > 165f) log.AppendLine("주의 | 180° 부근은 한 프레임만으로 회전 방향을 정하기 어렵습니다.");
            var trial = (Matrix4x4[])skin.Clone();
            bool preset = HandTest(log, bones, ids, bind, trial, fore, hand);
            if (!preset)
            {
                log.AppendLine("Hand X 설정 예측 조건이 맞지 않아 이상적으로 회전을 나눈 참고 그림만 제공합니다. 실제 설정값의 결과와 다릅니다.");
                trial[b1] = Turn(skin[b1], bones[b1].position, axis, target * .5f - roll1);
                trial[c] = Turn(skin[c], bones[c].position, axis, target - roll2);
            }
            log.AppendLine($"시험 손목 | ForeTwist2 → Hand 축 회전 {Roll(trial[c],skin[h],axis):F1}° (손 본 고정)");
            int upper = ids[6];
            if (upper >= 0 && IsRegular(skin[upper]))
                log.AppendLine($"팔꿈치 | UpArmTwist2 ↔ ForeTwist 굽힘 포함 전체 차이 {Quaternion.Angle(skin[upper].rotation,skin[a].rotation):F1}° → 시험 {Quaternion.Angle(skin[upper].rotation,trial[a].rotation):F1}°. 정상 굽힘도 포함되므로 비틀림 각도로 해석하지 마세요.");
            if (!original || !mesh.isReadable)
            {
                log.AppendLine("각도만 기록했습니다. 원본 메시의 정점 정보와 그림은 생략합니다.");
                return null;
            }
            var plot = Calculate(log, mesh, skin, trial, ids, fore.position, arm);
            plot.preset = preset;
            return plot;
        }

        static Matrix4x4 Turn(Matrix4x4 m, Vector3 pivot, Vector3 axis, float degrees)
        {
            return Matrix4x4.Translate(pivot) * Matrix4x4.Rotate(Quaternion.AngleAxis(degrees, axis))
                   * Matrix4x4.Translate(-pivot) * m;
        }

        static Plot Calculate(StringBuilder log, Mesh mesh, Matrix4x4[] now, Matrix4x4[] test, int[] ids, Vector3 origin, Vector3 arm)
        {
            Vector3[] src = mesh.vertices;
            int[] triangles = mesh.triangles;
            var count = mesh.GetBonesPerVertex();
            var all = mesh.GetAllBoneWeights();
            if (count.Length != src.Length || all.Length == 0) throw new InvalidOperationException("스킨 가중치가 없습니다.");
            var p = new Plot();
            var first = new Vector3[src.Length];
            var second = new Vector3[src.Length];
            var use = new bool[src.Length];
            int[] group = new int[now.Length];
            for (int i = 0; i < ids.Length; i++) if (ids[i] >= 0) group[ids[i]] = i + 1;
            int off = 0, wrist = 0, last = 0, elbow = 0, helper = 0;
            var affected = new int[8];
            float length = arm.magnitude;
            Vector3 x = arm.normalized;
            Vector3 y = Vector3.Cross(x, Mathf.Abs(x.y) < .9f ? Vector3.up : Vector3.forward).normalized;
            Vector3 z = Vector3.Cross(x,y);
            for (int v = 0; v < src.Length; v++)
            {
                float f = 0, h = 0, end = 0, u = 0, e = 0;
                Vector3 va = Vector3.zero, vb = Vector3.zero;
                for (int j = 0; j < count[v]; j++)
                {
                    var bw = all[off++];
                    int i = bw.boneIndex;
                    float w = bw.weight;
                    if (i < 0 || i >= now.Length) throw new InvalidOperationException("정점이 참조하는 본 인덱스가 범위를 벗어납니다.");
                    int g = group[i];
                    if (g > 0) affected[g-1]++;
                    if (g >= 1 && g <= 3) f += w;
                    if (g == 3) end += w;
                    if (g == 4) h += w;
                    if (g >= 5 && g <= 7) u += w;
                    if (g == 8) e += w;
                    va += now[i].MultiplyPoint3x4(src[v]) * w;
                    vb += test[i].MultiplyPoint3x4(src[v]) * w;
                }
                if (f >= .1f && h >= .1f) wrist++;
                if (end >= .1f && h >= .1f) last++;
                if (f >= .1f && u >= .1f) elbow++;
                if (e >= .1f && f + u >= .1f) helper++;
                if (f + h + u + e < .05f) continue;
                va = (va - origin) / length;
                vb = (vb - origin) / length;
                first[v] = new Vector3(Vector3.Dot(va,x),Vector3.Dot(va,y),Vector3.Dot(va,z));
                second[v] = new Vector3(Vector3.Dot(vb,x),Vector3.Dot(vb,y),Vector3.Dot(vb,z));
                use[v] = first[v].x >= -.18f && first[v].x <= 1.4f;
            }
            log.AppendLine($"영향 정점 수 | ForeTwist 0/1/2 = {affected[0]}/{affected[1]}/{affected[2]}, Hand={affected[3]}, elbow={affected[7]}");
            log.AppendLine($"각 그룹 가중치 10% 이상인 혼합 정점 | ForeTwist 계열+Hand={wrist}, 이 중 ForeTwist2+Hand={last}");
            log.AppendLine($"팔꿈치 혼합 정점 | UpArmTwist 계열+ForeTwist 계열={elbow}, elbow+팔 트위스트 계열={helper}");
            log.AppendLine("10%는 집계 기준입니다. 정점 수만으로 오류 여부를 판단할 수 없습니다.");
            var seen = new HashSet<long>();
            for (int i = 0; i + 2 < triangles.Length; i += 3)
                for (int j = 0; j < 3; j++)
                {
                    int a = triangles[i+j], b = triangles[i+(j+1)%3];
                    if (!use[a] || !use[b]) continue;
                    long key = ((long)Math.Min(a,b) << 32) | (uint)Math.Max(a,b);
                    if (!seen.Add(key)) continue;
                    p.before.Add(first[a]); p.before.Add(first[b]);
                    p.after.Add(second[a]); p.after.Add(second[b]);
                }
            if (p.before.Count == 0) throw new InvalidOperationException("표시할 전완 삼각형이 없습니다.");
            return p;
        }

        sealed class Plot
        {
            public bool preset;
            public readonly List<Vector3> before = new List<Vector3>(), after = new List<Vector3>();
            readonly List<Vector3> screen = new List<Vector3>();
            public void Draw(bool test, float angle)
            {
                GUILayout.Label(test ? (preset ? "시험   |   Hand X • 0 / 0.5 / 0.5 • Weight 1" : "참고   |   이상적 회전 분산 (설정 예측 아님)") : "현재   |   왼쪽은 팔꿈치, 오른쪽은 손목", EditorStyles.boldLabel);
                Rect r = GUILayoutUtility.GetRect(100, 10000, 138, 138, GUILayout.ExpandWidth(true));
                if (Event.current.type != EventType.Repaint) return;
                EditorGUI.DrawRect(r, new Color(.055f,.08f,.12f));
                float k = Mathf.Min(r.width / 1.62f, r.height / .55f);
                float x0 = r.center.x - .61f * k;
                var points = test ? after : before;
                float co = Mathf.Cos(angle * Mathf.Deg2Rad), si = Mathf.Sin(angle * Mathf.Deg2Rad);
                screen.Clear();
                for (int i = 0; i < points.Count; i += 2)
                {
                    Vector3 a = points[i], b = points[i+1];
                    var pa = new Vector2(x0 + a.x*k, r.center.y - (a.y*co + a.z*si)*k);
                    var pb = new Vector2(x0 + b.x*k, r.center.y - (b.y*co + b.z*si)*k);
                    if (r.Contains(pa) && r.Contains(pb)) { screen.Add(pa); screen.Add(pb); }
                }
                var old = Handles.color;
                Handles.color = test ? new Color(.32f,.94f,.84f,.84f) : new Color(1,.78f,.43f,.87f);
                if (screen.Count > 0) Handles.DrawLines(screen.ToArray());
                Handles.color = old;
                EditorGUI.DrawRect(new Rect(x0 + k, r.y, 1, r.height), new Color(1,1,1,.36f));
            }
        }
    }
}
#endif
