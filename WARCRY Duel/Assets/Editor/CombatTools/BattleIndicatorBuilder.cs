using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Builds the "battle in progress" icon (circle backdrop + crossed swords,
// always facing the camera) shown above a figure's board stand-in while it's
// fighting at the arena. Same build-a-reusable-prefab-from-code approach as
// FruitfulFuryVFXBuilder, for the same reason: tunable from code, reviewable
// without hand-authoring in the Editor UI.
public static class BattleIndicatorBuilder
{
    private const string TexturesDir = "Resources/VFX/Textures";
    private const string MaterialsDir = "Resources/VFX/Materials";
    private const string PrefabPath = "Assets/Resources/VFX/BattleIndicator.prefab";
    private const string SwordsSourcePath = "Assets/Resources/VFX/Textures/BattleIndicatorSwords.png";

    [MenuItem("Tools/Combat/Rebuild Battle Indicator")]
    public static void Build()
    {
        if (!File.Exists(Path.Combine(Application.dataPath, "..", SwordsSourcePath)))
        {
            Debug.LogError($"[BattleIndicatorBuilder] Missing {SwordsSourcePath} - copy the swords icon there first.");
            return;
        }

        ImportAsSprite(SwordsSourcePath);
        string circlePath = SaveTexturePNG(GenerateCircleTexture(256), Path.Combine(TexturesDir, "BattleIndicatorCircle.png"));

        Texture2D swordsTex = AssetDatabase.LoadAssetAtPath<Texture2D>(SwordsSourcePath);
        Texture2D circleTex = AssetDatabase.LoadAssetAtPath<Texture2D>(circlePath);

        Directory.CreateDirectory(Path.Combine(Application.dataPath, MaterialsDir));
        Material circleMat = CreateUnlitTransparentMaterial("BattleIndicatorCircleMat", circleTex, "Assets/" + MaterialsDir + "/BattleIndicatorCircleMat.mat");
        Material swordsMat = CreateUnlitTransparentMaterial("BattleIndicatorSwordsMat", swordsTex, "Assets/" + MaterialsDir + "/BattleIndicatorSwordsMat.mat");

        GameObject root = new GameObject("BattleIndicator");
        root.transform.localPosition = new Vector3(0f, 1.6f, 0f);
        root.AddComponent<BillboardIcon>();

        GameObject backdrop = BuildQuad("Backdrop", root.transform, circleMat, scale: 0.6f, localZ: 0f);
        GameObject icon = BuildQuad("Icon", root.transform, swordsMat, scale: 0.4f, localZ: -0.01f);

        if (File.Exists(Path.Combine(Application.dataPath, "..", PrefabPath)))
        {
            AssetDatabase.DeleteAsset(PrefabPath);
        }
        PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
        Object.DestroyImmediate(root);

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        Debug.Log("[BattleIndicatorBuilder] Built battle indicator prefab at " + PrefabPath);
    }

    private static GameObject BuildQuad(string name, Transform parent, Material mat, float scale, float localZ)
    {
        GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
        Object.DestroyImmediate(quad.GetComponent<Collider>());
        quad.name = name;
        quad.transform.SetParent(parent, false);
        quad.transform.localPosition = new Vector3(0f, 0f, localZ);
        quad.transform.localScale = new Vector3(scale, scale, 1f);
        quad.GetComponent<MeshRenderer>().sharedMaterial = mat;
        return quad;
    }

    private static Material CreateUnlitTransparentMaterial(string name, Texture2D tex, string savePath)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
        if (shader == null) shader = Shader.Find("Particles/Standard Unlit");
        if (shader == null) shader = Shader.Find("Sprites/Default");

        Material mat = new Material(shader) { name = name };

        if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
        else if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", tex);

        if (mat.HasProperty("_Surface"))
        {
            mat.SetFloat("_Surface", 1f);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
        }
        if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f); // Alpha, not additive - this icon needs legible flat colors
        if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
        if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", (float)CullMode.Off); // visible regardless of which way the quad ends up facing after billboarding
        mat.renderQueue = (int)RenderQueue.Transparent;

        if (File.Exists(Path.Combine(Application.dataPath, "..", savePath)))
        {
            AssetDatabase.DeleteAsset(savePath);
        }
        AssetDatabase.CreateAsset(mat, savePath);
        return mat;
    }

    private static Texture2D GenerateCircleTexture(int size)
    {
        Vector2 center = new Vector2(size / 2f, size / 2f);
        float maxR = size * 0.48f;
        float edgeStart = maxR * 0.88f;
        Color32 fill = new Color32(40, 8, 8, 217); // dark red badge, ~85% opaque

        Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        Color32[] pixels = new Color32[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);
                float edgeT = Mathf.InverseLerp(maxR, edgeStart, dist); // 0 outside, 1 past edgeStart
                byte alpha = (byte)Mathf.RoundToInt(Mathf.Clamp01(edgeT) * fill.a);
                pixels[y * size + x] = new Color32(fill.r, fill.g, fill.b, alpha);
            }
        }

        tex.SetPixels32(pixels);
        tex.Apply();
        return tex;
    }

    private static void ImportAsSprite(string assetPath)
    {
        AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);
        TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(assetPath);
        importer.textureType = TextureImporterType.Default;
        importer.alphaIsTransparency = true;
        importer.mipmapEnabled = false;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.filterMode = FilterMode.Bilinear;
        importer.SaveAndReimport();
    }

    private static string SaveTexturePNG(Texture2D tex, string assetsRelativePath)
    {
        string fullPath = Path.Combine(Application.dataPath, assetsRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath));
        File.WriteAllBytes(fullPath, tex.EncodeToPNG());

        string assetPath = "Assets/" + assetsRelativePath.Replace("\\", "/");
        ImportAsSprite(assetPath);

        return assetPath;
    }
}
