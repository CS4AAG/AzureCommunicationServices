// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;
using Azure.Communication.Calling.UnityClient;
using PropertyChangedEventArgs = Azure.Communication.Calling.UnityClient.PropertyChangedEventArgs;

/// <summary>
/// Streams the world position and rotation of the MRTK XR Rig (specifically its main camera)
/// over an ACS DataChannel. Spawns and manages 3D visual indicators for remote participants.
/// </summary>
public class DataChannelPoseController : MonoBehaviour
{
    private MeetingManager meetingManager;
    private CommonCommunicationCall currentCall;
    private DataChannelCallFeature dataChannelFeature;
    private DataChannelSender dataChannelSender;

    private bool isInitialized = false;
    private const int PoseChannelId = 1001; // Distinct from mouse click channel (1000)

    [Header("Tracking Settings")]
    [SerializeField] private Transform targetTransform;
    [SerializeField] private float sendInterval = 0.05f; // 20 Hz (every 50ms)
    private float nextSendTime = 0f;

    [Header("Indicator Settings")]
    [SerializeField] private float cleanupTimeout = 5.0f;

    private Guid localUserId;

    private struct ReceivedPoseData
    {
        public Guid UserId;
        public Vector3 Position;
        public Quaternion Rotation;
        public string DisplayName;
    }

    private readonly ConcurrentQueue<ReceivedPoseData> incomingPosesQueue = new ConcurrentQueue<ReceivedPoseData>();

    private class RemoteIndicator
    {
        public GameObject GameObject;
        public Transform LabelTransform;
        public float LastHeardTime;
    }

    private readonly Dictionary<Guid, RemoteIndicator> remoteIndicators = new Dictionary<Guid, RemoteIndicator>();

    private void Start()
    {
        localUserId = Guid.NewGuid();
        meetingManager = FindFirstObjectByType<MeetingManager>();
        if (meetingManager == null)
        {
            Debug.LogError("[DataChannelPoseController] MeetingManager not found in scene.");
        }

        if (targetTransform == null)
        {
            // Fallback to Main Camera
            if (Camera.main != null)
            {
                targetTransform = Camera.main.transform;
            }
            else
            {
                GameObject mainCam = GameObject.FindWithTag("MainCamera");
                if (mainCam != null)
                {
                    targetTransform = mainCam.transform;
                }
            }
        }

        if (targetTransform == null)
        {
            Debug.LogWarning("[DataChannelPoseController] Target Transform is null. Will search for Main Camera dynamically in Update.");
        }
    }

    private void Update()
    {
        // 1. Resolve targetTransform if still null
        if (targetTransform == null && Camera.main != null)
        {
            targetTransform = Camera.main.transform;
        }

        // 2. Process incoming poses on the main thread
        ProcessIncomingPoses();

        // 3. Monitor call connection status and set up/tear down DataChannels
        CheckCallStatus();

        // 4. Send local pose periodically if connected
        if (isInitialized && dataChannelSender != null && targetTransform != null)
        {
            if (Time.time >= nextSendTime)
            {
                nextSendTime = Time.time + sendInterval;
                SendLocalPose();
            }
        }

        // 5. Clean up stale indicators and billboard labels
        UpdateRemoteIndicators();
    }

    private void CheckCallStatus()
    {
        if (meetingManager == null) return;

        var activeScenario = meetingManager.CurrentActiveScenario;
        var activeCall = activeScenario != null ? activeScenario.ActiveCall : null;

        if (activeCall != currentCall)
        {
            if (currentCall != null)
            {
                CleanupDataChannel();
            }
            currentCall = activeCall;
        }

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
            Debug.Log("[DataChannelPoseController] Initializing Pose DataChannel feature...");
            dataChannelFeature = currentCall.Features.DataChannel;
            if (dataChannelFeature == null)
            {
                Debug.LogError("[DataChannelPoseController] DataChannelCallFeature is null or not supported on this call.");
                return;
            }

            var options = new DataChannelSenderOptions();
            options.ChannelId = PoseChannelId;
            options.BitrateInKbps = 32;
            options.Priority = DataChannelPriority.Normal;
            options.Reliability = DataChannelReliability.Lossy; // Lossy is ideal for continuous coordinate streaming

            dataChannelSender = dataChannelFeature.GetDataChannelSender(options);
            dataChannelFeature.ReceiverCreated += OnReceiverCreated;

            isInitialized = true;
            Debug.Log("[DataChannelPoseController] Pose DataChannel initialized successfully.");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelPoseController] Exception initializing Pose DataChannel: {ex.Message}\n{ex.StackTrace}");
            CleanupDataChannel();
        }
    }

    private void CleanupDataChannel()
    {
        Debug.Log("[DataChannelPoseController] Cleaning up Pose DataChannel...");
        if (dataChannelFeature != null)
        {
            dataChannelFeature.ReceiverCreated -= OnReceiverCreated;
        }

        dataChannelFeature = null;
        dataChannelSender = null;
        currentCall = null;
        isInitialized = false;

        // Clean up all visual indicators when leaving call
        ClearAllIndicators();
    }

    private async void SendLocalPose()
    {
        if (targetTransform == null || dataChannelSender == null) return;

        try
        {
            Vector3 pos = targetTransform.position;
            Quaternion rot = targetTransform.rotation;
            string name = meetingManager != null ? meetingManager.LocalParticipantDisplayName : "MRTK User";
            if (string.IsNullOrEmpty(name)) name = "MRTK User";

            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
            byte[] guidBytes = localUserId.ToByteArray();

            // Total size: Guid(16) + Position(12) + Rotation(16) + NameLen(4) + NameBytes(N)
            byte[] data = new byte[16 + 12 + 16 + 4 + nameBytes.Length];

            // 1. Guid
            Buffer.BlockCopy(guidBytes, 0, data, 0, 16);

            // 2. Position
            Buffer.BlockCopy(BitConverter.GetBytes(pos.x), 0, data, 16, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(pos.y), 0, data, 20, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(pos.z), 0, data, 24, 4);

            // 3. Rotation
            Buffer.BlockCopy(BitConverter.GetBytes(rot.x), 0, data, 28, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(rot.y), 0, data, 32, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(rot.z), 0, data, 36, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(rot.w), 0, data, 40, 4);

            // 4. Name Length
            Buffer.BlockCopy(BitConverter.GetBytes(nameBytes.Length), 0, data, 44, 4);

            // 5. Name Bytes
            Buffer.BlockCopy(nameBytes, 0, data, 48, nameBytes.Length);

            await dataChannelSender.SendMessageAsync(data);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelPoseController] Error sending local pose: {ex.Message}");
        }
    }

    private void OnReceiverCreated(object sender, DataChannelReceiverCreatedEventArgs args)
    {
        try
        {
            var receiver = args.Receiver;
            if (receiver != null && receiver.ChannelId == PoseChannelId)
            {
                Debug.Log($"[DataChannelPoseController] Remote receiver created for channel {PoseChannelId}. Subscribing...");
                receiver.MessageReceived += OnMessageReceived;
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelPoseController] Error in OnReceiverCreated: {ex.Message}");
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

            if (bytesPtr != IntPtr.Zero && size >= 48)
            {
                byte[] data = new byte[size];
                System.Runtime.InteropServices.Marshal.Copy(bytesPtr, data, 0, size);

                // 1. Guid
                byte[] guidBytes = new byte[16];
                Buffer.BlockCopy(data, 0, guidBytes, 0, 16);
                Guid userId = new Guid(guidBytes);

                // 2. Position
                float px = BitConverter.ToSingle(data, 16);
                float py = BitConverter.ToSingle(data, 20);
                float pz = BitConverter.ToSingle(data, 24);
                Vector3 position = new Vector3(px, py, pz);

                // 3. Rotation
                float rx = BitConverter.ToSingle(data, 28);
                float ry = BitConverter.ToSingle(data, 32);
                float rz = BitConverter.ToSingle(data, 36);
                float rw = BitConverter.ToSingle(data, 40);
                Quaternion rotation = new Quaternion(rx, ry, rz, rw);

                // 4. Name Length and Name
                int nameLen = BitConverter.ToInt32(data, 44);
                string displayName = "MRTK User";
                if (nameLen > 0 && 48 + nameLen <= size)
                {
                    displayName = System.Text.Encoding.UTF8.GetString(data, 48, nameLen);
                }

                incomingPosesQueue.Enqueue(new ReceivedPoseData
                {
                    UserId = userId,
                    Position = position,
                    Rotation = rotation,
                    DisplayName = displayName
                });
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[DataChannelPoseController] Error receiving pose message: {ex.Message}");
        }
    }

    private void ProcessIncomingPoses()
    {
        while (incomingPosesQueue.TryDequeue(out var pose))
        {
            // Ignore ourselves if we somehow receive our own packets
            if (pose.UserId == localUserId) continue;

            if (remoteIndicators.TryGetValue(pose.UserId, out var indicator))
            {
                // Update position and rotation
                indicator.GameObject.transform.position = pose.Position;
                indicator.GameObject.transform.rotation = pose.Rotation;
                indicator.LastHeardTime = Time.time;
            }
            else
            {
                // Create a new visual indicator
                CreateRemoteIndicator(pose);
            }
        }
    }

    private void CreateRemoteIndicator(ReceivedPoseData pose)
    {
        GameObject rootObj = new GameObject($"RemoteUser_{pose.UserId.ToString().Substring(0, 8)}");
        rootObj.transform.position = pose.Position;
        rootObj.transform.rotation = pose.Rotation;

        // Head Sphere
        GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        sphere.name = "Head";
        sphere.transform.SetParent(rootObj.transform, false);
        sphere.transform.localScale = new Vector3(0.25f, 0.25f, 0.25f);
        
        // Gaze Pointer (Cylinder pointing forward along local Z)
        GameObject pointer = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        pointer.name = "GazePointer";
        pointer.transform.SetParent(rootObj.transform, false);
        pointer.transform.localPosition = new Vector3(0f, 0f, 0.15f);
        pointer.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        pointer.transform.localScale = new Vector3(0.05f, 0.08f, 0.05f);

        // Standard materials default to Standard shader. Let's color them nicely.
        var sphereRenderer = sphere.GetComponent<Renderer>();
        if (sphereRenderer != null)
        {
            sphereRenderer.material.color = Color.cyan;
        }

        var pointerRenderer = pointer.GetComponent<Renderer>();
        if (pointerRenderer != null)
        {
            pointerRenderer.material.color = Color.yellow;
        }

        // Label above head
        GameObject labelObj = new GameObject("Label");
        labelObj.transform.SetParent(rootObj.transform, false);
        labelObj.transform.localPosition = new Vector3(0f, 0.35f, 0f);

        TextMesh textMesh = labelObj.AddComponent<TextMesh>();
        textMesh.text = pose.DisplayName;
        textMesh.fontSize = 32;
        textMesh.characterSize = 0.012f;
        textMesh.anchor = TextAnchor.LowerCenter;
        textMesh.alignment = TextAlignment.Center;
        textMesh.color = Color.white;

        var indicator = new RemoteIndicator
        {
            GameObject = rootObj,
            LabelTransform = labelObj.transform,
            LastHeardTime = Time.time
        };

        remoteIndicators.Add(pose.UserId, indicator);
        Debug.Log($"[DataChannelPoseController] Spawned new visual indicator for remote user '{pose.DisplayName}' ({pose.UserId})");
    }

    private void UpdateRemoteIndicators()
    {
        List<Guid> stales = new List<Guid>();
        Transform camTransform = Camera.main != null ? Camera.main.transform : null;

        foreach (var kvp in remoteIndicators)
        {
            var indicator = kvp.Value;

            // 1. Clean up stale indicators
            if (Time.time - indicator.LastHeardTime > cleanupTimeout)
            {
                stales.Add(kvp.Key);
                continue;
            }

            // 2. Billboard label to face the main camera
            if (camTransform != null && indicator.LabelTransform != null)
            {
                indicator.LabelTransform.LookAt(camTransform);
                indicator.LabelTransform.Rotate(0f, 180f, 0f); // Correct orientation so text reads left-to-right
            }
        }

        foreach (var guid in stales)
        {
            if (remoteIndicators.TryGetValue(guid, out var indicator))
            {
                if (indicator.GameObject != null)
                {
                    Destroy(indicator.GameObject);
                }
                remoteIndicators.Remove(guid);
                Debug.Log($"[DataChannelPoseController] Cleaned up stale visual indicator for remote user: {guid}");
            }
        }
    }

    private void ClearAllIndicators()
    {
        foreach (var kvp in remoteIndicators)
        {
            if (kvp.Value.GameObject != null)
            {
                Destroy(kvp.Value.GameObject);
            }
        }
        remoteIndicators.Clear();
    }

    private void OnDestroy()
    {
        CleanupDataChannel();
    }
}