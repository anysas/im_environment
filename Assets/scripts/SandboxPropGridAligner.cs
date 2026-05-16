using System.Collections.Generic;
using UnityEngine;

namespace AlgorithmicGallery.Corruption
{
    /// <summary>
    /// On each player placement, snaps all player-placed sandbox props to a shared floor grid.
    /// </summary>
    public class SandboxPropGridAligner : MonoBehaviour
    {
        [Header("References")]
        [SerializeField] private SandboxManager _sandbox;
        [SerializeField] private PropPlacer _placer;

        [Header("Grid")]
        [Tooltip("Distance between grid slots (smaller = tighter cluster).")]
        [SerializeField] private float _gridSpacing = 0.72f;
        [Tooltip("Grid footprint as a fraction of the sandbox size (centered). Lower = squish props to the middle.")]
        [SerializeField] private float _gridRegionFill = 0.42f;
        [SerializeField] private float _sandboxEdgeInset = 0.2f;
        [Tooltip("If true, yaw snaps to 0/90/180/270 each alignment pass.")]
        [SerializeField] private bool _snapRotationToCardinal = true;
        [Tooltip("Max grid rings searched when two props want the same cell.")]
        [SerializeField] private int _overlapSearchRings = 6;

        private readonly List<GameObject> _propsScratch = new();
        private readonly HashSet<long> _occupiedCells = new();
        private bool _subscribed;

        void Start()
        {
            ResolveReferences();
            Subscribe();
        }

        void OnDestroy()
        {
            Unsubscribe();
        }

        private void ResolveReferences()
        {
            if (_sandbox == null)
                _sandbox = FindFirstObjectByType<SandboxManager>();
            if (_placer == null)
                _placer = FindFirstObjectByType<PropPlacer>();
        }

        private void Subscribe()
        {
            if (_subscribed || _placer == null)
                return;

            _placer.OnPropPlacedWithContext += HandlePropPlaced;
            _subscribed = true;
        }

        private void Unsubscribe()
        {
            if (!_subscribed || _placer == null)
                return;

            _placer.OnPropPlacedWithContext -= HandlePropPlaced;
            _subscribed = false;
        }

        private void HandlePropPlaced(bool isPlayer, PropEntry prop, Vector3 worldPosition)
        {
            if (!isPlayer || _sandbox == null || !_sandbox.SandboxActive)
                return;

            SnapAllPlayerPropsToGrid();
        }

        private void SnapAllPlayerPropsToGrid()
        {
            ResolveReferences();
            _propsScratch.Clear();
            PropBudget.Instance?.GetTrackedPlayerPlacedProps(_propsScratch);

            if (_propsScratch.Count == 0 || !TryGetSandboxBounds(out Bounds sandboxBounds))
                return;

            float grid = Mathf.Max(0.25f, _gridSpacing);
            Bounds gridRegion = GetCenteredGridRegion(sandboxBounds);
            Vector3 gridOrigin = gridRegion.center;
            _occupiedCells.Clear();

            for (int i = 0; i < _propsScratch.Count; i++)
            {
                GameObject prop = _propsScratch[i];
                if (prop == null || !prop.activeInHierarchy)
                    continue;

                Transform t = prop.transform;
                Vector3 current = t.position;
                Vector3 snapped = SnapXZToGrid(current, gridOrigin, grid);
                snapped = ResolveOccupiedCell(snapped, gridOrigin, grid, gridRegion, sandboxBounds, prop);
                snapped.y = current.y;

                t.position = snapped;

                if (_snapRotationToCardinal)
                {
                    float yaw = Mathf.Round(t.eulerAngles.y / 90f) * 90f;
                    t.rotation = Quaternion.Euler(0f, yaw, 0f);
                }
            }
        }

        private Bounds GetCenteredGridRegion(Bounds sandboxBounds)
        {
            float fill = Mathf.Clamp(_gridRegionFill, 0.15f, 1f);
            var size = new Vector3(
                sandboxBounds.size.x * fill,
                sandboxBounds.size.y,
                sandboxBounds.size.z * fill);
            return new Bounds(sandboxBounds.center, size);
        }

        private Vector3 ResolveOccupiedCell(
            Vector3 desired,
            Vector3 gridOrigin,
            float gridSpacing,
            Bounds gridRegion,
            Bounds sandboxBounds,
            GameObject prop)
        {
            if (_occupiedCells.Add(PackCellKey(desired, gridOrigin, gridSpacing)))
                return ClampPropCenterToRegion(desired, prop, gridRegion, sandboxBounds);

            int cx = Mathf.RoundToInt((desired.x - gridOrigin.x) / gridSpacing);
            int cz = Mathf.RoundToInt((desired.z - gridOrigin.z) / gridSpacing);

            for (int ring = 1; ring <= Mathf.Max(1, _overlapSearchRings); ring++)
            {
                for (int dx = -ring; dx <= ring; dx++)
                {
                    for (int dz = -ring; dz <= ring; dz++)
                    {
                        if (Mathf.Abs(dx) != ring && Mathf.Abs(dz) != ring)
                            continue;

                        Vector3 candidate = CellToWorld(cx + dx, cz + dz, gridOrigin, gridSpacing);
                        candidate = ClampPropCenterToRegion(candidate, prop, gridRegion, sandboxBounds);

                        if (_occupiedCells.Add(PackCellKey(candidate, gridOrigin, gridSpacing)))
                            return candidate;
                    }
                }
            }

            _occupiedCells.Add(PackCellKey(desired, gridOrigin, gridSpacing));
            return ClampPropCenterToRegion(desired, prop, gridRegion, sandboxBounds);
        }

        private static Vector3 SnapXZToGrid(Vector3 worldPos, Vector3 gridOrigin, float gridSpacing)
        {
            float x = gridOrigin.x + Mathf.Round((worldPos.x - gridOrigin.x) / gridSpacing) * gridSpacing;
            float z = gridOrigin.z + Mathf.Round((worldPos.z - gridOrigin.z) / gridSpacing) * gridSpacing;
            return new Vector3(x, worldPos.y, z);
        }

        private static long PackCellKey(Vector3 worldPos, Vector3 gridOrigin, float gridSpacing)
        {
            int cx = Mathf.RoundToInt((worldPos.x - gridOrigin.x) / gridSpacing);
            int cz = Mathf.RoundToInt((worldPos.z - gridOrigin.z) / gridSpacing);
            return PackCellIndices(cx, cz);
        }

        private static long PackCellIndices(int cx, int cz)
        {
            return ((long)cx << 32) | (uint)cz;
        }

        private static Vector3 CellToWorld(int cx, int cz, Vector3 gridOrigin, float gridSpacing)
        {
            return new Vector3(
                gridOrigin.x + cx * gridSpacing,
                0f,
                gridOrigin.z + cz * gridSpacing);
        }

        private Vector3 ClampPropCenterToRegion(
            Vector3 center,
            GameObject prop,
            Bounds gridRegion,
            Bounds sandboxBounds)
        {
            float pad = Mathf.Max(0f, _sandboxEdgeInset);
            GetPropFootprintHalfExtents(prop, out float halfX, out float halfZ);

            float xMin = gridRegion.min.x + pad + halfX;
            float xMax = gridRegion.max.x - pad - halfX;
            float zMin = gridRegion.min.z + pad + halfZ;
            float zMax = gridRegion.max.z - pad - halfZ;

            if (xMax < xMin)
            {
                xMin = gridRegion.min.x + pad;
                xMax = gridRegion.max.x - pad;
            }

            if (zMax < zMin)
            {
                zMin = gridRegion.min.z + pad;
                zMax = gridRegion.max.z - pad;
            }

            center.x = Mathf.Clamp(center.x, xMin, xMax);
            center.z = Mathf.Clamp(center.z, zMin, zMax);

            // Never leave the physical pedestal.
            float outerPad = pad * 0.5f;
            center.x = Mathf.Clamp(center.x, sandboxBounds.min.x + outerPad + halfX, sandboxBounds.max.x - outerPad - halfX);
            center.z = Mathf.Clamp(center.z, sandboxBounds.min.z + outerPad + halfZ, sandboxBounds.max.z - outerPad - halfZ);
            return center;
        }

        private static void GetPropFootprintHalfExtents(GameObject prop, out float halfX, out float halfZ)
        {
            halfX = 0.12f;
            halfZ = 0.12f;

            if (prop == null)
                return;

            bool hasBounds = false;
            Bounds bounds = default;

            var renderers = prop.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null || !renderer.enabled)
                    continue;

                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }

            if (!hasBounds)
                return;

            halfX = Mathf.Max(halfX, bounds.extents.x);
            halfZ = Mathf.Max(halfZ, bounds.extents.z);
        }

        private bool TryGetSandboxBounds(out Bounds bounds)
        {
            bounds = default;
            Transform floor = _sandbox?.SandboxFloor;
            if (floor == null)
                return false;

            var col = floor.GetComponent<Collider>();
            if (col != null)
            {
                bounds = col.bounds;
                return true;
            }

            var renderers = floor.GetComponentsInChildren<Renderer>(true);
            if (renderers == null || renderers.Length == 0)
                return false;

            bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);
            return true;
        }
    }
}
