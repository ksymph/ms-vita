// Ask the *editor* how it encodes PSP2 texture platform settings, and let it write the value we
// actually want, so the pipeline can copy the verified numbers instead of guessing an enum value.
//
// Run: wine Unity.exe -batchmode -nographics -quit -accept-apiupdate -buildTarget PSP2 \
//        -projectPath <project> -executeMethod TextureAudit.Run -logFile <log>
// then grep the log for AUDIT (and inspect a .meta afterwards).

using UnityEditor;
using UnityEngine;

public static class TextureAudit
{
    private static readonly string[] Probe =
    {
        "Assets/Texture2D/atlas0_23.png",
        "Assets/Texture2D/atlas0_13.png",
    };

    public static void Run()
    {
        foreach (string path in Probe)
        {
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null)
            {
                Debug.Log("AUDIT FAIL no TextureImporter at " + path);
                continue;
            }

            var settings = importer.GetPlatformTextureSettings("PSP2");
            Debug.Log("AUDIT " + path + " before: overridden=" + settings.overridden +
                      " format=" + settings.format + " (" + (int)settings.format + ")" +
                      " compression=" + settings.textureCompression +
                      " maxSize=" + settings.maxTextureSize +
                      " auto=" + importer.GetAutomaticFormat("PSP2"));
        }

        // Now let the editor write what we want: PVRTC for power-of-two, RGBA32 otherwise.
        string[] guids = AssetDatabase.FindAssets("t:Texture2D");
        int changed = 0;
        foreach (string guid in guids)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) continue;

            bool pot = IsPowerOfTwoTexture(path);
            var format = pot ? TextureImporterFormat.PVRTC_RGBA4 : TextureImporterFormat.RGBA32;
            importer.SetPlatformTextureSettings("PSP2", 2048, format, 50, true);
            importer.SaveAndReimport();
            changed++;
        }
        Debug.Log("AUDIT wrote PSP2 platform settings for " + changed + " texture(s)");

        foreach (string path in Probe)
        {
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) continue;
            var settings = importer.GetPlatformTextureSettings("PSP2");
            Debug.Log("AUDIT " + path + " after: overridden=" + settings.overridden +
                      " format=" + settings.format + " (" + (int)settings.format + ")" +
                      " compression=" + settings.textureCompression +
                      " maxSize=" + settings.maxTextureSize);
        }
        AssetDatabase.Refresh();
    }

    private static bool IsPowerOfTwoTexture(string path)
    {
        var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        if (texture == null) return false;
        return IsPowerOfTwo((uint)texture.width) && IsPowerOfTwo((uint)texture.height);
    }

    private static bool IsPowerOfTwo(uint value)
    {
        return value > 0 && (value & (value - 1)) == 0;
    }
}
