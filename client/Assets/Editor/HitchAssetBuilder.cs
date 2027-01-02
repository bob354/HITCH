using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;
using Hitch.VR;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Imports Unitree G1 + Dex3-1 STL meshes (converted from MuJoCo right-handed coordinates to Unity)
/// and household albedo textures from ../server/assets, and builds Assets/Scenes/HitchVR.unity.
/// </summary>
[InitializeOnLoad]
public static class HitchAssetBuilder
{
    private const string MeshOutDir = "Assets/Resources/HitchMeshes";
    private const string MatOutDir = "Assets/Resources/HitchMaterials";
    private const string VrScenePath = "Assets/Scenes/HitchVR.unity";
    private const string LegacyScenePath = "Assets/Scenes/HitchSession.unity";

    static HitchAssetBuilder()
    {
        if (Application.isBatchMode) return;
        if (!Directory.Exists(MeshOutDir) || Directory.GetFiles(MeshOutDir, "*.asset").Length == 0 ||
            !Directory.Exists(MatOutDir) || Directory.GetFiles(MatOutDir, "*.png").Length == 0)
        {
            EditorApplication.delayCall += () =>
            {
                if (!EditorApplication.isPlayingOrWillChangePlaymode)
                    BuildAll();
            };
        }
    }

    [MenuItem("HITCH/Build VR Assets & Scene")]
    public static void BuildAll()
    {
        string projectRoot = Directory.GetParent(Application.dataPath).FullName;
        string serverAssets = Path.GetFullPath(Path.Combine(projectRoot, "..", "server", "assets"));
        if (!Directory.Exists(serverAssets))
            throw new DirectoryNotFoundException($"Could not locate server/assets at '{serverAssets}'.");

        int meshCount = BakeG1Meshes(Path.Combine(serverAssets, "g1"));
        int texCount = ImportHouseholdTextures(Path.Combine(serverAssets, "materials", "household"));
        BuildVrScene();

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log($"HITCH_VR_BUILD_OK meshes={meshCount} textures={texCount} scene={VrScenePath}");
    }

    private static int BakeG1Meshes(string g1Dir)
    {
        string meshesDir = Path.Combine(g1Dir, "meshes");
        if (!Directory.Exists(meshesDir))
            throw new DirectoryNotFoundException($"Missing G1 meshes directory: {meshesDir}");

        Directory.CreateDirectory(MeshOutDir);

        // Map MuJoCo mesh name -> STL path (captures aliases like torso_link -> torso_link_rev_1_0.STL)
        var nameToFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string g1Xml = Path.Combine(g1Dir, "g1.xml");
        if (File.Exists(g1Xml))
        {
            var doc = XDocument.Load(g1Xml);
            foreach (var elem in doc.Descendants("mesh"))
            {
                string name = (string)elem.Attribute("name");
                string file = (string)elem.Attribute("file");
                if (string.IsNullOrEmpty(file)) continue;
                string full = Path.Combine(meshesDir, file);
                if (!File.Exists(full)) continue;
                string key = string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(file) : name;
                nameToFile[key] = full;
            }
        }

        // Also include every .STL file by its filename stem (covers Dex3-1 finger meshes and direct lookups)
        foreach (string stlPath in Directory.GetFiles(meshesDir, "*.STL"))
        {
            string stem = Path.GetFileNameWithoutExtension(stlPath);
            if (!nameToFile.ContainsKey(stem))
                nameToFile[stem] = stlPath;
        }

        int built = 0;
        foreach (var pair in nameToFile)
        {
            Mesh mesh = LoadStlAsUnityMesh(pair.Value, pair.Key);
            if (mesh.vertexCount == 0)
                throw new InvalidDataException($"STL '{pair.Value}' produced zero vertices.");

            string assetPath = $"{MeshOutDir}/{pair.Key}.asset";
            if (AssetDatabase.LoadAssetAtPath<Mesh>(assetPath) != null)
                AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(mesh, assetPath);
            built++;
        }

        return built;
    }

    private static Mesh LoadStlAsUnityMesh(string path, string meshName)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 84)
        {
            uint triCount = BitConverter.ToUInt32(bytes, 80);
            long expectedSize = 84L + 50L * triCount;
            if (triCount > 0 && expectedSize == bytes.Length)
                return ParseBinaryStl(bytes, (int)triCount, meshName);
        }
        return ParseAsciiStl(Encoding.UTF8.GetString(bytes), meshName);
    }

    private static Mesh ParseBinaryStl(byte[] bytes, int triCount, string meshName)
    {
        var vertices = new Vector3[triCount * 3];
        var triangles = new int[triCount * 3];

        int offset = 84;
        for (int i = 0; i < triCount; i++)
        {
            offset += 12; // skip STL facet normal; recompute in Unity space
            Vector3 v0 = ReadStlVertex(bytes, offset); offset += 12;
            Vector3 v1 = ReadStlVertex(bytes, offset); offset += 12;
            Vector3 v2 = ReadStlVertex(bytes, offset); offset += 12;
            offset += 2; // attribute byte count

            int baseIdx = i * 3;
            vertices[baseIdx] = v0;
            vertices[baseIdx + 1] = v1;
            vertices[baseIdx + 2] = v2;

            // Right-handed (MuJoCo) -> Left-handed (Unity) flips winding so outward faces remain front-facing.
            triangles[baseIdx] = baseIdx;
            triangles[baseIdx + 1] = baseIdx + 2;
            triangles[baseIdx + 2] = baseIdx + 1;
        }

        return FinalizeMesh(meshName, vertices, triangles);
    }

    private static Vector3 ReadStlVertex(byte[] bytes, int offset)
    {
        float x = BitConverter.ToSingle(bytes, offset);
        float y = BitConverter.ToSingle(bytes, offset + 4);
        float z = BitConverter.ToSingle(bytes, offset + 8);
        return HitchCoordinates.ToUnity(new Vector3(x, y, z));
    }

    private static Mesh ParseAsciiStl(string text, string meshName)
    {
        var verts = new List<Vector3>();
        var tris = new List<int>();
        using var reader = new StringReader(text);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Trim();
            if (!line.StartsWith("vertex ", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            float x = float.Parse(parts[1], CultureInfo.InvariantCulture);
            float y = float.Parse(parts[2], CultureInfo.InvariantCulture);
            float z = float.Parse(parts[3], CultureInfo.InvariantCulture);
            verts.Add(HitchCoordinates.ToUnity(new Vector3(x, y, z)));
            if (verts.Count % 3 == 0)
            {
                int b = verts.Count - 3;
                tris.Add(b);
                tris.Add(b + 2);
                tris.Add(b + 1);
            }
        }
        return FinalizeMesh(meshName, verts.ToArray(), tris.ToArray());
    }

    private static Mesh FinalizeMesh(string name, Vector3[] vertices, int[] triangles)
    {
        var mesh = new Mesh
        {
            name = name,
            indexFormat = vertices.Length > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16,
            vertices = vertices,
            triangles = triangles,
        };
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    private static int ImportHouseholdTextures(string householdDir)
    {
        if (!Directory.Exists(householdDir))
            throw new DirectoryNotFoundException($"Missing household materials directory: {householdDir}");

        Directory.CreateDirectory(MatOutDir);
        int copied = 0;
        var assetPaths = new List<string>();
        foreach (string png in Directory.GetFiles(householdDir, "*.png"))
        {
            string fileName = Path.GetFileName(png);
            string dest = Path.Combine(MatOutDir, fileName);
            File.Copy(png, dest, overwrite: true);
            assetPaths.Add($"{MatOutDir}/{fileName}");
            copied++;
        }

        AssetDatabase.Refresh();
        foreach (string assetPath in assetPaths)
        {
            if (AssetImporter.GetAtPath(assetPath) is TextureImporter importer)
            {
                importer.textureType = TextureImporterType.Default;
                importer.sRGBTexture = true;
                importer.wrapMode = TextureWrapMode.Repeat;
                importer.anisoLevel = 4;
                importer.SaveAndReimport();
            }
        }
        return copied;
    }

    private static void BuildVrScene()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var viewer = new GameObject("HitchVrRig", typeof(Camera), typeof(AudioListener));
        viewer.tag = "MainCamera";
        viewer.transform.position = new Vector3(-1.35f, 1.55f, -1.65f);
        viewer.transform.LookAt(new Vector3(0f, 0.85f, 0.45f));

        var cam = viewer.GetComponent<Camera>();
        cam.nearClipPlane = 0.03f;
        cam.farClipPlane = 60f;
        cam.fieldOfView = 70f;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.11f, 0.14f, 0.19f, 1f);

        viewer.AddComponent<HitchVrStream>();
        viewer.AddComponent<HitchSceneBuilder>();
        viewer.AddComponent<HitchEgoWindow>();
        viewer.AddComponent<HitchGazeController>();
        viewer.AddComponent<HitchDesktopPanel>();
        viewer.AddComponent<HitchVrApp>();

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.55f, 0.58f, 0.62f, 1f);

        var keyLight = new GameObject("KeyLight").AddComponent<Light>();
        keyLight.type = LightType.Directional;
        keyLight.transform.rotation = Quaternion.Euler(52f, 38f, 0f);
        keyLight.color = new Color(1f, 0.97f, 0.92f);
        keyLight.intensity = 1.05f;
        keyLight.shadows = LightShadows.Soft;

        var fillLight = new GameObject("FillLight").AddComponent<Light>();
        fillLight.type = LightType.Directional;
        fillLight.transform.rotation = Quaternion.Euler(35f, 215f, 0f);
        fillLight.color = new Color(0.76f, 0.84f, 0.95f);
        fillLight.intensity = 0.45f;
        fillLight.shadows = LightShadows.None;

        Directory.CreateDirectory("Assets/Scenes");
        if (!EditorSceneManager.SaveScene(scene, VrScenePath))
            throw new IOException($"Failed to save {VrScenePath}");

        var buildScenes = new List<EditorBuildSettingsScene> { new EditorBuildSettingsScene(VrScenePath, true) };
        if (File.Exists(LegacyScenePath))
            buildScenes.Add(new EditorBuildSettingsScene(LegacyScenePath, true));
        EditorBuildSettings.scenes = buildScenes.ToArray();
    }
}
