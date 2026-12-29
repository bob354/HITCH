using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Hitch.VR
{
    /// <summary>
    /// Dynamically constructs any HITCH MuJoCo seed (tabletop_pick, bimanual_pot, flat, etc.)
    /// from the server's visual geom manifest and updates body poses at 30 Hz.
    /// </summary>
    public sealed class HitchSceneBuilder : MonoBehaviour
    {
        public const int InteractableLayer = 27;
        public const int RobotHeadLayer = 28;
        public const int OverlayLayer = 29;

        private readonly Dictionary<string, Transform> bodies = new Dictionary<string, Transform>();
        private readonly Dictionary<string, HitchInteractable> interactableMap = new Dictionary<string, HitchInteractable>();
        private readonly List<HitchInteractable> interactables = new List<HitchInteractable>();
        private readonly Dictionary<string, Mesh> meshCache = new Dictionary<string, Mesh>();
        private readonly Dictionary<string, Texture2D> textureCache = new Dictionary<string, Texture2D>();
        private readonly List<Object> runtimeAssets = new List<Object>();

        private GameObject simRoot;
        private Shader standardShader;
        private Texture2D checkerTexture;

        public string SessionId { get; private set; } = "";
        public string SceneName { get; private set; } = "";
        public int Seed { get; private set; }
        public string HandMode { get; private set; } = "";
        public string Instruction { get; private set; } = "";
        public string InstructionTemplate { get; private set; } = "";
        public bool HasScene => simRoot != null;
        public IReadOnlyList<HitchInteractable> Interactables => interactables;

        public Vector3 DefaultStartPosition { get; private set; } = new Vector3(-1.35f, 1.55f, -1.65f);
        public Quaternion DefaultStartRotation { get; private set; } = Quaternion.LookRotation(new Vector3(0.55f, -0.35f, 0.75f), Vector3.up);

        private void Awake()
        {
            standardShader = Shader.Find("Standard");
            if (standardShader == null) standardShader = Shader.Find("Sprites/Default");
        }

        public void BuildFromManifest(JObject manifest)
        {
            ClearScene();

            SessionId = (string)manifest["session_id"] ?? "";
            SceneName = (string)manifest["scene"] ?? "unknown";
            Seed = (int?)manifest["seed"] ?? 0;
            HandMode = (string)manifest["hand"] ?? "";
            Instruction = (string)manifest["instruction"] ?? "";
            InstructionTemplate = (string)manifest["instruction_template"] ?? "";

            simRoot = new GameObject($"HitchSimulation ({SceneName} seed {Seed})");
            var worldNode = new GameObject("world").transform;
            worldNode.SetParent(simRoot.transform, false);
            bodies["world"] = worldNode;

            if (manifest["bodies"] is JArray bodyList)
            {
                foreach (var token in bodyList)
                {
                    string bodyName = (string)token;
                    if (string.IsNullOrEmpty(bodyName) || bodies.ContainsKey(bodyName)) continue;
                    var go = new GameObject(bodyName);
                    go.transform.SetParent(simRoot.transform, false);
                    bodies[bodyName] = go.transform;
                }
            }

            var staticBodyNames = new HashSet<string>();
            if (manifest["static_poses"] is JObject staticPoses)
            {
                foreach (var pair in staticPoses)
                {
                    staticBodyNames.Add(pair.Key);
                    if (!bodies.TryGetValue(pair.Key, out var t))
                    {
                        var go = new GameObject(pair.Key);
                        go.transform.SetParent(simRoot.transform, false);
                        t = go.transform;
                        bodies[pair.Key] = t;
                    }
                    ApplyTransform(t, pair.Value);
                }
            }

            if (manifest["objects"] is JArray objList)
            {
                foreach (JObject obj in objList)
                {
                    string bodyName = (string)obj["body"];
                    if (string.IsNullOrEmpty(bodyName)) continue;
                    if (!bodies.TryGetValue(bodyName, out var t))
                    {
                        var go = new GameObject(bodyName);
                        go.transform.SetParent(simRoot.transform, false);
                        t = go.transform;
                        bodies[bodyName] = t;
                    }
                    string label = (string)obj["label"] ?? bodyName;
                    string colorName = (string)obj["color"] ?? "";
                    string shapeName = (string)obj["shape"] ?? "";
                    Color baseCol = obj["rgba"] is JArray rgba && rgba.Count >= 4
                        ? HitchCoordinates.ReadColor(rgba)
                        : Color.white;
                    RegisterInteractable(t, bodyName, label, colorName, shapeName, baseCol);
                }
            }

            Vector2 wallX = new Vector2(-4.1f, 4.1f);
            Vector2 wallY = new Vector2(-4.1f, 4.1f);
            bool hasWalls = false;
            if (manifest["walls"] is JArray walls && walls.Count == 2)
            {
                wallX = new Vector2((float)walls[0][0], (float)walls[0][1]);
                wallY = new Vector2((float)walls[1][0], (float)walls[1][1]);
                hasWalls = true;
            }

            if (manifest["geoms"] is JArray geoms)
            {
                foreach (JObject geom in geoms)
                {
                    SpawnGeom(geom, staticBodyNames, hasWalls, wallX, wallY);
                }
            }

            ComputeDefaultVantage(hasWalls, wallX, wallY);
        }

        public void ApplyFramePoses(JObject poses)
        {
            if (poses == null) return;
            foreach (var pair in poses)
            {
                if (bodies.TryGetValue(pair.Key, out var t))
                {
                    ApplyTransform(t, pair.Value);
                }
            }
        }

        public void UpdateInstructionMeta(string instruction, string instructionTemplate)
        {
            if (!string.IsNullOrEmpty(instruction))
                Instruction = instruction;
            if (instructionTemplate != null)
                InstructionTemplate = instructionTemplate;
        }

        private HitchInteractable RegisterInteractable(Transform bodyTransform, string bodyName, string label, string colorName, string shapeName, Color baseColor)
        {
            if (interactableMap.TryGetValue(bodyName, out var existing))
                return existing;
            var rb = bodyTransform.GetComponent<Rigidbody>();
            if (rb == null)
            {
                rb = bodyTransform.gameObject.AddComponent<Rigidbody>();
                rb.isKinematic = true;
                rb.useGravity = false;
            }
            var comp = bodyTransform.gameObject.AddComponent<HitchInteractable>();
            comp.Initialize(bodyName, label, colorName, shapeName, baseColor);
            interactableMap[bodyName] = comp;
            interactables.Add(comp);
            return comp;
        }

        public bool TryGetBodyPosition(string name, out Vector3 position)
        {
            if (bodies.TryGetValue(name, out var t) && t != null)
            {
                position = t.position;
                return true;
            }
            position = Vector3.zero;
            return false;
        }

        private static void ApplyTransform(Transform t, JToken q)
        {
            t.SetPositionAndRotation(
                HitchCoordinates.ReadVector3(q, 0),
                HitchCoordinates.ReadQuat(q, 3));
        }

        private void SpawnGeom(JObject geom, HashSet<string> staticBodyNames, bool hasWalls, Vector2 wallX, Vector2 wallY)
        {
            string bodyName = (string)geom["body"] ?? "world";
            string geomName = (string)geom["name"] ?? "geom";
            string type = (string)geom["type"] ?? "box";
            if (!bodies.TryGetValue(bodyName, out var parent))
            {
                var go = new GameObject(bodyName);
                go.transform.SetParent(simRoot.transform, false);
                parent = go.transform;
                bodies[bodyName] = parent;
            }

            Vector3 localPos = HitchCoordinates.ReadVector3(geom["pos"]);
            Quaternion localRot = HitchCoordinates.ReadQuat(geom["quat"]);
            Vector3 rawSize = HitchCoordinates.ReadRawVector3(geom["size"]);
            Color color = HitchCoordinates.ReadColor(geom["rgba"]);
            string matKey = (string)geom["material"];
            Vector2 texRepeat = Vector2.one;
            if (geom["texrepeat"] is JArray rep && rep.Count >= 2)
                texRepeat = new Vector2((float)rep[0], (float)rep[1]);

            bool isWall = geomName.StartsWith("room_wall_");
            bool isStaticCollider = isWall || staticBodyNames.Contains(bodyName);
            bool isInteractable = interactableMap.TryGetValue(bodyName, out var interactable);
            if (!isInteractable && bodyName.StartsWith("item_") && !staticBodyNames.Contains(bodyName))
            {
                interactable = RegisterInteractable(parent, bodyName, bodyName, "", type, color);
                isInteractable = true;
            }
            int targetLayer = (bodyName == "torso_link" && (geomName == "head_link" || (string)geom["mesh"] == "head_link"))
                ? RobotHeadLayer
                : (isInteractable ? InteractableLayer : 0);

            if (type == "plane")
            {
                SpawnFloorPlane(parent, geomName, localPos, color, matKey, texRepeat, hasWalls, wallX, wallY);
                return;
            }

            if (type == "mesh")
            {
                string meshName = (string)geom["mesh"] ?? "";
                Mesh mesh = LoadMesh(meshName);
                if (mesh == null)
                {
                    Debug.LogWarning($"[HitchSceneBuilder] Missing baked mesh '{meshName}' (run HITCH -> Build VR Assets & Scene).");
                    return;
                }
                var go = new GameObject(geomName);
                go.layer = targetLayer;
                go.transform.SetParent(parent, false);
                go.transform.localPosition = localPos;
                go.transform.localRotation = localRot;
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = CreateMaterial(color, matKey, Vector2.one, metallic: 0.15f, smoothness: 0.42f);
                if (isInteractable)
                {
                    var mc = go.AddComponent<MeshCollider>();
                    mc.sharedMesh = mesh;
                    interactable.RegisterGeomRenderer(mr);
                }
                return;
            }

            if (type == "capsule")
            {
                SpawnCapsule(parent, geomName, localPos, localRot, rawSize.x, rawSize.y, color, targetLayer, isInteractable, interactable);
                return;
            }

            PrimitiveType prim;
            Vector3 scale;
            Vector2 uvScale = Vector2.one;
            if (type == "cylinder")
            {
                prim = PrimitiveType.Cylinder;
                scale = new Vector3(2f * rawSize.x, rawSize.y, 2f * rawSize.x);
                uvScale = new Vector2(2f * rawSize.x * texRepeat.x, 2f * rawSize.x * texRepeat.y);
            }
            else if (type == "sphere")
            {
                prim = PrimitiveType.Sphere;
                scale = Vector3.one * (2f * rawSize.x);
            }
            else
            {
                prim = PrimitiveType.Cube;
                scale = HitchCoordinates.BoxScale(rawSize);
                uvScale = new Vector2(scale.x * texRepeat.x, scale.z * texRepeat.y);
            }

            var item = GameObject.CreatePrimitive(prim);
            item.name = geomName;
            item.layer = targetLayer;
            item.transform.SetParent(parent, false);
            item.transform.localPosition = localPos;
            item.transform.localRotation = localRot;
            item.transform.localScale = scale;

            var col = item.GetComponent<Collider>();
            if (col != null && !isStaticCollider && !isInteractable)
                Destroy(col);

            var renderer = item.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = CreateMaterial(color, matKey, uvScale, metallic: 0.04f, smoothness: isWall ? 0.12f : 0.28f);
            if (isWall)
                renderer.shadowCastingMode = ShadowCastingMode.Off;
            if (isInteractable)
                interactable.RegisterGeomRenderer(renderer);
        }

        private void SpawnCapsule(Transform parent, string name, Vector3 pos, Quaternion rot, float radius, float halfLen, Color color, int layer, bool keepCollider, HitchInteractable interactable)
        {
            var container = new GameObject(name);
            container.layer = layer;
            container.transform.SetParent(parent, false);
            container.transform.localPosition = pos;
            container.transform.localRotation = rot;
            var mat = CreateMaterial(color, null, Vector2.one, metallic: 0.1f, smoothness: 0.35f);

            void Part(PrimitiveType type, string partName, Vector3 p, Vector3 s)
            {
                var go = GameObject.CreatePrimitive(type);
                go.name = partName;
                go.layer = layer;
                go.transform.SetParent(container.transform, false);
                go.transform.localPosition = p;
                go.transform.localScale = s;
                var c = go.GetComponent<Collider>();
                if (c != null && !keepCollider) Destroy(c);
                var mr = go.GetComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                if (interactable != null) interactable.RegisterGeomRenderer(mr);
            }

            Part(PrimitiveType.Cylinder, "Shaft", Vector3.zero, new Vector3(2f * radius, halfLen, 2f * radius));
            Part(PrimitiveType.Sphere, "CapTop", Vector3.up * halfLen, Vector3.one * (2f * radius));
            Part(PrimitiveType.Sphere, "CapBot", Vector3.down * halfLen, Vector3.one * (2f * radius));
        }

        private void SpawnFloorPlane(Transform parent, string name, Vector3 pos, Color color, string matKey, Vector2 texRepeat, bool hasWalls, Vector2 wallX, Vector2 wallY)
        {
            float sizeZ = hasWalls ? (wallX.y - wallX.x) : 20f;
            float sizeX = hasWalls ? (wallY.y - wallY.x) : 20f;
            float centerZ = hasWalls ? 0.5f * (wallX.x + wallX.y) : 0f;
            float centerX = hasWalls ? -0.5f * (wallY.x + wallY.y) : 0f;

            float hx = sizeX * 0.5f;
            float hz = sizeZ * 0.5f;
            float uMax = sizeX * Mathf.Max(0.05f, texRepeat.x);
            float vMax = sizeZ * Mathf.Max(0.05f, texRepeat.y);

            var mesh = new Mesh
            {
                name = "HitchFloorQuad",
                vertices = new[]
                {
                    new Vector3(-hx, 0f, -hz),
                    new Vector3(-hx, 0f, hz),
                    new Vector3(hx, 0f, hz),
                    new Vector3(hx, 0f, -hz),
                },
                uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(0f, vMax),
                    new Vector2(uMax, vMax),
                    new Vector2(uMax, 0f),
                },
                triangles = new[] { 0, 1, 2, 0, 2, 3 },
            };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            runtimeAssets.Add(mesh);

            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(centerX, pos.y, centerZ);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = CreateMaterial(color, matKey, Vector2.one, metallic: 0f, smoothness: 0.14f);
            mr.shadowCastingMode = ShadowCastingMode.Off;
        }

        private void ComputeDefaultVantage(bool hasWalls, Vector2 wallX, Vector2 wallY)
        {
            Vector3 focus = new Vector3(0f, 0.85f, 0.45f);
            if (bodies.TryGetValue("source", out var src))
                focus = Vector3.Lerp(new Vector3(0f, 0.9f, 0f), src.position + Vector3.up * 0.7f, 0.5f);

            // 3/4 view slightly to the left and in front/side of the workspace
            Vector3 pos = focus + new Vector3(-1.55f, 0.72f, -1.35f);
            pos.y = 1.55f;

            if (hasWalls)
            {
                float minX = -wallY.y + 0.55f;
                float maxX = -wallY.x - 0.55f;
                float minZ = wallX.x + 0.55f;
                float maxZ = wallX.y - 0.55f;
                pos.x = Mathf.Clamp(pos.x, minX, maxX);
                pos.z = Mathf.Clamp(pos.z, minZ, maxZ);
            }

            DefaultStartPosition = pos;
            Vector3 lookDir = focus - pos;
            if (lookDir.sqrMagnitude < 0.01f) lookDir = Vector3.forward;
            DefaultStartRotation = Quaternion.LookRotation(lookDir.normalized, Vector3.up);
        }

        private Mesh LoadMesh(string meshName)
        {
            if (string.IsNullOrEmpty(meshName)) return null;
            if (meshCache.TryGetValue(meshName, out var cached)) return cached;
            var loaded = Resources.Load<Mesh>("HitchMeshes/" + meshName);
            meshCache[meshName] = loaded;
            return loaded;
        }

        private Texture2D LoadTexture(string matKey)
        {
            if (string.IsNullOrEmpty(matKey)) return null;
            if (matKey == "checker") return GetCheckerTexture();
            if (textureCache.TryGetValue(matKey, out var cached)) return cached;
            var loaded = Resources.Load<Texture2D>("HitchMaterials/" + matKey);
            textureCache[matKey] = loaded;
            return loaded;
        }

        private Texture2D GetCheckerTexture()
        {
            if (checkerTexture != null) return checkerTexture;
            const int size = 64;
            checkerTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Point,
            };
            Color a = new Color(0.20f, 0.30f, 0.40f, 1f);
            Color b = new Color(0.12f, 0.20f, 0.30f, 1f);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool odd = ((x / (size / 2)) + (y / (size / 2))) % 2 == 1;
                    checkerTexture.SetPixel(x, y, odd ? a : b);
                }
            }
            checkerTexture.Apply();
            return checkerTexture;
        }

        private Material CreateMaterial(Color color, string matKey, Vector2 uvScale, float metallic, float smoothness)
        {
            var mat = new Material(standardShader);
            mat.color = color;
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", metallic);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", smoothness);

            Texture2D tex = LoadTexture(matKey);
            if (tex != null)
            {
                mat.mainTexture = tex;
                mat.mainTextureScale = uvScale;
            }

            runtimeAssets.Add(mat);
            return mat;
        }

        public void ClearScene()
        {
            bodies.Clear();
            interactableMap.Clear();
            interactables.Clear();
            if (simRoot != null)
            {
                Destroy(simRoot);
                simRoot = null;
            }
            for (int i = 0; i < runtimeAssets.Count; i++)
            {
                if (runtimeAssets[i] != null) Destroy(runtimeAssets[i]);
            }
            runtimeAssets.Clear();
        }

        private void OnDestroy()
        {
            ClearScene();
            if (checkerTexture != null) Destroy(checkerTexture);
        }
    }
}
