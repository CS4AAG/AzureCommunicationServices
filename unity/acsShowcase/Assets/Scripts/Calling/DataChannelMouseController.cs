// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using UnityEngine;
using Azure.Communication.Calling.UnityClient;
using PropertyChangedEventArgs = Azure.Communication.Calling.UnityClient.PropertyChangedEventArgs;

/// <summary>
/// Monitors calling status via MeetingManager, sets up a real-time ACS DataChannel
/// with lossy reliability (perfect for high-frequency coordinate streaming), and broadcasts
/// mouse clicks and normalized screen coordinates to all participants.
/// </summary>
public class DataChannelMouseController : MonoBehaviour
{
    private MeetingManager meetingManager;
    private CommonCommunicationCall currentCall;
    private DataChannelCallFeature dataChannelFeature;
    private DataChannelSender dataChannelSender;

    private bool isInitialized = false;
    private const int MouseChannelId = 1000;

    // Thread-safe queue for processing received clicks on the main thread
    private readonly ConcurrentQueue<Vector2> incomingClicksQueue = new ConcurrentQueue<Vector2>();

    /// <summary>
    /// Fired on the main thread whenever a remote participant's click is received.
    /// The Vector2 contains normalized viewport coordinates (0-1, 0-1).
    /// Subscribe to this from DataChannelAnnotationController on the HoloLens.
    /// </summary>
    public event Action<Vector2> RemoteClickReceived;

    private void Start()
    {
        meetingManager = FindFirstObjectByType<MeetingManager>();
        if (meetingManager == null)
        {
            Debug.LogError("[DataChannelMouseController] MeetingManager not found in scene.");
        }
    }

    private void Update()
    {
        // 1. Process any incoming click messages from other users
        while (incomingClicksQueue.TryDequeue(out Vector2 normalizedPos))
        {
            Vector2 screenPos = new Vector2(normalizedPos.x * Screen.width, normalizedPos.y * Screen.height);
            SpawnClickIndicator(screenPos, Color.red); // Red for remote clicks
            RemoteClickReceived?.Invoke(normalizedPos);
        }

        // 2. Monitor call connection status and set up/tear down DataChannels
        CheckCallStatus();

        // 3. Capture local mouse clicks, display local feedback immediately, and send if in a call
        if (Input.GetMouseButtonDown(0))
        {
            HandleLocalClick();
        }
    }

    private void CheckCallStatus()
    {
        if (meetingManager == null) return;

        var activeScenario = meetingManager.CurrentActiveScenario;
        var activeCall = activeScenario != null ? activeScenario.ActiveCall : null;

        // If the active call object changed, reset the old one first
        if (activeCall != currentCall)
        {
            if (currentCall != null)
            {
                CleanupDataChannel();
            }
            currentCall = activeCall;
        }

        // Monitor connection state and manage initialization continuously
        if (currentCall != null)
        {
            if (currentCall.State == CallState.Connected)
            {
                if (!isInitialized)
                {
                    InitializeDataChannel();
                }
            }
            else
            {
                if (isInitialized)
                {
                    CleanupDataChannel();
                }
            }
        }
        else
        {
            if (isInitialized)
            {
                CleanupDataChannel();
            }
        }
    }

    private void InitializeDataChannel()
    {
        if (currentCall == null) return;

        try
        {
            Debug.Log("[DataChannelMouseController] Initializing DataChannel feature...");
            dataChannelFeature = currentCall.Features.DataChannel;
            if (dataChannelFeature == null)
            {
                Debug.LogError("[DataChannelMouseController] DataChannelCallFeature is null or not supported on this call.");
                return;
            }

            // Set up sender options
            var options = new DataChannelSenderOptions();
            options.ChannelId = MouseChannelId;
            options.BitrateInKbps = 32;
            options.Priority = DataChannelPriority.Normal;
            options.Reliability = DataChannelReliability.Lossy; // Lossy is ideal for rapid real-time mouse inputs

            dataChannelSender = dataChannelFeature.GetDataChannelSender(options);
            
            // Set up receiver listener
            dataChannelFeature.ReceiverCreated += OnReceiverCreated;

            isInitialized = true;
            Debug.Log("[DataChannelMouseController] DataChannel initialized successfully.");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelMouseController] Exception initializing DataChannel: {ex.Message}\n{ex.StackTrace}");
            CleanupDataChannel();
        }
    }

    private void CleanupDataChannel()
    {
        Debug.Log("[DataChannelMouseController] Cleaning up DataChannel...");
        if (dataChannelFeature != null)
        {
            dataChannelFeature.ReceiverCreated -= OnReceiverCreated;
        }

        dataChannelFeature = null;
        dataChannelSender = null;
        currentCall = null;
        isInitialized = false;
    }

    private async void HandleLocalClick()
    {
        Vector2 mousePos = Input.mousePosition;

        // 1. Draw Cyan circle immediately for instant local click feedback
        SpawnClickIndicator(mousePos, Color.cyan);

        // 2. If connected, send the click to other participants
        if (isInitialized && dataChannelSender != null)
        {
            try
            {
                float normX = mousePos.x / Screen.width;
                float normY = mousePos.y / Screen.height;

                // Serialize into 8 bytes (two floats)
                byte[] data = new byte[8];
                Buffer.BlockCopy(BitConverter.GetBytes(normX), 0, data, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(normY), 0, data, 4, 4);

                await dataChannelSender.SendMessageAsync(data);
                Debug.Log($"[DataChannelMouseController] Sent click at normalized position: ({normX:F3}, {normY:F3})");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[DataChannelMouseController] Error sending click: {ex.Message}");
            }
        }
        else
        {
            Debug.Log($"[DataChannelMouseController] Local click drawn at {mousePos} (DataChannel not initialized / No active call).");
        }
    }

    private void OnReceiverCreated(object sender, DataChannelReceiverCreatedEventArgs args)
    {
        try
        {
            var receiver = args.Receiver;
            if (receiver != null && receiver.ChannelId == MouseChannelId)
            {
                Debug.Log($"[DataChannelMouseController] Remote receiver created for channel {MouseChannelId}. Subscribing to messages...");
                receiver.MessageReceived += OnMessageReceived;
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelMouseController] Error in OnReceiverCreated: {ex.Message}");
        }
    }

    private void OnMessageReceived(object sender, PropertyChangedEventArgs args)
    {
        try
        {
            var receiver = sender as DataChannelReceiver;
            if (receiver == null) return;

            var message = receiver.PopMessage();
            if (message == null) return;

            IntPtr bytesPtr;
            int size;
            message.ReadData(out bytesPtr, out size);

            if (bytesPtr != IntPtr.Zero && size >= 8)
            {
                byte[] data = new byte[size];
                System.Runtime.InteropServices.Marshal.Copy(bytesPtr, data, 0, size);

                // Read normalized coordinates
                float normX = BitConverter.ToSingle(data, 0);
                float normY = BitConverter.ToSingle(data, 4);

                // Queue for main thread processing
                incomingClicksQueue.Enqueue(new Vector2(normX, normY));
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelMouseController] Error receiving message: {ex.Message}");
        }
    }

    private void OnDestroy()
    {
        CleanupDataChannel();
    }

    // --- UI Visual Feedback System ---

    private static Sprite circleSprite;
    private static Sprite GetCircleSprite()
    {
        if (circleSprite != null) return circleSprite;

        int size = 64;
        Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        float center = size / 2f;
        float radius = size / 2f - 2f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = Vector2.Distance(new Vector2(x, y), new Vector2(center, center));
                if (dist < radius)
                {
                    float alpha = Mathf.Clamp01(radius - dist);
                    tex.SetPixel(x, y, new Color(1, 1, 1, alpha));
                }
                else
                {
                    tex.SetPixel(x, y, Color.clear);
                }
            }
        }
        tex.Apply();
        circleSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f));
        return circleSprite;
    }

    private void SpawnClickIndicator(Vector2 screenPosition, Color color)
    {
        GameObject canvasObj = GameObject.Find("DataChannelClickCanvas");
        if (canvasObj == null)
        {
            canvasObj = new GameObject("DataChannelClickCanvas");
            Canvas canvas = canvasObj.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 999;
            canvasObj.AddComponent<UnityEngine.UI.CanvasScaler>();
        }

        GameObject dotObj = new GameObject("ClickIndicator");
        dotObj.transform.SetParent(canvasObj.transform, false);

        UnityEngine.UI.Image image = dotObj.AddComponent<UnityEngine.UI.Image>();
        image.sprite = GetCircleSprite();
        image.color = color;
        image.raycastTarget = false; // Prevent blocking click events for other UI elements (like SignIn) under the mouse

        RectTransform rect = dotObj.GetComponent<RectTransform>();
        rect.sizeDelta = new Vector2(24, 24);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.zero;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = screenPosition;

        dotObj.AddComponent<ClickIndicatorAnimation>().Init();
    }
}

/// <summary>
/// A helper class to animate the scale and opacity of click indicators, then auto-destruct them.
/// </summary>
public class ClickIndicatorAnimation : MonoBehaviour
{
    private UnityEngine.UI.Image image;
    private RectTransform rectTransform;
    private float duration = 0.8f;
    private float elapsed = 0.0f;
    private Vector2 startSize;

    public void Init()
    {
        image = GetComponent<UnityEngine.UI.Image>();
        rectTransform = GetComponent<RectTransform>();
        startSize = rectTransform.sizeDelta;
    }

    private void Update()
    {
        elapsed += Time.deltaTime;
        float t = elapsed / duration;
        if (t >= 1.0f)
        {
            Destroy(gameObject);
            return;
        }

        rectTransform.sizeDelta = startSize * Mathf.Lerp(1.0f, 2.0f, t);
        Color col = image.color;
        col.a = Mathf.Lerp(1.0f, 0.0f, t);
        image.color = col;
    }
}
