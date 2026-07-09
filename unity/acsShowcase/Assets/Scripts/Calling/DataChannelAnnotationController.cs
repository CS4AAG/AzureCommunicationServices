// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// HoloLens-side Remote Assistance annotation controller.
///
/// How it works:
///   1. The Desktop operator clicks on the HoloLens camera feed.
///   2. DataChannelMouseController receives the normalized viewport coordinates (0-1) and fires
///      its RemoteClickReceived event.
///   3. This controller converts those coordinates into a world-space Ray from the HoloLens main
///      camera using Camera.main.ViewportPointToRay().
///   4. A Physics.Raycast against the SpatialMesh (configurable LayerMask) finds the exact 3D hit
///      point on the real world surface.
///   5. A small sphere annotation is placed there, aligned to the surface normal.
///   6. Annotations are automatically removed after 'annotationLifetime' seconds and are also
///      capped by 'maxAnnotations' using FIFO eviction.
///
/// Setup (HoloLens scene only):
///   - Add this component to any persistent GameObject in the HoloLens scene.
///   - Set the 'spatialMeshLayer' LayerMask to the layer used by the MRTK Spatial Awareness mesh
///     (default layer name: "Spatial Awareness").
///   - Make sure DataChannelMouseController is present in the same scene.
/// </summary>
public class DataChannelAnnotationController : MonoBehaviour
{
    [Header("Raycast Settings")]
    [Tooltip("LayerMask for the Spatial Awareness mesh. Set this to the 'Spatial Awareness' layer in the Inspector.")]
    [SerializeField] private LayerMask spatialMeshLayer = ~0; // Default: all layers (safe fallback)

    [Tooltip("Maximum raycast distance in metres.")]
    [SerializeField] private float maxRaycastDistance = 10f;

    [Tooltip("Fallback distance (metres) along the ray when no SpatialMesh surface is hit.")]
    [SerializeField] private float fallbackDistance = 2f;

    [Header("Annotation Appearance")]
    [Tooltip("Diameter of the spawned annotation sphere in metres.")]
    [SerializeField] private float annotationDiameter = 0.10f; // 10 cm

    [Tooltip("Color of the annotation sphere.")]
    [SerializeField] private Color annotationColor = new Color(1f, 0.3f, 0f); // Orange

    [Header("Annotation Management")]
    [Tooltip("Lifetime of each annotation in seconds. Set to 0 to disable auto-removal.")]
    [SerializeField] private float annotationLifetime = 30f;

    [Tooltip("Maximum number of simultaneous annotations. Oldest annotation is removed when exceeded.")]
    [SerializeField] private int maxAnnotations = 20;

    // FIFO list so we can evict oldest entries
    private readonly LinkedList<AnnotationEntry> annotations = new LinkedList<AnnotationEntry>();

    private DataChannelMouseController mouseController;

    private class AnnotationEntry
    {
        public GameObject GameObject;
        public float SpawnTime;
    }

    private void Start()
    {
        mouseController = FindFirstObjectByType<DataChannelMouseController>();
        if (mouseController == null)
        {
            Debug.LogWarning("[DataChannelAnnotationController] DataChannelMouseController not found in scene. " +
                             "Annotations will not work until one is present.");
            return;
        }

        mouseController.RemoteClickReceived += OnRemoteClickReceived;
        Debug.Log("[DataChannelAnnotationController] Subscribed to RemoteClickReceived.");
    }

    private void Update()
    {
        if (annotationLifetime <= 0f) return;

        float now = Time.time;
        while (annotations.Count > 0 && now - annotations.First.Value.SpawnTime >= annotationLifetime)
        {
            RemoveOldest();
        }
    }

    private void OnDestroy()
    {
        if (mouseController != null)
        {
            mouseController.RemoteClickReceived -= OnRemoteClickReceived;
        }

        ClearAllAnnotations();
    }

    // ----- Core logic -----

    private void OnRemoteClickReceived(Vector2 normalizedViewport)
    {
        if (Camera.main == null)
        {
            Debug.LogWarning("[DataChannelAnnotationController] Camera.main is null; cannot cast ray.");
            return;
        }

        // Build a world-space ray from the HoloLens camera using the viewport coordinates sent by
        // the Desktop operator. ViewportPointToRay expects (0,0) = bottom-left, (1,1) = top-right.
        Ray ray = Camera.main.ViewportPointToRay(new Vector3(normalizedViewport.x, normalizedViewport.y, 0f));

        Vector3 hitPoint;
        Quaternion hitRotation;

        if (Physics.Raycast(ray, out RaycastHit hit, maxRaycastDistance, spatialMeshLayer))
        {
            hitPoint = hit.point;
            // Align sphere slightly above the surface so it does not z-fight with the mesh
            hitPoint += hit.normal * (annotationDiameter * 0.5f);
            hitRotation = Quaternion.LookRotation(hit.normal);
            Debug.Log($"[DataChannelAnnotationController] Ray hit SpatialMesh at {hitPoint} " +
                      $"(normal {hit.normal}, dist {hit.distance:F2} m).");
        }
        else
        {
            // No spatial mesh hit — place annotation at fallback distance along the ray
            hitPoint = ray.origin + ray.direction * fallbackDistance;
            hitRotation = Quaternion.identity;
            Debug.LogWarning($"[DataChannelAnnotationController] No SpatialMesh hit. " +
                             $"Placing annotation at fallback distance ({fallbackDistance} m).");
        }

        SpawnAnnotation(hitPoint, hitRotation);
    }

    private void SpawnAnnotation(Vector3 position, Quaternion rotation)
    {
        // Enforce max count via FIFO eviction before adding
        while (annotations.Count >= maxAnnotations && annotations.Count > 0)
        {
            RemoveOldest();
        }

        GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        sphere.name = "RemoteAnnotation";
        sphere.transform.position = position;
        sphere.transform.rotation = rotation;
        sphere.transform.localScale = Vector3.one * annotationDiameter;

        // Remove the collider so the annotation does not interfere with future raycasts
        Collider col = sphere.GetComponent<Collider>();
        if (col != null) Destroy(col);

        // Apply annotation color
        // Note: on URP/HDRP projects the Standard shader material may appear magenta.
        // In that case, assign an appropriate material in the Inspector via the prefab approach,
        // or manually set the shader here to match your pipeline's Lit shader.
        Renderer rend = sphere.GetComponent<Renderer>();
        if (rend != null)
        {
            rend.material.color = annotationColor;
        }

        // Optional: add a brief pulse animation component for visual feedback
        sphere.AddComponent<AnnotationPulseAnimation>().Init(annotationDiameter);

        annotations.AddLast(new AnnotationEntry
        {
            GameObject = sphere,
            SpawnTime = Time.time
        });

        Debug.Log($"[DataChannelAnnotationController] Annotation placed at {position}. " +
                  $"Total active: {annotations.Count}");
    }

    private void RemoveOldest()
    {
        if (annotations.Count == 0) return;
        var oldest = annotations.First.Value;
        if (oldest.GameObject != null) Destroy(oldest.GameObject);
        annotations.RemoveFirst();
    }

    /// <summary>Removes all active annotations immediately.</summary>
    public void ClearAllAnnotations()
    {
        foreach (var entry in annotations)
        {
            if (entry.GameObject != null) Destroy(entry.GameObject);
        }
        annotations.Clear();
        Debug.Log("[DataChannelAnnotationController] All annotations cleared.");
    }
}

/// <summary>
/// Small helper that briefly scales the annotation sphere up from zero to give a satisfying
/// "pop-in" effect, then stays at the target size until the parent is destroyed.
/// </summary>
public class AnnotationPulseAnimation : MonoBehaviour
{
    private float targetDiameter;
    private float elapsed;
    private const float AnimDuration = 0.25f;

    public void Init(float diameter)
    {
        targetDiameter = diameter;
        transform.localScale = Vector3.zero;
    }

    private void Update()
    {
        if (elapsed >= AnimDuration)
        {
            transform.localScale = Vector3.one * targetDiameter;
            Destroy(this); // animation finished, remove component
            return;
        }

        elapsed += Time.deltaTime;
        float t = elapsed / AnimDuration;
        // Overshoot spring feel: ease-out cubic
        float scale = targetDiameter * (1f - Mathf.Pow(1f - t, 3f));
        transform.localScale = Vector3.one * scale;
    }
}
