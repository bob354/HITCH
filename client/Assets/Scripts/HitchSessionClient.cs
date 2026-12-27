using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UIElements;

[RequireComponent(typeof(UIDocument))]
public sealed class HitchSessionClient : MonoBehaviour
{
    [SerializeField] private string sessionUrl = "http://127.0.0.1:18800";

    private Button refresh;
    private Label connection;
    private Label session;
    private Label cameraMessage;
    private VisualElement cameraView;
    private Texture2D snapshot;

    [Serializable]
    private sealed class Reply<T>
    {
        public bool ok;
        public T result;
        public ServerError error;
    }

    [Serializable]
    private sealed class ServerError
    {
        public string message;
    }

    [Serializable]
    private sealed class Health
    {
        public string session_id;
    }

    [Serializable]
    private sealed class Status
    {
        public string robot;
        public string state;
    }

    [Serializable]
    private sealed class Observation
    {
        public string[] images;
        public string vision_error;
    }

    private void Start()
    {
        var root = GetComponent<UIDocument>().rootVisualElement;
        refresh = root.Q<Button>("refresh");
        connection = root.Q<Label>("connection");
        session = root.Q<Label>("session");
        cameraMessage = root.Q<Label>("camera-message");
        cameraView = root.Q("camera");
        cameraMessage.enableRichText = false;
        session.enableRichText = false;
        root.Q<Label>("endpoint").text = sessionUrl;
        refresh.clicked += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        refresh.SetEnabled(false);
        StartCoroutine(LoadSnapshot(sessionUrl.TrimEnd('/')));
    }

    private IEnumerator LoadSnapshot(string endpoint)
    {
        SetConnection("Connecting", false);
        session.text = "";
        ShowCameraMessage("Contacting the HITCH session…");

        try
        {
            string sessionId;
            using (var request = UnityWebRequest.Get(endpoint + "/health"))
            {
                request.timeout = 5;
                yield return request.SendWebRequest();
                if (!ReadResult(request, out Health health, out string error) || string.IsNullOrEmpty(health.session_id))
                {
                    SetConnection("Disconnected", true);
                    ShowCameraMessage(error ?? "The endpoint did not return a HITCH session ID.");
                    yield break;
                }

                sessionId = health.session_id;
            }

            SetConnection("Connected", false);
            session.text = sessionId;
            using (var request = Call(endpoint, "status"))
            {
                yield return request.SendWebRequest();
                if (!ReadResult(request, out Status status, out string error))
                {
                    SetConnection("Status unavailable", true);
                    ShowCameraMessage(error);
                    yield break;
                }

                session.text = $"{sessionId}  ·  {status.robot}  ·  {status.state}";
            }

            ShowCameraMessage("Capturing the head camera…");
            string imagePath;
            using (var request = Call(endpoint, "observe"))
            {
                yield return request.SendWebRequest();
                if (!ReadResult(request, out Observation observation, out string error))
                {
                    ShowCameraMessage(error);
                    yield break;
                }

                if (observation.images == null || observation.images.Length == 0)
                {
                    ShowCameraMessage(observation.vision_error ?? "The session returned no camera image.");
                    yield break;
                }

                imagePath = string.Join("/", Array.ConvertAll(observation.images[0].Split('/'), Uri.EscapeDataString));
            }

            using (var request = UnityWebRequestTexture.GetTexture($"{endpoint}/files/{imagePath}", nonReadable: true))
            {
                request.timeout = 15;
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    ShowCameraMessage($"Camera download failed ({request.error}).");
                    yield break;
                }

                var nextSnapshot = DownloadHandlerTexture.GetContent(request);
                cameraView.style.backgroundImage = new StyleBackground(nextSnapshot);
                Destroy(snapshot);
                snapshot = nextSnapshot;
                ShowCameraMessage(null);
            }
        }
        finally
        {
            refresh.SetEnabled(true);
        }
    }

    private static UnityWebRequest Call(string endpoint, string operation)
    {
        var request = UnityWebRequest.Post(endpoint + "/call", $"{{\"op\":\"{operation}\",\"args\":{{}}}}", "application/json");
        request.timeout = 15;
        return request;
    }

    private static bool ReadResult<T>(UnityWebRequest request, out T result, out string error) where T : class
    {
        Reply<T> reply = null;
        try
        {
            reply = JsonUtility.FromJson<Reply<T>>(request.downloadHandler.text);
        }
        catch (ArgumentException)
        {
            // The SSH tunnel or a different process on that port may return non-JSON data.
        }

        result = reply?.result;
        error = reply?.error?.message ?? request.error ?? "Invalid response from the HITCH session.";
        return request.result == UnityWebRequest.Result.Success && reply?.ok == true && result != null;
    }

    private void SetConnection(string text, bool error)
    {
        connection.text = text;
        connection.EnableInClassList("error", error);
    }

    private void ShowCameraMessage(string message)
    {
        cameraMessage.text = message;
        cameraMessage.style.display = message == null ? DisplayStyle.None : DisplayStyle.Flex;
    }

    private void OnDestroy()
    {
        if (refresh != null)
            refresh.clicked -= Refresh;
        Destroy(snapshot);
    }
}
