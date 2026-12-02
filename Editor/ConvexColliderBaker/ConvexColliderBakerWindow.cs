using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NachoTools.EditorTools
{
    /// <summary>
    /// Configuration wizard for <see cref="ConvexColliderBaker"/>: one page per object, each with its own settings
    /// (from <see cref="ConvexColliderBakeSettings.ForTarget"/>), a live point count and a scene-view preview of the
    /// slice outlines. Every menu entry opens it; nothing bakes without it (except code and the MCP tool).
    /// </summary>
    public class ConvexColliderBakerWindow : EditorWindow
    {
        private class Page
        {
            public Object Target;
            public ConvexColliderBakerWizardState State;
            public IConvexColliderBakePreset Preset;
            public BakeResult Preview;
            public BakeResult LastBake;
        }

        private readonly List<Page> _pages = new();
        private int _index;
        private Vector2 _scroll;
        private bool _showPreview = true;
        private bool _showModelProxy = true;
        private bool _showLevelDetails;
        private GameObject _proxy;
        private Object _proxyFor;

        // ---------------------------------------------------------------- menus

        [MenuItem("Tools/NachoTools/Convex Collider Baker...", priority = 200)]
        private static void OpenFromTools() => Open(Selection.objects);

        [MenuItem("GameObject/NachoTools/Bake Convex Collider...", false, 30)]
        private static void OpenFromHierarchy(MenuCommand command)
        {
            // Hierarchy context menus run once per selected object: open once, for the whole selection.
            if (Selection.objects.Length > 1 && command.context != null && command.context != Selection.objects[0]) return;
            Open(Selection.gameObjects);
        }

        [MenuItem("GameObject/NachoTools/Bake Convex Collider...", true)]
        private static bool ValidateHierarchy() => Selection.gameObjects.Length > 0;

        [MenuItem("Assets/NachoTools/Bake Convex Collider...", false, 30)]
        private static void OpenFromAssets() => Open(Selection.objects);

        [MenuItem("Assets/NachoTools/Bake Convex Collider...", true)]
        private static bool ValidateAssets() => Selection.objects.Any(ConvexColliderBaker.IsBakeable);

        [MenuItem("CONTEXT/MeshCollider/Re-bake Convex Collider...")]
        private static void OpenFromCollider(MenuCommand command)
        {
            if (command.context is not MeshCollider c) return;
            GameObject go = c.gameObject;
            // On a prefab asset inspected in the Project window, bake the whole prefab.
            Open(new Object[] { EditorUtility.IsPersistent(go) ? go.transform.root.gameObject : go });
        }

        /// <summary>Opens the wizard with one page per bakeable object.</summary>
        public static ConvexColliderBakerWindow Open(IEnumerable<Object> targets)
        {
            var window = GetWindow<ConvexColliderBakerWindow>(false, "Convex Collider Baker", true);
            window.minSize = new Vector2(380, 420);
            window.SetTargets(targets);
            window.Show();
            return window;
        }

        public static ConvexColliderBakerWindow Open(Object target) => Open(new[] { target });

        // ---------------------------------------------------------------- lifecycle

        // Survives script reloads (pages don't; they're rebuilt from the targets, with fresh defaults).
        [SerializeField] private List<Object> _targets = new();

        private void OnEnable()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            if (_pages.Count == 0 && _targets.Count > 0) EditorApplication.delayCall += () => { if (this != null) SetTargets(_targets.ToList()); };
        }

        private void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            DestroyProxy();
            foreach (Page p in _pages) if (p.State != null) DestroyImmediate(p.State);
        }

        private void SetTargets(IEnumerable<Object> targets)
        {
            foreach (Page p in _pages) if (p.State != null) DestroyImmediate(p.State);
            _pages.Clear();
            _index = 0;
            if (targets != null)
                foreach (Object t in targets.Where(ConvexColliderBaker.IsBakeable).Distinct())
                    _pages.Add(MakePage(t));
            SyncTargets();
            DestroyProxy();
            Recompute();
            FrameCurrent();
        }

        private static Page MakePage(Object target)
        {
            var state = CreateInstance<ConvexColliderBakerWizardState>();
            state.hideFlags = HideFlags.DontSave; // not HideAndDontSave: its NotEditable flag greys out the fields
            state.settings = ConvexColliderBakeSettings.ForTarget(target, out IConvexColliderBakePreset preset);
            return new Page { Target = target, State = state, Preset = preset };
        }

        private Page Current => _index >= 0 && _index < _pages.Count ? _pages[_index] : null;

        private void Recompute()
        {
            Page page = Current;
            if (page == null) return;
            page.State.settings.Validate();
            page.Preview = ConvexColliderBaker.Compute(page.Target, page.State.settings);
            SceneView.RepaintAll();
        }

        // ---------------------------------------------------------------- GUI

        private void OnGUI()
        {
            DrawTargetBar();
            Page page = Current;
            if (page == null)
            {
                EditorGUILayout.HelpBox("Select prefabs, scene objects, models or meshes (or drop one in the field above), " +
                                        "then use the NachoTools > Bake Convex Collider menu or the field.", MessageType.Info);
                if (GUILayout.Button("Use Current Selection")) SetTargets(Selection.objects);
                return;
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            if (page.Preset != null)
                EditorGUILayout.HelpBox($"Preset: {page.Preset.DisplayName}. Its post-bake step runs after the collider is applied.", MessageType.None);

            var so = new SerializedObject(page.State);
            so.Update();
            EditorGUI.BeginChangeCheck();
            DrawSettings(so, page);
            if (EditorGUI.EndChangeCheck())
            {
                so.ApplyModifiedPropertiesWithoutUndo();
                Recompute();
            }

            EditorGUILayout.Space();
            DrawSummary(page);
            EditorGUILayout.EndScrollView();

            DrawButtons(page);
        }

        private void DrawTargetBar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                using (new EditorGUI.DisabledScope(_index <= 0))
                    if (GUILayout.Button("◀", EditorStyles.toolbarButton, GUILayout.Width(24))) { _index--; OnPageChanged(); }
                GUILayout.Label(_pages.Count == 0 ? "No objects" : $"Object {_index + 1} of {_pages.Count}", EditorStyles.miniLabel);
                using (new EditorGUI.DisabledScope(_index >= _pages.Count - 1))
                    if (GUILayout.Button("▶", EditorStyles.toolbarButton, GUILayout.Width(24))) { _index++; OnPageChanged(); }
                GUILayout.FlexibleSpace();
                _showPreview = GUILayout.Toggle(_showPreview, "Preview", EditorStyles.toolbarButton);
                bool proxy = GUILayout.Toggle(_showModelProxy, new GUIContent("Model", "Show an asset's meshes at the scene view pivot under the outlines."), EditorStyles.toolbarButton);
                if (proxy != _showModelProxy) { _showModelProxy = proxy; DestroyProxy(); SceneView.RepaintAll(); }
                if (GUILayout.Button("Frame", EditorStyles.toolbarButton)) FrameCurrent();
            }

            Page page = Current;
            EditorGUI.BeginChangeCheck();
            Object picked = EditorGUILayout.ObjectField("Object", page?.Target, typeof(Object), true);
            if (EditorGUI.EndChangeCheck() && picked != null && ConvexColliderBaker.IsBakeable(picked))
            {
                if (page == null) { _pages.Add(MakePage(picked)); _index = 0; }
                else
                {
                    DestroyImmediate(page.State);
                    _pages[_index] = MakePage(picked);
                }
                OnPageChanged();
            }
        }

        private void SyncTargets()
        {
            _targets.Clear();
            foreach (Page p in _pages) _targets.Add(p.Target);
        }

        private void OnPageChanged()
        {
            SyncTargets();
            DestroyProxy();
            Recompute();
            FrameCurrent();
            GUI.FocusControl(null);
        }

        private static void DrawSettings(SerializedObject so, Page page)
        {
            SerializedProperty s = so.FindProperty("settings");
            SerializedProperty P(string name) => s.FindPropertyRelative(name);
            bool editsGameObject = ConvexColliderBaker.EditsGameObject(page.Target);

            EditorGUILayout.LabelField("Slicing", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(P("sliceAxis"));
            EditorGUILayout.PropertyField(P("autoStationAxis"));
            if (!P("autoStationAxis").boolValue) EditorGUILayout.PropertyField(P("stationAxis"));
            EditorGUILayout.PropertyField(P("useExplicitLevels"));
            if (P("useExplicitLevels").boolValue)
                EditorGUILayout.PropertyField(P("levels"), true);
            else
            {
                EditorGUILayout.PropertyField(P("levelCount"));
                EditorGUILayout.PropertyField(P("inset"));
            }
            EditorGUILayout.PropertyField(P("protectedLevels"), true);
            EditorGUILayout.PropertyField(P("stationCount"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Point budget", EditorStyles.boldLabel);
            SerializedProperty max = P("maxPoints");
            max.intValue = EditorGUILayout.IntSlider(new GUIContent("Max Collider Points", max.tooltip), max.intValue,
                ConvexColliderBakeSettings.MinPoints, ConvexColliderBakeSettings.MaxPhysXPoints);
            EditorGUILayout.PropertyField(P("simplifyFraction"));
            EditorGUILayout.PropertyField(P("simplifyTolerance"));

            if (page.Target is GameObject)
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("Meshes", EditorStyles.boldLabel);
                EditorGUILayout.PropertyField(P("boundsSource"));
                EditorGUILayout.PropertyField(P("skipNames"), true);
                EditorGUILayout.PropertyField(P("includeInactive"));
                EditorGUILayout.PropertyField(P("includeSkinned"));
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Output", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PropertyField(P("outputPath"));
                if (GUILayout.Button("...", GUILayout.Width(28)))
                {
                    string current = P("outputPath").stringValue;
                    string path = EditorUtility.SaveFilePanelInProject("Collider mesh", System.IO.Path.GetFileNameWithoutExtension(current),
                        "asset", "Where to save the collider mesh", System.IO.Path.GetDirectoryName(current));
                    if (!string.IsNullOrEmpty(path)) P("outputPath").stringValue = path;
                }
            }
            EditorGUILayout.PropertyField(P("meshName"));

            if (editsGameObject)
            {
                EditorGUILayout.PropertyField(P("addCollider"));
                using (new EditorGUI.DisabledScope(!P("addCollider").boolValue))
                {
                    EditorGUILayout.PropertyField(P("disableOtherRootColliders"));
                    EditorGUILayout.PropertyField(P("preserveInertia"));
                }
            }
            else
                EditorGUILayout.HelpBox("Models and meshes get the collider mesh asset only; add it to a MeshCollider yourself.", MessageType.None);
        }

        private void DrawSummary(Page page)
        {
            EditorGUILayout.LabelField("Result", EditorStyles.boldLabel);
            BakeResult r = page.Preview;
            if (r == null) return;
            if (!r.Success)
            {
                EditorGUILayout.HelpBox(r.Error, MessageType.Error);
                return;
            }
            int max = page.State.settings.maxPoints;
            EditorGUILayout.LabelField($"{r.MeshCount} mesh(es), {r.Levels.Count} levels, {r.TotalPoints} / {max} points",
                r.TotalPoints > max ? EditorStyles.boldLabel : EditorStyles.label);
            EditorGUILayout.LabelField($"Slice {r.SliceAxis}, stations along {r.StationAxis}, tolerance {r.Tolerance:0.####}");
            _showLevelDetails = EditorGUILayout.Foldout(_showLevelDetails, "Levels", true);
            if (_showLevelDetails)
                using (new EditorGUI.IndentLevelScope())
                    for (int l = 0; l < r.Levels.Count; l++)
                        EditorGUILayout.LabelField($"[{l}] height {r.Levels[l]:0.###}", $"{r.Outlines[l].Count} points" +
                            (page.State.settings.protectedLevels.Contains(l) ? " (protected)" : ""));
            foreach (string w in r.Warnings) EditorGUILayout.HelpBox(w, MessageType.Warning);
            if (page.LastBake != null)
                EditorGUILayout.HelpBox(page.LastBake.Success ? $"Baked → {page.LastBake.MeshPath}" : $"Bake failed: {page.LastBake.Error}",
                    page.LastBake.Success ? MessageType.Info : MessageType.Error);
        }

        private void DrawButtons(Page page)
        {
            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Reset to Defaults"))
                {
                    page.State.settings = ConvexColliderBakeSettings.ForTarget(page.Target, out page.Preset);
                    Recompute();
                }
                using (new EditorGUI.DisabledScope(_pages.Count < 2))
                    if (GUILayout.Button(new GUIContent("Apply to All", "Copy these settings to every page (each keeps its own output path and mesh name).")))
                        foreach (Page other in _pages)
                        {
                            if (other == page) continue;
                            string output = other.State.settings.outputPath, meshName = other.State.settings.meshName;
                            other.State.settings = page.State.settings.Clone();
                            other.State.settings.outputPath = output;
                            other.State.settings.meshName = meshName;
                            other.Preview = null;
                        }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Cancel")) Close();
                using (new EditorGUI.DisabledScope(page.Preview == null || !page.Preview.Success))
                    if (GUILayout.Button("Bake", GUILayout.Height(24))) BakePages(new[] { page });
                using (new EditorGUI.DisabledScope(_pages.Count < 2))
                    if (GUILayout.Button($"Bake All ({_pages.Count})", GUILayout.Height(24))) BakePages(_pages);
            }
        }

        private void BakePages(IList<Page> pages)
        {
            DestroyProxy();
            try
            {
                for (int i = 0; i < pages.Count; i++)
                {
                    Page p = pages[i];
                    if (pages.Count > 1 && EditorUtility.DisplayCancelableProgressBar("Convex Collider Baker", p.Target.name, i / (float)pages.Count)) break;
                    p.LastBake = ConvexColliderBaker.Bake(p.Target, p.State.settings);
                }
            }
            finally { EditorUtility.ClearProgressBar(); }
            Recompute();
        }

        // ---------------------------------------------------------------- scene preview

        // Where the current target is drawn: the scene object itself, or a script-free proxy of an asset's meshes
        // placed at the scene view pivot.
        private bool TryGetPreviewMatrix(Page page, out Matrix4x4 matrix)
        {
            matrix = Matrix4x4.identity;
            if (page.Target is GameObject go && !EditorUtility.IsPersistent(go))
            {
                matrix = go.transform.localToWorldMatrix;
                return true;
            }
            if (_proxy == null || _proxyFor != page.Target) BuildProxy(page);
            if (_proxy == null) return false;
            matrix = _proxy.transform.localToWorldMatrix;
            return true;
        }

        private void BuildProxy(Page page)
        {
            DestroyProxy();
            SceneView view = SceneView.lastActiveSceneView;
            _proxy = new GameObject("Convex Collider Preview") { hideFlags = HideFlags.HideAndDontSave };
            _proxy.transform.position = view != null ? view.pivot : Vector3.zero;
            _proxyFor = page.Target;
            if (!_showModelProxy || page.Target is not GameObject root) return;
            foreach ((Mesh mesh, Matrix4x4 local, Renderer renderer) in ConvexColliderBaker.CollectMeshes(root, page.State.settings))
            {
                var child = new GameObject(mesh.name) { hideFlags = HideFlags.HideAndDontSave };
                child.transform.SetParent(_proxy.transform, false);
                child.transform.localPosition = local.GetColumn(3);
                child.transform.localRotation = local.rotation;
                child.transform.localScale = local.lossyScale;
                child.AddComponent<MeshFilter>().sharedMesh = mesh;
                child.AddComponent<MeshRenderer>().sharedMaterials = renderer != null ? renderer.sharedMaterials : new Material[0];
            }
        }

        private void DestroyProxy()
        {
            if (_proxy != null) DestroyImmediate(_proxy);
            _proxy = null;
            _proxyFor = null;
        }

        private void FrameCurrent()
        {
            Page page = Current;
            SceneView view = SceneView.lastActiveSceneView;
            if (page == null || view == null || !TryGetPreviewMatrix(page, out Matrix4x4 m)) return;
            if (!ConvexColliderBaker.TryGetBounds(page.Target, page.State.settings, out Bounds local)) return;
            var world = new Bounds(m.MultiplyPoint3x4(local.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
                world.Encapsulate(m.MultiplyPoint3x4(local.center + Vector3.Scale(local.extents,
                    new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1))));
            view.Frame(world, false);
        }

        private void OnSceneGUI(SceneView view)
        {
            Page page = Current;
            if (!_showPreview || page?.Preview == null || !page.Preview.Success) return;
            if (!TryGetPreviewMatrix(page, out Matrix4x4 m)) return;

            BakeResult r = page.Preview;
            using (new Handles.DrawingScope(m))
            {
                Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
                for (int l = 0; l < r.Levels.Count; l++)
                {
                    List<Vector2> outline = r.Outlines[l];
                    if (outline.Count < 2) continue;
                    bool isProtected = page.State.settings.protectedLevels.Contains(l);
                    Handles.color = isProtected ? new Color(1f, 0.6f, 0.1f) : new Color(0.2f, 0.9f, 1f);
                    var points = new Vector3[outline.Count + 1];
                    for (int i = 0; i < outline.Count; i++) points[i] = r.ToLocal(outline[i], r.Levels[l]);
                    points[outline.Count] = points[0];
                    Handles.DrawAAPolyLine(isProtected ? 4f : 2.5f, points);
                    foreach (Vector3 p in points) Handles.DotHandleCap(0, p, Quaternion.identity, HandleUtility.GetHandleSize(p) * 0.015f, EventType.Repaint);
                }
            }
        }
    }
}
