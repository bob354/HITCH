using System;
using System.Collections.Generic;
using UnityEngine;

namespace Hitch.VR
{
    /// <summary>
    /// Docked in-Unity Desktop Control Panel for HITCH (replaces needing a browser Web Studio).
    /// Provides scene/seed/hand/instruction configuration, Stage/Run/Confirm/Stop actions,
    /// live per-object gaze confidence bars, and desktop gaze cone tuning.
    /// Automatically hidden while OpenXR VR mode is active.
    /// </summary>
    public sealed class HitchDesktopPanel : MonoBehaviour
    {
        private const string SeedControlName = "HitchSeedField";
        private const string InstControlName = "HitchInstField";
        private const string UrlControlName = "HitchStudioUrlField";

        private const float PanelWidth = 344f;
        private const float Margin = 10f;
        private const float BottomBarHeight = 36f;

        private HitchVrStream stream;
        private HitchSceneBuilder sceneBuilder;
        private HitchEgoWindow egoWindow;
        private HitchGazeController gaze;

        private Action onResetView;
        private Action onToggleVr;
        private Action onToggleFpsLock;

        // Episode launcher form state (defaults to Seed 7 Gaze Demo)
        private string selectedScene = "tabletop_pick";
        private string selectedHand = "dex3";
        private int selectedSeed = 7;
        private string seedInput = "7";
        private string customInstruction =
            "Take the this from the long counter with one hand; you do not need to put it anywhere";
        private bool pausedMode = true;
        private bool waitForGaze = true;
        private string studioUrlInput = "http://127.0.0.1:18790";

        // Runtime panel state
        private bool collapsed;
        private bool visible = true;
        private bool active = true;
        private bool fpsLookLocked;
        private Vector2 scrollPos;
        private Rect panelRect;
        private Rect bottomBarRect;

        // Live telemetry mirrored from HitchVrApp
        private string phase = "disconnected";
        private string phaseDetail = "";
        private float simTime;
        private int turn;
        private string activeSkills = "";
        private string gazeLockedLabel = "";
        private string transientNotice = "";

        // Cached IMGUI textures & styles
        private bool stylesReady;
        private readonly List<Texture2D> ownedTextures = new List<Texture2D>();
        private Texture2D whiteTex;
        private GUIStyle panelStyle;
        private GUIStyle cardStyle;
        private GUIStyle headerStyle;
        private GUIStyle sectionStyle;
        private GUIStyle labelStyle;
        private GUIStyle mutedStyle;
        private GUIStyle previewStyle;
        private GUIStyle buttonStyle;
        private GUIStyle buttonSelectedStyle;
        private GUIStyle buttonPrimaryStyle;
        private GUIStyle buttonConfirmStyle;
        private GUIStyle buttonStopStyle;
        private GUIStyle textFieldStyle;
        private GUIStyle textAreaStyle;
        private GUIStyle pillStyle;
        private GUIStyle barLabelStyle;
        private GUIStyle barPctStyle;
        private GUIStyle bottomBarStyle;

        public bool UsesPointer { get; private set; }
        public bool IsTypingText { get; private set; }
        public bool Collapsed => collapsed;

        public void Init(
            HitchVrStream streamRef,
            HitchSceneBuilder sceneBuilderRef,
            HitchEgoWindow egoWindowRef,
            HitchGazeController gazeRef,
            Action resetViewCallback,
            Action toggleVrCallback,
            Action toggleFpsLockCallback)
        {
            stream = streamRef;
            sceneBuilder = sceneBuilderRef;
            egoWindow = egoWindowRef;
            gaze = gazeRef;
            onResetView = resetViewCallback;
            onToggleVr = toggleVrCallback;
            onToggleFpsLock = toggleFpsLockCallback;
            if (gaze != null)
            {
                customInstruction = gaze.DefaultTemplateInstruction;
                studioUrlInput = gaze.StudioUrl;
            }
        }

        public void ToggleCollapsed() => collapsed = !collapsed;

        public void SetVisible(bool isVisible) => visible = isVisible;

        public void SetDesktopActive(bool isDesktopActive)
        {
            active = isDesktopActive;
            if (!active)
            {
                UsesPointer = false;
                IsTypingText = false;
            }
        }

        public void SyncRuntimeState(
            string curPhase,
            string curDetail,
            float curSimTime,
            int curTurn,
            string curSkills,
            string curLockedLabel,
            string curNotice,
            bool curFpsLocked)
        {
            phase = curPhase ?? "disconnected";
            phaseDetail = curDetail ?? "";
            simTime = curSimTime;
            turn = curTurn;
            activeSkills = curSkills ?? "";
            gazeLockedLabel = curLockedLabel ?? "";
            transientNotice = curNotice ?? "";
            fpsLookLocked = curFpsLocked;
        }

        public void LaunchConfiguredEpisode()
        {
            if (gaze == null) return;
            ParseSeedInput();
            gaze.StudioUrl = studioUrlInput;
            gaze.StartEpisode(selectedScene, selectedHand, selectedSeed, customInstruction, pausedMode, waitForGaze);
        }

        public void LoadSeed7Preset()
        {
            selectedScene = "tabletop_pick";
            selectedHand = "dex3";
            selectedSeed = 7;
            seedInput = "7";
            customInstruction = gaze != null
                ? gaze.DefaultTemplateInstruction
                : "Take the this from the long counter with one hand; you do not need to put it anywhere";
            pausedMode = true;
            waitForGaze = true;
        }

        private void Update()
        {
            if (!active || !visible || Cursor.lockState == CursorLockMode.Locked)
            {
                UsesPointer = false;
                return;
            }

            Vector2 guiMouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            UsesPointer = panelRect.Contains(guiMouse) || bottomBarRect.Contains(guiMouse);
        }

        private void OnGUI()
        {
            if (!active || !visible || gaze == null)
            {
                UsesPointer = false;
                IsTypingText = false;
                return;
            }

            EnsureStyles();

            Event ev = Event.current;
            bool lockActive = Cursor.lockState == CursorLockMode.Locked;

            // Compute panel & bottom bar bounds
            if (collapsed)
            {
                panelRect = new Rect(Margin, Margin, 128f, 30f);
            }
            else
            {
                float maxHeight = Mathf.Max(220f, Screen.height - Margin * 2f - BottomBarHeight - 8f);
                panelRect = new Rect(Margin, Margin, PanelWidth, maxHeight);
            }

            float barLeft = Margin;
            float barWidth = Mathf.Max(320f, Screen.width - Margin * 2f);
            bottomBarRect = new Rect(barLeft, Screen.height - BottomBarHeight - Margin, barWidth, BottomBarHeight);

            if (!lockActive && ev.type == EventType.MouseDown && !panelRect.Contains(ev.mousePosition))
            {
                GUI.FocusControl(null);
            }

            if (collapsed)
            {
                DrawCollapsedToggle();
            }
            else
            {
                DrawMainPanel();
            }

            DrawBottomBar();

            // Subtle center crosshair when in CameraCenter (FPS) aim mode
            if (gaze.DesktopAimMode == DesktopGazeMode.CameraCenter || lockActive)
            {
                DrawCenterCrosshair();
            }

            string focused = GUI.GetNameOfFocusedControl();
            IsTypingText = !collapsed && (focused == SeedControlName || focused == InstControlName || focused == UrlControlName);
            UsesPointer = !lockActive && (panelRect.Contains(ev.mousePosition) || bottomBarRect.Contains(ev.mousePosition));
        }

        private void DrawCollapsedToggle()
        {
            if (GUI.Button(panelRect, "▶  HITCH Panel", buttonPrimaryStyle))
                collapsed = false;
        }

        private void DrawMainPanel()
        {
            GUI.Box(panelRect, GUIContent.none, panelStyle);
            Rect inner = new Rect(panelRect.x + 10f, panelRect.y + 8f, panelRect.width - 20f, panelRect.height - 16f);

            GUILayout.BeginArea(inner);

            // Header
            GUILayout.BeginHorizontal();
            GUILayout.Label("HITCH DESKTOP", headerStyle);
            GUILayout.FlexibleSpace();
            bool connected = stream != null && stream.Connected;
            Color prevColor = GUI.color;
            GUI.color = connected ? new Color(0.20f, 0.88f, 0.56f) : new Color(0.96f, 0.45f, 0.36f);
            GUILayout.Label(connected ? "● LIVE" : "● OFFLINE", mutedStyle, GUILayout.Width(68f));
            GUI.color = prevColor;
            if (GUILayout.Button("◀", buttonStyle, GUILayout.Width(28f), GUILayout.Height(22f)))
                collapsed = true;
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            scrollPos = GUILayout.BeginScrollView(scrollPos, false, false);

            DrawStatusSection();
            GUILayout.Space(8f);
            DrawEpisodeLauncherSection();
            GUILayout.Space(8f);
            DrawGazeIntentSection();
            GUILayout.Space(8f);
            DrawGazeTuningSection();
            GUILayout.Space(8f);
            DrawViewAndConnectionSection();

            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void DrawStatusSection()
        {
            GUILayout.BeginVertical(cardStyle);

            GUILayout.BeginHorizontal();
            DrawPhasePill(phase);
            GUILayout.FlexibleSpace();
            if (sceneBuilder != null && sceneBuilder.HasScene)
                GUILayout.Label($"t={simTime:0.0}s · T{turn}", mutedStyle);
            GUILayout.EndHorizontal();

            if (sceneBuilder != null && sceneBuilder.HasScene)
            {
                string meta = $"{sceneBuilder.SceneName} (seed {sceneBuilder.Seed}, {sceneBuilder.HandMode})";
                if (!string.IsNullOrEmpty(activeSkills)) meta += $"  [{activeSkills}]";
                GUILayout.Label(meta, labelStyle);
            }
            else
            {
                GUILayout.Label("No active simulation loaded.", mutedStyle);
            }

            string detail = !string.IsNullOrEmpty(transientNotice) ? transientNotice : phaseDetail;
            if (!string.IsNullOrEmpty(detail))
                GUILayout.Label(detail, mutedStyle);

            GUILayout.EndVertical();
        }

        private void DrawEpisodeLauncherSection()
        {
            GUILayout.Label("EPISODE LAUNCHER", sectionStyle);
            GUILayout.BeginVertical(cardStyle);

            // Scene selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Scene", mutedStyle, GUILayout.Width(44f));
            if (GUILayout.Button("tabletop_pick", selectedScene == "tabletop_pick" ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                selectedScene = "tabletop_pick";
            if (GUILayout.Button("bimanual_pot", selectedScene == "bimanual_pot" ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                selectedScene = "bimanual_pot";
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            // Hand selector
            GUILayout.BeginHorizontal();
            GUILayout.Label("Hand", mutedStyle, GUILayout.Width(44f));
            if (GUILayout.Button("Dex3-1", selectedHand == "dex3" ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                selectedHand = "dex3";
            if (GUILayout.Button("Rubber", selectedHand == "rubber" ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                selectedHand = "rubber";
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            // Seed selector + Seed 7 preset
            GUILayout.BeginHorizontal();
            GUILayout.Label("Seed", mutedStyle, GUILayout.Width(44f));
            if (GUILayout.Button("-", buttonStyle, GUILayout.Width(26f), GUILayout.Height(24f)))
            {
                selectedSeed = Mathf.Max(0, selectedSeed - 1);
                seedInput = selectedSeed.ToString();
            }
            GUI.SetNextControlName(SeedControlName);
            string nextSeed = GUILayout.TextField(seedInput, 6, textFieldStyle, GUILayout.Width(48f), GUILayout.Height(24f));
            if (nextSeed != seedInput)
            {
                seedInput = nextSeed;
                ParseSeedInput();
            }
            if (GUILayout.Button("+", buttonStyle, GUILayout.Width(26f), GUILayout.Height(24f)))
            {
                selectedSeed = Mathf.Min(9999, selectedSeed + 1);
                seedInput = selectedSeed.ToString();
            }
            GUILayout.Space(6f);
            if (GUILayout.Button("Seed 7 Gaze", buttonStyle, GUILayout.Height(24f)))
            {
                LoadSeed7Preset();
                LaunchConfiguredEpisode();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            // Custom instruction
            GUILayout.BeginHorizontal();
            GUILayout.Label("Instruction (use \"this\" for gaze)", mutedStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Clear", buttonStyle, GUILayout.Width(46f), GUILayout.Height(18f)))
            {
                customInstruction = "";
                waitForGaze = false;
            }
            GUILayout.EndHorizontal();

            GUI.SetNextControlName(InstControlName);
            string prevInst = customInstruction;
            customInstruction = GUILayout.TextArea(customInstruction, textAreaStyle, GUILayout.MinHeight(46f));
            if (customInstruction != prevInst && HitchGazeController.HasDeicticThis(customInstruction))
                waitForGaze = true;

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            pausedMode = GUILayout.Toggle(pausedMode, " Pause during VLM", labelStyle);
            waitForGaze = GUILayout.Toggle(waitForGaze, " Wait for gaze", labelStyle);
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            // Primary action buttons
            bool isRunning = phase == "starting_sim" || phase == "waiting_for_gaze" ||
                             phase == "vlm_thinking" || phase == "planner_executing";
            bool isWaitingGaze = phase == "waiting_for_gaze";

            GUILayout.BeginHorizontal();
            GUI.enabled = !gaze.RequestInFlight && !isRunning;
            string runLbl = (waitForGaze || HitchGazeController.HasDeicticThis(customInstruction))
                ? "▶ Stage Scene"
                : "▶ Run Live";
            if (GUILayout.Button(runLbl, buttonPrimaryStyle, GUILayout.Height(28f)))
                LaunchConfiguredEpisode();

            GUI.enabled = !gaze.RequestInFlight && isWaitingGaze && gaze.HasValidTarget;
            if (GUILayout.Button("✓ Confirm", buttonConfirmStyle, GUILayout.Height(28f)))
                gaze.ConfirmCurrentGaze();

            GUI.enabled = !gaze.RequestInFlight && isRunning;
            if (GUILayout.Button("■ Stop", buttonStopStyle, GUILayout.Width(64f), GUILayout.Height(28f)))
                gaze.StopEpisode();

            GUI.enabled = true;
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawGazeIntentSection()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("LIVE GAZE INTENT", sectionStyle);
            GUILayout.FlexibleSpace();
            GUILayout.Label($"σ = {gaze.CurrentSigmaDeg:0.1}°", mutedStyle);
            GUILayout.EndHorizontal();

            GUILayout.BeginVertical(cardStyle);

            // Resolved instruction preview
            string previewTemplate = !string.IsNullOrEmpty(sceneBuilder?.InstructionTemplate)
                ? sceneBuilder.InstructionTemplate
                : customInstruction;
            string resolved = !string.IsNullOrEmpty(gazeLockedLabel) && phase != "waiting_for_gaze" && phase != "idle"
                ? (sceneBuilder != null && !string.IsNullOrEmpty(sceneBuilder.Instruction)
                    ? sceneBuilder.Instruction
                    : HitchGazeController.ResolveDeictic(previewTemplate, gazeLockedLabel))
                : HitchGazeController.ResolveDeictic(previewTemplate, gaze.HasValidTarget ? gaze.TopTarget.Label : "");

            Color prevCol = GUI.contentColor;
            if (!string.IsNullOrEmpty(gazeLockedLabel) && phase != "waiting_for_gaze")
                GUI.contentColor = new Color(0.45f, 0.96f, 0.68f);
            else if (gaze.HasValidTarget)
                GUI.contentColor = new Color(0.45f, 0.92f, 1.0f);
            else
                GUI.contentColor = new Color(0.95f, 0.78f, 0.42f);

            GUILayout.Label(string.IsNullOrEmpty(resolved) ? "(Scene default instruction)" : $"\"{resolved}\"", previewStyle);
            GUI.contentColor = prevCol;

            GUILayout.Space(6f);

            // Per-object confidence bars
            var scores = gaze.SmoothedScores;
            if (sceneBuilder != null && sceneBuilder.Interactables.Count > 0)
            {
                for (int i = 0; i < sceneBuilder.Interactables.Count; i++)
                {
                    var item = sceneBuilder.Interactables[i];
                    if (item == null) continue;
                    scores.TryGetValue(item.BodyName, out float conf);
                    bool isTop = gaze.TopTarget == item && gaze.HasValidTarget;
                    string rightText = isTop
                        ? $"{Mathf.RoundToInt(conf * 100f)}% @ {gaze.TargetDistanceM:0.2}m"
                        : $"{Mathf.RoundToInt(conf * 100f)}%";
                    Color fill = isTop ? new Color(0.08f, 0.76f, 0.88f, 0.90f) : new Color(0.28f, 0.44f, 0.62f, 0.75f);
                    DrawConfidenceBar(item.Label, rightText, conf, fill, item.BaseColor);
                }
            }
            else
            {
                GUILayout.Label("Stage a scene to inspect objects.", mutedStyle);
            }

            // Null (background) bar
            DrawConfidenceBar(
                "Null (background)",
                $"{Mathf.RoundToInt(gaze.NullConfidence * 100f)}%",
                gaze.NullConfidence,
                new Color(0.34f, 0.40f, 0.48f, 0.75f),
                new Color(0.45f, 0.50f, 0.58f, 1f));

            // Dwell progress bar if active
            if (gaze.DwellEnabled && gaze.DwellProgress > 0.005f)
            {
                GUILayout.Space(3f);
                DrawConfidenceBar(
                    "Dwell Lock",
                    $"{Mathf.RoundToInt(gaze.DwellProgress * 100f)}%",
                    gaze.DwellProgress,
                    new Color(0.14f, 0.82f, 0.48f, 0.95f),
                    new Color(0.14f, 0.82f, 0.48f, 1f));
            }

            GUILayout.EndVertical();
        }

        private void DrawGazeTuningSection()
        {
            GUILayout.Label("GAZE CONE & AIMING", sectionStyle);
            GUILayout.BeginVertical(cardStyle);

            // Aim mode selector
            GUILayout.BeginHorizontal();
            bool isCursor = gaze.DesktopAimMode == DesktopGazeMode.CursorCone;
            if (GUILayout.Button("Cursor Cone", isCursor ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                gaze.DesktopAimMode = DesktopGazeMode.CursorCone;
            if (GUILayout.Button("FPS Center (M)", !isCursor ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                gaze.DesktopAimMode = DesktopGazeMode.CameraCenter;
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            // Feature toggles (2x2)
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(gaze.ShowConeVisual ? "Cone: ON" : "Cone: OFF", gaze.ShowConeVisual ? buttonSelectedStyle : buttonStyle, GUILayout.Height(22f)))
                gaze.ShowConeVisual = !gaze.ShowConeVisual;
            if (GUILayout.Button(gaze.ShowDebugRays ? "Rays (G): ON" : "Rays (G): OFF", gaze.ShowDebugRays ? buttonSelectedStyle : buttonStyle, GUILayout.Height(22f)))
                gaze.ToggleDebugRays();
            GUILayout.EndHorizontal();

            GUILayout.Space(3f);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(gaze.DwellEnabled ? "Dwell (T): ON" : "Dwell (T): OFF", gaze.DwellEnabled ? buttonSelectedStyle : buttonStyle, GUILayout.Height(22f)))
                gaze.ToggleDwell();
            bool egoVis = egoWindow != null && egoWindow.Visible;
            if (GUILayout.Button(egoVis ? "Ego PiP (V): ON" : "Ego PiP (V): OFF", egoVis ? buttonSelectedStyle : buttonStyle, GUILayout.Height(22f)))
                egoWindow?.ToggleVisible();
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            gaze.BaseSigmaDeg = DrawSlider("Base σ", gaze.BaseSigmaDeg, 1.0f, 10.0f, $"{gaze.BaseSigmaDeg:0.1}°");
            if (gaze.MaxSigmaDeg < gaze.BaseSigmaDeg) gaze.MaxSigmaDeg = gaze.BaseSigmaDeg;
            gaze.MaxSigmaDeg = DrawSlider("Max σ", gaze.MaxSigmaDeg, gaze.BaseSigmaDeg, 18.0f, $"{gaze.MaxSigmaDeg:0.1}°");
            gaze.DwellDurationSec = DrawSlider("Dwell", gaze.DwellDurationSec, 0.4f, 3.5f, $"{gaze.DwellDurationSec:0.1}s");
            gaze.AngularJitterDeg = DrawSlider("Drift", gaze.AngularJitterDeg, 0.0f, 2.5f, $"{gaze.AngularJitterDeg:0.2}°");

            GUILayout.EndVertical();
        }

        private void DrawViewAndConnectionSection()
        {
            GUILayout.Label("VIEW & STUDIO", sectionStyle);
            GUILayout.BeginVertical(cardStyle);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Reset View (R)", buttonStyle, GUILayout.Height(24f)))
                onResetView?.Invoke();
            if (GUILayout.Button(fpsLookLocked ? "Unlock Look (Esc)" : "FPS Look (F)", fpsLookLocked ? buttonSelectedStyle : buttonStyle, GUILayout.Height(24f)))
                onToggleFpsLock?.Invoke();
            if (GUILayout.Button("VR (F8)", buttonStyle, GUILayout.Width(64f), GUILayout.Height(24f)))
                onToggleVr?.Invoke();
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Studio", mutedStyle, GUILayout.Width(44f));
            GUI.SetNextControlName(UrlControlName);
            string nextUrl = GUILayout.TextField(studioUrlInput, textFieldStyle, GUILayout.Height(22f));
            if (nextUrl != studioUrlInput)
            {
                studioUrlInput = nextUrl;
                gaze.StudioUrl = studioUrlInput;
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
        }

        private void DrawBottomBar()
        {
            GUI.Box(bottomBarRect, GUIContent.none, bottomBarStyle);
            string actionHint = phase == "waiting_for_gaze"
                ? (gaze.DesktopAimMode == DesktopGazeMode.CursorCone
                    ? "LMB / Space: Confirm Gaze"
                    : "Space / Enter: Confirm Gaze")
                : "Space: Stage Scene";
            string lookHint = fpsLookLocked ? "Mouse: Look (Esc unlock)" : "RMB Drag: Look · Scroll: Dolly";
            string text = $"WASD + Q/E: Move · {lookHint} · {actionHint} · M: Aim Mode · G: Rays · T: Dwell · Tab: Panel · H: HUD";
            if (!string.IsNullOrEmpty(transientNotice))
                text = $"{transientNotice}   |   {text}";

            Rect labelRect = new Rect(bottomBarRect.x + 12f, bottomBarRect.y + 2f, bottomBarRect.width - 24f, bottomBarRect.height - 4f);
            GUI.Label(labelRect, text, barLabelStyle);
        }

        private void DrawCenterCrosshair()
        {
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;
            Color prev = GUI.color;
            GUI.color = gaze.HasValidTarget
                ? new Color(0.15f, 0.96f, 1.0f, 0.9f)
                : new Color(0.85f, 0.90f, 0.96f, 0.65f);
            GUI.DrawTexture(new Rect(cx - 7f, cy - 1f, 5f, 2f), whiteTex);
            GUI.DrawTexture(new Rect(cx + 2f, cy - 1f, 5f, 2f), whiteTex);
            GUI.DrawTexture(new Rect(cx - 1f, cy - 7f, 2f, 5f), whiteTex);
            GUI.DrawTexture(new Rect(cx - 1f, cy + 2f, 2f, 5f), whiteTex);
            GUI.color = prev;
        }

        private void DrawConfidenceBar(string label, string rightText, float value, Color fillColor, Color swatchColor)
        {
            Rect r = GUILayoutUtility.GetRect(100f, 20f, GUILayout.ExpandWidth(true));
            Color prev = GUI.color;

            // Track background
            GUI.color = new Color(0.06f, 0.09f, 0.15f, 0.95f);
            GUI.DrawTexture(r, whiteTex);

            // Fill bar
            float clamped = Mathf.Clamp01(value);
            if (clamped > 0.002f)
            {
                GUI.color = fillColor;
                GUI.DrawTexture(new Rect(r.x, r.y, r.width * clamped, r.height), whiteTex);
            }

            // Object color swatch
            GUI.color = swatchColor;
            GUI.DrawTexture(new Rect(r.x + 4f, r.y + 4f, 12f, 12f), whiteTex);

            GUI.color = prev;
            GUI.Label(new Rect(r.x + 21f, r.y, r.width - 96f, r.height), label, barLabelStyle);
            GUI.Label(new Rect(r.xMax - 82f, r.y, 78f, r.height), rightText, barPctStyle);
            GUILayout.Space(3f);
        }

        private float DrawSlider(string label, float value, float min, float max, string readout)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, mutedStyle, GUILayout.Width(48f));
            float next = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.Label(readout, barPctStyle, GUILayout.Width(44f));
            GUILayout.EndHorizontal();
            return next;
        }

        private void DrawPhasePill(string p)
        {
            Color bg;
            switch (p)
            {
                case "waiting_for_gaze": bg = new Color(0.06f, 0.48f, 0.58f, 1f); break;
                case "vlm_thinking": bg = new Color(0.35f, 0.16f, 0.62f, 1f); break;
                case "planner_executing": bg = new Color(0.04f, 0.45f, 0.32f, 1f); break;
                case "finished_ok": bg = new Color(0.09f, 0.50f, 0.25f, 1f); break;
                case "finished_fail":
                case "error":
                case "stopped": bg = new Color(0.62f, 0.14f, 0.16f, 1f); break;
                default: bg = new Color(0.16f, 0.24f, 0.38f, 1f); break;
            }
            string text = (p ?? "idle").Replace('_', ' ').ToUpperInvariant();
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = bg;
            GUILayout.Label(text, pillStyle, GUILayout.Height(20f));
            GUI.backgroundColor = prev;
        }

        private void ParseSeedInput()
        {
            if (int.TryParse(seedInput.Trim(), out int parsed))
                selectedSeed = Mathf.Clamp(parsed, 0, 9999);
        }

        private void EnsureStyles()
        {
            if (stylesReady) return;
            stylesReady = true;

            whiteTex = MakeTex(Color.white);
            Texture2D panelBg = MakeTex(new Color(0.05f, 0.08f, 0.14f, 0.90f));
            Texture2D cardBg = MakeTex(new Color(0.09f, 0.13f, 0.21f, 0.92f));
            Texture2D bottomBg = MakeTex(new Color(0.05f, 0.08f, 0.14f, 0.86f));
            Texture2D btnBg = MakeTex(new Color(0.14f, 0.20f, 0.30f, 1f));
            Texture2D btnHover = MakeTex(new Color(0.20f, 0.29f, 0.42f, 1f));
            Texture2D btnSel = MakeTex(new Color(0.06f, 0.52f, 0.64f, 1f));
            Texture2D btnPrim = MakeTex(new Color(0.14f, 0.42f, 0.86f, 1f));
            Texture2D btnPrimHover = MakeTex(new Color(0.20f, 0.50f, 0.94f, 1f));
            Texture2D btnConfirm = MakeTex(new Color(0.05f, 0.60f, 0.38f, 1f));
            Texture2D btnConfirmHover = MakeTex(new Color(0.08f, 0.70f, 0.46f, 1f));
            Texture2D btnStop = MakeTex(new Color(0.76f, 0.18f, 0.18f, 1f));
            Texture2D btnStopHover = MakeTex(new Color(0.86f, 0.24f, 0.24f, 1f));
            Texture2D fieldBg = MakeTex(new Color(0.04f, 0.06f, 0.11f, 1f));

            panelStyle = new GUIStyle { normal = { background = panelBg } };
            bottomBarStyle = new GUIStyle { normal = { background = bottomBg } };
            cardStyle = new GUIStyle
            {
                normal = { background = cardBg },
                padding = new RectOffset(8, 8, 7, 7),
            };
            headerStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.32f, 0.82f, 0.98f) },
            };
            sectionStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.58f, 0.68f, 0.80f) },
            };
            labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                wordWrap = true,
                normal = { textColor = new Color(0.92f, 0.95f, 0.98f) },
            };
            mutedStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                wordWrap = true,
                normal = { textColor = new Color(0.62f, 0.70f, 0.80f) },
            };
            previewStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                wordWrap = true,
                normal = { textColor = Color.white },
            };
            pillStyle = new GUIStyle(GUI.skin.box)
            {
                fontSize = 10,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(8, 8, 2, 2),
                normal = { background = whiteTex, textColor = Color.white },
            };
            barLabelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                normal = { textColor = new Color(0.94f, 0.97f, 1.0f) },
            };
            barPctStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                normal = { textColor = new Color(0.86f, 0.94f, 1.0f) },
            };
            textFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(6, 6, 3, 3),
                normal = { background = fieldBg, textColor = Color.white },
                focused = { background = fieldBg, textColor = new Color(0.75f, 0.95f, 1.0f) },
            };
            textAreaStyle = new GUIStyle(GUI.skin.textArea)
            {
                fontSize = 12,
                wordWrap = true,
                padding = new RectOffset(6, 6, 5, 5),
                normal = { background = fieldBg, textColor = Color.white },
                focused = { background = fieldBg, textColor = new Color(0.75f, 0.95f, 1.0f) },
            };

            buttonStyle = MakeButtonStyle(btnBg, btnHover, new Color(0.90f, 0.94f, 0.98f));
            buttonSelectedStyle = MakeButtonStyle(btnSel, btnSel, Color.white);
            buttonPrimaryStyle = MakeButtonStyle(btnPrim, btnPrimHover, Color.white);
            buttonConfirmStyle = MakeButtonStyle(btnConfirm, btnConfirmHover, Color.white);
            buttonStopStyle = MakeButtonStyle(btnStop, btnStopHover, Color.white);
        }

        private GUIStyle MakeButtonStyle(Texture2D normalTex, Texture2D hoverTex, Color textColor)
        {
            return new GUIStyle(GUI.skin.button)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(6, 6, 3, 3),
                normal = { background = normalTex, textColor = textColor },
                hover = { background = hoverTex, textColor = Color.white },
                active = { background = hoverTex, textColor = Color.white },
            };
        }

        private Texture2D MakeTex(Color color)
        {
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            tex.SetPixel(0, 0, color);
            tex.Apply();
            ownedTextures.Add(tex);
            return tex;
        }

        private void OnDestroy()
        {
            for (int i = 0; i < ownedTextures.Count; i++)
            {
                if (ownedTextures[i] != null) Destroy(ownedTextures[i]);
            }
            ownedTextures.Clear();
        }
    }
}
