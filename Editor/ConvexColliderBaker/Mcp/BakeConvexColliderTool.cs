using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace NachoTools.EditorTools.Mcp
{
    /// <summary>
    /// Unity MCP entry point for <see cref="ConvexColliderBaker"/> (compiled only where com.coplaydev.unity-mcp is
    /// installed). Same engine, defaults and presets as the wizard; headless.
    /// </summary>
    [McpForUnityTool("bake_convex_collider", Group = "core", Description =
        "Bakes a convex MeshCollider from any model by slicing its meshes (NachoTools Convex Collider Baker). " +
        "Targets: prefab assets (collider saved into the prefab), scene GameObjects, model files and Mesh assets " +
        "(collider mesh asset only). Actions: get_settings (the defaults/preset the bake would start from), preview " +
        "(levels and point counts, writes nothing), bake. Any setting can be overridden; unspecified ones use the " +
        "object's defaults (or a project preset, e.g. ship hulls).")]
    public static class BakeConvexColliderTool
    {
        public class Parameters
        {
            [ToolParameter("get_settings | preview | bake")] public string action { get; set; }
            [ToolParameter("Target: asset path (Assets/...prefab|.fbx|.asset), model sub-mesh as 'Assets/x.fbx::MeshName', scene hierarchy path ('Root/Child'), or instance ID as a number string", Required = false)]
            public string target { get; set; }
            [ToolParameter("Several targets (same forms as target), instead of target", Required = false)]
            public string[] targets { get; set; }
            [ToolParameter("Slice axis: x | y | z", Required = false)] public string slice_axis { get; set; }
            [ToolParameter("Station axis: auto | x | y | z", Required = false)] public string station_axis { get; set; }
            [ToolParameter("Number of evenly spaced slice levels", Required = false)] public int? level_count { get; set; }
            [ToolParameter("Explicit root-local level heights along the slice axis (replaces level_count)", Required = false)] public float[] levels { get; set; }
            [ToolParameter("Level indices never simplified (must cut geometry)", Required = false)] public int[] protected_levels { get; set; }
            [ToolParameter("Fraction of the height the bottom/top levels sit inside the bounds", Required = false)] public float? inset { get; set; }
            [ToolParameter("Stations per level along the station axis", Required = false)] public int? station_count { get; set; }
            [ToolParameter("Collider point budget, 4-255 (default 240)", Required = false)] public int? max_points { get; set; }
            [ToolParameter("Simplify tolerance as a fraction of the largest extent", Required = false)] public float? simplify_fraction { get; set; }
            [ToolParameter("Absolute simplify tolerance (overrides the fraction when > 0)", Required = false)] public float? simplify_tolerance { get; set; }
            [ToolParameter("Bounds: meshes | box_collider", Required = false)] public string bounds_source { get; set; }
            [ToolParameter("Child name substrings to ignore", Required = false)] public string[] skip_names { get; set; }
            [ToolParameter("Include inactive children", Required = false)] public bool? include_inactive { get; set; }
            [ToolParameter("Include skinned meshes", Required = false)] public bool? include_skinned { get; set; }
            [ToolParameter("Collider mesh asset path (single target only)", Required = false)] public string output_path { get; set; }
            [ToolParameter("Collider mesh name", Required = false)] public string mesh_name { get; set; }
            [ToolParameter("Add/reuse a convex MeshCollider on the root", Required = false)] public bool? add_collider { get; set; }
            [ToolParameter("Disable the root's other non-trigger colliders", Required = false)] public bool? disable_other_root_colliders { get; set; }
            [ToolParameter("Keep the Rigidbody's current inertia tensor", Required = false)] public bool? preserve_inertia { get; set; }
        }

        public static object HandleCommand(JObject @params)
        {
            try
            {
                string action = (@params["action"]?.ToString() ?? "preview").Trim().ToLowerInvariant();
                var tokens = new List<JToken>();
                foreach (string key in new[] { "target", "targets" })
                {
                    JToken t = @params[key];
                    if (t == null || t.Type == JTokenType.Null) continue;
                    if (t.Type == JTokenType.Array) tokens.AddRange(t.Children());
                    else tokens.Add(t);
                }
                if (tokens.Count == 0) return new ErrorResponse("Give 'target' or 'targets'.");
                if (tokens.Count > 1 && @params["output_path"] != null)
                    return new ErrorResponse("'output_path' can only be used with a single target.");
                if (action == "bake" && EditorApplication.isPlayingOrWillChangePlaymode)
                    return new ErrorResponse("Leave Play mode before baking.");

                var results = new List<object>();
                foreach (JToken token in tokens)
                {
                    Object target = Resolve(token, out string resolveError);
                    if (target == null)
                    {
                        results.Add(new { target = token.ToString(), error = resolveError });
                        continue;
                    }

                    ConvexColliderBakeSettings settings = ConvexColliderBakeSettings.ForTarget(target, out IConvexColliderBakePreset preset);
                    string overrideError = ApplyOverrides(@params, settings);
                    if (overrideError != null) return new ErrorResponse(overrideError);
                    settings.Validate();

                    switch (action)
                    {
                        case "get_settings":
                            results.Add(new { target = Describe(target), preset = preset?.DisplayName, settings = SettingsToJson(settings) });
                            break;
                        case "preview":
                            results.Add(ResultToJson(target, preset, ConvexColliderBaker.Compute(target, settings), settings, false));
                            break;
                        case "bake":
                            results.Add(ResultToJson(target, preset, ConvexColliderBaker.Bake(target, settings), settings, true));
                            break;
                        default:
                            return new ErrorResponse($"Unknown action '{action}'. Use get_settings, preview or bake.");
                    }
                }

                int failed = results.Count(r => JObject.FromObject(r)["error"] is JToken e && e.Type != JTokenType.Null);
                string message = $"{action}: {results.Count - failed} of {results.Count} target(s) succeeded.";
                return failed == results.Count
                    ? new ErrorResponse(message, new { results })
                    : new SuccessResponse(message, new { results });
            }
            catch (Exception e)
            {
                return new ErrorResponse($"bake_convex_collider failed: {e.Message}");
            }
        }

        // ---------------------------------------------------------------- targets

        private static Object Resolve(JToken token, out string error)
        {
            error = null;
            if (token.Type == JTokenType.Integer || int.TryParse(token.ToString().Trim(), out _))
            {
                Object byId = UnityObjectIdCompat.InstanceIDToObjectCompat(int.Parse(token.ToString().Trim()));
                if (byId is Component c) byId = c.gameObject;
                if (byId == null) error = $"No object with instance ID {token}.";
                return Check(byId, ref error);
            }

            string s = token.ToString().Trim();
            int sep = s.IndexOf("::", StringComparison.Ordinal);
            if (sep >= 0)
            {
                string path = s.Substring(0, sep), meshName = s.Substring(sep + 2);
                Mesh mesh = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>().FirstOrDefault(m => m.name == meshName);
                if (mesh == null) error = $"No mesh '{meshName}' in {path}.";
                return mesh;
            }
            if (s.StartsWith("Assets/", StringComparison.Ordinal) || s.StartsWith("Packages/", StringComparison.Ordinal))
            {
                Object asset = AssetDatabase.LoadMainAssetAtPath(s);
                if (asset == null) error = $"No asset at {s}.";
                return Check(asset, ref error);
            }

            GameObject found = FindInScenes(s);
            if (found == null) error = $"No scene object at hierarchy path '{s}' (use 'Root/Child/...').";
            return found;
        }

        private static Object Check(Object o, ref string error)
        {
            if (o == null || ConvexColliderBaker.IsBakeable(o)) return o;
            error = $"{o.name} is a {o.GetType().Name}; targets must be GameObjects, prefabs, models or meshes.";
            return null;
        }

        private static GameObject FindInScenes(string hierarchyPath)
        {
            string[] parts = hierarchyPath.Trim('/').Split('/');
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (GameObject root in scene.GetRootGameObjects())
                {
                    if (root.name != parts[0]) continue;
                    Transform t = root.transform;
                    for (int p = 1; p < parts.Length && t != null; p++)
                    {
                        Transform next = null;
                        foreach (Transform child in t) if (child.name == parts[p]) { next = child; break; }
                        t = next;
                    }
                    if (t != null) return t.gameObject;
                }
            }
            return null;
        }

        private static string Describe(Object target)
        {
            string path = AssetDatabase.GetAssetPath(target);
            if (string.IsNullOrEmpty(path) && target is GameObject go)
            {
                var names = new List<string>();
                for (Transform t = go.transform; t != null; t = t.parent) names.Insert(0, t.name);
                return string.Join("/", names);
            }
            return target is Mesh && !AssetDatabase.IsMainAsset(target) ? $"{path}::{target.name}" : path;
        }

        // ---------------------------------------------------------------- settings

        private static string ApplyOverrides(JObject p, ConvexColliderBakeSettings s)
        {
            if (Str(p, "slice_axis") is string slice)
            {
                if (!TryAxis(slice, out s.sliceAxis)) return $"Bad slice_axis '{slice}'.";
            }
            if (Str(p, "station_axis") is string station)
            {
                if (station.Equals("auto", StringComparison.OrdinalIgnoreCase)) s.autoStationAxis = true;
                else if (TryAxis(station, out s.stationAxis)) s.autoStationAxis = false;
                else return $"Bad station_axis '{station}'.";
            }
            if (p["level_count"] != null) { s.levelCount = p.Value<int>("level_count"); s.useExplicitLevels = false; }
            if (p["levels"] is JArray levels) { s.levels = levels.Select(t => t.Value<float>()).ToList(); s.useExplicitLevels = s.levels.Count > 0; }
            if (p["protected_levels"] is JArray prot) s.protectedLevels = prot.Select(t => t.Value<int>()).ToList();
            if (p["inset"] != null) s.inset = p.Value<float>("inset");
            if (p["station_count"] != null) s.stationCount = p.Value<int>("station_count");
            if (p["max_points"] != null) s.maxPoints = p.Value<int>("max_points");
            if (p["simplify_fraction"] != null) s.simplifyFraction = p.Value<float>("simplify_fraction");
            if (p["simplify_tolerance"] != null) s.simplifyTolerance = p.Value<float>("simplify_tolerance");
            if (Str(p, "bounds_source") is string bounds)
            {
                string b = bounds.Replace("_", "").ToLowerInvariant();
                if (b == "meshes") s.boundsSource = BakeBoundsSource.Meshes;
                else if (b == "boxcollider") s.boundsSource = BakeBoundsSource.BoxCollider;
                else return $"Bad bounds_source '{bounds}'.";
            }
            if (p["skip_names"] is JArray skip) s.skipNames = skip.Select(t => t.ToString()).ToList();
            if (p["include_inactive"] != null) s.includeInactive = p.Value<bool>("include_inactive");
            if (p["include_skinned"] != null) s.includeSkinned = p.Value<bool>("include_skinned");
            if (Str(p, "output_path") is string output) s.outputPath = output;
            if (Str(p, "mesh_name") is string meshName) s.meshName = meshName;
            if (p["add_collider"] != null) s.addCollider = p.Value<bool>("add_collider");
            if (p["disable_other_root_colliders"] != null) s.disableOtherRootColliders = p.Value<bool>("disable_other_root_colliders");
            if (p["preserve_inertia"] != null) s.preserveInertia = p.Value<bool>("preserve_inertia");
            return null;
        }

        private static string Str(JObject p, string key) =>
            p[key] is JToken t && t.Type != JTokenType.Null && !string.IsNullOrWhiteSpace(t.ToString()) ? t.ToString().Trim() : null;

        private static bool TryAxis(string text, out BakeAxis axis) => Enum.TryParse(text.Trim(), true, out axis) && Enum.IsDefined(typeof(BakeAxis), axis);

        private static object SettingsToJson(ConvexColliderBakeSettings s) => new
        {
            slice_axis = s.sliceAxis.ToString().ToLowerInvariant(),
            station_axis = s.autoStationAxis ? "auto" : s.stationAxis.ToString().ToLowerInvariant(),
            level_count = s.levelCount,
            levels = s.useExplicitLevels ? s.levels : null,
            protected_levels = s.protectedLevels,
            inset = s.inset,
            station_count = s.stationCount,
            max_points = s.maxPoints,
            simplify_fraction = s.simplifyFraction,
            simplify_tolerance = s.simplifyTolerance,
            bounds_source = s.boundsSource == BakeBoundsSource.BoxCollider ? "box_collider" : "meshes",
            skip_names = s.skipNames,
            include_inactive = s.includeInactive,
            include_skinned = s.includeSkinned,
            output_path = s.outputPath,
            mesh_name = s.meshName,
            add_collider = s.addCollider,
            disable_other_root_colliders = s.disableOtherRootColliders,
            preserve_inertia = s.preserveInertia,
        };

        private static object ResultToJson(Object target, IConvexColliderBakePreset preset, BakeResult r, ConvexColliderBakeSettings s, bool baked) => new
        {
            target = Describe(target),
            preset = preset?.DisplayName,
            error = r.Error,
            baked = baked && r.Success,
            slice_axis = r.SliceAxis.ToString().ToLowerInvariant(),
            station_axis = r.StationAxis.ToString().ToLowerInvariant(),
            mesh_count = r.MeshCount,
            levels = r.Levels,
            points_per_level = r.Outlines.Select(o => o.Count).ToArray(),
            total_points = r.TotalPoints,
            max_points = s.maxPoints,
            tolerance = r.Tolerance,
            mesh_path = r.MeshPath,
            warnings = r.Warnings,
        };
    }
}
