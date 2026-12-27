using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.UI;
using UnityEngine.XR;
using UnityEngine.XR.Management;
using TouchController = UnityEngine.XR.OpenXR.Features.Interactions.OculusTouchControllerProfile.OculusTouchController;

namespace Hitch.VR
{
    /// <summary>
    /// On-demand OpenXR PC VR headset rig with horizontal locomotion and stereo WorldSpace HUD.
    /// Modeled on Robot_serverside's GazeHeadset.cs, simplified for left-controller-only ergonomics.
    /// </summary>
    public sealed class HitchVrHeadset : IDisposable
    {
        public static bool Requested => Array.Exists(Environment.GetCommandLineArgs(), a => a == "-hitchVR");
        public static TouchController Left => XRController.leftHand as TouchController;
        public static TouchController Right => XRController.rightHand as TouchController;

        private readonly Camera camera;
        private readonly XRManagerSettings manager;
        private readonly bool ownsLoader;
        private readonly Canvas hud;
        private readonly Material overlay;
        private readonly Text label;
        private readonly bool previousMSAA;
        private readonly bool previousForceTexture;

        private Vector3 origin;
        private Vector3 reference;
        private Quaternion yaw;
        private bool recenter;

        public static HitchVrHeadset Start(Camera camera)
        {
            var manager = XRGeneralSettings.Instance?.Manager;
            if (!manager) return null;
            bool ownsLoader = !manager.activeLoader;
            if (ownsLoader)
            {
                manager.InitializeLoaderSync();
                if (!manager.activeLoader) return null;
                manager.StartSubsystems();
            }
            return new HitchVrHeadset(camera, manager, ownsLoader);
        }

        private HitchVrHeadset(Camera camera, XRManagerSettings manager, bool ownsLoader)
        {
            this.camera = camera;
            this.manager = manager;
            this.ownsLoader = ownsLoader;
            previousMSAA = camera.allowMSAA;
            previousForceTexture = camera.forceIntoRenderTexture;
            camera.allowMSAA = false;
            camera.forceIntoRenderTexture = true;
            Place(camera.transform.position, camera.transform.rotation);

            var hudShader = Resources.Load<Shader>("HitchHud");
            overlay = hudShader != null ? new Material(hudShader) : new Material(Shader.Find("Sprites/Default"));

            var hudGo = new GameObject("HitchVrHud", typeof(Canvas));
            hudGo.layer = HitchSceneBuilder.OverlayLayer;
            hud = hudGo.GetComponent<Canvas>();
            hud.renderMode = RenderMode.WorldSpace;
            hud.worldCamera = camera;
            hud.transform.SetParent(camera.transform, false);
            hud.transform.localPosition = Vector3.forward * 1.45f;
            hud.transform.localScale = Vector3.one * 0.001f;
            ((RectTransform)hud.transform).sizeDelta = new Vector2(1200f, 960f);

            var bg = CreateElement<Image>("Background", -275f, 1080f, 164f);
            bg.color = new Color(0.02f, 0.035f, 0.055f, 0.88f);

            label = CreateElement<Text>("Status", -275f, 1040f, 152f);
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 26;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;

            Application.onBeforeRender += RefreshPose;
        }

        private T CreateElement<T>(string name, float y, float w, float h) where T : Graphic
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = HitchSceneBuilder.OverlayLayer;
            var item = go.AddComponent<T>();
            item.material = overlay;
            item.rectTransform.SetParent(hud.transform, false);
            item.rectTransform.sizeDelta = new Vector2(w, h);
            item.rectTransform.anchoredPosition = new Vector2(0f, y);
            item.raycastTarget = false;
            return item;
        }

        public void Place(Vector3 position, Quaternion rotation)
        {
            origin = position;
            yaw = Quaternion.Euler(0f, rotation.eulerAngles.y, 0f);
            recenter = true;
            RefreshPose();
        }

        private void RefreshPose() => TryUpdatePose();

        public bool TryUpdatePose()
        {
            var hmd = InputSystem.GetDevice<XRHMD>();
            const InputTrackingState required = InputTrackingState.Position | InputTrackingState.Rotation;
            if (hmd == null || !hmd.isTracked.isPressed ||
                ((InputTrackingState)hmd.trackingState.ReadValue() & required) != required)
                return false;

            Vector3 pos = hmd.centerEyePosition.ReadValue();
            Quaternion rot = hmd.centerEyeRotation.ReadValue();
            if (recenter)
            {
                reference = pos;
                yaw *= Quaternion.Euler(0f, -rot.eulerAngles.y, 0f);
                recenter = false;
            }
            camera.transform.SetPositionAndRotation(origin + yaw * (pos - reference), yaw * rot);
            return true;
        }

        public void MoveHorizontal(Vector3 delta)
        {
            origin += new Vector3(delta.x, 0f, delta.z);
            RefreshPose();
        }

        public bool TryAim(bool left, out Ray ray)
        {
            ray = default;
            var hand = left ? Left : Right;
            if (recenter || hand == null || !hand.isTracked.isPressed) return false;
            Quaternion q = hand.pointerRotation.ReadValue();
            if (Quaternion.Dot(q, q) < 0.5f) return false;
            Vector3 p = origin + yaw * (hand.pointerPosition.ReadValue() - reference);
            ray = new Ray(p, yaw * q * Vector3.forward);
            return true;
        }

        public void SetHudVisible(bool visible)
        {
            if (hud != null) hud.enabled = visible;
        }

        public void Display(string text)
        {
            if (label != null) label.text = text;
        }

        public void Dispose()
        {
            Application.onBeforeRender -= RefreshPose;
            if (camera != null)
            {
                camera.allowMSAA = previousMSAA;
                camera.forceIntoRenderTexture = previousForceTexture;
            }
            if (hud != null) UnityEngine.Object.Destroy(hud.gameObject);
            if (overlay != null) UnityEngine.Object.Destroy(overlay);
            if (ownsLoader && manager != null && manager.activeLoader != null)
                manager.DeinitializeLoader();
        }
    }
}
