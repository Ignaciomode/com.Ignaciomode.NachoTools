using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace NachoTools.EditorTools
{
    /// <summary>What a bake produced: slice levels and their convex outlines, in the bake frame.</summary>
    public class BakeResult
    {
        public string Error;
        public bool Success => Error == null;
        public readonly List<string> Warnings = new();

        public BakeAxis SliceAxis, StationAxis;
        /// <summary>Root-local heights along the slice axis, sorted.</summary>
        public List<float> Levels = new();
        /// <summary>Per level, the outline as (across, along) = (remaining axis, station axis) coordinates.</summary>
        public List<Vector2>[] Outlines = Array.Empty<List<Vector2>>();
        public int TotalPoints;
        public float Tolerance;
        public int MeshCount;
        public string MeshPath;

        /// <summary>Back from the bake frame (across, level, along) to root-local space.</summary>
        public Vector3 ToLocal(Vector2 outlinePoint, float level) =>
            ConvexColliderBaker.FromFrame(new Vector3(outlinePoint.x, level, outlinePoint.y), SliceAxis, StationAxis);

        public static BakeResult Fail(string error) => new() { Error = error };
    }

    /// <summary>
    /// Bakes a convex MeshCollider from any model: the meshes are cut by planes across the slice axis; each cut gives
    /// the extents at stations along the station axis (closer together toward the ends) and its two tips; each level's
    /// points are reduced to their convex outline and simplified until the total fits the point budget; PhysX builds
    /// the convex hull from what is left. Works on prefab assets, scene objects, model files and Mesh assets.
    /// </summary>
    public static class ConvexColliderBaker
    {
        private const string Log = "[Convex Collider]";

        private struct Source { public Mesh Mesh; public Matrix4x4 Matrix; public Object Context; }

        // ---------------------------------------------------------------- presets

        private static List<IConvexColliderBakePreset> _presets;

        public static IConvexColliderBakePreset FindPreset(Object target, out ConvexColliderBakeSettings settings)
        {
            settings = null;
            if (target == null) return null;
            if (_presets == null)
            {
                _presets = new List<IConvexColliderBakePreset>();
                foreach (Type t in TypeCache.GetTypesDerivedFrom<IConvexColliderBakePreset>())
                {
                    if (t.IsAbstract || t.IsInterface || t.GetConstructor(Type.EmptyTypes) == null) continue;
                    try { _presets.Add((IConvexColliderBakePreset)Activator.CreateInstance(t)); }
                    catch (Exception e) { Debug.LogWarning($"{Log} Preset {t.Name} failed to construct: {e.Message}"); }
                }
            }
            foreach (IConvexColliderBakePreset p in _presets)
                if (p.TryGetSettings(target, out settings) && settings != null) return p;
            settings = null;
            return null;
        }

        // ---------------------------------------------------------------- entry point

        /// <summary>
        /// Bakes <paramref name="target"/>: a prefab asset (collider saved into it), a scene GameObject (Undo-recorded),
        /// a model file (mesh asset only) or a Mesh asset (mesh asset only). <paramref name="settings"/> null = <see
        /// cref="ConvexColliderBakeSettings.ForTarget"/>. A preset handling the target runs its AfterBake step.
        /// </summary>
        public static BakeResult Bake(Object target, ConvexColliderBakeSettings settings = null)
        {
            try { return BakeInternal(target, settings); }
            catch (Exception e)
            {
                Debug.LogException(e);
                return BakeResult.Fail(e.Message);
            }
        }

        private static BakeResult BakeInternal(Object target, ConvexColliderBakeSettings settings)
        {
            if (target == null) return BakeResult.Fail("No target.");
            if (EditorApplication.isPlayingOrWillChangePlaymode) return BakeResult.Fail("Leave Play mode before baking.");

            settings = settings?.Clone() ?? ConvexColliderBakeSettings.ForTarget(target);
            settings.Validate();
            IConvexColliderBakePreset preset = FindPreset(target, out _);
            BakeResult result;

            if (target is Mesh mesh)
            {
                result = Compute(mesh, settings);
                if (result.Success) SaveMesh(result, settings, mesh.name);
            }
            else if (target is GameObject go && EditorUtility.IsPersistent(go))
            {
                string path = AssetDatabase.GetAssetPath(go);
                if (PrefabUtility.GetPrefabAssetType(go) == PrefabAssetType.Model || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    result = Compute(go, settings);
                    if (result.Success) SaveMesh(result, settings, go.name);
                }
                else
                {
                    GameObject root = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        Inertia inertia = settings.preserveInertia ? MeasureInertia(go) : default;
                        result = Compute(root, settings);
                        if (result.Success)
                        {
                            Mesh baked = SaveMesh(result, settings, root.name);
                            ApplyCollider(root, baked, settings, inertia, false);
                            preset?.AfterBake(target, root, result);
                            PrefabUtility.SaveAsPrefabAsset(root, path);
                        }
                    }
                    finally { PrefabUtility.UnloadPrefabContents(root); }
                }
            }
            else if (target is GameObject sceneObject)
            {
                Inertia inertia = default;
                if (settings.preserveInertia && sceneObject.TryGetComponent(out Rigidbody rb))
                {
                    Physics.SyncTransforms();
                    inertia = new Inertia { Valid = true, Tensor = rb.inertiaTensor, Rotation = rb.inertiaTensorRotation };
                }
                result = Compute(sceneObject, settings);
                if (result.Success)
                {
                    Mesh baked = SaveMesh(result, settings, sceneObject.name);
                    ApplyCollider(sceneObject, baked, settings, inertia, true);
                    preset?.AfterBake(target, sceneObject, result);
                    EditorSceneManager.MarkSceneDirty(sceneObject.scene);
                }
            }
            else return BakeResult.Fail($"{target.name}: only GameObjects, prefabs, models and meshes can be baked.");

            if (result.Success)
                Debug.Log($"{Log} {target.name}: {result.Levels.Count} levels, {result.TotalPoints} points " +
                          $"(tolerance {result.Tolerance:0.####}) → {result.MeshPath}", target);
            else
                Debug.LogError($"{Log} {target.name}: {result.Error}", target);
            foreach (string w in result.Warnings) Debug.LogWarning($"{Log} {target.name}: {w}", target);
            return result;
        }

        // ---------------------------------------------------------------- compute (no writes)

        /// <summary>Levels and outlines for a GameObject hierarchy. Writes nothing.</summary>
        public static BakeResult Compute(GameObject root, ConvexColliderBakeSettings settings)
        {
            settings.Validate();
            var result = new BakeResult();
            List<Source> sources = GatherSources(root, settings, result.Warnings);
            BoxCollider box = settings.boundsSource == BakeBoundsSource.BoxCollider ? root.GetComponent<BoxCollider>() : null;
            if (settings.boundsSource == BakeBoundsSource.BoxCollider && box == null)
                result.Warnings.Add("No root BoxCollider; using the mesh bounds.");
            Bounds? clamp = box != null ? new Bounds(box.center, box.size) : null;
            return Compute(sources, clamp, settings, result);
        }

        /// <summary>Levels and outlines for any supported target (GameObject, prefab, model or Mesh). Writes nothing.</summary>
        public static BakeResult Compute(Object target, ConvexColliderBakeSettings settings) => target switch
        {
            Mesh m => Compute(m, settings),
            GameObject go => Compute(go, settings),
            null => BakeResult.Fail("No target."),
            _ => BakeResult.Fail($"{target.name}: only GameObjects, prefabs, models and meshes can be baked."),
        };

        /// <summary>True for objects <see cref="Bake"/> accepts.</summary>
        public static bool IsBakeable(Object target) => target is Mesh || target is GameObject;

        /// <summary>True when baking <paramref name="target"/> edits a GameObject (scene object or prefab), not just a mesh asset.</summary>
        public static bool EditsGameObject(Object target)
        {
            if (target is not GameObject go) return false;
            if (!EditorUtility.IsPersistent(go)) return true;
            return PrefabUtility.GetPrefabAssetType(go) != PrefabAssetType.Model &&
                   AssetDatabase.GetAssetPath(go).EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The meshes a bake of <paramref name="root"/> would read, with their root-local matrices and renderers.</summary>
        public static List<(Mesh mesh, Matrix4x4 rootLocal, Renderer renderer)> CollectMeshes(GameObject root, ConvexColliderBakeSettings settings)
        {
            var list = new List<(Mesh, Matrix4x4, Renderer)>();
            foreach (Source s in GatherSources(root, settings, new List<string>()))
                list.Add((s.Mesh, s.Matrix, s.Context is Component c ? c.GetComponent<Renderer>() : null));
            return list;
        }

        /// <summary>Levels and outlines for a single mesh in its own space. Writes nothing.</summary>
        public static BakeResult Compute(Mesh mesh, ConvexColliderBakeSettings settings)
        {
            settings.Validate();
            var sources = new List<Source> { new() { Mesh = mesh, Matrix = Matrix4x4.identity, Context = mesh } };
            return Compute(sources, null, settings, new BakeResult());
        }

        /// <summary>Root-local bounds of what would be baked (the BoxCollider when that is the bounds source).</summary>
        public static bool TryGetBounds(Object target, ConvexColliderBakeSettings settings, out Bounds bounds)
        {
            bounds = default;
            List<Source> sources;
            if (target is Mesh m) sources = new List<Source> { new() { Mesh = m, Matrix = Matrix4x4.identity, Context = m } };
            else if (target is GameObject go)
            {
                if (settings.boundsSource == BakeBoundsSource.BoxCollider && go.TryGetComponent(out BoxCollider b))
                {
                    bounds = new Bounds(b.center, b.size);
                    return true;
                }
                sources = GatherSources(go, settings, new List<string>());
            }
            else return false;

            bool any = false;
            foreach (Source s in sources)
            {
                Bounds mb = s.Mesh.bounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = mb.center + Vector3.Scale(mb.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    Vector3 p = s.Matrix.MultiplyPoint3x4(corner);
                    if (!any) { bounds = new Bounds(p, Vector3.zero); any = true; }
                    else bounds.Encapsulate(p);
                }
            }
            return any;
        }

        private static List<Source> GatherSources(GameObject root, ConvexColliderBakeSettings settings, List<string> warnings)
        {
            var sources = new List<Source>();
            Matrix4x4 toRoot = root.transform.worldToLocalMatrix;
            foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(settings.includeInactive))
            {
                if (filter.sharedMesh == null || filter.GetComponent<MeshRenderer>() == null || Skipped(filter.transform, root.transform, settings)) continue;
                sources.Add(new Source { Mesh = filter.sharedMesh, Matrix = toRoot * filter.transform.localToWorldMatrix, Context = filter });
            }
            if (settings.includeSkinned)
                foreach (SkinnedMeshRenderer skinned in root.GetComponentsInChildren<SkinnedMeshRenderer>(settings.includeInactive))
                {
                    if (skinned.sharedMesh == null || Skipped(skinned.transform, root.transform, settings)) continue;
                    sources.Add(new Source { Mesh = skinned.sharedMesh, Matrix = toRoot * skinned.transform.localToWorldMatrix, Context = skinned });
                }
            if (sources.Count == 0) warnings.Add("No meshes found.");
            return sources;
        }

        private static bool Skipped(Transform t, Transform root, ConvexColliderBakeSettings settings)
        {
            if (settings.skipNames.Count == 0) return false;
            for (; t != null && t != root; t = t.parent)
                foreach (string skip in settings.skipNames)
                    if (!string.IsNullOrEmpty(skip) && t.name.Contains(skip, StringComparison.Ordinal)) return true;
            return false;
        }

        private static BakeResult Compute(List<Source> sources, Bounds? clampBounds, ConvexColliderBakeSettings settings, BakeResult result)
        {
            // Every source's vertices and triangles, in the bake frame (across, slice, along).
            var meshes = new List<(Vector3[] vertices, int[] triangles)>();
            Bounds frameBounds = default;
            bool any = false;
            BakeAxis slice = settings.sliceAxis;

            var rawVertices = new List<(Vector3[] v, int[] t, Matrix4x4 m)>();
            Bounds rootBounds = default;
            foreach (Source s in sources)
            {
                if (!ReadMesh(s.Mesh, out Vector3[] v, out int[] t))
                {
                    result.Warnings.Add($"Mesh {s.Mesh.name} couldn't be read (enable Read/Write in its import settings); skipped.");
                    continue;
                }
                rawVertices.Add((v, t, s.Matrix));
                for (int i = 0; i < v.Length; i++)
                {
                    Vector3 p = s.Matrix.MultiplyPoint3x4(v[i]);
                    if (!any) { rootBounds = new Bounds(p, Vector3.zero); any = true; }
                    else rootBounds.Encapsulate(p);
                }
            }
            if (!any) return BakeResult.Fail(result.Warnings.Count > 0 ? string.Join(" ", result.Warnings) : "No readable meshes.");
            result.MeshCount = rawVertices.Count;

            Bounds rb = clampBounds ?? rootBounds;
            BakeAxis station = settings.stationAxis;
            if (settings.autoStationAxis)
            {
                (BakeAxis a, BakeAxis b) = slice switch
                {
                    BakeAxis.X => (BakeAxis.Y, BakeAxis.Z),
                    BakeAxis.Y => (BakeAxis.X, BakeAxis.Z),
                    _ => (BakeAxis.X, BakeAxis.Y),
                };
                station = rb.size[(int)a] > rb.size[(int)b] ? a : b;
            }
            if (station == slice) return BakeResult.Fail("The station axis must differ from the slice axis.");
            result.SliceAxis = slice;
            result.StationAxis = station;

            foreach ((Vector3[] v, int[] t, Matrix4x4 m) in rawVertices)
            {
                var local = new Vector3[v.Length];
                for (int i = 0; i < v.Length; i++) local[i] = ToFrame(m.MultiplyPoint3x4(v[i]), slice, station);
                meshes.Add((local, t));
            }
            frameBounds = new Bounds(ToFrame(rb.center, slice, station), Abs(ToFrame(rb.size, slice, station)));

            // Levels.
            float bottom = frameBounds.min.y, top = frameBounds.max.y, height = top - bottom;
            var levels = new List<float>();
            if (settings.useExplicitLevels && settings.levels.Count > 0) levels.AddRange(settings.levels);
            else if (settings.levelCount == 1) levels.Add(frameBounds.center.y);
            else
                for (int i = 0; i < settings.levelCount; i++)
                    levels.Add(Mathf.Lerp(bottom + settings.inset * height, top - settings.inset * height, i / (float)(settings.levelCount - 1)));
            levels.Sort();
            result.Levels = levels;

            // Cut.
            List<Vector2>[] sections = Cut(meshes, frameBounds, clampBounds.HasValue, levels, settings.stationCount);

            var protectedSet = new HashSet<int>();
            foreach (int p in settings.protectedLevels)
            {
                if (p < 0 || p >= levels.Count) { result.Warnings.Add($"Protected level {p} doesn't exist; ignored."); continue; }
                if (sections[p].Count < 3) return BakeResult.Fail($"Protected level {p} (height {levels[p]:0.###}) cuts no geometry; check the model and bounds.");
                protectedSet.Add(p);
            }

            // Outlines, simplified until they fit the budget.
            float tolerance = settings.simplifyTolerance > 0f
                ? settings.simplifyTolerance
                : settings.simplifyFraction * Mathf.Max(frameBounds.size.x, Mathf.Max(frameBounds.size.y, frameBounds.size.z));
            var outlines = new List<Vector2>[levels.Count];
            int total = 0;
            for (int l = 0; l < levels.Count; l++)
            {
                outlines[l] = ConvexOutline.Simplify(ConvexOutline.ConvexHull(sections[l]), tolerance);
                total += outlines[l].Count;
            }
            int previous = int.MaxValue;
            while (total > settings.maxPoints)
            {
                if (total >= previous && tolerance > 1e6f) break;
                previous = total;
                tolerance *= 1.5f;
                total = 0;
                for (int l = 0; l < levels.Count; l++)
                {
                    if (!protectedSet.Contains(l)) outlines[l] = ConvexOutline.Simplify(outlines[l], tolerance);
                    total += outlines[l].Count;
                }
            }
            if (total > settings.maxPoints)
                result.Warnings.Add($"{total} points don't fit the budget of {settings.maxPoints}; use fewer levels or protected levels.");

            result.Outlines = outlines;
            result.TotalPoints = total;
            result.Tolerance = tolerance;
            return result;
        }

        // Mesh data, also for meshes with Read/Write off (readable through the read-only mesh data in the Editor).
        private static bool ReadMesh(Mesh mesh, out Vector3[] vertices, out int[] triangles)
        {
            vertices = null;
            triangles = null;
            if (mesh.isReadable)
            {
                vertices = mesh.vertices;
                triangles = mesh.triangles;
                return true;
            }
            try
            {
                using Mesh.MeshDataArray dataArray = Mesh.AcquireReadOnlyMeshData(mesh);
                Mesh.MeshData data = dataArray[0];
                using var v = new NativeArray<Vector3>(data.vertexCount, Allocator.Temp);
                data.GetVertices(v);
                vertices = v.ToArray();
                var tris = new List<int>();
                for (int s = 0; s < data.subMeshCount; s++)
                {
                    if (data.GetSubMesh(s).topology != MeshTopology.Triangles) continue;
                    using var idx = new NativeArray<int>(data.GetSubMesh(s).indexCount, Allocator.Temp);
                    data.GetIndices(idx, s);
                    tris.AddRange(idx);
                }
                triangles = tris.ToArray();
                return vertices.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Cuts every mesh with each level's plane. Per level: the extents (both sides) at stations along the station
        // axis, plus the cut's two tips, as (across, along) points (clamped inside the bounds when clamping).
        private static List<Vector2>[] Cut(List<(Vector3[] vertices, int[] triangles)> meshes, Bounds bounds, bool clamp,
                                           List<float> levels, int stationCount)
        {
            int count = levels.Count;
            float minX = bounds.min.x, maxX = bounds.max.x, minZ = bounds.min.z, maxZ = bounds.max.z;

            var stations = new float[stationCount];
            for (int s = 0; s < stationCount; s++)
                stations[s] = Mathf.Lerp(minZ, maxZ, 0.5f - 0.5f * Mathf.Cos(Mathf.PI * (s + 0.5f) / stationCount));

            var lo = new float[count, stationCount];
            var hi = new float[count, stationCount];
            for (int l = 0; l < count; l++)
                for (int s = 0; s < stationCount; s++) { lo[l, s] = float.MaxValue; hi[l, s] = float.MinValue; }
            var fore = new Vector2[count];
            var aft = new Vector2[count];
            for (int l = 0; l < count; l++) { fore[l] = new Vector2(0f, float.MinValue); aft[l] = new Vector2(0f, float.MaxValue); }

            var cut = new Vector2[3];
            foreach ((Vector3[] local, int[] triangles) in meshes)
            {
                float yMin = float.MaxValue, yMax = float.MinValue;
                for (int i = 0; i < local.Length; i++) { yMin = Mathf.Min(yMin, local[i].y); yMax = Mathf.Max(yMax, local[i].y); }

                for (int l = 0; l < count; l++)
                {
                    float y = levels[l];
                    if (y < yMin || y > yMax) continue;
                    for (int t = 0; t + 2 < triangles.Length; t += 3)
                    {
                        Vector3 a = local[triangles[t]], b = local[triangles[t + 1]], c = local[triangles[t + 2]];
                        int n = 0;
                        Edge(a, b, y, cut, ref n);
                        Edge(b, c, y, cut, ref n);
                        Edge(c, a, y, cut, ref n);
                        if (n < 2) continue;
                        Vector2 p = cut[0], q = cut[1];
                        if (clamp) { p = Clamp(p, minX, maxX, minZ, maxZ); q = Clamp(q, minX, maxX, minZ, maxZ); }

                        for (int s = 0; s < stationCount; s++)
                        {
                            float z = stations[s];
                            if ((p.y - z) * (q.y - z) > 0f) continue;
                            float x = Mathf.Approximately(p.y, q.y) ? Mathf.Max(p.x, q.x) : Mathf.Lerp(p.x, q.x, (z - p.y) / (q.y - p.y));
                            float x2 = Mathf.Approximately(p.y, q.y) ? Mathf.Min(p.x, q.x) : x;
                            lo[l, s] = Mathf.Min(lo[l, s], x2);
                            hi[l, s] = Mathf.Max(hi[l, s], x);
                        }
                        if (p.y > fore[l].y) fore[l] = p;
                        if (q.y > fore[l].y) fore[l] = q;
                        if (p.y < aft[l].y) aft[l] = p;
                        if (q.y < aft[l].y) aft[l] = q;
                    }
                }
            }

            var sections = new List<Vector2>[count];
            for (int l = 0; l < count; l++)
            {
                var list = new List<Vector2>();
                for (int s = 0; s < stationCount; s++)
                {
                    if (lo[l, s] > hi[l, s]) continue;
                    list.Add(new Vector2(lo[l, s], stations[s]));
                    list.Add(new Vector2(hi[l, s], stations[s]));
                }
                if (fore[l].y > float.MinValue) list.Add(fore[l]);
                if (aft[l].y < float.MaxValue) list.Add(aft[l]);
                sections[l] = list;
            }
            return sections;
        }

        private static void Edge(Vector3 a, Vector3 b, float level, Vector2[] cut, ref int n)
        {
            if (n >= 2) return;
            float da = a.y - level, db = b.y - level;
            if (da * db > 0f || Mathf.Approximately(da, db)) return;
            float t = da / (da - db);
            Vector3 p = Vector3.Lerp(a, b, t);
            cut[n++] = new Vector2(p.x, p.z);
        }

        private static Vector2 Clamp(Vector2 p, float minX, float maxX, float minZ, float maxZ) =>
            new(Mathf.Clamp(p.x, minX, maxX), Mathf.Clamp(p.y, minZ, maxZ));

        // ---------------------------------------------------------------- frame

        private static BakeAxis Across(BakeAxis slice, BakeAxis station) => (BakeAxis)(3 - (int)slice - (int)station);

        /// <summary>Root-local → bake frame (x = across, y = slice, z = station). Identity for slice Y / station Z.</summary>
        public static Vector3 ToFrame(Vector3 p, BakeAxis slice, BakeAxis station) =>
            new(p[(int)Across(slice, station)], p[(int)slice], p[(int)station]);

        /// <summary>Bake frame → root-local.</summary>
        public static Vector3 FromFrame(Vector3 q, BakeAxis slice, BakeAxis station)
        {
            var p = new Vector3();
            p[(int)Across(slice, station)] = q.x;
            p[(int)slice] = q.y;
            p[(int)station] = q.z;
            return p;
        }

        private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        // ---------------------------------------------------------------- writes

        /// <summary>
        /// The collider point cloud as a mesh: each level's outline as a fan (PhysX builds the convex hull from the
        /// vertices; the fans only make it a valid, viewable mesh). Saved at the output path, updated in place.
        /// </summary>
        public static Mesh SaveMesh(BakeResult result, ConvexColliderBakeSettings settings, string objectName)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            for (int l = 0; l < result.Levels.Count; l++)
            {
                int first = vertices.Count;
                foreach (Vector2 p in result.Outlines[l]) vertices.Add(result.ToLocal(p, result.Levels[l]));
                for (int i = 1; i + 1 < result.Outlines[l].Count; i++)
                {
                    triangles.Add(first);
                    triangles.Add(first + i + 1);
                    triangles.Add(first + i);
                }
            }

            string path = string.IsNullOrEmpty(settings.outputPath) ? $"Assets/{objectName}_ConvexCollider.asset" : settings.outputPath;
            if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) path += ".asset";
            EnsureFolder(System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/'));

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            bool created = mesh == null;
            if (created && AssetDatabase.LoadMainAssetAtPath(path) != null)
                throw new InvalidOperationException($"{path} exists and isn't a Mesh.");
            if (created) mesh = new Mesh();
            mesh.Clear();
            mesh.name = string.IsNullOrEmpty(settings.meshName) ? $"{objectName} convex collider" : settings.meshName;
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            mesh.RecalculateNormals();
            if (created) AssetDatabase.CreateAsset(mesh, path);
            else EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssets();
            result.MeshPath = path;
            return mesh;
        }

        private static void EnsureFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder)) return;
            string parent = System.IO.Path.GetDirectoryName(folder)?.Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(folder));
        }

        private struct Inertia { public bool Valid; public Vector3 Tensor; public Quaternion Rotation; }

        // The prefab's current inertia, measured on a copy in a temporary scene (prefab contents aren't simulated).
        private static Inertia MeasureInertia(GameObject prefabAsset)
        {
            if (prefabAsset.GetComponent<Rigidbody>() == null) return default;
            Scene scratch = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                var copy = (GameObject)PrefabUtility.InstantiatePrefab(prefabAsset, scratch);
                var rb = copy.GetComponent<Rigidbody>();
                Physics.SyncTransforms();
                return new Inertia { Valid = rb.inertiaTensor.sqrMagnitude > 0f, Tensor = rb.inertiaTensor, Rotation = rb.inertiaTensorRotation };
            }
            finally { EditorSceneManager.CloseScene(scratch, true); }
        }

        private static void ApplyCollider(GameObject root, Mesh mesh, ConvexColliderBakeSettings settings, Inertia inertia, bool undo)
        {
            if (!settings.addCollider) return;
            var collider = root.GetComponent<MeshCollider>();
            if (collider == null) collider = undo ? Undo.AddComponent<MeshCollider>(root) : root.AddComponent<MeshCollider>();
            else if (undo) Undo.RecordObject(collider, "Bake Convex Collider");

            // (Not naming the material type: PhysicMaterial was renamed PhysicsMaterial in Unity 6.)
            Collider materialSource = null;
            foreach (Collider c in root.GetComponents<Collider>())
                if (c != collider && c.sharedMaterial != null) { materialSource = c; break; }

            collider.sharedMesh = mesh;
            collider.convex = true;
            collider.isTrigger = false;
            if (materialSource != null) collider.sharedMaterial = materialSource.sharedMaterial;
            collider.enabled = true;

            if (settings.disableOtherRootColliders)
                foreach (Collider c in root.GetComponents<Collider>())
                {
                    if (c == collider || c.isTrigger || !c.enabled) continue;
                    if (undo) Undo.RecordObject(c, "Bake Convex Collider");
                    c.enabled = false;
                }

            if (settings.preserveInertia && inertia.Valid && root.TryGetComponent(out Rigidbody rb))
            {
                if (undo) Undo.RecordObject(rb, "Bake Convex Collider");
#if UNITY_2022_2_OR_NEWER
                rb.automaticInertiaTensor = false;
#endif
                rb.inertiaTensor = inertia.Tensor;
                rb.inertiaTensorRotation = inertia.Rotation;
            }
        }
    }
}
