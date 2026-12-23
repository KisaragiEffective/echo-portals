using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;

// Echo Portals planner: pick how many orange exits, the clone and full portaling, see what each costs against VRChat's limits
// before anything is built, then Apply. Every extra "body" (an orange exit, the clone's two, the way back) is a full copy of
// your portal meshes driven by one constraint per moving bone, so the constraint limit (2,000) is what runs out first.
public class PortalPlanner : EditorWindow
{
    public const int ConstraintCap = 2000, ContactCap = 256;
    // VRChat PC performance ranks: the most allowed for "Poor"; past it is "Very Poor" (still uploads; people who hide
    // Very Poor avatars see your fallback instead)
    const int PoorSkins = 16, PoorSlots = 32, PoorTris = 70000, PoorConstraints = 350, PoorContacts = 32;

    GameObject avatar;
    int exits = 1; bool clone, full;
    bool planLoaded;
    PortalRigid rigid;
    bool refreshRigid;
    void OnHierarchyChange() { refreshRigid = true; Repaint(); }
    void OnFocus() { refreshRigid = true; }
    Vector2 scroll;

    [MenuItem("Tools/Echo Portals/Planner (what fits, what it costs)")]
    static void Open() { var w = GetWindow<PortalPlanner>("Echo Portals planner"); w.minSize = new Vector2(420, 520); }

    void OnSelectionChange() { Repaint(); }

    // ---- what the avatar has now ------------------------------------------------------------------------------------
    public sealed class Now
    {
        public Transform rig;
        public int exits; public bool clone, full;
        public int bodyCopies;
        public int constraints, contacts, skins, slots, tris;
        public int portalSkins, portalSlots, portalTris, perCopyConstraints;
        public int optional, skipped, plugReceivers;
        public bool sps;
        public int fullContacts;   // the way back on THIS avatar: the orange sensor + a probe on each probed bone it has
        // the last test or upload build of this avatar (EditorPrefs, written by PortalBuildBounds)
        public bool built; public int builtConstraints, builtContacts, builtCopies; public bool builtFull; public int builtFullContacts; public string builtAt;
    }

    // per project + per avatar (its blueprint id when it has one, else its name): another project's or avatar's build never feeds this one
    public static string BuildKey(GameObject avatar)
    {
        var pm = avatar.GetComponent<VRC.Core.PipelineManager>();
        var id = pm && !string.IsNullOrEmpty(pm.blueprintId) ? pm.blueprintId : avatar.name.Replace("(Clone)", "").Trim();
        return $"EchoPortals.LastBuild.{Application.dataPath.GetHashCode():x8}.{id}";
    }

    internal static int Tris(Mesh m) { if (!m) return 0; int n = 0; for (int i = 0; i < m.subMeshCount; i++) n += (int)m.GetIndexCount(i) / 3; return n; }

    public static Now Measure(GameObject root)
    {
        var n = new Now { rig = root.transform.Find(PortalBuilder.RigName) };
        var renderers = root.GetComponentsInChildren<Renderer>(true).Where(r => r is SkinnedMeshRenderer || r is MeshRenderer).ToList();
        n.skins = renderers.Count(r => r is SkinnedMeshRenderer);
        n.slots = renderers.Sum(r => r.sharedMaterials.Length);
        n.tris = renderers.Sum(r => Tris(r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>() ? r.GetComponent<MeshFilter>().sharedMesh : null));
        n.constraints = root.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length + root.GetComponentsInChildren<UnityEngine.Animations.IConstraint>(true).Length;
        n.contacts = root.GetComponentsInChildren<ContactBase>(true).Length;
        n.fullContacts = PortalFull.ContactsFor(root);
        n.sps = root.GetComponentsInChildren<MonoBehaviour>(true).Any(m => m && (m.GetType().Name == "VRCFuryHapticSocket" || m.GetType().Name == "VRCFuryHapticPlug"));
        if (!n.rig) return n;
        n.exits = PortalExits.All(n.rig).Count;
        n.clone = n.rig.Find("Clone1");
        n.full = PortalFull.Installed(n.rig);
        n.bodyCopies = PortalExits.BodyCopies(n.rig);
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => !s.transform.IsChildOf(n.rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        if (PortalRootBones.Marked(n.rig)) wearer.RemoveAll(w => PortalBuilder.EchoPuppet(w.transform, root.transform));
        n.portalSkins = wearer.Count; n.portalSlots = wearer.Sum(s => s.sharedMaterials.Length); n.portalTris = wearer.Sum(s => Tris(s.sharedMesh));
        var flip = n.rig.Find("PortalB/Flip");
        n.perCopyConstraints = flip ? flip.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length : 0;
        // Remove the last build's rigid constraints before adding the current selection's estimate.
        var rec = EditorPrefs.GetString(BuildKey(root), "").Split('|');
        if (rec.Length >= 6 && int.TryParse(rec[0], out var bc) && int.TryParse(rec[1], out var bk) && int.TryParse(rec[2], out var be) && int.TryParse(rec[3], out var bx))
        { n.built = true; n.builtConstraints = bc - bx; n.builtContacts = bk; n.builtCopies = be; int.TryParse(rec[4], out n.builtFullContacts); n.builtFull = n.builtFullContacts > 0; n.builtAt = rec[5]; }
        if (n.built && rec.Length > 6 && int.TryParse(rec[6], out n.optional)) n.builtConstraints -= n.optional;
        if (n.built && rec.Length > 7) int.TryParse(rec[7], out n.skipped);
        if (n.built && rec.Length > 8) int.TryParse(rec[8], out n.plugReceivers);
        return n;
    }

    // ---- what a plan costs -------------------------------------------------------------------------------------------
    public sealed class Cost { public int copies, constraints, contacts, skins, slots, tris; public bool fromBuild, straight; }

    public static Cost Plan(Now n, int exits, bool clone, bool full)
    {
        int copies = exits + (clone ? 2 : 0) + (full ? 1 : 0);
        int dCopies = copies - n.bodyCopies;
        int dTwin = (full ? 1 : 0) - (n.full ? 1 : 0);   // the twin is your meshes again on your own bones: meshes, no constraints
        // outside the body copies: the clone's anchor, HipsRel, two spots, two rings and its InA (7); full portaling's InB (1)
        int dExtra = ((clone ? 7 : 0) - (n.clone ? 7 : 0)) + ((full ? 1 : 0) - (n.full ? 1 : 0));
        // a build that matches the scene (same body copies) is the real, trimmed count to start from; added copies are
        // counted untrimmed (the build trims ~5-10% of them), so the estimate errs high
        bool fromBuild = n.built && n.builtCopies == n.bodyCopies;
        // Full portaling can fit by dropping the optional receivers counted in the last build.
        int contacts = n.built
            ? n.builtContacts + ((full ? n.fullContacts : 0) - (n.builtFull ? n.builtFullContacts : 0))
            : n.contacts + (full ? n.fullContacts : 0) - (n.full ? 1 : 0);   // only the sensor exists in the scene
        bool straight = contacts > ContactCap && contacts - n.plugReceivers <= ContactCap;
        return new Cost
        {
            copies = copies,
            fromBuild = fromBuild,
            constraints = (fromBuild ? n.builtConstraints : n.constraints) + dCopies * n.perCopyConstraints + dExtra,
            contacts = straight ? contacts - n.plugReceivers : contacts, straight = straight,
            skins = n.skins + (dCopies + dTwin) * n.portalSkins,
            slots = n.slots + (dCopies + dTwin) * n.portalSlots,
            tris = n.tris + (dCopies + dTwin) * n.portalTris,
        };
    }

    // portal assets live next to the portal materials: <base>/Mats/..., <base>/Clips, <base>/Swaps
    public static (string clips, string mats, string swaps) Folders(GameObject root, Transform rig)
    {
        // the avatar's own "Portal On" clip says where its portal files are (a renamed avatar keeps them)
        var on = PortalMenu.ToggleClip(root, "Portal/Portal On");
        string clips = on ? System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(on)).Replace('\\', '/') : PortalInstaller.WorkFolder(root) + "/Clips";
        // a duplicated avatar shares those files: changing one would change (or delete) the other's
        foreach (var d in UnityEngine.Object.FindObjectsOfType<VRCAvatarDescriptor>(true))
        {
            if (d.gameObject == root || !d.gameObject.scene.IsValid() || !d.transform.Find(PortalBuilder.RigName)) continue;
            var other = PortalMenu.ToggleClip(d.gameObject, "Portal/Portal On");
            if (on && other == on) throw new InvalidOperationException($"'{root.name}' shares its portal files with '{d.name}' (a duplicate?). Remove Echo Portals from one of them and install it again there.");
        }
        var b = clips.EndsWith("/Clips", StringComparison.Ordinal) ? clips.Substring(0, clips.Length - "/Clips".Length) : clips;
        // the portal materials sit in <base>/Mats or one folder below it (copy and swap variants in Copy/ and Swap/)
        var mat = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA")
            .SelectMany(s => s.sharedMaterials).Select(AssetDatabase.GetAssetPath).FirstOrDefault(p => p.StartsWith(b + "/Mats/", StringComparison.Ordinal));
        var matFolder = b + "/Mats";
        if (mat != null)
        {
            var rest = mat.Substring(matFolder.Length + 1);
            if (rest.Contains("/") && !rest.StartsWith("Copy/") && !rest.StartsWith("Swap/")) matFolder += "/" + rest.Substring(0, rest.IndexOf('/'));
        }
        return (clips, matFolder, b + "/Swaps");
    }

    // ---- window ------------------------------------------------------------------------------------------------------
    void OnGUI()
    {
        scroll = EditorGUILayout.BeginScrollView(scroll);
        var sel = Selection.activeGameObject ? Selection.activeGameObject.GetComponentInParent<VRCAvatarDescriptor>(true) : null;
        if (!avatar && sel) { avatar = sel.gameObject; planLoaded = false; }
        var picked = (GameObject)EditorGUILayout.ObjectField("Avatar", avatar, typeof(GameObject), true);
        if (picked != avatar) { avatar = picked; planLoaded = false; }
        if (!avatar || EditorUtility.IsPersistent(avatar) || !avatar.GetComponent<VRCAvatarDescriptor>())
        {
            EditorGUILayout.HelpBox("Drag your avatar (the object with the VRC Avatar Descriptor) from the scene into the box above.", MessageType.Info);
            EditorGUILayout.EndScrollView(); return;
        }
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            EditorGUILayout.HelpBox("Leave play mode to plan or change the portals.", MessageType.Info);
            EditorGUILayout.EndScrollView(); return;
        }
        var now = Measure(avatar);
        if (!now.rig)
        {
            EditorGUILayout.HelpBox("Echo Portals is not on this avatar yet. Install puts one blue and one orange portal on it; then come back here to add more.", MessageType.Info);
            if (GUILayout.Button("Install Echo Portals", GUILayout.Height(28)))
                Run(() => PortalInstaller.Install(avatar));
            EditorGUILayout.EndScrollView(); return;
        }
        if (!planLoaded) { exits = Mathf.Max(1, now.exits); clone = now.clone; full = now.full; rigid = null; planLoaded = true; }

        EditorGUILayout.LabelField("What you want", EditorStyles.boldLabel);
        EditorGUILayout.LabelField($"Every extra body is a full copy of your portal meshes ({now.portalSkins} meshes, {now.portalSlots} material slots, {now.portalTris:N0} triangles) " +
            $"moved by about {now.perCopyConstraints} constraints. They share your meshes and textures, so the download barely grows; " +
            $"the limits are VRChat's 2,000 constraints and the performance rank.", EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.Space(4);
        exits = EditorGUILayout.IntSlider(new GUIContent("Orange exits", "Where what goes into blue comes out. Each one is one body copy."), exits, 1, PortalExits.Max);
        EditorGUILayout.LabelField("Each orange exit: 1 body copy. Your hand into blue shows at every orange exit you have switched on.", EditorStyles.wordWrappedMiniLabel);
        clone = EditorGUILayout.ToggleLeft(new GUIContent("Clone with its own portals", "A live copy of you standing where you put it, cut by its own blue ring."), clone);
        EditorGUILayout.LabelField("The clone: 2 body copies (the clone itself + what comes out of its orange ring).", EditorStyles.wordWrappedMiniLabel);
        full = EditorGUILayout.ToggleLeft(new GUIContent("Full portaling (the way back)", "Push into ORANGE and come out of BLUE too."), full);
        EditorGUILayout.LabelField($"The way back: 1 body copy (what comes out of blue) + your meshes once more (cut at orange, no constraints) + {now.fullContacts} contacts. " +
            "One ring at a time: while something of yours is in orange, blue doesn't cut you. It works for you, not for the clone (that would be 2 more body copies).", EditorStyles.wordWrappedMiniLabel);

        var c = Plan(now, exits, clone, full);
        EditorGUILayout.LabelField(PortalRigid.Description, EditorStyles.wordWrappedMiniLabel);
        if (rigid != null || PortalRigid.HasSelection(now.rig) || GUILayout.Button("Show rigid parts"))
        {
            if (rigid == null || refreshRigid) rigid = PortalRigid.Preview(now.rig, rigid);
            refreshRigid = false;
            rigid.Draw(c, exits, clone, full);
        }
        EditorGUILayout.Space(8);
        EditorGUILayout.LabelField("What it costs", EditorStyles.boldLabel);
        Bar($"Body copies: {c.copies} of {PortalExits.MaxCopies}", c.copies / (float)PortalExits.MaxCopies);
        Bar($"Constraints: about {c.constraints:N0} of {ConstraintCap:N0}" + (c.fromBuild ? $" (from your build {now.builtAt})" : " (the build trims some)"), c.constraints / (float)ConstraintCap);
        if (now.optional > 0) EditorGUILayout.LabelField($"Your last build used {now.optional} extra constraints so accessories such as helmets and weapons follow you on the copy. They are added only if they fit.", EditorStyles.wordWrappedMiniLabel);
        if (now.skipped > 0) EditorGUILayout.LabelField($"In your last build the {now.skipped} extra constraints for accessories such as helmets and weapons didn't fit. Their copies stayed at the ring.", EditorStyles.wordWrappedMiniLabel);
        Bar(now.built ? $"Contacts: about {c.contacts} of {ContactCap} (from your build {now.builtAt})" : $"Contacts: {c.contacts} of {ContactCap}{(now.sps ? " + SPS copies at build" : "")}", c.contacts / (float)ContactCap);
        Rank("Skinned meshes", c.skins, PoorSkins);
        Rank("Material slots", c.slots, PoorSlots);
        Rank("Triangles", c.tris, PoorTris);
        Rank("Constraints (rank)", c.constraints, PoorConstraints);
        Rank("Contacts (rank)", c.contacts, PoorContacts);
        EditorGUILayout.LabelField("Very Poor still uploads. People who hide Very Poor avatars see your fallback.", EditorStyles.wordWrappedMiniLabel);
        if (now.sps && !now.built) EditorGUILayout.HelpBox("The first build counts the SPS contacts added at orange exit 1. If they exceed 256, Echo leaves out the receivers that bend the SPS 3 plug on the copy. The build stops if you're still over 256.", MessageType.Info);
        if (c.straight) EditorGUILayout.HelpBox($"To fit 256 contacts, the plug at orange exit 1 would stay straight ({now.plugReceivers} receivers left out).", MessageType.Warning);

        var errors = new List<string>();
        if (c.copies > PortalExits.MaxCopies) errors.Add($"{c.copies} body copies is more than {PortalExits.MaxCopies}. Use fewer orange exits, or drop the clone or the way back.");
        if (c.constraints > ConstraintCap) errors.Add($"About {c.constraints:N0} constraints: VRChat won't take more than {ConstraintCap:N0}. Use fewer bodies.");
        if (c.contacts > ContactCap) errors.Add($"{c.contacts} contacts: VRChat won't take more than {ContactCap}.");
        foreach (var e in errors) EditorGUILayout.HelpBox(e, MessageType.Error);

        EditorGUILayout.Space(8);
        bool layout = exits != Mathf.Max(1, now.exits) || clone != now.clone || full != now.full;
        bool changed = layout || rigid?.Changed == true;
        using (new EditorGUI.DisabledScope(!changed || errors.Count > 0))
            if (GUILayout.Button(changed ? "Apply" : "Nothing to change", GUILayout.Height(28)))
            {
                if (layout) Apply(now);
                else Run(() => { rigid.Save(); return "Rigid parts saved for the next build."; });
            }
        EditorGUILayout.EndScrollView();
    }

    void Apply(Now now)
    {
        var gone = new List<string>();
        if (now.full && !full) gone.Add("full portaling (the twin, the way-back body, the orange sensor)");
        if (now.clone && !clone) gone.Add("the clone and its two portals");
        if (exits < now.exits) gone.Add($"orange exit{(now.exits - exits > 1 ? "s" : "")} {string.Join(", ", Enumerable.Range(exits + 1, now.exits - exits))} and where you placed them");
        if (gone.Count > 0 && !EditorUtility.DisplayDialog("Echo Portals", "This deletes:\n- " + string.Join("\n- ", gone) + "\n\nThere's no undo; adding them back later puts them back as new.", "Delete and apply", "Cancel")) return;
        Run(() =>
        {
            if (rigid?.Changed == true) rigid.CheckSave();
            var (clips, mats, swaps) = Folders(avatar, now.rig);
            var log = new List<string>();
            // removals first, so the shared budget has room for the additions
            if (now.full && !full) log.Add(PortalFull.Remove(avatar, clips, mats, swaps));
            if (now.clone && !clone) log.Add(PortalClone.Remove(avatar, 1, clips, mats, swaps));
            if (exits < now.exits) log.Add(PortalExits.RemoveExtra(avatar, exits, clips));
            if (exits > now.exits) log.Add(PortalExits.Add(avatar, exits, clips, mats, swaps));
            if (!now.clone && clone) log.Add(PortalClone.Add(avatar, 1, clips, mats, swaps));
            if (!now.full && full) log.Add(PortalFull.Add(avatar, clips, mats, swaps));
            if (exits < now.exits) log.Add(PortalSwaps.Apply(avatar, mats, swaps).Trim());   // re-wire the swaps for the bodies that are left
            if (rigid?.Changed == true) rigid.Save();
            AssetDatabase.SaveAssets();
            return string.Join("\n", log);
        });
    }

    void Run(Func<string> act)
    {
        try { Debug.Log("[Echo Portals] " + act()); }
        catch (Exception e) { Debug.LogError("[Echo Portals] " + e); EditorUtility.DisplayDialog("Echo Portals", e.Message, "OK"); }
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(avatar.scene);
        planLoaded = false;
        Repaint();
    }

    static void Bar(string label, float fill)
    {
        var rect = EditorGUILayout.GetControlRect(false, 20);
        EditorGUI.ProgressBar(rect, Mathf.Clamp01(fill), label + (fill > 1 ? "  (TOO MANY)" : ""));
    }

    static void Rank(string what, int count, int poor) =>
        EditorGUILayout.LabelField(what, $"{count:N0}{(count > poor ? "  Very Poor" : "")}", count > poor ? EditorStyles.boldLabel : EditorStyles.label);
}
