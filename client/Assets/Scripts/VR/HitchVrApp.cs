using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Hitch.VR
{
    /// <summary>
    /// Top-level VR/desktop viewer coordinator for HITCH.
    /// Left Oculus Touch controller handles all VR navigation and movable ego-window control.
    /// </summary>
    [RequireComponent(typeof(Camera))]
    [RequireComponent(typeof(HitchVrStream))]
    [RequireComponent(typeof(HitchSceneBuilder))]
    [RequireComponent(typeof(HitchEgoWindow))]
    public sealed class HitchVrApp : MonoBehaviour
    {
        [SerializeField] private float moveSpeed = 1.6f;
        [SerializeField] private float playerRadius = 0.14f;

        private Camera eye;
        private HitchVrStream stream;
        private HitchSceneBuilder sceneBuilder;
        private HitchEgoWindow egoWindow;
        private HitchVrHeadset xr;

        private LineRenderer pointerBeam;
        private Material beamMaterial;
        private bool hudVisible = true;
        private float noticeUntil;
        private string notice = "";

        private string phase = "disconnected";
        private string phaseDetail = "Waiting for VR bridge on 127.0.0.1:18801 (run Start-Hitch.ps1)";
        private float simTime;
        private int turn;
        private string activeSkills = "";

        private void Start()
        {
            eye = GetComponent<Camera>();
            stream = GetComponent<HitchVrStream>();
            sceneBuilder = GetComponent<HitchSceneBuilder>();
            egoWindow = GetComponent<HitchEgoWindow>();

            egoWindow.Init(eye);
            CreatePointerBeam();
            stream.StartStream();

            if (HitchVrHeadset.Requested) ToggleVR();
        }

        private void CreatePointerBeam()
        {
            var go = new GameObject("ControllerBeam");
            go.layer = HitchSceneBuilder.OverlayLayer;
            go.transform.SetParent(transform, false);
            pointerBeam = go.AddComponent<LineRenderer>();
            pointerBeam.useWorldSpace = true;
            pointerBeam.positionCount = 2;
            pointerBeam.widthMultiplier = 0.0045f;
            beamMaterial = new Material(Shader.Find("Sprites/Default"));
            pointerBeam.sharedMaterial = beamMaterial;
            pointerBeam.enabled = false;
        }

        private void ToggleVR()
        {
            if (xr != null)
            {
                xr.Dispose();
                xr = null;
                return;
            }
            xr = HitchVrHeadset.Start(eye);
            if (xr == null)
            {
                Notify("OpenXR unavailable — connect headset / Link and press F8.");
            }
            else
            {
                xr.SetHudVisible(hudVisible);
                if (sceneBuilder.HasScene)
                    xr.Place(sceneBuilder.DefaultStartPosition, sceneBuilder.DefaultStartRotation);
                egoWindow.ScheduleRecall();
            }
        }

        private void Notify(string message)
        {
            notice = message;
            noticeUntil = Time.unscaledTime + 3.5f;
        }

        private void ResetViewpoint()
        {
            if (xr != null) xr.Place(sceneBuilder.DefaultStartPosition, sceneBuilder.DefaultStartRotation);
            else transform.SetPositionAndRotation(sceneBuilder.DefaultStartPosition, sceneBuilder.DefaultStartRotation);
        }

        private void Update()
        {
            ConsumeNetwork();

            if (Input.GetKeyDown(KeyCode.F8)) ToggleVR();
            if (Input.GetKeyDown(KeyCode.H))
            {
                hudVisible = !hudVisible;
                xr?.SetHudVisible(hudVisible);
            }
            if (Input.GetKeyDown(KeyCode.R)) ResetViewpoint();
            if (Input.GetKeyDown(KeyCode.V)) egoWindow.ToggleVisible();

            bool vr = xr != null;
            bool tracked = !vr || xr.TryUpdatePose();
            var left = vr ? HitchVrHeadset.Left : null;
            var right = vr ? HitchVrHeadset.Right : null;

            bool recall = vr && (left?.thumbstickClicked.wasPressedThisFrame == true || left?.secondaryButton.wasPressedThisFrame == true);
            if (vr && left?.primaryButton.wasPressedThisFrame == true) egoWindow.ToggleVisible();
            if (vr && left?.triggerPressed.wasPressedThisFrame == true)
            {
                hudVisible = !hudVisible;
                xr.SetHudVisible(hudVisible);
            }

            egoWindow.TickUi(vr, eye, tracked, recall);

            // Controller ray interaction with the movable ego window (left controller primary; right optional)
            pointerBeam.enabled = false;
            bool leftGrabbingWindow = false;
            if (vr && tracked)
            {
                bool hasLeft = xr.TryAim(true, out Ray leftRay);
                bool hasRight = xr.TryAim(false, out Ray rightRay);

                bool leftGripPressed = left?.gripPressed.wasPressedThisFrame == true;
                bool leftGripHeld = left?.gripPressed.isPressed == true;
                float leftReach = left?.thumbstick.ReadValue().y ?? 0f;

                if (hasLeft && egoWindow.PointScreen(true, leftRay, leftGripPressed, leftGripHeld, leftReach, out float leftDist))
                {
                    DrawBeam(leftRay, leftDist, egoWindow.Grabbing ? new Color(1f, 0.58f, 0.08f) : new Color(0.12f, 1f, 0.69f));
                    leftGrabbingWindow = egoWindow.Grabbing;
                }
                else if (hasRight && egoWindow.PointScreen(true, rightRay, right?.gripPressed.wasPressedThisFrame == true, right?.gripPressed.isPressed == true, right?.thumbstick.ReadValue().y ?? 0f, out float rightDist))
                {
                    DrawBeam(rightRay, rightDist, egoWindow.Grabbing ? new Color(1f, 0.58f, 0.08f) : new Color(0.12f, 1f, 0.69f));
                }
                else
                {
                    egoWindow.PointScreen(false, default, false, false, 0f, out _);
                }
            }

            // Desktop mouse look
            if (!vr && !egoWindow.UsesMouse && Input.GetMouseButton(1))
            {
                Vector3 angles = transform.eulerAngles;
                float pitch = Mathf.Clamp(Mathf.DeltaAngle(0f, angles.x) - 2.2f * Input.GetAxis("Mouse Y"), -80f, 80f);
                float yaw = angles.y + 2.2f * Input.GetAxis("Mouse X");
                transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            // Player horizontal locomotion: left thumbstick in VR (paused while left grip drags ego window), WASD on desktop
            Vector2 moveInput = Vector2.zero;
            if (vr)
            {
                if (tracked && !leftGrabbingWindow && left != null)
                    moveInput = left.thumbstick.ReadValue();
            }
            else
            {
                moveInput = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
            }

            if (moveInput.magnitude > 0.16f)
            {
                moveInput = Vector2.ClampMagnitude(moveInput, 1f);
                Vector3 worldDelta = Quaternion.Euler(0f, transform.eulerAngles.y, 0f)
                    * new Vector3(moveInput.x, 0f, moveInput.y)
                    * (moveSpeed * Time.unscaledDeltaTime);
                MoveWithSliding(worldDelta, vr);
            }

            if (vr)
            {
                string controls = egoWindow.Grabbing
                    ? "Left Stick: Window Distance    Release Grip: Pin Window"
                    : "Left Stick: Move    L-Grip on Window: Move Ego    Y / Click: Recall    X: Hide Ego    LT: HUD";
                xr.Display(tracked ? $"{BuildStatusText()}\n{controls}" : "Waiting for headset tracking...");
            }
        }

        private void MoveWithSliding(Vector3 delta, bool vr)
        {
            const int worldMask = 1 << 0; // Default layer (walls & static furniture only)
            Vector3 applied = Vector3.zero;
            Vector3 probe = transform.position;

            Vector3 stepX = new Vector3(delta.x, 0f, 0f);
            if (!Physics.CheckSphere(probe + stepX, playerRadius, worldMask))
            {
                applied += stepX;
                probe += stepX;
            }

            Vector3 stepZ = new Vector3(0f, 0f, delta.z);
            if (!Physics.CheckSphere(probe + stepZ, playerRadius, worldMask))
            {
                applied += stepZ;
            }

            if (applied.sqrMagnitude > 0f)
            {
                if (vr) xr.MoveHorizontal(applied);
                else transform.position += applied;
            }
        }

        private void DrawBeam(Ray ray, float distance, Color color)
        {
            pointerBeam.enabled = true;
            pointerBeam.startColor = pointerBeam.endColor = color;
            pointerBeam.SetPosition(0, ray.origin);
            pointerBeam.SetPosition(1, ray.GetPoint(distance));
        }

        private void ConsumeNetwork()
        {
            if (!stream.Consume(out string manifestJson, out string packetJson)) return;

            if (manifestJson != null)
            {
                var manifest = JObject.Parse(manifestJson);
                bool sceneChanged = (string)manifest["session_id"] != sceneBuilder.SessionId;
                sceneBuilder.BuildFromManifest(manifest);
                if (sceneChanged)
                {
                    ResetViewpoint();
                    egoWindow.ScheduleRecall();
                }
            }

            if (packetJson != null)
            {
                var packet = JObject.Parse(packetJson);
                string type = (string)packet["type"];
                if (packet["status"] is JObject st)
                {
                    phase = (string)st["phase"] ?? phase;
                    phaseDetail = (string)st["detail"] ?? "";
                    turn = (int?)st["turn"] ?? 0;
                    if (st["skills"] is JArray sk && sk.Count > 0)
                        activeSkills = string.Join(", ", sk.Values<string>());
                    else
                        activeSkills = "";
                }

                if (type == "standby")
                {
                    egoWindow.ClearPose();
                    return;
                }

                if (type == "frame")
                {
                    simTime = (float?)packet["sim_time"] ?? simTime;
                    sceneBuilder.ApplyFramePoses(packet["poses"] as JObject);

                    if (packet["ego"] is JArray ego && ego.Count >= 10)
                    {
                        Vector3 pos = HitchCoordinates.ReadVector3(ego, 0);
                        Vector3 fwd = HitchCoordinates.ReadVector3(ego, 3);
                        Vector3 up = HitchCoordinates.ReadVector3(ego, 6);
                        float fovy = (float)ego[9];
                        egoWindow.UpdateEgoPose(pos, fwd, up, fovy);
                    }
                }
            }
        }

        private string BuildStatusText()
        {
            if (!stream.Connected)
                return $"Disconnected  ·  Waiting for {stream.host}:{stream.port} (run Start-Hitch.ps1)";
            if (Time.unscaledTime < noticeUntil)
                return notice;
            if (!sceneBuilder.HasScene)
                return $"Connected  ·  {phase}  ·  {phaseDetail}";

            string head = $"{sceneBuilder.SceneName} (seed {sceneBuilder.Seed}, {sceneBuilder.HandMode})  ·  t={simTime:0.0}s";
            if (turn > 0) head += $"  ·  Turn {turn}";
            if (!string.IsNullOrEmpty(activeSkills)) head += $"  [{activeSkills}]";

            string detail = !string.IsNullOrEmpty(phaseDetail) ? phaseDetail : sceneBuilder.Instruction;
            if (detail.Length > 92) detail = detail.Substring(0, 91) + "…";
            return string.IsNullOrEmpty(detail) ? head : $"{head}\n{detail}";
        }

        private void OnGUI()
        {
            if (xr != null || !hudVisible) return;
            float width = Mathf.Min(Screen.width - 24f, 980f);
            string footer = "WASD: Move    RMB: Look    Drag Ego: Reposition    V: Toggle Ego    R: Reset View    H: HUD    F8: VR";
            GUI.Box(new Rect((Screen.width - width) * 0.5f, Screen.height - 76f, width, 64f), $"{BuildStatusText()}\n{footer}");
        }

        private void OnDestroy()
        {
            xr?.Dispose();
            if (beamMaterial != null) Destroy(beamMaterial);
        }
    }
}
