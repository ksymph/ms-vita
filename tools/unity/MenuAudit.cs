// Editor-side audit of the MainMenu scene: what size are the tk2d sprites *here*, where the
// 2018.2 import is known-good?
//
// On device the menu is invisible except a grid of tiny specks, which is what you get if every
// sprite collapses to a ~1-unit quad. Comparing `Renderer.bounds.size` plus the sprite
// collection's definition scale in the editor against the device log says whether the geometry is
// wrong in the project or only at runtime.
//
// Run: wine Unity.exe -batchmode -nographics -quit -accept-apiupdate -buildTarget PSP2 \
//        -projectPath <project> -executeMethod MenuAudit.Run -logFile <log>
// then grep the log for AUDIT.

using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class MenuAudit
{
    private const string ScenePath = "Assets/Scenes/MainMenu.unity";

    public static void Run()
    {
        var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        if (!scene.IsValid())
        {
            Debug.Log("AUDIT FAIL could not open " + ScenePath);
            return;
        }

        tk2dSprite[] sprites = Object.FindObjectsOfType<tk2dSprite>();
        tk2dTextMesh[] texts = Object.FindObjectsOfType<tk2dTextMesh>();
        Debug.Log("AUDIT sprites=" + sprites.Length + " textMeshes=" + texts.Length);

        int shown = 0;
        for (int i = 0; i < sprites.Length && shown < 12; i++)
        {
            tk2dSprite sprite = sprites[i];
            Renderer renderer = sprite.GetComponent<Renderer>();
            if (renderer == null) continue;
            Vector3 size = renderer.bounds.size;
            Vector3 position = renderer.bounds.center;
            string collection = sprite.Collection == null ? "<none>" : sprite.Collection.name;
            int definitionCount = sprite.Collection == null ? 0 : sprite.Collection.Count;
            Debug.Log("AUDIT sprite '" + sprite.name + "' id=" + sprite.spriteId +
                      " collection='" + collection + "' defs=" + definitionCount +
                      " bounds=" + size.x.ToString("0.00") + "x" + size.y.ToString("0.00") + "x" + size.z.ToString("0.00") +
                      " center=" + position.x.ToString("0.0") + "," + position.y.ToString("0.0") + "," + position.z.ToString("0.0") +
                      " scale=" + sprite.transform.localScale.x.ToString("0.000"));
            shown++;
        }

        shown = 0;
        for (int i = 0; i < texts.Length && shown < 6; i++)
        {
            tk2dTextMesh text = texts[i];
            Renderer renderer = text.GetComponent<Renderer>();
            if (renderer == null) continue;
            Vector3 size = renderer.bounds.size;
            Debug.Log("AUDIT text '" + text.name + "' chars='" + Trim(text.text) + "'" +
                      " bounds=" + size.x.ToString("0.00") + "x" + size.y.ToString("0.00") +
                      " scale=" + text.scale.x.ToString("0.000"));
            shown++;
        }

        // Aggregate: if the editor's sprites are pixel-sized, the union is large; the device probe
        // computed a union of 1252 x 531 for the same set, so the numbers are comparable.
        bool any = false;
        Bounds union = new Bounds(Vector3.zero, Vector3.zero);
        for (int i = 0; i < sprites.Length; i++)
        {
            Renderer renderer = sprites[i].GetComponent<Renderer>();
            if (renderer == null) continue;
            if (!any) { union = renderer.bounds; any = true; }
            else union.Encapsulate(renderer.bounds);
        }
        if (any)
        {
            Debug.Log("AUDIT sprite union center=" + union.center.x.ToString("0.0") + "," +
                      union.center.y.ToString("0.0") + " size=" + union.size.x.ToString("0.0") + "x" +
                      union.size.y.ToString("0.0"));
        }
        Debug.Log("AUDIT done");
    }

    private static string Trim(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= 24 ? value : value.Substring(0, 24);
    }
}
