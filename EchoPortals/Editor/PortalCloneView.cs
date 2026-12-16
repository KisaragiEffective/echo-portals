using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.Constraint.Components;

// Clone view: while your head is through ring A, you see what the copy out of B sees (local only, menu "Clone view").
// Avatars can't move the player's camera, so:
// - EyeInA (child of PortalA): world ParentConstraint to the head at the avatar's view position, turned so +z = the
//   avatar's forward at rest -> the eye pose in A space.
// - CloneCam (child of PortalB/Flip): LOCAL copy of EyeInA (position AND rotation) -> the copy's eyes. Renders into its
//   own render texture (unique size Size).
// - CloneScreen (rig child, world constraint to the head, 0.1 m in front of the eyes): quad with the window shader
//   (ZTest Always, overlay queue) showing that texture with your own eye's per-pixel ray -> it lines up with your view.
// - CloneSense (under Ring A, active with Portal On + the menu toggle): local-only contact receiver behind A's plane;
//   EyeTip (sender on the eye point) touching it sets EchoPortals/HeadIn -> a small FX layer turns cam + screen on.
public static class PortalCloneView
{
    public const int Size = 1021;            // unique RT size: the screen never draws into its own camera
    public const float Fov = 120f;
    public const string Param = "EchoPortals/HeadIn";
    const string Tag = "EchoPortalsEye";
    const float ScreenDist = 0.1f;

    public static string Build(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        if (rig.Find("CloneScreen")) return "clone view already set up";
        var d = root.GetComponent<VRCAvatarDescriptor>();
        var anim = root.GetComponent<Animator>();
        var head = anim.GetBoneTransform(HumanBodyBones.Head);
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        var flip = pB.Find("Flip"); var ringA = pA.Find("Ring");
        string dir = PortalPaths.Shared + "/Window";
        PortalPaths.Ensure(dir); PortalPaths.Ensure(clipFolder);

        // head-forward frame: eye position, rotation = avatar forward at rest
        var eyeOffset = head.InverseTransformPoint(root.transform.TransformPoint(d.ViewPosition));
        var rotOffset = (Quaternion.Inverse(head.rotation) * root.transform.rotation).eulerAngles;
        Transform Follow(string name, Transform parent, Vector3 extra)
        {
            var t = new GameObject(name).transform; t.SetParent(parent, false);
            var c = t.gameObject.AddComponent<VRCParentConstraint>();
            var pos = head.InverseTransformPoint(root.transform.TransformPoint(d.ViewPosition + extra));
            c.Sources.Add(new VRCConstraintSource(head, 1f, pos, rotOffset));
            c.GlobalWeight = 1; c.SolveInLocalSpace = false; c.Locked = true; c.IsActive = true;
            return t;
        }

        var eyeInA = Follow("EyeInA", pA, Vector3.zero);

        // camera at the copy's eyes
        var rt = AssetDatabase.LoadAssetAtPath<RenderTexture>($"{dir}/PortalCloneView.renderTexture");
        if (!rt)
        {
            rt = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGB32) { name = "PortalCloneView", useMipMap = false, antiAliasing = 1, wrapMode = TextureWrapMode.Clamp };
            AssetDatabase.CreateAsset(rt, $"{dir}/PortalCloneView.renderTexture");
        }
        var camT = new GameObject("CloneCam").transform; camT.SetParent(flip, false);
        var cam = camT.gameObject.AddComponent<Camera>();
        cam.targetTexture = rt; cam.fieldOfView = Fov; cam.aspect = 1; cam.nearClipPlane = 0.1f; cam.farClipPlane = 500f;   // 0.1: skips the copy's own face/hair
        cam.clearFlags = CameraClearFlags.Skybox; cam.depth = -10; cam.allowHDR = false; cam.allowMSAA = false; cam.useOcclusionCulling = false;
        var cc = camT.gameObject.AddComponent<VRCParentConstraint>();
        cc.Sources.Add(new VRCConstraintSource(eyeInA, 1f, Vector3.zero, Vector3.zero));
        cc.GlobalWeight = 1; cc.SolveInLocalSpace = true; cc.Locked = true; cc.IsActive = true;
        camT.gameObject.SetActive(false);

        // screen in front of your eyes
        var mat = AssetDatabase.LoadAssetAtPath<Material>($"{dir}/PortalCloneView.mat");
        if (!mat) { mat = new Material(Shader.Find("PortalLab/Window")); AssetDatabase.CreateAsset(mat, $"{dir}/PortalCloneView.mat"); }
        mat.SetTexture("_MainTex", rt);
        mat.SetFloat("_TanHalfFov", Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad));
        mat.SetFloat("_RTSize", Size);
        mat.SetFloat("_ZTest", (float)UnityEngine.Rendering.CompareFunction.Always);
        mat.renderQueue = 4000;
        EditorUtility.SetDirty(mat);
        var screen = Follow("CloneScreen", rig, Vector3.zero);
        var quad = new GameObject("Quad", typeof(MeshFilter), typeof(MeshRenderer)).transform; quad.SetParent(screen, false);
        quad.localPosition = new Vector3(0, 0, ScreenDist);
        quad.GetComponent<MeshFilter>().sharedMesh = QuadMesh(dir, ScreenDist * Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad));
        var mr = quad.GetComponent<MeshRenderer>(); mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; mr.receiveShadows = false;
        mr.probeAnchor = anim.GetBoneTransform(HumanBodyBones.Hips);
        screen.gameObject.SetActive(false);

        // head-past-A sensing: sender on the eye point, local-only receiver capsule along A's +z (into the portal)
        var tip = Follow("EyeTip", rig, Vector3.zero);
        var sender = tip.gameObject.AddComponent<VRCContactSender>();
        sender.shapeType = ContactBase.ShapeType.Sphere; sender.radius = 0.01f; sender.collisionTags.Add(Tag);
        var sense = new GameObject("CloneSense").transform; sense.SetParent(ringA, false);
        var recv = sense.gameObject.AddComponent<VRCContactReceiver>();
        recv.shapeType = ContactBase.ShapeType.Capsule; recv.radius = PortalBuilder.RingRadius * 0.75f; recv.height = 1.2f;
        recv.position = new Vector3(0, 0, 0.6f + 0.01f); recv.rotation = Quaternion.Euler(90, 0, 0);   // capsule axis (y) -> portal +z
        recv.collisionTags.Add(Tag); recv.allowSelf = true; recv.allowOthers = false; recv.localOnly = true;
        recv.receiverType = ContactReceiver.ReceiverType.Constant; recv.parameter = Param;
        sense.gameObject.SetActive(false);

        // FX: HeadIn -> cam + screen on (VRCFury Full Controller, global param so the receiver's name matches)
        string R(Transform t) => AnimationUtility.CalculateTransformPath(t, rig);
        AnimationClip Clip(string name, float v) => PortalMenu.Clip(clipFolder, name, c =>
        {
            foreach (var t in new[] { camT, screen })
                AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(R(t), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, v));
        });
        var on = Clip("CloneViewOn", 1); var off = Clip("CloneViewOff", 0);
        var ctrlPath = $"{clipFolder}/CloneView.controller";
        AssetDatabase.DeleteAsset(ctrlPath);
        var ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
        ctrl.AddParameter(Param, AnimatorControllerParameterType.Float);
        var sm = ctrl.layers[0].stateMachine;
        var sOff = sm.AddState("Off"); sOff.motion = off; sOff.writeDefaultValues = false;
        var sOn = sm.AddState("On"); sOn.motion = on; sOn.writeDefaultValues = false;
        sm.defaultState = sOff;
        var t1 = sOff.AddTransition(sOn); t1.hasExitTime = false; t1.duration = 0; t1.AddCondition(AnimatorConditionMode.Greater, 0.5f, Param);
        var t2 = sOn.AddTransition(sOff); t2.hasExitTime = false; t2.duration = 0; t2.AddCondition(AnimatorConditionMode.Less, 0.5f, Param);
        EditorUtility.SetDirty(ctrl);
        var api = Type.GetType("com.vrcfury.api.FuryComponents, com.vrcfury.api") ?? throw new InvalidOperationException("VRCFury's public API wasn't found: update VRCFury");
        var fc = api.GetMethod("CreateFullController").Invoke(null, new object[] { rig.gameObject });
        fc.GetType().GetMethod("AddController").Invoke(fc, new object[] { ctrl, VRCAvatarDescriptor.AnimLayerType.FX });
        fc.GetType().GetMethod("AddGlobalParam").Invoke(fc, new object[] { Param });

        // menu: Clone view (local only, saved, default off) arms the sensor
        var arm = PortalMenu.Clip(clipFolder, "CloneViewArm", c =>
            AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(sense, root.transform), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, 1)));
        if (!PortalMenu.HasToggle(rig.gameObject, $"{menu}/Clone view"))
            PortalMenu.AddToggle(rig.gameObject, $"{menu}/Clone view", arm, defaultOn: false, saved: true, localOnly: true);
        AssetDatabase.SaveAssets();
        return $"clone view: camera {Fov} deg {Size}px at the copy's eyes, screen {ScreenDist} m in front, toggle {menu}/Clone view (local only)";
    }

    static Mesh QuadMesh(string dir, float half)
    {
        var path = $"{dir}/PortalCloneQuad.asset";
        var m = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (m) return m;
        m = new Mesh { name = "PortalCloneQuad", vertices = new[] { new Vector3(-half, -half, 0), new Vector3(half, -half, 0), new Vector3(half, half, 0), new Vector3(-half, half, 0) },
                       triangles = new[] { 0, 2, 1, 0, 3, 2 } };
        m.RecalculateNormals(); m.RecalculateBounds();
        AssetDatabase.CreateAsset(m, path);
        return m;
    }
}
