using UnityEngine;

namespace NachoTools.EditorTools
{
    /// <summary>
    /// Lets a project give some objects their own starting settings and a post-bake step (e.g. ships: levels at fender
    /// height, writing a fender outline). Implementations are found automatically (any non-abstract class with a public
    /// parameterless constructor, in any editor assembly); the wizard, the menus, code callers and the MCP tool all use
    /// them. The first preset whose <see cref="TryGetSettings"/> returns true handles the object.
    /// </summary>
    public interface IConvexColliderBakePreset
    {
        /// <summary>Shown in the wizard.</summary>
        string DisplayName { get; }

        /// <summary>True (with the starting settings) when this preset handles <paramref name="target"/>.</summary>
        bool TryGetSettings(Object target, out ConvexColliderBakeSettings settings);

        /// <summary>
        /// Runs after the collider is applied and before the object is saved, on the object being edited (a prefab's
        /// loaded contents, or the scene object). Not called for mesh/model assets (no GameObject is edited).
        /// </summary>
        void AfterBake(Object target, GameObject root, BakeResult result);
    }
}
