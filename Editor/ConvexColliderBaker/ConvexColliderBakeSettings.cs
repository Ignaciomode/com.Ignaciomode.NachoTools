using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NachoTools.EditorTools
{
    public enum BakeAxis { X = 0, Y = 1, Z = 2 }

    public enum BakeBoundsSource
    {
        /// <summary>The bounds of the baked meshes themselves.</summary>
        Meshes,
        /// <summary>The root's BoxCollider: cut points are clamped inside it and generated levels span its height.</summary>
        BoxCollider,
    }

    /// <summary>
    /// Settings for one <see cref="ConvexColliderBaker"/> bake. Not persisted: every bake starts from
    /// <see cref="ForTarget"/> (an <see cref="IConvexColliderBakePreset"/>'s settings, or defaults derived from the object).
    /// Heights in <see cref="levels"/> are root-local coordinates along <see cref="sliceAxis"/>.
    /// </summary>
    [Serializable]
    public class ConvexColliderBakeSettings
    {
        public const int MinPoints = 4;
        public const int MaxPhysXPoints = 255;

        [Tooltip("The meshes are cut by planes perpendicular to this root-local axis.")]
        public BakeAxis sliceAxis = BakeAxis.Y;
        [Tooltip("Pick the station axis automatically: the longer of the two axes across the slice axis.")]
        public bool autoStationAxis = true;
        [Tooltip("Axis along which each slice is sampled at stations (used when Auto Station Axis is off).")]
        public BakeAxis stationAxis = BakeAxis.Z;

        [Tooltip("Number of slice levels, spaced evenly between the inset bottom and top (ignored with explicit levels).")]
        public int levelCount = 6;
        [Tooltip("Bottom and top levels sit this fraction of the height inside the bounds.")]
        [Range(0f, 0.49f)] public float inset = 0.03f;
        [Tooltip("Use the explicit level heights below instead of Level Count.")]
        public bool useExplicitLevels;
        [Tooltip("Root-local heights along the slice axis.")]
        public List<float> levels = new();
        [Tooltip("Level indices (after sorting) whose outlines are never simplified. Each must cut some geometry.")]
        public List<int> protectedLevels = new();

        [Tooltip("Stations sampled along the station axis per level, closer together toward the ends.")]
        public int stationCount = 24;

        [Tooltip("Outline vertices closer than this fraction of the largest bounds extent to the line of their neighbours are dropped.")]
        public float simplifyFraction = 0.002f;
        [Tooltip("Absolute simplify tolerance in root-local units; overrides the fraction when > 0.")]
        public float simplifyTolerance;
        [Tooltip("Collider point budget. The tolerance grows until the outlines fit. PhysX convex hulls hold up to 255 vertices.")]
        public int maxPoints = 240;

        public BakeBoundsSource boundsSource = BakeBoundsSource.Meshes;
        [Tooltip("Children whose name contains any of these (case-sensitive) are ignored, with everything under them.")]
        public List<string> skipNames = new();
        public bool includeInactive = true;
        public bool includeSkinned = true;

        [Tooltip("Where the collider mesh asset is saved (overwritten in place on a re-bake).")]
        public string outputPath = "";
        [Tooltip("Name of the collider mesh; empty = \"<object> convex collider\".")]
        public string meshName = "";

        [Tooltip("Add (or reuse) a convex MeshCollider on the root with the baked mesh.")]
        public bool addCollider = true;
        [Tooltip("Disable the root's other non-trigger colliders.")]
        public bool disableOtherRootColliders;
        [Tooltip("Keep the Rigidbody's current inertia tensor instead of letting the new collider change it.")]
        public bool preserveInertia = true;

        public ConvexColliderBakeSettings Clone() =>
            JsonUtility.FromJson<ConvexColliderBakeSettings>(JsonUtility.ToJson(this));

        /// <summary>Clamps counts and tolerances to valid ranges.</summary>
        public void Validate()
        {
            levelCount = Mathf.Max(1, levelCount);
            stationCount = Mathf.Max(2, stationCount);
            maxPoints = Mathf.Clamp(maxPoints, MinPoints, MaxPhysXPoints);
            inset = Mathf.Clamp(inset, 0f, 0.49f);
            simplifyFraction = Mathf.Max(0f, simplifyFraction);
            simplifyTolerance = Mathf.Max(0f, simplifyTolerance);
            levels ??= new List<float>();
            protectedLevels ??= new List<int>();
            skipNames ??= new List<string>();
        }

        /// <summary>
        /// The settings a bake of <paramref name="target"/> starts from: the first <see cref="IConvexColliderBakePreset"/>
        /// that handles it, otherwise defaults derived from the object (slice across its shortest extent, the root
        /// BoxCollider as bounds when it has one, output next to the source asset).
        /// </summary>
        public static ConvexColliderBakeSettings ForTarget(Object target) => ForTarget(target, out _);

        public static ConvexColliderBakeSettings ForTarget(Object target, out IConvexColliderBakePreset preset)
        {
            preset = ConvexColliderBaker.FindPreset(target, out ConvexColliderBakeSettings presetSettings);
            if (preset != null)
            {
                presetSettings.Validate();
                if (string.IsNullOrEmpty(presetSettings.outputPath))
                    presetSettings.outputPath = DefaultOutputPath(target);
                return presetSettings;
            }

            var settings = new ConvexColliderBakeSettings();
            GameObject root = target as GameObject;
            if (root != null && root.GetComponent<BoxCollider>() != null)
                settings.boundsSource = BakeBoundsSource.BoxCollider;

            if (ConvexColliderBaker.TryGetBounds(target, settings, out Bounds bounds))
            {
                Vector3 s = bounds.size;
                settings.sliceAxis = s.y <= s.x && s.y <= s.z ? BakeAxis.Y : s.x <= s.z ? BakeAxis.X : BakeAxis.Z;
            }
            if (root != null && root.GetComponent<Rigidbody>() == null) settings.preserveInertia = false;
            settings.outputPath = DefaultOutputPath(target);
            return settings;
        }

        /// <summary>
        /// <c>&lt;source asset folder&gt;/&lt;name&gt;_ConvexCollider.asset</c>; for scene objects, next to the scene
        /// (or in Assets for an unsaved scene).
        /// </summary>
        public static string DefaultOutputPath(Object target)
        {
            if (target == null) return "Assets/ConvexCollider.asset";
            string folder = "Assets";
            string assetPath = AssetDatabase.GetAssetPath(target);
            if (!string.IsNullOrEmpty(assetPath))
                folder = System.IO.Path.GetDirectoryName(assetPath)?.Replace('\\', '/') ?? "Assets";
            else if (target is GameObject go && !string.IsNullOrEmpty(go.scene.path))
                folder = System.IO.Path.GetDirectoryName(go.scene.path)?.Replace('\\', '/') ?? "Assets";

            string name = target.name;
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return $"{folder}/{name}_ConvexCollider.asset";
        }
    }
}
