using System.Collections.Generic;
using UnityEngine;

namespace Hitch.VR
{
    /// <summary>
    /// Semantic metadata and stereo-safe gaze highlight attached to interactable HITCH scene bodies (e.g. item_0, item_1).
    /// </summary>
    public sealed class HitchInteractable : MonoBehaviour
    {
        private const int RingSegments = 36;

        public string BodyName { get; private set; } = "";
        public string Label { get; private set; } = "";
        public string ColorName { get; private set; } = "";
        public string ShapeName { get; private set; } = "";
        public Color BaseColor { get; private set; } = Color.white;

        private readonly List<Material> itemMaterials = new List<Material>();
        private LineRenderer haloRing;
        private LineRenderer dwellArc;
        private Material ringMaterial;
        private Material dwellMaterial;
        private float visualRadius = 0.055f;

        public void Initialize(string bodyName, string label, string colorName, string shapeName, Color baseColor)
        {
            BodyName = bodyName ?? "";
            Label = string.IsNullOrEmpty(label) ? BodyName : label;
            ColorName = colorName ?? "";
            ShapeName = shapeName ?? "";
            BaseColor = baseColor;
        }

        public void RegisterGeomRenderer(MeshRenderer renderer)
        {
            if (renderer == null) return;
            var mat = renderer.sharedMaterial;
            if (mat != null && !itemMaterials.Contains(mat))
                itemMaterials.Add(mat);

            Bounds b = renderer.bounds;
            float r = Mathf.Max(b.extents.x, Mathf.Max(b.extents.y, b.extents.z));
            if (r > 0.005f) visualRadius = Mathf.Max(visualRadius, r);
        }

        public void SetGazeFocus(Camera viewer, float confidence, bool isTopTarget, bool isLocked, float dwellProgress)
        {
            // Subtle emission highlight on the object's material
            Color emission = Color.black;
            if (isLocked)
            {
                emission = new Color(0.08f, 0.52f, 0.24f);
            }
            else if (isTopTarget && confidence > 0.02f)
            {
                Color tint = Color.Lerp(new Color(0.65f, 0.42f, 0.04f), new Color(0.05f, 0.52f, 0.62f), Mathf.Clamp01(confidence * 1.4f));
                emission = tint * Mathf.Lerp(0.28f, 0.95f, Mathf.Clamp01(confidence * 1.2f));
            }
            else if (confidence > 0.04f)
            {
                emission = new Color(0.25f, 0.22f, 0.08f) * Mathf.Clamp01(confidence);
            }

            for (int i = 0; i < itemMaterials.Count; i++)
            {
                var mat = itemMaterials[i];
                if (mat == null || !mat.HasProperty("_EmissionColor")) continue;
                if (emission.maxColorComponent > 0.001f)
                {
                    mat.EnableKeyword("_EMISSION");
                    mat.SetColor("_EmissionColor", emission);
                }
                else
                {
                    mat.SetColor("_EmissionColor", Color.black);
                }
            }

            bool showHalo = viewer != null && (isLocked || (isTopTarget && confidence > 0.02f));
            if (!showHalo)
            {
                if (haloRing != null) haloRing.enabled = false;
                if (dwellArc != null) dwellArc.enabled = false;
                return;
            }

            EnsureRings();
            Vector3 center = transform.position;
            Vector3 toViewer = (viewer.transform.position - center);
            if (toViewer.sqrMagnitude < 1e-5f) toViewer = Vector3.forward;
            Quaternion faceViewer = Quaternion.LookRotation(toViewer.normalized, viewer.transform.up);

            float haloRadius = Mathf.Max(0.055f, visualRadius * 1.42f);
            Color ringColor = isLocked
                ? new Color(0.18f, 1.0f, 0.48f, 0.95f)
                : Color.Lerp(new Color(1.0f, 0.68f, 0.16f, 0.85f), new Color(0.12f, 0.95f, 1.0f, 0.95f), Mathf.Clamp01(confidence * 1.5f));

            haloRing.enabled = true;
            haloRing.startColor = haloRing.endColor = ringColor;
            UpdateCircle(haloRing, center, faceViewer, haloRadius, 1f);

            if (!isLocked && dwellProgress > 0.01f)
            {
                dwellArc.enabled = true;
                dwellArc.startColor = dwellArc.endColor = new Color(0.20f, 1.0f, 0.58f, 0.98f);
                UpdateCircle(dwellArc, center, faceViewer, haloRadius * 1.18f, Mathf.Clamp01(dwellProgress));
            }
            else if (dwellArc != null)
            {
                dwellArc.enabled = false;
            }
        }

        private void EnsureRings()
        {
            if (haloRing != null) return;
            Shader shader = Shader.Find("Sprites/Default");

            ringMaterial = new Material(shader);
            var haloGo = new GameObject("GazeHalo");
            haloGo.layer = HitchSceneBuilder.OverlayLayer;
            haloGo.transform.SetParent(transform, false);
            haloRing = haloGo.AddComponent<LineRenderer>();
            haloRing.useWorldSpace = true;
            haloRing.loop = false;
            haloRing.widthMultiplier = 0.0055f;
            haloRing.positionCount = RingSegments + 1;
            haloRing.sharedMaterial = ringMaterial;

            dwellMaterial = new Material(shader);
            var dwellGo = new GameObject("GazeDwellArc");
            dwellGo.layer = HitchSceneBuilder.OverlayLayer;
            dwellGo.transform.SetParent(transform, false);
            dwellArc = dwellGo.AddComponent<LineRenderer>();
            dwellArc.useWorldSpace = true;
            dwellArc.loop = false;
            dwellArc.widthMultiplier = 0.0075f;
            dwellArc.positionCount = RingSegments + 1;
            dwellArc.sharedMaterial = dwellMaterial;
            dwellArc.enabled = false;
        }

        private static void UpdateCircle(LineRenderer lr, Vector3 center, Quaternion rot, float radius, float fraction)
        {
            int steps = Mathf.Max(2, Mathf.RoundToInt(RingSegments * fraction));
            if (lr.positionCount != steps + 1)
                lr.positionCount = steps + 1;

            float maxAngle = Mathf.PI * 2f * fraction;
            for (int i = 0; i <= steps; i++)
            {
                float a = maxAngle * (i / (float)steps);
                Vector3 local = new Vector3(Mathf.Sin(a) * radius, Mathf.Cos(a) * radius, 0f);
                lr.SetPosition(i, center + rot * local);
            }
        }

        private void OnDestroy()
        {
            if (ringMaterial != null) Destroy(ringMaterial);
            if (dwellMaterial != null) Destroy(dwellMaterial);
        }
    }
}
