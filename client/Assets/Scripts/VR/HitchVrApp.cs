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
        private HitchGazeController gaze;
        private HitchDesktopPanel desktopPanel;
        private HitchVrHeadset xr;

        private LineRenderer pointerBeam;
        private Material beamMaterial;
        private bool hudVisible = true;
        private bool desktopFpsLocked;
        private float noticeUntil;
        private string notice = "";

        private string phase = "disconnected";
        private string phaseDetail = "Waiting for VR bridge on 127.0.0.1:18801 (run Start-Hitch.ps1 -Studio)";
        private float simTime;
        private int turn;
        private string activeSkills = "";
        private string gazeLockedBody = "";
        private string gazeLockedLabel = "";

        private void Start()
        {
            eye = GetComponent<Camera>();
            stream = GetComponent<HitchVrStream>();
            sceneBuilder = GetComponent<HitchSceneBuilder>();
            egoWindow = GetComponent<HitchEgoWindow>();
            gaze = GetComponent<HitchGazeController>();
            if (gaze == null) gaze = gameObject.AddComponent<HitchGazeController>();
            desktopPanel = GetComponent<HitchDesktopPanel>();
            if (desktopPanel == null) desktopPanel = gameObject.AddComponent<HitchDesktopPanel>();

            egoWindow.Init(eye);
            gaze.Init(eye);
            desktopPanel.Init(stream, sceneBuilder, egoWindow, gaze, ResetViewpoint, ToggleVR, ToggleDesktopFpsLock);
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
            SetDesktopFpsLock(false);
            if (xr != null)
            {
                xr.Dispose();
                xr = null;
                desktopPanel?.SetDesktopActive(true);
                return;
            }
            xr = HitchVrHeadset.Start(eye);
            if (xr == null)
            {
                Notify("OpenXR unavailable — staying in Desktop mode.");
                desktopPanel?.SetDesktopActive(true);
            }
            else
            {
                desktopPanel?.SetDesktopActive(false);
                xr.SetHudVisible(hudVisible);
                if (sceneBuilder.HasScene)
                    xr.Place(sceneBuilder.DefaultStartPosition, sceneBuilder.DefaultStartRotation);
                egoWindow.ScheduleRecall();
            }
        }

        private void ToggleDesktopFpsLock() => SetDesktopFpsLock(!desktopFpsLocked);

        private void SetDesktopFpsLock(bool locked)
        {
            desktopFpsLocked = locked && xr == null;
            Cursor.lockState = desktopFpsLocked ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !desktopFpsLocked;
            if (desktopFpsLocked && gaze != null)
                gaze.DesktopAimMode = DesktopGazeMode.CameraCenter;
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
            if (desktopFpsLocked && Input.GetKeyDown(KeyCode.Escape)) SetDesktopFpsLock(false);

            bool vr = xr != null;
            bool typing = !vr && desktopPanel != null && desktopPanel.IsTypingText;
            bool pointerOverUi = !vr && !desktopFpsLocked && (egoWindow.UsesMouse || (desktopPanel != null && desktopPanel.UsesPointer));

            if (!typing)
            {
                if (Input.GetKeyDown(KeyCode.H))
                {
                    hudVisible = !hudVisible;
                    xr?.SetHudVisible(hudVisible);
                    desktopPanel?.SetVisible(hudVisible);
                }
                if (Input.GetKeyDown(KeyCode.R)) ResetViewpoint();
                if (Input.GetKeyDown(KeyCode.V)) egoWindow.ToggleVisible();
                if (!vr && Input.GetKeyDown(KeyCode.Tab)) desktopPanel?.ToggleCollapsed();
                if (!vr && Input.GetKeyDown(KeyCode.F)) ToggleDesktopFpsLock();
                if (!vr && Input.GetKeyDown(KeyCode.M))
                {
                    gaze.ToggleDesktopAimMode();
                    Notify(gaze.DesktopAimMode == DesktopGazeMode.CursorCone
                        ? "Desktop Gaze: Mouse Cursor Cone"
                        : "Desktop Gaze: FPS Camera Center");
                }
            }

            bool tracked = !vr || xr.TryUpdatePose();
            var left = vr ? HitchVrHeadset.Left : null;
            var right = vr ? HitchVrHeadset.Right : null;

            bool recall = vr && (left?.thumbstickClicked.wasPressedThisFrame == true || left?.secondaryButton.wasPressedThisFrame == true);
            if (vr && left?.primaryButton.wasPressedThisFrame == true) egoWindow.ToggleVisible();

            bool gazeActionPhase = phase == "waiting_for_gaze" || phase == "idle" || phase == "disconnected" ||
                                   phase == "finished_ok" || phase == "finished_fail" ||
                                   phase == "stopped" || phase == "error";
            bool leftTrigger = vr && left?.triggerPressed.wasPressedThisFrame == true;
            bool rightConfirm = vr && (right?.triggerPressed.wasPressedThisFrame == true || right?.primaryButton.wasPressedThisFrame == true);
            bool desktopKeyConfirm = !vr && !typing && (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return));
            bool desktopClickConfirm = !vr && !typing && !pointerOverUi && !Input.GetMouseButton(1) &&
                                       phase == "waiting_for_gaze" && Input.GetMouseButtonDown(0);

            bool vrConfirmOrStage = rightConfirm || (leftTrigger && gazeActionPhase);
            bool gazeConfirmPressed = vr ? vrConfirmOrStage : (desktopClickConfirm || (desktopKeyConfirm && phase == "waiting_for_gaze"));

            if (!vr && desktopKeyConfirm && phase != "waiting_for_gaze" && gazeActionPhase && desktopPanel != null)
            {
                desktopPanel.LaunchConfiguredEpisode();
            }

            if (leftTrigger && !gazeActionPhase)
            {
                hudVisible = !hudVisible;
                xr.SetHudVisible(hudVisible);
            }

            if ((!typing && Input.GetKeyDown(KeyCode.T)) || (vr && right?.secondaryButton.wasPressedThisFrame == true))
            {
                gaze.ToggleDwell();
                Notify(gaze.DwellEnabled ? $"Gaze Dwell ON (hold {gaze.DwellDurationSec:0.1}s to confirm)" : "Gaze Dwell OFF (click/button confirm)");
            }
            if ((!typing && Input.GetKeyDown(KeyCode.G)) || (vr && right?.thumbstickClicked.wasPressedThisFrame == true))
            {
                gaze.ToggleDebugRays();
                Notify(gaze.ShowDebugRays ? "Gaze Debug Rays ON" : "Gaze Debug Rays OFF");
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

            // Desktop mouse look (RMB drag or FPS cursor lock)
            if (!vr && (desktopFpsLocked || (!pointerOverUi && Input.GetMouseButton(1))))
            {
                Vector3 angles = transform.eulerAngles;
                float pitch = Mathf.Clamp(Mathf.DeltaAngle(0f, angles.x) - 2.2f * Input.GetAxis("Mouse Y"), -80f, 80f);
                float yaw = angles.y + 2.2f * Input.GetAxis("Mouse X");
                transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            // Player locomotion: left thumbstick in VR; WASD + Q/E + Scroll Dolly (+ Shift/Ctrl speed) on desktop
            Vector2 moveInput = Vector2.zero;
            float speedScale = 1f;
            if (vr)
            {
                if (tracked && !leftGrabbingWindow && left != null)
                    moveInput = left.thumbstick.ReadValue();
            }
            else if (!typing)
            {
                moveInput = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) speedScale = 2.0f;
                else if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) speedScale = 0.4f;
            }

            if (moveInput.magnitude > 0.16f)
            {
                moveInput = Vector2.ClampMagnitude(moveInput, 1f);
                Vector3 worldDelta = Quaternion.Euler(0f, transform.eulerAngles.y, 0f)
                    * new Vector3(moveInput.x, 0f, moveInput.y)
                    * (moveSpeed * speedScale * Time.unscaledDeltaTime);
                MoveWithSliding(worldDelta, vr);
            }

            if (!vr && !typing)
            {
                float elevInput = (Input.GetKey(KeyCode.E) ? 1f : 0f) - (Input.GetKey(KeyCode.Q) ? 1f : 0f);
                if (Mathf.Abs(elevInput) > 0.01f)
                    MoveVerticalDesktop(elevInput * (moveSpeed * 0.75f * speedScale * Time.unscaledDeltaTime));

                if (!pointerOverUi)
                {
                    float scroll = Input.mouseScrollDelta.y;
                    if (Mathf.Abs(scroll) > 0.01f)
                    {
                        Vector3 dolly = transform.forward * (scroll * 0.28f * speedScale);
                        MoveWithSliding(new Vector3(dolly.x, 0f, dolly.z), false);
                        MoveVerticalDesktop(dolly.y);
                    }
                }
            }

            // Update simulated gaze cone (cursor or center on desktop; head pose in VR), visuals, dwell, and Studio confirmation.
            gaze.TickGaze(eye, sceneBuilder, phase, gazeLockedBody, gazeConfirmPressed, vr, pointerOverUi);
            if (gaze.ConsumeHttpNotice(out string gazeNotice))
                Notify(gazeNotice);

            if (vr)
            {
                string controls;
                if (egoWindow.Grabbing)
                    controls = "Left Stick: Window Distance    Release Grip: Pin Window";
                else if (phase == "waiting_for_gaze")
                    controls = "Look at Ball + Trigger / A: Confirm & Pick    B: Toggle Dwell    R-Stick: Rays    X: Ego";
                else if (gazeActionPhase)
                    controls = "Trigger / A: Stage Seed 7 Gaze Demo    B: Dwell    L-Stick: Move    Y: Recall Ego";
                else
                    controls = "L-Stick: Move    L-Grip on Window: Move Ego    Y: Recall    X: Ego    LT: HUD    R-Stick: Rays";
                xr.Display(tracked ? $"{BuildStatusText()}\n{controls}" : "Waiting for headset tracking...");
            }
            else if (desktopPanel != null)
            {
                string liveNotice = Time.unscaledTime < noticeUntil ? notice : "";
                desktopPanel.SyncRuntimeState(phase, phaseDetail, simTime, turn, activeSkills, gazeLockedLabel, liveNotice, desktopFpsLocked);
            }
        }

        private void MoveVerticalDesktop(float dy)
        {
            if (Mathf.Abs(dy) < 1e-5f) return;
            const int worldMask = 1 << 0;
            Vector3 next = transform.position + new Vector3(0f, dy, 0f);
            next.y = Mathf.Clamp(next.y, 0.45f, 2.60f);
            if (!Physics.CheckSphere(next, playerRadius, worldMask))
                transform.position = next;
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

                    string stInst = (string)st["instruction"];
                    string stTpl = (string)st["instruction_template"];
                    if (stInst != null || stTpl != null)
                        sceneBuilder.UpdateInstructionMeta(stInst, stTpl);
                    gazeLockedBody = (string)st["gaze_target_body"] ?? "";
                    gazeLockedLabel = (string)st["gaze_target_label"] ?? "";
                }

                if (type == "standby")
                {
                    egoWindow.ClearPose();
                    gazeLockedBody = "";
                    gazeLockedLabel = "";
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
                return $"Disconnected  ·  Waiting for {stream.host}:{stream.port} (run Start-Hitch.ps1 -Studio)";
            if (Time.unscaledTime < noticeUntil)
                return notice;
            if (!sceneBuilder.HasScene)
                return $"Connected  ·  {phase}  ·  {phaseDetail}";

            string head = $"{sceneBuilder.SceneName} (seed {sceneBuilder.Seed}, {sceneBuilder.HandMode})  ·  t={simTime:0.0}s  ·  {phase}";
            if (turn > 0) head += $"  ·  Turn {turn}";
            if (!string.IsNullOrEmpty(activeSkills)) head += $"  [{activeSkills}]";

            string gazeSummary = gaze != null ? gaze.BuildGazeHudSummary(phase, gazeLockedLabel) : "";
            if (phase == "waiting_for_gaze" && !string.IsNullOrEmpty(gazeSummary))
                return $"{head}\n{gazeSummary}";

            string detail = !string.IsNullOrEmpty(phaseDetail) ? phaseDetail : sceneBuilder.Instruction;
            if (detail.Length > 92) detail = detail.Substring(0, 91) + "…";
            if (!string.IsNullOrEmpty(gazeSummary))
                return string.IsNullOrEmpty(detail) ? $"{head}\n{gazeSummary}" : $"{head}\n{detail}\n{gazeSummary}";
            return string.IsNullOrEmpty(detail) ? head : $"{head}\n{detail}";
        }

        private void OnDestroy()
        {
            SetDesktopFpsLock(false);
            xr?.Dispose();
            if (beamMaterial != null) Destroy(beamMaterial);
        }
    }
}
