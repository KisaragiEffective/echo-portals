using System.Linq;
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
        try { PortalRootBones.Verify(avatar, "during Echo's build steps"); }
        catch (System.Exception e) { Debug.LogWarning("[Portal] WARNING: couldn't check the portal renderers: " + e.Message); }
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
        // full portaling hides your own meshes with _PortalHide: a shader the patcher skipped would leave you visible
        // next to the twin
        if (PortalFull.Installed(rig))
        {
            var unhidden = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig))
                .SelectMany(s => s.sharedMaterials).Where(m => PortalShaders.Named(m) != null && !m.HasProperty(PortalShaderPatch.HideProp))
                .Select(m => m.name).Distinct().ToList();
            if (unhidden.Count > 0)
            {
                Debug.LogError($"[Portal] build stopped: full portaling can't hide these materials ({string.Join(", ", unhidden)}): their shader wasn't patched. Unlock and re-lock them, or turn full portaling off in Tools > Echo Portals > Planner.");
                PortalLog.End("BUILD STOPPED: materials without the hide switch");
                return false;
            }
        }
        // for the planner: what this avatar really came to (SPS adds contacts only at build)
        UnityEditor.EditorPrefs.SetString(PortalPlanner.BuildKey(avatar), $"{cons}|{contacts}|{PortalExits.BodyCopies(rig)}|0|{(PortalFull.Installed(rig) ? avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Count(k => k.name == "PortalBodyProbe" || k.name == "FullSense") : 0)}|{System.DateTime.Now:yyyy-MM-dd HH:mm}");
        if (cons > 2000 || contacts > 256)
        {
            Debug.LogError($"[Portal] build stopped: {cons} constraints (VRChat allows 2,000) and {contacts} contacts (allows 256). " +
                           "Use fewer bodies in Tools > Echo Portals > Planner.");
            PortalLog.End("BUILD STOPPED: over VRChat's limits");
            return false;
        }
        return true;
    }
}
