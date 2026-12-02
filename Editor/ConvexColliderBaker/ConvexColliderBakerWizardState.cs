using UnityEngine;

namespace NachoTools.EditorTools
{
    /// <summary>In-memory holder so the wizard can draw and edit settings through SerializedProperty (lists, tooltips).</summary>
    public class ConvexColliderBakerWizardState : ScriptableObject
    {
        public ConvexColliderBakeSettings settings = new();
    }
}
