using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// High-performance GPU-instanced grass scatterer for URP.
/// - Zero GameObjects: renders via Graphics.DrawMeshInstanced (max 1023 per batch).
/// - Placement: downward raycasts against a custom environment mesh (MeshCollider required).
/// - Alignment: instances rotate to match hit.normal, with random Y-spin and scale variation.
/// - Per-instance wind/color variation via MaterialPropertyBlock arrays.
/// - Batches are grouped into spatial cells so distant cells can be skipped cheaply.
/// </summary>
public class GrassInstancer : MonoBehaviour
{
    [Header("Rendering")]
    [Tooltip("The grass blade / grass card mesh (e.g. a simple quad or crossed quads).")]
    public Mesh grassMesh;

    [Tooltip("Grass_Mat, must have 'Enable GPU Instancing' checked.")]
    public Material grassMaterial;

    public UnityEngine.Rendering.ShadowCastingMode castShadows = UnityEngine.Rendering.ShadowCastingMode.Off;
    public bool receiveShadows = true;

    [Header("Scatter Area (centered on this GameObject)")]
    [Tooltip("X/Z size of the scatter area in meters. Your map is ~600x400.")]
    public Vector2 areaSize = new Vector2(600f, 400f);

    [Header("Density")]
    [Tooltip("Instances per square meter. 1.0 on a 600x400 map = ~240,000 blades. Start low (0.5,1) and increase.")]
    [Range(0.05f, 8f)]
    public float density = 1.0f;

    [Tooltip("Quick multiplier presets: Sparse=0.25x, Normal=1x, Dense=2.5x of the density value above.")]
    public DensityPreset preset = DensityPreset.Normal;
    public enum DensityPreset { Sparse, Normal, Dense }

    [Tooltip("Random positional jitter (0 = perfect grid, 1 = fully randomized inside each cell).")]
    [Range(0f, 1f)]
    public float jitter = 0.9f;

    [Header("Ground Detection")]
    [Tooltip("Layer(s) of your environment mesh. The mesh MUST have a MeshCollider.")]
    public LayerMask groundLayer = ~0;

    [Tooltip("Height above the area from which rays are fired downward.")]
    public float raycastHeight = 200f;

    [Tooltip("Skip surfaces steeper than this angle (degrees), avoids grass on cliffs.")]
    [Range(0f, 90f)]
    public float maxSlopeAngle = 50f;

    [Tooltip("Blend between fully upright (0) and fully normal-aligned (1).")]
    [Range(0f, 1f)]
    public float normalAlignment = 1f;

    [Header("Instance Variation")]
    public Vector2 scaleRange = new Vector2(0.8f, 1.3f);
    public Vector2 windSpeedRange = new Vector2(0.8f, 1.4f);
    public Vector2 windStrengthRange = new Vector2(0.7f, 1.3f);
    public Color baseColor = new Color(0.35f, 0.6f, 0.2f);
    [Tooltip("How much each instance's color tint may deviate from Base Color.")]
    [Range(0f, 0.5f)]
    public float colorVariation = 0.15f;
    public int randomSeed = 1234;

    [Header("Culling")]
    [Tooltip("Spatial cell size (m). Cells outside Max Render Distance are skipped.")]
    public float cellSize = 40f;
    [Tooltip("Cells whose center is farther than this from the camera are not drawn. 0 = no culling.")]
    public float maxRenderDistance = 250f;

    // ------------------------------------------------------------------

    private const int MAX_INSTANCES_PER_BATCH = 1023;

    // Shader property IDs, these MUST match the *Reference* names in your Shader Graph Blackboard.
    private static readonly int WindSpeedID    = Shader.PropertyToID("_WindSpeed");
    private static readonly int WindStrengthID = Shader.PropertyToID("_WindStrength");
    private static readonly int GrassColorID   = Shader.PropertyToID("_GrassColor");

    private class Batch
    {
        public Matrix4x4[] matrices;
        public MaterialPropertyBlock mpb;
        public Vector3 center;
        public Bounds bounds; // AABB of this batch, padded for blade height + wind sway
    }

    [Tooltip("Padding added to each batch's culling bounds. Should cover max blade height + wind sway so edge blades don't pop at the screen border.")]
    public float cullingBoundsPadding = 2.5f;

    private readonly List<Batch> _batches = new List<Batch>();
    private readonly Plane[] _frustumPlanes = new Plane[6]; // preallocated, no per-frame GC
    private Camera _cam;

    // ------------------------------------------------------------------

    private void Start()
    {
        _cam = Camera.main;
        BuildGrass();
    }

    /// <summary>Call this at runtime if you change density/area and want to rebuild.</summary>
    [ContextMenu("Rebuild Grass")]
    public void BuildGrass()
    {
        _batches.Clear();

        if (grassMesh == null || grassMaterial == null)
        {
            Debug.LogError("[GrassInstancer] Assign a grass mesh and Grass_Mat first.");
            return;
        }
        if (!grassMaterial.enableInstancing)
        {
            Debug.LogWarning("[GrassInstancer] 'Enable GPU Instancing' is OFF on the material — enabling it now.");
            grassMaterial.enableInstancing = true;
        }

        Random.State prevState = Random.state;
        Random.InitState(randomSeed);

        float effectiveDensity = density * PresetMultiplier(preset);
        float spacing = 1f / Mathf.Sqrt(Mathf.Max(effectiveDensity, 0.0001f));

        Vector3 origin = transform.position;
        float halfX = areaSize.x * 0.5f;
        float halfZ = areaSize.y * 0.5f;

        int cellsX = Mathf.CeilToInt(areaSize.x / cellSize);
        int cellsZ = Mathf.CeilToInt(areaSize.y / cellSize);

        // Spatial buckets: one matrix list per cell, split into <=1023 batches afterwards.
        var cellMatrices = new Dictionary<int, List<Matrix4x4>>();

        int totalPlaced = 0;
        float cosMaxSlope = Mathf.Cos(maxSlopeAngle * Mathf.Deg2Rad);

        for (float x = -halfX; x < halfX; x += spacing)
        {
            for (float z = -halfZ; z < halfZ; z += spacing)
            {
                float jx = (Random.value - 0.5f) * spacing * jitter;
                float jz = (Random.value - 0.5f) * spacing * jitter;

                Vector3 rayStart = new Vector3(origin.x + x + jx, origin.y + raycastHeight, origin.z + z + jz);

                if (!Physics.Raycast(rayStart, Vector3.down, out RaycastHit hit, raycastHeight * 2f, groundLayer))
                    continue;

                // Slope rejection (dot of normal with up == cos of slope angle)
                if (Vector3.Dot(hit.normal, Vector3.up) < cosMaxSlope)
                    continue;

                // Rotation: align up-axis to surface normal, blended, plus random spin around local up.
                Quaternion align = Quaternion.FromToRotation(Vector3.up, hit.normal);
                align = Quaternion.Slerp(Quaternion.identity, align, normalAlignment);
                Quaternion spin = Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.up);
                Quaternion rot = align * spin;

                float s = Random.Range(scaleRange.x, scaleRange.y);
                Matrix4x4 m = Matrix4x4.TRS(hit.point, rot, new Vector3(s, s, s));

                // Bucket by cell
                int cx = Mathf.Clamp((int)((x + halfX) / cellSize), 0, cellsX - 1);
                int cz = Mathf.Clamp((int)((z + halfZ) / cellSize), 0, cellsZ - 1);
                int key = cx * cellsZ + cz;

                if (!cellMatrices.TryGetValue(key, out var list))
                {
                    list = new List<Matrix4x4>(256);
                    cellMatrices[key] = list;
                }
                list.Add(m);
                totalPlaced++;
            }
        }

        // Split each cell into batches of <=1023 and build per-instance MPB arrays.
        foreach (var kvp in cellMatrices)
        {
            var list = kvp.Value;
            for (int i = 0; i < list.Count; i += MAX_INSTANCES_PER_BATCH)
            {
                int count = Mathf.Min(MAX_INSTANCES_PER_BATCH, list.Count - i);

                var batch = new Batch
                {
                    matrices = new Matrix4x4[count],
                    mpb = new MaterialPropertyBlock()
                };
                list.CopyTo(i, batch.matrices, 0, count);

                // Per-instance randomization arrays
                var windSpeeds    = new float[count];
                var windStrengths = new float[count];
                var colors        = new Vector4[count];
                Vector3 centerSum = Vector3.zero;
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

                for (int j = 0; j < count; j++)
                {
                    windSpeeds[j]    = Random.Range(windSpeedRange.x, windSpeedRange.y);
                    windStrengths[j] = Random.Range(windStrengthRange.x, windStrengthRange.y);

                    Color c = baseColor * Random.Range(1f - colorVariation, 1f + colorVariation);
                    c.a = 1f;
                    colors[j] = c;

                    Vector3 pos = batch.matrices[j].GetColumn(3);
                    centerSum += pos;
                    min = Vector3.Min(min, pos);
                    max = Vector3.Max(max, pos);
                }

                batch.mpb.SetFloatArray(WindSpeedID, windSpeeds);
                batch.mpb.SetFloatArray(WindStrengthID, windStrengths);
                batch.mpb.SetVectorArray(GrassColorID, colors);
                batch.center = centerSum / count;

                // Culling AABB: instance base positions, padded for blade height + wind sway
                var b = new Bounds();
                b.SetMinMax(min, max);
                b.Expand(cullingBoundsPadding * 2f);
                batch.bounds = b;

                _batches.Add(batch);
            }
        }

        Random.state = prevState;
        Debug.Log($"[GrassInstancer] Placed {totalPlaced:N0} grass instances in {_batches.Count} batches.");
    }

    private void Update()
    {
        if (_batches.Count == 0 || grassMesh == null || grassMaterial == null)
            return;

        if (_cam == null) _cam = Camera.main; // recover if camera spawned after Start()

        bool distCull = maxRenderDistance > 0f && _cam != null;
        bool frustumCull = _cam != null;
        Vector3 camPos = _cam != null ? _cam.transform.position : Vector3.zero;
        float maxDistSqr = maxRenderDistance * maxRenderDistance;

        // Compute frustum planes ONCE per frame, into a preallocated array (no GC).
        if (frustumCull)
            GeometryUtility.CalculateFrustumPlanes(_cam, _frustumPlanes);

        for (int i = 0; i < _batches.Count; i++)
        {
            Batch b = _batches[i];

            // Cheap test first (sphere-ish distance), then frustum AABB test.
            if (distCull && (b.center - camPos).sqrMagnitude > maxDistSqr)
                continue;

            if (frustumCull && !GeometryUtility.TestPlanesAABB(_frustumPlanes, b.bounds))
                continue;

            Graphics.DrawMeshInstanced(
                grassMesh, 0, grassMaterial,
                b.matrices, b.matrices.Length, b.mpb,
                castShadows, receiveShadows);
        }
    }

    private static float PresetMultiplier(DensityPreset p)
    {
        switch (p)
        {
            case DensityPreset.Sparse: return 0.25f;
            case DensityPreset.Dense:  return 2.5f;
            default:                   return 1f;
        }
    }

    private void OnDrawGizmosSelected()
    {
        Gizmos.color = new Color(0.2f, 1f, 0.3f, 0.35f);
        Gizmos.DrawWireCube(transform.position, new Vector3(areaSize.x, 1f, areaSize.y));
    }
}
