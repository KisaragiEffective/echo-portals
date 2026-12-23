using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

// The SDK's own message only names a class when a build stops. This one gives the reason and what to do. Never modal: a build
// can be driven by a script.
internal sealed class PortalBuildFailure : EditorWindow
{
    const string Title = "Echo Portals stopped the build", Pending = "EchoPortals.BuildFailure";
    [Serializable] sealed class Failure { public string avatar, step, message, log; }
    [SerializeField] Failure shown = new Failure();
    Vector2 scroll;

    static bool InteractiveBuild => !Application.isBatchMode && !EditorApplication.isPlayingOrWillChangePlaymode;

    internal static void Queue(string avatar, string step, string reason, string path)
    {
        if (!InteractiveBuild) return;
        SessionState.SetString(Pending, JsonUtility.ToJson(new Failure { avatar = avatar, step = step, message = reason, log = path }));
        Wait();
    }

    // Scripts can reload between the stop and the first quiet moment. Not delayCall: Unity can sit on it for minutes while
    // nobody touches the Editor, and that is how people wait for an upload.
    [InitializeOnLoadMethod]
    static void Wait()
    {
        if (SessionState.GetString(Pending, "").Length == 0) return;
        EditorApplication.update -= ShowLatest;
        EditorApplication.update += ShowLatest;
    }

    static void ShowLatest()
    {
        if (BuildPipeline.isBuildingPlayer || EditorApplication.isCompiling) return;
        EditorApplication.update -= ShowLatest;
        try
        {
            var json = SessionState.GetString(Pending, "");
            SessionState.EraseString(Pending);
            if (json.Length == 0 || !InteractiveBuild) return;
            var window = Resources.FindObjectsOfTypeAll<PortalBuildFailure>().FirstOrDefault();
            bool open = window;
            if (!open) window = CreateInstance<PortalBuildFailure>();
            window.titleContent = new GUIContent(Title);
            window.minSize = new Vector2(400, 180);
            window.shown = JsonUtility.FromJson<Failure>(json);
            window.scroll = Vector2.zero;
            if (open) window.Repaint(); else window.ShowUtility();   // an open one takes the new message without taking the focus
        }
        catch { }   // the Console still has the reason
    }

    void OnGUI()
    {
        EditorGUILayout.BeginVertical(EditorStyles.inspectorDefaultMargins);
        scroll = EditorGUILayout.BeginScrollView(scroll);
        if (!string.IsNullOrEmpty(shown.avatar)) EditorGUILayout.LabelField("Avatar: " + shown.avatar, EditorStyles.boldLabel);
        EditorGUILayout.LabelField(shown.message, EditorStyles.wordWrappedLabel);
        EditorGUILayout.Space();
        bool haveLog = File.Exists(shown.log);
        EditorGUILayout.LabelField(haveLog ? $"For details, open the build log and look for \"FAILED in {shown.step}\". If you need help, send the log, but take out private names and folder paths first."
            : "No build log available. Copy this message and the Console error if you need help.", EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.EndScrollView();
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Copy message")) EditorGUIUtility.systemCopyBuffer = $"{shown.avatar}: {shown.message}";
        using (new EditorGUI.DisabledScope(!haveLog))
            if (GUILayout.Button("Open build log")) EditorUtility.OpenWithDefaultApp(shown.log);
        bool close = GUILayout.Button("Close");
        EditorGUILayout.EndHorizontal();
        EditorGUILayout.EndVertical();
        if (close) Close();
    }
}
