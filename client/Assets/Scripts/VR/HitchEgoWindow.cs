using UnityEngine;
using UnityEngine.UI;

namespace Hitch.VR
{
    /// <summary>
    /// Movable WorldSpace robot ego-view window in VR (pinned in 3D space, grabbed via controller ray + grip)
    /// and draggable Picture-in-Picture panel on desktop, fed by a local 640x400 ego Camera matching HITCH's D455.
    /// </summary>
    public sealed class HitchEgoWindow : MonoBehaviour
    {
        private const int FeedWidth = 640;
        private const int FeedHeight = 400;
        private const float WorldScreenWidth = 0.56f; // 0.56 m x 0.35 m (16:10 aspect)

        private Camera egoCamera;
        private RenderTexture feedTexture;
        private Material feedMaterial;
        private Canvas canvas;
        private RawImage panel;

        private bool stereo;
        private bool visible = true;
        private bool placeOnTracking;
        private bool grabbing;
        private bool dragging;
        private float grabDistance;
        private Vector3 grabOffset;
        private Vector2 desktopPosition = new Vector2(1f, 0f); // bottom-right default
        private Vector2 dragOffset;
        private bool hasPose;

        public bool Grabbing => grabbing;
        public bool UsesMouse { get; private set; }
        public bool Visible => visible;

        public void Init(Camera mainCamera)
        {
            var camGo = new GameObject("HitchEgoCamera");
            egoCamera = camGo.AddComponent<Camera>();
            egoCamera.enabled = false; // rendered manually on pose arrival
            egoCamera.stereoTargetEye = StereoTargetEyeMask.None;
            egoCamera.allowHDR = false;
            egoCamera.allowMSAA = false;
            egoCamera.fieldOfView = 64.01f;
            egoCamera.aspect = FeedWidth / (float)FeedHeight;
            egoCamera.nearClipPlane = 0.01f;
            egoCamera.farClipPlane = 20f;
            egoCamera.clearFlags = CameraClearFlags.SolidColor;
            egoCamera.backgroundColor = new Color(0.06f, 0.08f, 0.11f, 1f);
            egoCamera.cullingMask = ~((1 << HitchSceneBuilder.RobotHeadLayer) | (1 << HitchSceneBuilder.OverlayLayer));

            feedTexture = new RenderTexture(FeedWidth, FeedHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                name = "HitchEgoFeedRT",
            };
            feedTexture.Create();
            egoCamera.targetTexture = feedTexture;

            var shader = Resources.Load<Shader>("HitchEgoFeed");
            feedMaterial = shader != null ? new Material(shader) : new Material(Shader.Find("Sprites/Default"));

            var canvasGo = new GameObject("HitchEgoMonitor", typeof(Canvas));
            canvasGo.layer = HitchSceneBuilder.OverlayLayer;
            canvas = canvasGo.GetComponent<Canvas>();
            canvas.transform.SetParent(transform, false);

            var panelGo = new GameObject("EgoLiveFeed", typeof(RectTransform), typeof(RawImage));
            panelGo.layer = HitchSceneBuilder.OverlayLayer;
            panel = panelGo.GetComponent<RawImage>();
            panel.transform.SetParent(canvas.transform, false);
            panel.material = feedMaterial;
            panel.texture = feedTexture;
            panel.raycastTarget = false;

            ApplyLayout(false, mainCamera);
        }

        public void ToggleVisible()
        {
            visible = !visible;
            if (!visible) grabbing = dragging = UsesMouse = false;
        }

        public void ScheduleRecall()
        {
            if (stereo) placeOnTracking = true;
        }

        public void Recall()
        {
            if (canvas == null) return;
            grabbing = false;
            placeOnTracking = false;
            Vector3 center = transform.position + transform.forward * 1.15f + transform.up * 0.10f;
            canvas.transform.SetPositionAndRotation(center, Quaternion.LookRotation(center - transform.position, Vector3.up));
        }

        public void ApplyLayout(bool vr, Camera mainCamera)
        {
            stereo = vr;
            grabbing = dragging = UsesMouse = false;
            placeOnTracking = vr;
            if (feedMaterial != null) feedMaterial.SetFloat("_Focus", 0f);
            if (canvas == null) return;

            var rt = (RectTransform)canvas.transform;
            // In VR, unparent to scene root so the ego monitor stays pinned in 3D space while walking.
            rt.SetParent(vr ? null : transform, false);
            canvas.renderMode = vr ? RenderMode.WorldSpace : RenderMode.ScreenSpaceOverlay;
            canvas.worldCamera = mainCamera;

            if (vr)
            {
                rt.localScale = Vector3.one * (WorldScreenWidth / FeedWidth);
                rt.sizeDelta = new Vector2(FeedWidth, FeedHeight);
                rt.pivot = Vector2.one * 0.5f;
            }

            var pr = panel.rectTransform;
            pr.anchorMin = pr.anchorMax = vr ? Vector2.one * 0.5f : Vector2.zero;
            pr.pivot = Vector2.one * 0.5f;
            pr.anchoredPosition3D = Vector3.zero;
            pr.localScale = Vector3.one;
            pr.localRotation = Quaternion.identity;
        }

        public bool ScreenHit(Ray ray, out float distance)
        {
            distance = 0f;
            if (!stereo || panel == null || !panel.enabled) return false;
            var t = panel.rectTransform;
            return new Plane(t.forward, t.position).Raycast(ray, out distance)
                && distance > 0.05f
                && t.rect.Contains(t.InverseTransformPoint(ray.GetPoint(distance)));
        }

        public bool PointScreen(bool valid, Ray ray, bool pressed, bool held, float reachAxis, out float distance)
        {
            distance = 0f;
            if (!valid || !held) grabbing = false;
            bool over = valid && ScreenHit(ray, out distance);
            var t = canvas.transform;

            if (over && pressed)
            {
                grabbing = true;
                grabDistance = distance;
                grabOffset = Quaternion.Inverse(t.rotation) * (ray.GetPoint(distance) - t.position);
            }

            if (grabbing)
            {
                if (Mathf.Abs(reachAxis) > 0.2f)
                    grabDistance = Mathf.Clamp(grabDistance + reachAxis * 1.6f * Time.unscaledDeltaTime, 0.35f, 4.5f);

                Vector3 anchor = ray.GetPoint(grabDistance);
                Vector3 center = anchor - t.rotation * grabOffset;
                Vector3 toViewer = center - transform.position;
                if (toViewer.sqrMagnitude > 0.01f)
                {
                    Quaternion rot = Quaternion.LookRotation(toViewer, Vector3.up);
                    center = anchor - rot * grabOffset;
                    if ((center - transform.position).sqrMagnitude >= 0.20f)
                        t.SetPositionAndRotation(center, rot);
                }
                distance = grabDistance;
            }

            if (feedMaterial != null) feedMaterial.SetFloat("_Focus", grabbing ? 2f : (over ? 1f : 0f));
            return grabbing || over;
        }

        public void TickUi(bool vr, Camera mainCamera, bool tracked, bool recall)
        {
            if (panel == null) return;
            if (stereo != vr) ApplyLayout(vr, mainCamera);
            if (vr && tracked && (placeOnTracking || recall)) Recall();

            panel.enabled = visible && hasPose && (!vr || !placeOnTracking);
            if (vr)
            {
                panel.rectTransform.sizeDelta = new Vector2(FeedWidth, FeedHeight);
                UsesMouse = false;
            }
            else
            {
                UpdateDesktopPanel();
            }
        }

        public void UpdateEgoPose(Vector3 worldPos, Vector3 worldForward, Vector3 worldUp, float fovyDeg)
        {
            if (egoCamera == null) return;
            if (worldForward.sqrMagnitude < 1e-6f || worldUp.sqrMagnitude < 1e-6f) return;

            hasPose = true;
            egoCamera.fieldOfView = Mathf.Clamp(fovyDeg, 20f, 120f);
            egoCamera.transform.SetPositionAndRotation(worldPos, Quaternion.LookRotation(worldForward.normalized, worldUp.normalized));
            if (visible) egoCamera.Render();
        }

        public void ClearPose()
        {
            hasPose = false;
            if (panel != null) panel.enabled = false;
        }

        private void UpdateDesktopPanel()
        {
            var rect = panel.rectTransform;
            float width = Mathf.Min(Screen.width * 0.28f, Screen.height * 0.45f);
            rect.sizeDelta = new Vector2(width, width * (FeedHeight / (float)FeedWidth));
            Vector2 margin = rect.sizeDelta * 0.5f + new Vector2(16f, 76f);
            Vector2 travel = Vector2.Max(Vector2.one, new Vector2(Screen.width, Screen.height) - margin * 2f);
            Vector2 center = margin + Vector2.Scale(travel, desktopPosition);

            Vector2 mouse = Input.mousePosition;
            bool cursorLocked = Cursor.lockState == CursorLockMode.Locked;
            bool over = !cursorLocked && panel.enabled && rect.rect.Contains(mouse - center);
            if (over && Input.GetMouseButtonDown(0))
            {
                dragging = true;
                dragOffset = mouse - center;
            }
            UsesMouse = !cursorLocked && (over || dragging);
            if (cursorLocked || !panel.enabled || !Input.GetMouseButton(0)) dragging = false;
            if (dragging)
            {
                Vector2 p = mouse - dragOffset - margin;
                desktopPosition = new Vector2(Mathf.Clamp01(p.x / travel.x), Mathf.Clamp01(p.y / travel.y));
                center = margin + Vector2.Scale(travel, desktopPosition);
            }

            rect.anchoredPosition = center;
            if (feedMaterial != null) feedMaterial.SetFloat("_Focus", dragging ? 2f : (over ? 1f : 0f));
        }

        private void OnDestroy()
        {
            if (egoCamera != null) Destroy(egoCamera.gameObject);
            if (canvas != null) Destroy(canvas.gameObject);
            if (feedTexture != null)
            {
                feedTexture.Release();
                Destroy(feedTexture);
            }
            if (feedMaterial != null) Destroy(feedMaterial);
        }
    }
}
