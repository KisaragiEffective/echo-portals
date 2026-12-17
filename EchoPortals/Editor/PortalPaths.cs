using UnityEditor;

// Where Echo Portals keeps the assets every install shares (ring mesh, ring and window materials, the "draw nothing" material).
public static class PortalPaths
{
    // every install's own assets (menu clips, portal materials, install records); the build pre-check only trusts toggle
    // clips under it as Echo Portals' own
    public const string Generated = "Assets/EchoPortals/Generated";
    public const string Shared = "Assets/EchoPortals/Generated/_Shared";
    // build-only copies (patched materials, clip clones, converted swap materials); safe to delete while Unity is closed
    public const string BuildCache = "Assets/_PortalPatched";

    public static void Ensure(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder)) return;
        var parent = System.IO.Path.GetDirectoryName(folder).Replace('\\', '/');
        Ensure(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(folder));
    }
}
