using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace Hitch.VR
{
    public enum DesktopGazeMode
    {
        CursorCone = 0,
        CameraCenter = 1,
    }

    /// <summary>
    /// Simulated head/cursor gaze cone for HRI intent resolution in HitchVR (VR + Desktop).
    ///
    /// Casts a deterministic quasi-Monte Carlo 2D Gaussian ray bundle (golden-angle Vogel spiral with
    /// truncated inverse-CDF polar spacing) whose angular spread widens with gaze angular velocity.
    /// Close objects subtend a large solid angle (high certainty); distant objects share the cone with
    /// neighbors and empty space (null hypothesis g_0), yielding naturally lower certainty with distance.
    /// </summary>
    public sealed class HitchGazeController : MonoBehaviour
    {
        private const float GoldenAngleRad = 2.399963229728653f;
        private const int ConeRadialSegments = 36;
        private const int ReticleSegments = 48;

        private static readonly Regex DeicticRegex = new Regex(@"\b(?:the\s+)?this\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        [Header("Studio HTTP Endpoint")]
        [SerializeField] private string studioUrl = "http://127.0.0.1:18790";
        [SerializeField] private string defaultDemoScene = "tabletop_pick";
        [SerializeField] private string defaultDemoHand = "dex3";
        [SerializeField] private int defaultDemoSeed = 7;
        [SerializeField] private string defaultTemplateInstruction =
            "Take the this from the long counter with one hand; you do not need to put it anywhere";

        [Header("Gaussian Gaze Cone Model")]
        [SerializeField, Range(7, 127)] private int rayCount = 61;
        [SerializeField, Range(1.0f, 10.0f)] private float baseSigmaDeg = 2.5f;
        [SerializeField, Range(2.0f, 18.0f)] private float maxSigmaDeg = 7.0f;
        [SerializeField] private float fastHeadDegPerSec = 90f;
        [SerializeField, Range(1.5f, 3.5f)] private float coneCutoffSigmas = 2.6f;
        [SerializeField] private float maxGazeDistance = 6.0f;
        [SerializeField, Range(0.05f, 2.0f)] private float temporalTauSec = 0.45f;
        [SerializeField, Range(0.02f, 0.8f)] private float minConfirmConfidence = 0.08f;
        [SerializeField, Range(0.0f, 3.0f)] private float angularJitterDeg = 0.0f;

        [Header("Interaction & Visuals")]
        [SerializeField] private DesktopGazeMode desktopAimMode = DesktopGazeMode.CursorCone;
        [SerializeField] private bool showConeVisual = true;
        [SerializeField] private bool showDebugRays = false;
        [SerializeField] private bool dwellEnabled = false;
        [SerializeField, Range(0.4f, 4.0f)] private float dwellDurationSec = 1.5f;
        [SerializeField] private float telemetryRateHz = 5.0f;

        // Precomputed spiral pattern
        private int builtRayCount;
        private float builtCutoffSigmas;
        private float[] raySigmaFactors;
        private float[] rayCosPhi;
        private float[] raySinPhi;
        private Vector3[] rayEndPoints;
        private string[] rayHitBodies;
        private int[] rayHitClass; // 0 = null/background, 1 = secondary interactable, 2 = top interactable

        // Per-object probability state (smoothed)
        private readonly Dictionary<string, float> instantScores = new Dictionary<string, float>();
        private readonly Dictionary<string, float> smoothedScores = new Dictionary<string, float>();
        private readonly Dictionary<string, float> instantDistWeighted = new Dictionary<string, float>();
        private readonly List<string> scoreKeysScratch = new List<string>();

        // Gaze angular velocity & optional OU drift
        private Quaternion prevGazeRot = Quaternion.identity;
        private bool hasPrevGazeRot;
        private Quaternion lastAimRot = Quaternion.identity;
        private bool hasLastAimRot;
        private float smoothedHeadVelDegPerSec;
        private Vector2 ouJitterDeg;

        // Visual objects (OverlayLayer = 29, invisible to ego camera)
        private Transform coneTransform;
        private MeshRenderer coneRenderer;
        private Material coneMaterial;
        private Mesh coneMesh;
        private LineRenderer innerReticle;
        private LineRenderer outerReticle;
        private Material reticleMaterial;
        private Mesh debugRaysMesh;
        private MeshRenderer debugRaysRenderer;
        private Material debugRaysMaterial;
        private Vector3[] debugVerts;
        private Color32[] debugColors;
        private int[] debugIndices;
        private float smoothedDisplayDist = 1.6f;

        // Dwell & Studio HTTP state
        private string lastSessionId = "";
        private string dwellBody = "";
        private float dwellElapsed;
        private float nextTelemetryAt;
        private bool telemetryInFlight;
        private bool requestInFlight;
        private string lastHttpNotice = "";
        private float lastHttpNoticeAt = -10f;

        public HitchInteractable TopTarget { get; private set; }
        public float TopConfidence { get; private set; }
        public float NullConfidence { get; private set; } = 1f;
        public float TargetDistanceM { get; private set; }
        public float CurrentSigmaDeg { get; private set; } = 2.5f;
        public float DwellProgress => dwellEnabled && dwellDurationSec > 0.05f ? Mathf.Clamp01(dwellElapsed / dwellDurationSec) : 0f;
        public bool DwellEnabled
        {
            get => dwellEnabled;
            set
            {
                if (dwellEnabled == value) return;
                dwellEnabled = value;
                dwellElapsed = 0f;
                dwellBody = "";
            }
        }
        public bool ShowDebugRays
        {
            get => showDebugRays;
            set
            {
                showDebugRays = value;
                if (debugRaysRenderer != null) debugRaysRenderer.enabled = showDebugRays;
            }
        }
        public bool ShowConeVisual
        {
            get => showConeVisual;
            set => showConeVisual = value;
        }
        public DesktopGazeMode DesktopAimMode
        {
            get => desktopAimMode;
            set => desktopAimMode = value;
        }
        public float BaseSigmaDeg
        {
            get => baseSigmaDeg;
            set => baseSigmaDeg = Mathf.Clamp(value, 0.8f, 10f);
        }
        public float MaxSigmaDeg
        {
            get => maxSigmaDeg;
            set => maxSigmaDeg = Mathf.Clamp(value, baseSigmaDeg, 20f);
        }
        public float DwellDurationSec
        {
            get => dwellDurationSec;
            set => dwellDurationSec = Mathf.Clamp(value, 0.4f, 4f);
        }
        public float AngularJitterDeg
        {
            get => angularJitterDeg;
            set => angularJitterDeg = Mathf.Clamp(value, 0f, 3f);
        }
        public string StudioUrl
        {
            get => studioUrl;
            set => studioUrl = string.IsNullOrWhiteSpace(value) ? "http://127.0.0.1:18790" : value.Trim();
        }
        public string DefaultTemplateInstruction => defaultTemplateInstruction;
        public float MinConfirmConfidence => minConfirmConfidence;
        public bool HasValidTarget => TopTarget != null && TopConfidence >= minConfirmConfidence;
        public string ActiveTemplate { get; private set; } = "";
        public string LiveResolvedInstruction { get; private set; } = "";
        public bool RequestInFlight => requestInFlight;
        public IReadOnlyDictionary<string, float> SmoothedScores => smoothedScores;

        public void Init(Camera eyeCamera)
        {
            EnsureSpiralPattern();
            BuildVisuals(eyeCamera);
        }

        public void ToggleDwell() => DwellEnabled = !dwellEnabled;

        public void ToggleDebugRays() => ShowDebugRays = !showDebugRays;

        public void ToggleDesktopAimMode()
        {
            desktopAimMode = desktopAimMode == DesktopGazeMode.CursorCone
                ? DesktopGazeMode.CameraCenter
                : DesktopGazeMode.CursorCone;
            hasPrevGazeRot = false;
        }

        public bool ConsumeHttpNotice(out string message)
        {
            if (!string.IsNullOrEmpty(lastHttpNotice) && Time.unscaledTime - lastHttpNoticeAt < 0.25f)
            {
                message = lastHttpNotice;
                lastHttpNotice = "";
                return true;
            }
            message = "";
            return false;
        }

        public static bool HasDeicticThis(string text) =>
            !string.IsNullOrEmpty(text) && DeicticRegex.IsMatch(text);

        public static string ResolveDeictic(string template, string label)
        {
            if (string.IsNullOrEmpty(template)) return "";
            if (!HasDeicticThis(template)) return template;
            string replacement = string.IsNullOrEmpty(label) ? "[look at an object]" : $"the {label}";
            return DeicticRegex.Replace(template, match =>
            {
                if (match.Index == 0 && replacement.Length > 1)
                    return char.ToUpperInvariant(replacement[0]) + replacement.Substring(1);
                return replacement;
            }, 1);
        }

        public void ResetState()
        {
            instantScores.Clear();
            smoothedScores.Clear();
            instantDistWeighted.Clear();
            TopTarget = null;
            TopConfidence = 0f;
            NullConfidence = 1f;
            TargetDistanceM = 0f;
            dwellBody = "";
            dwellElapsed = 0f;
        }

        public void TickGaze(
            Camera eye,
            HitchSceneBuilder sceneBuilder,
            string phase,
            string lockedBody,
            bool confirmOrStagePressed,
            bool vrMode = false,
            bool pointerOverUi = false)
        {
            if (eye == null || sceneBuilder == null) return;
            EnsureSpiralPattern();

            string currentSession = sceneBuilder.SessionId ?? "";
            if (currentSession != lastSessionId)
            {
                lastSessionId = currentSession;
                ResetState();
            }

            float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.1f);
            Vector3 origin = eye.transform.position;

            bool useCursorAim = !vrMode && desktopAimMode == DesktopGazeMode.CursorCone && Cursor.lockState != CursorLockMode.Locked;
            bool freezeAim = useCursorAim && pointerOverUi;

            Quaternion aimRot = eye.transform.rotation;
            if (useCursorAim)
            {
                if (freezeAim && hasLastAimRot)
                {
                    aimRot = lastAimRot;
                }
                else
                {
                    Vector3 mouse = Input.mousePosition;
                    bool inViewport = mouse.x >= 0f && mouse.x <= Screen.width && mouse.y >= 0f && mouse.y <= Screen.height;
                    if (inViewport)
                    {
                        Ray cursorRay = eye.ScreenPointToRay(mouse);
                        if (cursorRay.direction.sqrMagnitude > 1e-6f)
                            aimRot = Quaternion.LookRotation(cursorRay.direction.normalized, eye.transform.up);
                    }
                    else if (hasLastAimRot)
                    {
                        aimRot = lastAimRot;
                    }
                    lastAimRot = aimRot;
                    hasLastAimRot = true;
                }
            }
            else
            {
                lastAimRot = aimRot;
                hasLastAimRot = true;
            }

            // 1) Velocity-adaptive sigma(omega): fast cursor/head movement widens cone, fixating tightens cone.
            if (hasPrevGazeRot)
            {
                float angVel = freezeAim ? 0f : Quaternion.Angle(prevGazeRot, aimRot) / dt;
                float velAlpha = 1f - Mathf.Exp(-dt / 0.12f);
                smoothedHeadVelDegPerSec = Mathf.Lerp(smoothedHeadVelDegPerSec, angVel, velAlpha);
            }
            prevGazeRot = aimRot;
            hasPrevGazeRot = true;

            float speedFactor = Mathf.Clamp01(smoothedHeadVelDegPerSec / Mathf.Max(10f, fastHeadDegPerSec));
            CurrentSigmaDeg = Mathf.Lerp(baseSigmaDeg, Mathf.Max(baseSigmaDeg, maxSigmaDeg), speedFactor);

            // Optional temporally correlated Ornstein-Uhlenbeck drift (zero by default)
            Quaternion gazeRot = aimRot;
            if (angularJitterDeg > 0.001f && !freezeAim)
            {
                float decay = Mathf.Exp(-dt / 0.35f);
                float noiseScale = angularJitterDeg * Mathf.Sqrt(Mathf.Max(0f, 1f - decay * decay));
                ouJitterDeg.x = ouJitterDeg.x * decay + SampleStandardNormal() * noiseScale;
                ouJitterDeg.y = ouJitterDeg.y * decay + SampleStandardNormal() * noiseScale;
                ouJitterDeg = Vector2.ClampMagnitude(ouJitterDeg, angularJitterDeg * 2.5f);
                gazeRot = aimRot * Quaternion.Euler(ouJitterDeg.y, ouJitterDeg.x, 0f);
            }

            // 2) Cast deterministic truncated-Gaussian cone of rays against static geometry + interactables.
            // While pointer hovers over desktop UI in CursorCone mode, freeze scores so clicking "Confirm Gaze" keeps the target.
            var interactables = sceneBuilder.Interactables;
            bool hasScene = sceneBuilder.HasScene;
            float centerHitDist = smoothedDisplayDist;
            bool centerHitFound = false;

            if (!freezeAim)
            {
                instantScores.Clear();
                instantDistWeighted.Clear();

                int rayMask = (1 << 0) | (1 << HitchSceneBuilder.InteractableLayer);
                float sigmaRad = CurrentSigmaDeg * Mathf.Deg2Rad;
                float rayWeight = 1f / builtRayCount;
                float instantNull = 0f;
                centerHitDist = maxGazeDistance;

                if (hasScene)
                {
                    for (int i = 0; i < builtRayCount; i++)
                    {
                        float theta = sigmaRad * raySigmaFactors[i];
                        float sinT = Mathf.Sin(theta);
                        float cosT = Mathf.Cos(theta);
                        Vector3 localDir = new Vector3(sinT * rayCosPhi[i], sinT * raySinPhi[i], cosT);
                        Vector3 worldDir = gazeRot * localDir;

                        if (Physics.Raycast(origin, worldDir, out RaycastHit hit, maxGazeDistance, rayMask, QueryTriggerInteraction.Ignore))
                        {
                            rayEndPoints[i] = hit.point;
                            if (i == 0)
                            {
                                centerHitDist = hit.distance;
                                centerHitFound = true;
                            }

                            var target = hit.collider.GetComponentInParent<HitchInteractable>();
                            if (target != null && !string.IsNullOrEmpty(target.BodyName))
                            {
                                instantScores.TryGetValue(target.BodyName, out float curW);
                                instantScores[target.BodyName] = curW + rayWeight;
                                instantDistWeighted.TryGetValue(target.BodyName, out float curD);
                                instantDistWeighted[target.BodyName] = curD + rayWeight * hit.distance;
                                rayHitBodies[i] = target.BodyName;
                                rayHitClass[i] = 1;
                            }
                            else
                            {
                                instantNull += rayWeight;
                                rayHitBodies[i] = null;
                                rayHitClass[i] = 0;
                            }
                        }
                        else
                        {
                            rayEndPoints[i] = origin + worldDir * maxGazeDistance;
                            instantNull += rayWeight;
                            rayHitBodies[i] = null;
                            rayHitClass[i] = 0;
                        }
                    }
                }
                else
                {
                    instantNull = 1f;
                }

                // 3) Short-memory exponential smoothing over per-object weights + null hypothesis g_0.
                float emaAlpha = 1f - Mathf.Exp(-dt / Mathf.Max(0.05f, temporalTauSec));
                for (int i = 0; i < interactables.Count; i++)
                {
                    string key = interactables[i].BodyName;
                    if (!smoothedScores.ContainsKey(key))
                        smoothedScores[key] = 0f;
                }

                scoreKeysScratch.Clear();
                foreach (var k in smoothedScores.Keys)
                    scoreKeysScratch.Add(k);

                float sumSmoothed = 0f;
                for (int i = 0; i < scoreKeysScratch.Count; i++)
                {
                    string key = scoreKeysScratch[i];
                    instantScores.TryGetValue(key, out float inst);
                    float next = Mathf.Lerp(smoothedScores[key], inst, emaAlpha);
                    smoothedScores[key] = next;
                    sumSmoothed += next;
                }
                NullConfidence = Mathf.Lerp(NullConfidence, instantNull, emaAlpha);
                float totalMass = sumSmoothed + NullConfidence;
                if (totalMass > 1e-5f)
                {
                    for (int i = 0; i < scoreKeysScratch.Count; i++)
                        smoothedScores[scoreKeysScratch[i]] /= totalMass;
                    NullConfidence /= totalMass;
                }
                else
                {
                    NullConfidence = 1f;
                }

                // 4) Resolve top gazed interactable + distance.
                HitchInteractable best = null;
                float bestScore = 0f;
                for (int i = 0; i < interactables.Count; i++)
                {
                    var item = interactables[i];
                    if (item == null) continue;
                    if (smoothedScores.TryGetValue(item.BodyName, out float s) && s > bestScore)
                    {
                        bestScore = s;
                        best = item;
                    }
                }

                TopTarget = best;
                TopConfidence = bestScore;
                if (best != null && instantScores.TryGetValue(best.BodyName, out float bw) && bw > 1e-5f &&
                    instantDistWeighted.TryGetValue(best.BodyName, out float bd))
                {
                    TargetDistanceM = bd / bw;
                }
                else if (best != null)
                {
                    TargetDistanceM = Vector3.Distance(origin, best.transform.position);
                }
                else
                {
                    TargetDistanceM = centerHitFound ? centerHitDist : 0f;
                }

                // Upgrade debug ray class for rays hitting the winning target
                if (hasScene && showDebugRays && TopTarget != null)
                {
                    string winBody = TopTarget.BodyName;
                    for (int i = 0; i < builtRayCount; i++)
                    {
                        if (rayHitClass[i] == 1 && rayHitBodies[i] == winBody)
                            rayHitClass[i] = 2;
                    }
                }
            }

            ActiveTemplate = !string.IsNullOrEmpty(sceneBuilder.InstructionTemplate)
                ? sceneBuilder.InstructionTemplate
                : defaultTemplateInstruction;
            LiveResolvedInstruction = ResolveDeictic(ActiveTemplate, HasValidTarget ? TopTarget.Label : "");

            // 5) Dwell auto-confirmation & explicit button confirm / seed 7 staging.
            bool waitingForGaze = phase == "waiting_for_gaze";
            bool canStage = !hasScene || phase == "idle" || phase == "disconnected" ||
                            phase == "finished_ok" || phase == "finished_fail" ||
                            phase == "stopped" || phase == "error";

            if (waitingForGaze && dwellEnabled && !requestInFlight && !freezeAim)
            {
                if (HasValidTarget)
                {
                    if (dwellBody == TopTarget.BodyName)
                    {
                        dwellElapsed += dt;
                        if (dwellElapsed >= dwellDurationSec)
                        {
                            dwellElapsed = 0f;
                            ConfirmCurrentGaze();
                        }
                    }
                    else
                    {
                        dwellBody = TopTarget.BodyName;
                        dwellElapsed = 0f;
                    }
                }
                else
                {
                    dwellBody = "";
                    dwellElapsed = 0f;
                }
            }
            else if (!freezeAim)
            {
                dwellBody = "";
                dwellElapsed = 0f;
            }

            if (confirmOrStagePressed && !requestInFlight)
            {
                if (waitingForGaze)
                {
                    if (HasValidTarget)
                    {
                        ConfirmCurrentGaze();
                    }
                    else
                    {
                        SetNotice("Look at an object until certainty rises above 8%, then confirm.");
                    }
                }
                else if (canStage)
                {
                    StageSeed7Demo();
                }
            }

            // 6) Update 3D visuals (cone, reticle, object highlights, optional debug rays).
            if (!freezeAim)
            {
                float rawDisplayDist = HasValidTarget
                    ? TargetDistanceM
                    : (centerHitFound ? centerHitDist : Mathf.Min(3.2f, maxGazeDistance));
                rawDisplayDist = Mathf.Clamp(rawDisplayDist, 0.35f, maxGazeDistance);
                smoothedDisplayDist = Mathf.Lerp(smoothedDisplayDist, rawDisplayDist, 1f - Mathf.Exp(-dt / 0.08f));
            }

            UpdateVisuals(eye, gazeRot, hasScene, waitingForGaze, lockedBody, interactables);

            // 7) Throttled live gaze telemetry to Web Studio (:18790/api/gaze).
            if (hasScene && !telemetryInFlight && Time.unscaledTime >= nextTelemetryAt)
            {
                nextTelemetryAt = Time.unscaledTime + (1f / Mathf.Max(1f, telemetryRateHz));
                StartCoroutine(PostLiveGazeTelemetry());
            }
        }

        public void StartEpisode(string sceneName, string handMode, int seed, string customInstruction, bool pausedMode, bool waitForGaze)
        {
            if (requestInFlight) return;
            string cleanScene = string.IsNullOrWhiteSpace(sceneName) ? defaultDemoScene : sceneName.Trim();
            string cleanHand = string.IsNullOrWhiteSpace(handMode) ? defaultDemoHand : handMode.Trim();
            string cleanInst = customInstruction ?? "";
            bool stageForGaze = waitForGaze || HasDeicticThis(cleanInst);

            var payload = new JObject
            {
                ["scene"] = cleanScene,
                ["hand"] = cleanHand,
                ["seed"] = Mathf.Max(0, seed),
                ["custom_instruction"] = cleanInst,
                ["paused_mode"] = pausedMode,
                ["wait_for_gaze"] = stageForGaze,
            };
            string pending = stageForGaze
                ? $"Staging {cleanScene} (seed {seed}) for gaze selection..."
                : $"Launching {cleanScene} (seed {seed})...";
            string ok = stageForGaze
                ? $"Staged {cleanScene} seed {seed} — aim at an object and confirm."
                : $"Started {cleanScene} seed {seed}.";
            SetNotice(pending);
            StartCoroutine(PostStudioCommand("/api/start", payload, ok));
        }

        public void StopEpisode()
        {
            if (requestInFlight) return;
            SetNotice("Stopping active episode...");
            StartCoroutine(PostStudioCommand("/api/stop", new JObject(), "Episode stop requested."));
        }

        public void StageSeed7Demo() =>
            StartEpisode(defaultDemoScene, defaultDemoHand, defaultDemoSeed, defaultTemplateInstruction, true, true);

        public void ConfirmCurrentGaze()
        {
            if (requestInFlight || TopTarget == null) return;
            string resolved = ResolveDeictic(ActiveTemplate, TopTarget.Label);
            var payload = new JObject
            {
                ["body"] = TopTarget.BodyName,
                ["label"] = TopTarget.Label,
                ["confidence"] = Math.Round(TopConfidence, 4),
                ["distance_m"] = Math.Round(TargetDistanceM, 3),
                ["resolved_instruction"] = resolved,
            };
            SetNotice($"Confirmed gaze: {TopTarget.Label} ({Mathf.RoundToInt(TopConfidence * 100f)}%)");
            StartCoroutine(PostStudioCommand("/api/gaze/confirm", payload, $"Gaze locked: {TopTarget.Label} — robot starting!"));
        }

        public string BuildGazeHudSummary(string phase, string lockedLabel)
        {
            string dwellTag = dwellEnabled ? $"Dwell ON ({dwellDurationSec:0.0}s)" : "Dwell OFF";
            if (!string.IsNullOrEmpty(lockedLabel) && phase != "waiting_for_gaze" && phase != "idle")
            {
                return $"Locked Gaze: {lockedLabel}  ·  Cone σ={CurrentSigmaDeg:0.0}°  ·  {dwellTag}";
            }
            string previewText = LiveResolvedInstruction.Length > 74
                ? LiveResolvedInstruction.Substring(0, 73) + "…"
                : LiveResolvedInstruction;
            if (HasValidTarget)
            {
                int pct = Mathf.RoundToInt(TopConfidence * 100f);
                int nullPct = Mathf.RoundToInt(NullConfidence * 100f);
                string dwellBar = dwellEnabled && DwellProgress > 0.01f ? $"  [Lock {Mathf.RoundToInt(DwellProgress * 100f)}%]" : "";
                string line1 = $"Gaze: {TopTarget.Label} ({pct}% @ {TargetDistanceM:0.2}m)  ·  Null {nullPct}%  ·  σ={CurrentSigmaDeg:0.1}°{dwellBar}";
                if (phase == "waiting_for_gaze")
                    return $"{line1}\nPreview: \"{previewText}\"";
                return line1;
            }
            else
            {
                int nullPct = Mathf.RoundToInt(NullConfidence * 100f);
                string line1 = $"Gaze: none (Null {nullPct}%)  ·  σ={CurrentSigmaDeg:0.1}°  ·  {dwellTag}";
                if (phase == "waiting_for_gaze")
                    return $"{line1}\nPreview: \"{previewText}\"";
                return line1;
            }
        }

        private void EnsureSpiralPattern()
        {
            int n = Mathf.Clamp(rayCount, 7, 127);
            float cutoff = Mathf.Clamp(coneCutoffSigmas, 1.5f, 3.5f);
            if (builtRayCount == n && Mathf.Approximately(builtCutoffSigmas, cutoff) && raySigmaFactors != null)
                return;

            builtRayCount = n;
            builtCutoffSigmas = cutoff;
            raySigmaFactors = new float[n];
            rayCosPhi = new float[n];
            raySinPhi = new float[n];
            rayEndPoints = new Vector3[n];
            rayHitBodies = new string[n];
            rayHitClass = new int[n];

            // Truncated 2D Gaussian inverse-CDF radial mapping on golden-angle Vogel spiral.
            // Ray 0 sits closest to center; every ray carries equal probability mass 1/N.
            float cdfMax = 1f - Mathf.Exp(-0.5f * cutoff * cutoff);
            for (int i = 0; i < n; i++)
            {
                float u = ((i + 0.5f) / n) * cdfMax;
                float rSigma = i == 0 ? 0f : Mathf.Sqrt(-2f * Mathf.Log(Mathf.Max(1e-6f, 1f - u)));
                float phi = i * GoldenAngleRad;
                raySigmaFactors[i] = Mathf.Min(cutoff, rSigma);
                rayCosPhi[i] = Mathf.Cos(phi);
                raySinPhi[i] = Mathf.Sin(phi);
            }

            if (debugRaysMesh != null)
                AllocateDebugRayBuffers(n);
        }

        private void BuildVisuals(Camera eyeCamera)
        {
            // 1) Translucent 3D gaze cone parented to eye camera
            coneMesh = CreateUnitConeMesh(ConeRadialSegments);
            Shader coneShader = Resources.Load<Shader>("HitchGazeCone");
            coneMaterial = coneShader != null
                ? new Material(coneShader)
                : new Material(Shader.Find("Sprites/Default"));
            coneMaterial.color = new Color(0.14f, 0.85f, 1.0f, 0.14f);

            var coneGo = new GameObject("HitchGazeCone");
            coneGo.layer = HitchSceneBuilder.OverlayLayer;
            coneGo.transform.SetParent(eyeCamera.transform, false);
            coneGo.AddComponent<MeshFilter>().sharedMesh = coneMesh;
            coneRenderer = coneGo.AddComponent<MeshRenderer>();
            coneRenderer.sharedMaterial = coneMaterial;
            coneRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            coneRenderer.receiveShadows = false;
            coneTransform = coneGo.transform;

            // 2) Inner (1-sigma) and outer (2-sigma) projected gaze rings
            reticleMaterial = new Material(Shader.Find("Sprites/Default"));
            innerReticle = CreateReticleRing("GazeReticleInner", 0.0042f);
            outerReticle = CreateReticleRing("GazeReticleOuter", 0.0028f);

            // 3) Single-draw-call toggleable debug ray mesh
            debugRaysMesh = new Mesh { name = "HitchGazeDebugRays" };
            debugRaysMesh.MarkDynamic();
            AllocateDebugRayBuffers(builtRayCount);
            debugRaysMaterial = new Material(Shader.Find("Sprites/Default"));

            var raysGo = new GameObject("HitchGazeDebugRays");
            raysGo.layer = HitchSceneBuilder.OverlayLayer;
            raysGo.AddComponent<MeshFilter>().sharedMesh = debugRaysMesh;
            debugRaysRenderer = raysGo.AddComponent<MeshRenderer>();
            debugRaysRenderer.sharedMaterial = debugRaysMaterial;
            debugRaysRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            debugRaysRenderer.receiveShadows = false;
            debugRaysRenderer.enabled = showDebugRays;
        }

        private LineRenderer CreateReticleRing(string name, float width)
        {
            var go = new GameObject(name);
            go.layer = HitchSceneBuilder.OverlayLayer;
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.loop = true;
            lr.positionCount = ReticleSegments;
            lr.widthMultiplier = width;
            lr.sharedMaterial = reticleMaterial;
            lr.enabled = false;
            return lr;
        }

        private void AllocateDebugRayBuffers(int n)
        {
            debugVerts = new Vector3[n * 2];
            debugColors = new Color32[n * 2];
            debugIndices = new int[n * 2];
            for (int i = 0; i < n * 2; i++)
                debugIndices[i] = i;
            debugRaysMesh.Clear();
            debugRaysMesh.vertices = debugVerts;
            debugRaysMesh.colors32 = debugColors;
            debugRaysMesh.SetIndices(debugIndices, MeshTopology.Lines, 0);
        }

        private void UpdateVisuals(
            Camera eye,
            Quaternion gazeRot,
            bool hasScene,
            bool waitingForGaze,
            string lockedBody,
            IReadOnlyList<HitchInteractable> interactables)
        {
            bool visible = hasScene && showConeVisual;
            bool isLockedPhase = !string.IsNullOrEmpty(lockedBody) && !waitingForGaze;

            if (coneRenderer != null)
            {
                coneRenderer.enabled = visible;
                if (visible)
                {
                    float cutoffRad = (CurrentSigmaDeg * coneCutoffSigmas) * Mathf.Deg2Rad;
                    float farRadius = smoothedDisplayDist * Mathf.Tan(cutoffRad);
                    coneTransform.localRotation = Quaternion.Inverse(eye.transform.rotation) * gazeRot;
                    coneTransform.localScale = new Vector3(farRadius, farRadius, smoothedDisplayDist);

                    Color coneColor;
                    if (isLockedPhase)
                        coneColor = new Color(0.18f, 0.95f, 0.52f, 0.08f);
                    else if (HasValidTarget)
                        coneColor = Color.Lerp(
                            new Color(1.0f, 0.68f, 0.16f, 0.13f),
                            new Color(0.10f, 0.92f, 1.0f, 0.17f),
                            Mathf.Clamp01(TopConfidence * 1.4f));
                    else
                        coneColor = new Color(0.62f, 0.74f, 0.88f, 0.09f);

                    coneMaterial.color = coneColor;
                }
            }

            // Projected 1-sigma and 2-sigma reticle rings
            if (innerReticle != null && outerReticle != null)
            {
                innerReticle.enabled = visible;
                outerReticle.enabled = visible;
                if (visible)
                {
                    Vector3 axis = gazeRot * Vector3.forward;
                    Vector3 center = eye.transform.position + axis * (smoothedDisplayDist - 0.015f);
                    float r1 = smoothedDisplayDist * Mathf.Tan(CurrentSigmaDeg * Mathf.Deg2Rad);
                    float r2 = smoothedDisplayDist * Mathf.Tan(2f * CurrentSigmaDeg * Mathf.Deg2Rad);

                    Color c1 = HasValidTarget
                        ? Color.Lerp(new Color(1f, 0.7f, 0.2f, 0.85f), new Color(0.12f, 0.95f, 1f, 0.92f), Mathf.Clamp01(TopConfidence * 1.4f))
                        : new Color(0.75f, 0.82f, 0.92f, 0.48f);
                    Color c2 = new Color(c1.r, c1.g, c1.b, c1.a * 0.35f);

                    innerReticle.startColor = innerReticle.endColor = c1;
                    outerReticle.startColor = outerReticle.endColor = c2;
                    UpdateReticleLoop(innerReticle, center, gazeRot, r1);
                    UpdateReticleLoop(outerReticle, center, gazeRot, r2);
                }
            }

            // Per-object highlights & dwell arcs
            for (int i = 0; i < interactables.Count; i++)
            {
                var item = interactables[i];
                if (item == null) continue;
                smoothedScores.TryGetValue(item.BodyName, out float conf);
                bool isTop = TopTarget == item && HasValidTarget;
                bool isLocked = !string.IsNullOrEmpty(lockedBody) && item.BodyName == lockedBody && !waitingForGaze;
                float dwell = isTop && waitingForGaze ? DwellProgress : 0f;
                item.SetGazeFocus(eye, conf, isTop, isLocked, dwell);
            }

            // Optional debug ray bundle
            if (debugRaysRenderer != null)
            {
                debugRaysRenderer.enabled = hasScene && showDebugRays;
                if (debugRaysRenderer.enabled && debugVerts != null && debugVerts.Length == builtRayCount * 2)
                {
                    Vector3 start = eye.transform.position + (gazeRot * Vector3.forward) * 0.25f;
                    var topCol = new Color32(30, 245, 255, 210);
                    var secCol = new Color32(255, 190, 50, 180);
                    var missCol = new Color32(150, 165, 185, 55);

                    for (int i = 0; i < builtRayCount; i++)
                    {
                        int v = i * 2;
                        debugVerts[v] = start;
                        debugVerts[v + 1] = rayEndPoints[i];
                        Color32 c = rayHitClass[i] == 2 ? topCol : (rayHitClass[i] == 1 ? secCol : missCol);
                        debugColors[v] = new Color32(c.r, c.g, c.b, (byte)(c.a / 3));
                        debugColors[v + 1] = c;
                    }
                    debugRaysMesh.vertices = debugVerts;
                    debugRaysMesh.colors32 = debugColors;
                    debugRaysMesh.RecalculateBounds();
                }
            }
        }

        private static void UpdateReticleLoop(LineRenderer lr, Vector3 center, Quaternion rot, float radius)
        {
            for (int i = 0; i < ReticleSegments; i++)
            {
                float a = (Mathf.PI * 2f * i) / ReticleSegments;
                Vector3 local = new Vector3(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius, 0f);
                lr.SetPosition(i, center + rot * local);
            }
        }

        private static Mesh CreateUnitConeMesh(int segments)
        {
            var mesh = new Mesh { name = "HitchUnitGazeCone" };
            var verts = new Vector3[(segments + 1) * 2];
            var normals = new Vector3[(segments + 1) * 2];
            var uvs = new Vector2[(segments + 1) * 2];
            var tris = new int[segments * 6];

            for (int i = 0; i <= segments; i++)
            {
                float u = i / (float)segments;
                float a = u * Mathf.PI * 2f;
                float c = Mathf.Cos(a);
                float s = Mathf.Sin(a);
                Vector3 n = new Vector3(c, s, -0.35f).normalized;

                int tip = i * 2;
                int rim = tip + 1;
                verts[tip] = Vector3.zero;
                verts[rim] = new Vector3(c, s, 1f);
                normals[tip] = n;
                normals[rim] = n;
                uvs[tip] = new Vector2(u, 0f);
                uvs[rim] = new Vector2(u, 1f);

                if (i < segments)
                {
                    int t = i * 6;
                    tris[t] = tip;
                    tris[t + 1] = rim;
                    tris[t + 2] = rim + 2;
                    tris[t + 3] = tip;
                    tris[t + 4] = rim + 2;
                    tris[t + 5] = tip + 2;
                }
            }

            mesh.vertices = verts;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private IEnumerator PostLiveGazeTelemetry()
        {
            telemetryInFlight = true;
            var dist = new JObject();
            foreach (var kv in smoothedScores)
                dist[kv.Key] = Math.Round(kv.Value, 4);
            dist["_null"] = Math.Round(NullConfidence, 4);

            var payload = new JObject
            {
                ["body"] = HasValidTarget ? TopTarget.BodyName : "",
                ["label"] = HasValidTarget ? TopTarget.Label : "",
                ["confidence"] = Math.Round(TopConfidence, 4),
                ["null_confidence"] = Math.Round(NullConfidence, 4),
                ["distance_m"] = Math.Round(TargetDistanceM, 3),
                ["sigma_deg"] = Math.Round(CurrentSigmaDeg, 2),
                ["resolved_instruction"] = HasValidTarget ? LiveResolvedInstruction : "",
                ["distribution"] = dist,
            };

            string url = studioUrl.TrimEnd('/') + "/api/gaze";
            using (var req = BuildJsonPost(url, payload.ToString(Newtonsoft.Json.Formatting.None), 2))
            {
                yield return req.SendWebRequest();
            }
            telemetryInFlight = false;
        }

        private IEnumerator PostStudioCommand(string path, JObject payload, string okNotice)
        {
            requestInFlight = true;
            string url = studioUrl.TrimEnd('/') + path;
            using (var req = BuildJsonPost(url, payload.ToString(Newtonsoft.Json.Formatting.None), 6))
            {
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success)
                {
                    SetNotice(okNotice);
                }
                else
                {
                    string err = req.downloadHandler?.text;
                    if (!string.IsNullOrEmpty(err))
                    {
                        try
                        {
                            var jo = JObject.Parse(err);
                            err = (string)jo["error"] ?? err;
                        }
                        catch { }
                    }
                    SetNotice($"Studio {path} failed: {err ?? req.error}");
                }
            }
            requestInFlight = false;
        }

        private static UnityWebRequest BuildJsonPost(string url, string json, int timeoutSec)
        {
            var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            req.uploadHandler = new UploadHandlerRaw(bytes);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = timeoutSec;
            return req;
        }

        private void SetNotice(string msg)
        {
            lastHttpNotice = msg;
            lastHttpNoticeAt = Time.unscaledTime;
        }

        private static float SampleStandardNormal()
        {
            float u1 = Mathf.Max(1e-6f, UnityEngine.Random.value);
            float u2 = UnityEngine.Random.value;
            return Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
        }

        private void OnDestroy()
        {
            if (coneTransform != null) Destroy(coneTransform.gameObject);
            if (innerReticle != null) Destroy(innerReticle.gameObject);
            if (outerReticle != null) Destroy(outerReticle.gameObject);
            if (debugRaysRenderer != null) Destroy(debugRaysRenderer.gameObject);
            if (coneMesh != null) Destroy(coneMesh);
            if (debugRaysMesh != null) Destroy(debugRaysMesh);
            if (coneMaterial != null) Destroy(coneMaterial);
            if (reticleMaterial != null) Destroy(reticleMaterial);
            if (debugRaysMaterial != null) Destroy(debugRaysMaterial);
        }
    }
}
