using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Build log: one file per avatar build (play mode or upload) in <project>/Logs/EchoPortals/, written line by line as the
// build goes, so it is complete even when a step (ours, VRCFury's, NDMF's, the SDK's) stops the build. It records the
// versions involved, what Echo Portals has on the avatar, which shaders its portal bodies use, every Echo Portals step
// message, and EVERY error / exception from anything during the build (with stack traces). When something fails, send
// Logs/EchoPortals/last-build.txt with the question: it holds no account data, only your project's names and versions.
public static class PortalLog
{
    public const string ToolVersion = "0.2.10";
    static string file, avatarName;
    static int errors;
    static bool pointed;
    static readonly object gate = new object();

    public static string Folder => Path.Combine(Path.GetDirectoryName(Application.dataPath), "Logs", "EchoPortals");
    public static string Last => Path.Combine(Folder, "last-build.txt");

    static void Write(string line)
    {
        lock (gate)
        {
            if (file == null) return;
            try { File.AppendAllText(file, line + Environment.NewLine); File.Copy(file, Last, true); } catch { }
        }
    }

    public static void Begin(GameObject avatar)
    {
        End(null);
        avatarName = avatar.name.Replace("(Clone)", "").Trim();
        try
        {
            Directory.CreateDirectory(Folder);
            var name = new string(avatar.name.Replace("(Clone)", "").Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            file = Path.Combine(Folder, $"build-{DateTime.Now:yyyyMMdd-HHmmss}-{name}.txt");
            File.WriteAllText(file, "");
            foreach (var old in new DirectoryInfo(Folder).GetFiles("build-*.txt").OrderByDescending(f => f.CreationTimeUtc).Skip(20)) old.Delete();
        }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] can't write the build log: " + e.Message); file = null; return; }
        errors = 0; pointed = false;
        Application.logMessageReceivedThreaded -= OnLog;
        Application.logMessageReceivedThreaded += OnLog;
        Write($"Echo Portals build log {DateTime.Now:yyyy-MM-dd HH:mm:ss}  ({(EditorApplication.isPlayingOrWillChangePlaymode ? "play mode" : "upload / build")})");
        Write($"tool {ToolVersion} | Unity {Application.unityVersion} | {SystemInfo.operatingSystem}");
        Write($"VRChat SDK {Version(typeof(VRCAvatarDescriptor))} | VRCFury {Version(Type.GetType("VF.Model.VRCFury, VRCFury"))} | NDMF {Version(Type.GetType("nadena.dev.ndmf.BuildContext, nadena.dev.ndmf"))} | {PortalShaders.Versions(Version, avatar)}");
        Write($"build tools: Modular Avatar {Package("nadena.dev.modular-avatar")} | AAO {Package("com.anatawa12.avatar-optimizer")} | d4rk Avatar Optimizer {D4rk()} | LAC {Package("dev.limitex.avatar-compressor")}");
        Write($"avatar '{avatar.name}'");
        try
        {
            var rig = avatar.transform.Find(PortalBuilder.RigName);
            if (!rig) { Write("Echo Portals: not on this avatar"); return; }
            Write($"Echo Portals: orange exits {PortalExits.All(rig).Count}, clone {(rig.Find("Clone1") ? "yes" : "no")}, full portaling {(PortalFull.Installed(rig) ? "yes" : "no")}, body copies {PortalExits.BodyCopies(rig)}");
            var bodies = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
            Write($"portal bodies {bodies.Count}: {string.Join(", ", bodies.Select(b => b.name))}");
            foreach (var g in bodies.SelectMany(b => b.sharedMaterials).Where(m => m).GroupBy(m => m.shader ? m.shader.name : "(no shader)"))
                Write($"  shader '{g.Key}' on {g.Count()} slot(s){PortalShaders.Describe(g.First())}");
            foreach (var part in PortalRigid.Selected(rig))
                Write($"rigid part selected '{AnimationUtility.CalculateTransformPath(part.transform, avatar.transform)}': " +
                    string.Join(", ", part.sharedMaterials.Select(m => m && m.shader ? m.shader.name : "(missing)")));
            int empty = bodies.Sum(b => b.sharedMaterials.Count(m => !m));
            if (empty > 0) Write($"  {empty} empty material slot(s)");
        }
        catch (Exception e) { Write("(couldn't read the avatar: " + e.Message + ")"); }
        Write("---- build ----");
    }

    static string Package(string id)
    {
        try { var p = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/" + id); return p != null ? p.version : "-"; }
        catch { return "?"; }
    }

    static string D4rk()
    {
        try { var t = PortalGuard.D4rkType(); return t == null ? "-" : Version(t); }
        catch { return "?"; }
    }

    static string Version(Type t)
    {
        if (t == null) return "not found";
        try { var p = UnityEditor.PackageManager.PackageInfo.FindForAssembly(t.Assembly); return p != null ? p.version : "in Assets (" + t.Assembly.GetName().Version + ")"; }
        catch { return "?"; }
    }

    static void OnLog(string message, string stack, LogType type)
    {
        bool ours = message.StartsWith("[Portal]") || message.StartsWith("[Echo Portals]");
        bool bad = type == LogType.Error || type == LogType.Exception || type == LogType.Assert;
        if (!ours && !bad) return;
        if (bad)
        {
            errors++;
            // the build may stop in someone else's step and never reach ours: say where the log is, once, after the error
            if (!pointed && !message.StartsWith("[Echo Portals]")) { pointed = true; EditorApplication.delayCall += () => Debug.LogWarning($"[Echo Portals] an error happened during this avatar build. Versions, settings and the full error are in {Last} (send this file when asking for help; take out private names and folder paths first)."); }
        }
        Write($"{DateTime.Now:HH:mm:ss} {type.ToString().ToUpperInvariant()} {message}");
        if (bad && !message.StartsWith("[Echo Portals]") && !string.IsNullOrEmpty(stack)) Write("    " + stack.Trim().Replace("\n", "\n    "));
    }

    public static void Step(string step, string detail) => Write($"{DateTime.Now:HH:mm:ss} STEP {step}: {detail}");

    public static void End(string result)
    {
        if (result != null) PortalRootBones.EndBuild();
        if (file == null) return;
        if (result != null) Write($"---- {result} ({errors} error(s) during the build) ----");
        Application.logMessageReceivedThreaded -= OnLog;
        if (result == null && errors > 0) Debug.LogWarning($"[Echo Portals] the last build had {errors} error(s): details in {Last}");
        file = null;
    }

    // a build that stops never reaches the end step: tell where the log is, once, as the editor settles
    public static void Failed(string step, Exception e)
    {
        try
        {
            Write($"{DateTime.Now:HH:mm:ss} FAILED in {step}: {e}");
            Debug.LogError($"[Echo Portals] {step} failed, build stopped: {e.Message}\nFull details: {Last} (send this file when asking for help; take out private names and folder paths first)");
            PortalBuildFailure.Queue(avatarName, step, e.Message, file);
        }
        catch { }   // reporting a failure must never throw into the SDK
        finally { End("BUILD STOPPED in " + step); }
    }

    [MenuItem("Tools/Echo Portals/Open the last build log")]
    static void Open()
    {
        if (File.Exists(Last)) EditorUtility.RevealInFinder(Last);
        else EditorUtility.DisplayDialog("Echo Portals", "No build log yet: enter play mode or build the avatar once.", "OK");
    }
}

// first and last in the build: open the log before VRCFury / NDMF run, close it after every Echo Portals step
public sealed class PortalLogStart : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => -1000000;
    public bool OnPreprocessAvatar(GameObject avatar) { if (avatar.transform.Find(PortalBuilder.RigName)) PortalLog.Begin(avatar); return true; }
}

public sealed class PortalLogEnd : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 1000000;
    public bool OnPreprocessAvatar(GameObject avatar) { PortalLog.End("build OK"); return true; }
}
