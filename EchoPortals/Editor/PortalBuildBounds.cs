using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

// VRCFury / NDMF reset a skinned renderer's bounds to its mesh around the root bone. A portal body's root bone is a frame
// behind its portal, metres from the body, so after them: bounds follow the bones every frame and cover the whole reach.
public sealed class PortalBuildBounds : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99900;   // after VRCFury (-10000), NDMF (-1025) and Echo's steps (99400-99800)

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        var rig = avatar.transform.Find(PortalBuilder.RigName);
        if (!rig) return true;
        int fixedCount = 0;
        foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!r.rootBone || (r.rootBone.name != "FrameA" && r.rootBone.name != "FrameB") || !r.rootBone.IsChildOf(rig)) continue;
            r.updateWhenOffscreen = true;
            r.localBounds = new Bounds(new Vector3(0, 0, PortalBuilder.D), Vector3.one * 4 * PortalBuilder.D);
            fixedCount++;
        }
        Debug.Log($"[Portal] bounds set on {fixedCount} portal renderers");
        // last Echo Portals step: VRChat's hard caps, counted after the bone trim (every exit / clone adds a body copy)
        int cons = avatar.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length;
        int contacts = avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Length;
        if (cons > 2000 || contacts > 256)
        {
            Debug.LogError($"[Portal] build stopped: {cons} constraints (VRChat allows 2,000) and {contacts} contacts (allows 256). " +
                           "Remove an orange exit or the clone and install again.");
            return false;
        }
        return true;
    }
}
