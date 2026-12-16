using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;

// See-through window, one direction : looking into portal A shows the view out of B.
// - ViewInA (child of PortalA): world ParentConstraint to the head at the avatar's view position -> the viewer's eye in A space.
// - WinCamA (child of PortalB/Flip): LOCAL position copy of ViewInA, rotation identity -> the eye mapped through the portals,
//   always looking straight through B (Flip +z). Fixed FOV, renders into PortalWindowA (1023 px, unique size).
// - WinA (child of PortalA/Ring): disc with PortalLab/Window; per pixel ray eye->point projected with the same FOV.
// - VRCFury toggle "Portal/Window" (local only, default off, not saved) switches WinA + WinCamA; both sit under objects that
//   Portal On activates, so the window never runs with the portal off.
public static class PortalWindow
{
    public const int Size = 1023;
    public const float Fov = 110f;
    const string Dir = PortalPaths.Shared + "/Window";

    // Both directions: looking into A shows the view out of B (camera under PortalB/Flip, 1023 px) and looking into B shows the
    // view out of A (camera under PortalA/FlipA, 1022 px). One local-only toggle switches all four objects. Re-runnable: builds
    // whichever direction is missing and rewrites the toggle clip.
    public static string Build(GameObject root, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        PortalPaths.Ensure(Dir);
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        // under Ring A (identity local transform, active only with Portal On) so the B->A camera never runs with the portal off
        var flipA = pA.Find("Ring/FlipA");
        if (!flipA) { flipA = new GameObject("FlipA").transform; flipA.SetParent(pA.Find("Ring"), false); flipA.localRotation = Quaternion.Euler(0, 180, 0); }
        var report = "";
        if (!pA.Find("ViewInA")) report += One(root, pA, pB.Find("Flip"), "A", Size) + "; ";
        if (!pB.Find("ViewInB")) report += One(root, pB, flipA, "B", Size - 1) + "; ";

        var objs = new[] { pA.Find("Ring/WinA"), pB.Find("Flip/WinCamA"), pB.Find("Ring/WinB"), flipA.Find("WinCamB") };
        var clipPath = $"{Dir}/Window.anim";
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
        bool fresh = !clip;
        if (fresh) { clip = new AnimationClip { name = "Window" }; AssetDatabase.CreateAsset(clip, clipPath); }
        clip.ClearCurves();
        foreach (var t in objs)
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(t, root.transform), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, 1));
        EditorUtility.SetDirty(clip);
        bool hasToggle = rig.GetComponents<MonoBehaviour>().Any(m => m && m.GetType().FullName == "VF.Model.VRCFury" && new SerializedObject(m).FindProperty("content.name")?.stringValue == $"{menu}/Window");
        if (!hasToggle) PortalMenu.AddToggle(rig.gameObject, $"{menu}/Window", clip, defaultOn: false, saved: false, localOnly: true);
        AssetDatabase.SaveAssets();
        return report + $"toggle {menu}/Window (local only) switches {objs.Length} objects";
    }

    // window for looking INTO `from`: eye in `from` space, camera at the same local position under `toFlip` (the other portal,
    // turned 180), disc in `from`'s plane
    static string One(GameObject root, Transform from, Transform toFlip, string tag, int size)
    {
        var d = root.GetComponent<VRCAvatarDescriptor>();
        var anim = root.GetComponent<Animator>();
        var head = anim.GetBoneTransform(HumanBodyBones.Head);
        var rt = AssetDatabase.LoadAssetAtPath<RenderTexture>($"{Dir}/PortalWindow{tag}.renderTexture");
        if (!rt)
        {
            rt = new RenderTexture(size, size, 24, RenderTextureFormat.ARGB32) { name = "PortalWindow" + tag, useMipMap = false, antiAliasing = 1, wrapMode = TextureWrapMode.Clamp };
            AssetDatabase.CreateAsset(rt, $"{Dir}/PortalWindow{tag}.renderTexture");
        }
        var mat = AssetDatabase.LoadAssetAtPath<Material>($"{Dir}/PortalWindow{tag}.mat");
        if (!mat) { mat = new Material(Shader.Find("PortalLab/Window")); AssetDatabase.CreateAsset(mat, $"{Dir}/PortalWindow{tag}.mat"); }
        mat.SetTexture("_MainTex", rt);
        mat.SetFloat("_TanHalfFov", Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad));
        mat.SetFloat("_RTSize", size);
        EditorUtility.SetDirty(mat);

        var view = new GameObject("ViewIn" + tag).transform; view.SetParent(from, false);
        var vc = view.gameObject.AddComponent<VRCParentConstraint>();
        vc.Sources.Add(new VRCConstraintSource(head, 1f, head.InverseTransformPoint(root.transform.TransformPoint(d.ViewPosition)), Vector3.zero));
        vc.GlobalWeight = 1; vc.SolveInLocalSpace = false; vc.Locked = true; vc.IsActive = true;

        var camT = new GameObject("WinCam" + tag).transform; camT.SetParent(toFlip, false);
        var cam = camT.gameObject.AddComponent<Camera>();
        cam.targetTexture = rt; cam.fieldOfView = Fov; cam.aspect = 1; cam.nearClipPlane = 0.05f; cam.farClipPlane = 500f;
        cam.clearFlags = CameraClearFlags.Skybox; cam.depth = -10; cam.allowHDR = false; cam.allowMSAA = false; cam.useOcclusionCulling = false;
        var cc = camT.gameObject.AddComponent<VRCParentConstraint>();
        cc.Sources.Add(new VRCConstraintSource(view, 1f, Vector3.zero, Vector3.zero));
        cc.GlobalWeight = 1; cc.SolveInLocalSpace = true; cc.Locked = true; cc.IsActive = true;
        cc.AffectsRotationX = cc.AffectsRotationY = cc.AffectsRotationZ = false; cc.RotationAtRest = Vector3.zero;
        camT.gameObject.SetActive(false);

        var disc = new GameObject("Win" + tag, typeof(MeshFilter), typeof(MeshRenderer)).transform; disc.SetParent(from.Find("Ring"), false);
        disc.GetComponent<MeshFilter>().sharedMesh = DiscMesh();
        var mr = disc.GetComponent<MeshRenderer>(); mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; mr.receiveShadows = false;
        mr.probeAnchor = anim.GetBoneTransform(HumanBodyBones.Hips);
        disc.gameObject.SetActive(false);
        return $"window into {from.name}: rt {size}px, fov {Fov}, view offset {vc.Sources[0].ParentPositionOffset:F3}";
    }

    static Mesh DiscMesh()
    {
        const string path = Dir + "/PortalDisc.asset";
        var m = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (m) return m;
        const int seg = 64; float r = PortalBuilder.RingRadius;
        var v = new Vector3[seg + 1]; var tri = new int[seg * 3];
        for (int i = 0; i < seg; i++) { float a = i * Mathf.PI * 2 / seg; v[i + 1] = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0); tri[i * 3] = 0; tri[i * 3 + 1] = i + 1; tri[i * 3 + 2] = (i + 1) % seg + 1; }
        m = new Mesh { name = "PortalDisc", vertices = v, triangles = tri };
        m.RecalculateNormals(); m.RecalculateBounds();
        AssetDatabase.CreateAsset(m, path);
        return m;
    }
}
