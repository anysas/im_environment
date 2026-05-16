using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using AlgorithmicGallery;

namespace AlgorithmicGallery.Corruption
{
    /// <summary>
    /// Builds a combined miniature of the finished sandbox and places it on the main hallway pedestal.
    /// </summary>
    public class SandboxPedestalModelBuilder : MonoBehaviour
    {
        private const string RuntimeDisplayName = "_RuntimeSandboxCombinedModel";
        private const string RuntimePromptLabelName = "_RuntimeMainNamePlatePrompt";
        private const string PersistedStateFileName = "main_pedestal_state.json";
        private const int PedestalCleanOverlayLayer = 7;
        private const int CleanRendererIndex = 1;
        private const string PedestalOverlayCameraName = "PedestalCleanOverlayCamera";

        [Header("Scene references")]
        [SerializeField] private SandboxManager _sandbox;
        [SerializeField] private SculptureSpawner _spawner;
        [SerializeField] private Transform _sandboxRoot;
        [SerializeField] private Transform _mainPedestal;
        [SerializeField] private string _mainPedestalName = "mainPedestal";
        [SerializeField] private Transform _mainNamePlate;
        [SerializeField] private string _mainNamePlateName = "mainNamePlate";
        [SerializeField] private Transform _plateTextBox;
        [SerializeField] private string _plateTextBoxName = "mainPlateTextBox";

        [Header("Miniature sizing")]
        [Tooltip("How much of the pedestal top the sandbox footprint should occupy.")]
        [SerializeField] private float _pedestalFootprintFill = 1f;
        [Tooltip("Maximum height of the miniature relative to the pedestal height.")]
        [SerializeField] private float _pedestalHeightFill = 1.5f;
        [SerializeField] private float _surfaceOffset = 0.04f;
        [Tooltip("If true, hides the full-size sandbox props once the miniature has been built.")]
        [SerializeField] private bool _hideSandboxPropsAfterBuild = true;
        [Tooltip("If true, renders the pedestal miniature on the clean overlay layer (no PSX filter). Off = same layer as mainPedestal (PSX applies).")]
        [SerializeField] private bool _useCleanOverlayLayerForPedestal = false;
        [Tooltip("Extra lift applied only when the miniature uses the clean overlay layer, to avoid depth conflicts with the pedestal surface.")]
        [SerializeField] private float _cleanOverlayAdditionalLift = 0.02f;

        [Header("Name plate prompt")]
        [SerializeField] private Color _promptTextColor = new Color(1f, 0.82f, 0.55f, 1f);
        [SerializeField] private int _promptWrapWidth = 20;
        [SerializeField] private float _promptWidthFill = 0.78f;
        [SerializeField] private float _promptHeightFill = 0.62f;
        [SerializeField] private float _promptSurfaceOffset = 0.003f;

        private readonly List<GameObject> _trackedPropsScratch = new();
        private readonly List<Mesh> _generatedMeshes = new();
        private readonly List<Material> _generatedMaterials = new();
        private readonly List<Texture2D> _generatedTextures = new();

        private GameObject _runtimeDisplay;
        private GameObject _runtimePromptLabel;
        private TextMesh _runtimePromptFront;
        private TextMesh _runtimePromptBack;
        private TMP_Text _mainPlatePromptText;
        private bool _isSubscribed;
        private Coroutine _loadPersistedStateRoutine;
        private Camera _pedestalBaseCamera;
        private Camera _pedestalOverlayCamera;
        private UniversalAdditionalCameraData _pedestalBaseCameraData;
        private UniversalAdditionalCameraData _pedestalOverlayCameraData;

        private static readonly int BaseColorPropertyId = Shader.PropertyToID("_BaseColor");
        private static readonly int LegacyColorPropertyId = Shader.PropertyToID("_Color");
        private static readonly int MainTexPropertyId = Shader.PropertyToID("_MainTex");
        private static readonly int BaseMapPropertyId = Shader.PropertyToID("_BaseMap");
        private static readonly int MetallicPropertyId = Shader.PropertyToID("_Metallic");
        private static readonly int SmoothnessPropertyId = Shader.PropertyToID("_Smoothness");
        private static readonly int GlossinessPropertyId = Shader.PropertyToID("_Glossiness");

        private sealed class MeshPart
        {
            public Mesh Mesh;
            public Transform Transform;
            public Material[] Materials;
            public Bounds RendererBounds;
        }

        private sealed class MaterialCombineGroup
        {
            public Material Material;
            public readonly List<CombineInstance> Instances = new();
        }

        [Serializable]
        private sealed class PersistedPedestalState
        {
            public string PromptText;
            public PersistedCombinedMesh CombinedMesh;
            public List<PersistedMaterialSnapshot> Materials = new();
            public List<PersistedPlacement> Placements = new();
        }

        [Serializable]
        private sealed class PersistedPlacement
        {
            public string GlbPath;
            public float[] Position;
            public float[] Rotation;
            public float[] WorldScale;
            public float[] LocalScale;
            public bool IsPlayer;
        }

        [Serializable]
        private sealed class PersistedCombinedMesh
        {
            public float[] Vertices;
            public float[] Normals;
            public float[] Uvs;
            public List<int[]> SubMeshTriangles = new();
        }

        [Serializable]
        private sealed class PersistedMaterialSnapshot
        {
            public string ShaderName;
            public float[] BaseColor;
            public float Metallic;
            public float Smoothness;
            public string MainTexturePngBase64;
            public float[] MainTextureScale;
            public float[] MainTextureOffset;
        }

        void Awake()
        {
            ResolveReferences();
            ClearMainNamePlatePrompt();
            SubscribeToSandbox();
            if (_loadPersistedStateRoutine != null)
                StopCoroutine(_loadPersistedStateRoutine);
            _loadPersistedStateRoutine = StartCoroutine(LoadPersistedStateRoutine());
        }

        void Start()
        {
            if (_runtimeDisplay == null && _loadPersistedStateRoutine == null)
                _loadPersistedStateRoutine = StartCoroutine(LoadPersistedStateRoutine());
        }

        void LateUpdate()
        {
            if (_useCleanOverlayLayerForPedestal)
                SyncPedestalOverlayCamera();
        }

        void OnDestroy()
        {
            UnsubscribeFromSandbox();
            if (_loadPersistedStateRoutine != null)
            {
                StopCoroutine(_loadPersistedStateRoutine);
                _loadPersistedStateRoutine = null;
            }
            ClearRuntimeDisplay();
            ClearRuntimePromptLabel();
        }

        private void SubscribeToSandbox()
        {
            if (_isSubscribed || _sandbox == null)
                return;

            _sandbox.OnSessionComplete.AddListener(HandleSessionComplete);
            _isSubscribed = true;
        }

        private void UnsubscribeFromSandbox()
        {
            if (!_isSubscribed || _sandbox == null)
                return;

            _sandbox.OnSessionComplete.RemoveListener(HandleSessionComplete);
            _isSubscribed = false;
        }

        private void ResolveReferences()
        {
            if (_sandbox == null)
                _sandbox = FindFirstObjectByType<SandboxManager>();

            if (_sandboxRoot == null && _sandbox != null)
                _sandboxRoot = _sandbox.SandboxFloor;

            if (_spawner == null)
                _spawner = FindFirstObjectByType<SculptureSpawner>();

            if (_spawner == null)
                _spawner = gameObject.AddComponent<SculptureSpawner>();

            if (_mainPedestal == null && !string.IsNullOrWhiteSpace(_mainPedestalName))
            {
                var pedestalGo = GameObject.Find(_mainPedestalName);
                if (pedestalGo != null)
                    _mainPedestal = pedestalGo.transform;
            }

            if (_mainNamePlate == null && !string.IsNullOrWhiteSpace(_mainNamePlateName))
            {
                var namePlateGo = GameObject.Find(_mainNamePlateName);
                if (namePlateGo != null)
                    _mainNamePlate = namePlateGo.transform;
            }

            if (_plateTextBox == null)
            {
                if (_mainNamePlate != null)
                    _plateTextBox = _mainNamePlate.Find(_plateTextBoxName);

                if (_plateTextBox == null && !string.IsNullOrWhiteSpace(_plateTextBoxName))
                {
                    var plateTextBoxGo = GameObject.Find(_plateTextBoxName);
                    if (plateTextBoxGo != null)
                        _plateTextBox = plateTextBoxGo.transform;
                }
            }

            if (_plateTextBox != null)
            {
                if (_mainPlatePromptText == null)
                    _mainPlatePromptText = _plateTextBox.GetComponent<TMP_Text>();
                if (_mainPlatePromptText == null)
                    _mainPlatePromptText = _plateTextBox.GetComponentInChildren<TMP_Text>(true);

                if (_mainPlatePromptText != null)
                    SetLayerRecursive(_mainPlatePromptText.gameObject, SystemPropCleanOverlaySetup.SystemPropLayer);
            }
        }

        private void HandleSessionComplete()
        {
            UpdateMainNamePlatePrompt(_sandbox?.SelectedPrompt?.DisplayText);
            BuildMiniatureOnMainPedestal(savePersistedState: true);
        }

        private void ClearMainNamePlatePrompt()
        {
            ResolveReferences();

            if (_mainPlatePromptText != null)
                _mainPlatePromptText.text = string.Empty;

            ClearRuntimePromptLabel();
        }

        private void UpdateMainNamePlatePrompt(string promptText = null)
        {
            ResolveReferences();

            string prompt = string.IsNullOrWhiteSpace(promptText)
                ? _sandbox?.SelectedPrompt?.DisplayText
                : promptText;

            if (string.IsNullOrWhiteSpace(prompt))
            {
                ClearMainNamePlatePrompt();
                return;
            }

            if (_mainPlatePromptText != null)
            {
                _mainPlatePromptText.text = $"\"{prompt.Trim()}\"";
                ClearRuntimePromptLabel();
                return;
            }

            if (_plateTextBox == null)
                return;

            EnsureRuntimePromptLabel();
            if (_runtimePromptFront == null || _runtimePromptBack == null)
                return;

            string wrappedPrompt = WrapPromptText($"\"{prompt.Trim()}\"");
            ApplyPromptText(_runtimePromptFront, wrappedPrompt);
            ApplyPromptText(_runtimePromptBack, wrappedPrompt);
            PositionRuntimePromptLabel();
        }

        private IEnumerator LoadPersistedStateRoutine()
        {
            ResolveReferences();

            PersistedPedestalState state = TryLoadPersistedState();
            if (state == null)
            {
                _loadPersistedStateRoutine = null;
                yield break;
            }

            if (TryRestoreCachedCombinedDisplay(state))
            {
                ClearMainNamePlatePrompt();
                _loadPersistedStateRoutine = null;
                yield break;
            }

            if (state.Placements == null || state.Placements.Count == 0 || _mainPedestal == null || _spawner == null)
            {
                _loadPersistedStateRoutine = null;
                yield break;
            }

            var tempRoot = new GameObject("_PersistedPedestalRebuild");
            tempRoot.transform.SetParent(transform, worldPositionStays: false);

            var loadedProps = new List<GameObject>(state.Placements.Count);
            for (int i = 0; i < state.Placements.Count; i++)
            {
                PersistedPlacement placement = state.Placements[i];
                if (placement == null || string.IsNullOrWhiteSpace(placement.GlbPath))
                    continue;

                var loadTask = _spawner.LoadModel(
                    placement.GlbPath,
                    parent: tempRoot.transform,
                    addSculptureController: false,
                    addCollider: false,
                    normalizeScale: false,
                    scaleMultiplier: 1f);

                while (!loadTask.IsCompleted)
                    yield return null;

                GameObject go = loadTask.Result;
                if (go == null)
                    continue;

                go.transform.position = ToVector3(placement.Position);
                go.transform.rotation = ToQuaternion(placement.Rotation);
                go.transform.localScale = GetPersistedPlacementScale(placement);
                loadedProps.Add(go);
            }

            if (loadedProps.Count > 0)
            {
                ClearRuntimeDisplay();
                if (TryBuildCombinedMesh(loadedProps, out Mesh combinedMesh, out Material[] combinedMaterials, out Bounds sourceWorldBounds))
                {
                    ShowCombinedMeshOnPedestal(combinedMesh, combinedMaterials);
                    if (_runtimeDisplay != null)
                    {
                        var blockers = FindFirstObjectByType<SandboxViewBlockerController>();
                        blockers?.AttachBlockersToPedestalDisplay(_runtimeDisplay.transform, sourceWorldBounds);
                    }
                }
            }

            Destroy(tempRoot);
            ClearMainNamePlatePrompt();
            _loadPersistedStateRoutine = null;
        }

        private IEnumerator SaveCurrentSessionStateDeferred(Mesh combinedMesh, Material[] combinedMaterials)
        {
            yield return null;
            SaveCurrentSessionState(combinedMesh, combinedMaterials);
        }

        private void SaveCurrentSessionState(Mesh combinedMesh, Material[] combinedMaterials)
        {
            try
            {
                PersistedPedestalState state = BuildCurrentSessionState(combinedMesh, combinedMaterials);
                if (state == null)
                    return;

                string path = GetPersistedStatePath();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonConvert.SerializeObject(state, Formatting.None));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SandboxPedestalModelBuilder] Failed to save persisted pedestal state: {e.Message}");
            }
        }

        private PersistedPedestalState BuildCurrentSessionState(Mesh combinedMesh, Material[] combinedMaterials)
        {
            ResolveReferences();

            string promptText = _sandbox?.SelectedPrompt?.DisplayText;
            if (string.IsNullOrWhiteSpace(promptText) || combinedMesh == null || combinedMaterials == null)
                return null;

            CollectTrackedProps();

            var placements = new List<PersistedPlacement>();
            for (int i = 0; i < _trackedPropsScratch.Count; i++)
            {
                GameObject go = _trackedPropsScratch[i];
                if (go == null)
                    continue;

                var metadata = go.GetComponent<PlacedPropMetadata>();
                if (metadata == null || string.IsNullOrWhiteSpace(metadata.GlbPath))
                    continue;

                placements.Add(new PersistedPlacement
                {
                    GlbPath = metadata.GlbPath,
                    Position = ToArray(go.transform.position),
                    Rotation = ToArray(go.transform.rotation),
                    WorldScale = ToArray(go.transform.lossyScale),
                    LocalScale = ToArray(go.transform.localScale),
                    IsPlayer = metadata.IsPlayerPlaced,
                });
            }

            if (placements.Count == 0 && _sandbox?.StyleProfile != null)
                placements = BuildPlacementsFromStyleHistory(_sandbox.StyleProfile.History);

            return new PersistedPedestalState
            {
                PromptText = promptText,
                CombinedMesh = CaptureCombinedMesh(combinedMesh),
                Materials = CaptureMaterialSnapshots(combinedMaterials),
                Placements = placements
            };
        }

        private static List<PersistedPlacement> BuildPlacementsFromStyleHistory(IReadOnlyList<PlacementRecord> history)
        {
            var placements = new List<PersistedPlacement>();
            if (history == null)
                return placements;

            for (int i = 0; i < history.Count; i++)
            {
                PlacementRecord record = history[i];
                if (record == null || string.IsNullOrWhiteSpace(record.GlbPath))
                    continue;

                placements.Add(new PersistedPlacement
                {
                    GlbPath = record.GlbPath,
                    Position = ToArray(record.Position),
                    Rotation = ToArray(record.Rotation),
                    LocalScale = ToArray(record.LocalScale),
                    IsPlayer = record.IsPlayer,
                });
            }

            return placements;
        }

        private bool TryRestoreCachedCombinedDisplay(PersistedPedestalState state)
        {
            if (state?.CombinedMesh == null || state.Materials == null || state.Materials.Count == 0)
                return false;

            Mesh restoredMesh = RestoreCombinedMesh(state.CombinedMesh);
            Material[] restoredMaterials = RestoreMaterialSnapshots(state.Materials);
            if (!IsValidRestoredMesh(restoredMesh))
                return false;

            restoredMaterials = EnsureVisibleMaterialSet(restoredMesh, restoredMaterials);
            if (restoredMaterials == null || restoredMaterials.Length == 0)
                return false;

            ClearRuntimeDisplay();
            ShowCombinedMeshOnPedestal(restoredMesh, restoredMaterials);
            Debug.Log("[SandboxPedestalModelBuilder] Restored cached pedestal display.");
            return true;
        }

        private PersistedCombinedMesh CaptureCombinedMesh(Mesh mesh)
        {
            if (mesh == null)
                return null;

            var persisted = new PersistedCombinedMesh
            {
                Vertices = Flatten(mesh.vertices),
                Normals = Flatten(mesh.normals),
                Uvs = Flatten(mesh.uv)
            };

            for (int i = 0; i < mesh.subMeshCount; i++)
                persisted.SubMeshTriangles.Add(mesh.GetTriangles(i));

            return persisted;
        }

        private List<PersistedMaterialSnapshot> CaptureMaterialSnapshots(Material[] materials)
        {
            var snapshots = new List<PersistedMaterialSnapshot>();
            if (materials == null)
                return snapshots;

            for (int i = 0; i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null)
                    continue;

                var snapshot = new PersistedMaterialSnapshot
                {
                    ShaderName = material.shader != null ? material.shader.name : string.Empty,
                    BaseColor = ToArray(GetMaterialBaseColor(material)),
                    Metallic = material.HasProperty(MetallicPropertyId) ? material.GetFloat(MetallicPropertyId) : 0f,
                    Smoothness = material.HasProperty(SmoothnessPropertyId)
                        ? material.GetFloat(SmoothnessPropertyId)
                        : (material.HasProperty(GlossinessPropertyId) ? material.GetFloat(GlossinessPropertyId) : 0f),
                    MainTextureScale = ToArray(GetMaterialMainTextureScale(material)),
                    MainTextureOffset = ToArray(GetMaterialMainTextureOffset(material))
                };

                snapshots.Add(snapshot);
            }

            return snapshots;
        }

        private Mesh RestoreCombinedMesh(PersistedCombinedMesh persisted)
        {
            if (persisted == null || persisted.Vertices == null || persisted.Vertices.Length == 0)
                return null;

            var mesh = new Mesh
            {
                name = "PersistedSandboxCombinedMesh",
                indexFormat = UnityEngine.Rendering.IndexFormat.UInt32
            };

            mesh.vertices = ExpandVector3(persisted.Vertices);

            Vector3[] normals = ExpandVector3(persisted.Normals);
            if (normals.Length == mesh.vertexCount)
                mesh.normals = normals;

            Vector2[] uvs = ExpandVector2(persisted.Uvs);
            if (uvs.Length == mesh.vertexCount)
                mesh.uv = uvs;

            int subMeshCount = persisted.SubMeshTriangles != null ? persisted.SubMeshTriangles.Count : 0;
            mesh.subMeshCount = Mathf.Max(1, subMeshCount);
            if (subMeshCount > 0)
            {
                for (int i = 0; i < subMeshCount; i++)
                    mesh.SetTriangles(persisted.SubMeshTriangles[i] ?? Array.Empty<int>(), i);
            }
            else
            {
                mesh.SetTriangles(Array.Empty<int>(), 0);
            }

            if (normals.Length != mesh.vertexCount)
                mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            if (!IsValidRestoredMesh(mesh))
            {
                UnityEngine.Object.Destroy(mesh);
                return null;
            }

            _generatedMeshes.Add(mesh);
            return mesh;
        }

        private static bool IsValidRestoredMesh(Mesh mesh)
        {
            if (mesh == null || mesh.vertexCount <= 0 || mesh.subMeshCount <= 0)
                return false;

            int totalTriangles = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                totalTriangles += mesh.GetIndexCount(i) > int.MaxValue ? int.MaxValue : (int)mesh.GetIndexCount(i);

            return totalTriangles > 0 && mesh.bounds.size.sqrMagnitude > 0.000001f;
        }

        private Material[] RestoreMaterialSnapshots(List<PersistedMaterialSnapshot> snapshots)
        {
            if (snapshots == null || snapshots.Count == 0)
                return Array.Empty<Material>();

            var restored = new Material[snapshots.Count];
            for (int i = 0; i < snapshots.Count; i++)
            {
                PersistedMaterialSnapshot snapshot = snapshots[i];
                Shader shader = !string.IsNullOrWhiteSpace(snapshot.ShaderName) ? Shader.Find(snapshot.ShaderName) : null;
                if (shader == null)
                    shader = Shader.Find("Universal Render Pipeline/Lit");
                if (shader == null)
                    shader = Shader.Find("Standard");
                if (shader == null)
                    shader = Shader.Find("Universal Render Pipeline/Unlit");
                if (shader == null)
                    continue;

                var material = new Material(shader)
                {
                    name = $"PersistedPedestalMaterial_{i}"
                };
                _generatedMaterials.Add(material);

                ApplyMaterialBaseColor(material, ToColor(snapshot.BaseColor, Color.white));
                if (material.HasProperty(MetallicPropertyId))
                    material.SetFloat(MetallicPropertyId, snapshot.Metallic);
                if (material.HasProperty(SmoothnessPropertyId))
                    material.SetFloat(SmoothnessPropertyId, snapshot.Smoothness);
                else if (material.HasProperty(GlossinessPropertyId))
                    material.SetFloat(GlossinessPropertyId, snapshot.Smoothness);

                SetMaterialMainTextureScale(material, ToVector2(snapshot.MainTextureScale, Vector2.one));
                SetMaterialMainTextureOffset(material, ToVector2(snapshot.MainTextureOffset, Vector2.zero));

                restored[i] = material;
            }

            for (int i = 0; i < restored.Length; i++)
            {
                if (restored[i] != null)
                    continue;

                Shader fallbackShader = Shader.Find("Universal Render Pipeline/Lit");
                if (fallbackShader == null)
                    fallbackShader = Shader.Find("Standard");
                if (fallbackShader == null)
                    continue;

                restored[i] = new Material(fallbackShader)
                {
                    name = $"PersistedPedestalFallbackMaterial_{i}"
                };
                _generatedMaterials.Add(restored[i]);
            }

            return restored;
        }

        private Material[] EnsureVisibleMaterialSet(Mesh mesh, Material[] materials)
        {
            int required = mesh != null ? Mathf.Max(1, mesh.subMeshCount) : 1;
            var visible = new Material[required];

            for (int i = 0; i < required; i++)
            {
                if (materials != null && i < materials.Length && materials[i] != null)
                {
                    visible[i] = materials[i];
                    continue;
                }

                visible[i] = CreateFallbackDisplayMaterial(i);
            }

            return visible;
        }

        private Material CreateFallbackDisplayMaterial(int index)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null)
                shader = Shader.Find("Standard");
            if (shader == null)
                shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
                return null;

            var material = new Material(shader)
            {
                name = $"PersistedPedestalVisibleFallback_{index}"
            };
            ApplyMaterialBaseColor(material, new Color(0.82f, 0.82f, 0.82f, 1f));
            if (material.HasProperty(SmoothnessPropertyId))
                material.SetFloat(SmoothnessPropertyId, 0.15f);
            else if (material.HasProperty(GlossinessPropertyId))
                material.SetFloat(GlossinessPropertyId, 0.15f);

            _generatedMaterials.Add(material);
            return material;
        }

        private PersistedPedestalState TryLoadPersistedState()
        {
            string path = GetPersistedStatePath();
            if (!File.Exists(path))
                return null;

            try
            {
                return JsonConvert.DeserializeObject<PersistedPedestalState>(File.ReadAllText(path));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SandboxPedestalModelBuilder] Failed to load persisted pedestal state: {e.Message}");
                return null;
            }
        }

        private static float[] Flatten(Vector3[] source)
        {
            if (source == null || source.Length == 0)
                return Array.Empty<float>();

            float[] flat = new float[source.Length * 3];
            for (int i = 0; i < source.Length; i++)
            {
                int offset = i * 3;
                flat[offset] = source[i].x;
                flat[offset + 1] = source[i].y;
                flat[offset + 2] = source[i].z;
            }
            return flat;
        }

        private static float[] Flatten(Vector2[] source)
        {
            if (source == null || source.Length == 0)
                return Array.Empty<float>();

            float[] flat = new float[source.Length * 2];
            for (int i = 0; i < source.Length; i++)
            {
                int offset = i * 2;
                flat[offset] = source[i].x;
                flat[offset + 1] = source[i].y;
            }
            return flat;
        }

        private static Vector3[] ExpandVector3(float[] source)
        {
            if (source == null || source.Length < 3)
                return Array.Empty<Vector3>();

            int count = source.Length / 3;
            var expanded = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int offset = i * 3;
                expanded[i] = new Vector3(source[offset], source[offset + 1], source[offset + 2]);
            }
            return expanded;
        }

        private static Vector2[] ExpandVector2(float[] source)
        {
            if (source == null || source.Length < 2)
                return Array.Empty<Vector2>();

            int count = source.Length / 2;
            var expanded = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                int offset = i * 2;
                expanded[i] = new Vector2(source[offset], source[offset + 1]);
            }
            return expanded;
        }

        private static float[] ToArray(Vector3 value) => new[] { value.x, value.y, value.z };
        private static float[] ToArray(Quaternion value) => new[] { value.x, value.y, value.z, value.w };
        private static float[] ToArray(Vector2 value) => new[] { value.x, value.y };
        private static float[] ToArray(Color value) => new[] { value.r, value.g, value.b, value.a };

        private static Vector3 ToVector3(float[] source, Vector3 fallback = default)
        {
            if (source == null || source.Length < 3)
                return fallback;

            return new Vector3(source[0], source[1], source[2]);
        }

        private static Quaternion ToQuaternion(float[] source)
        {
            if (source == null || source.Length < 4)
                return Quaternion.identity;

            return new Quaternion(source[0], source[1], source[2], source[3]);
        }

        private static Vector2 ToVector2(float[] source, Vector2 fallback)
        {
            if (source == null || source.Length < 2)
                return fallback;

            return new Vector2(source[0], source[1]);
        }

        private static Color ToColor(float[] source, Color fallback)
        {
            if (source == null || source.Length < 4)
                return fallback;

            return new Color(source[0], source[1], source[2], source[3]);
        }

        private static Color GetMaterialBaseColor(Material material)
        {
            if (material == null)
                return Color.white;

            if (material.HasProperty(BaseColorPropertyId))
                return material.GetColor(BaseColorPropertyId);
            if (material.HasProperty(LegacyColorPropertyId))
                return material.GetColor(LegacyColorPropertyId);
            return material.color;
        }

        private static void ApplyMaterialBaseColor(Material material, Color color)
        {
            if (material == null)
                return;

            if (material.HasProperty(BaseColorPropertyId))
                material.SetColor(BaseColorPropertyId, color);
            if (material.HasProperty(LegacyColorPropertyId))
                material.SetColor(LegacyColorPropertyId, color);
            material.color = color;
        }

        private static Texture GetMaterialMainTexture(Material material)
        {
            if (material == null)
                return null;

            if (material.HasProperty(BaseMapPropertyId))
                return material.GetTexture(BaseMapPropertyId);
            if (material.HasProperty(MainTexPropertyId))
                return material.GetTexture(MainTexPropertyId);
            return material.mainTexture;
        }

        private static Vector2 GetMaterialMainTextureScale(Material material)
        {
            if (material == null)
                return Vector2.one;

            if (material.HasProperty(BaseMapPropertyId))
                return material.GetTextureScale(BaseMapPropertyId);
            if (material.HasProperty(MainTexPropertyId))
                return material.GetTextureScale(MainTexPropertyId);
            return Vector2.one;
        }

        private static Vector2 GetMaterialMainTextureOffset(Material material)
        {
            if (material == null)
                return Vector2.zero;

            if (material.HasProperty(BaseMapPropertyId))
                return material.GetTextureOffset(BaseMapPropertyId);
            if (material.HasProperty(MainTexPropertyId))
                return material.GetTextureOffset(MainTexPropertyId);
            return Vector2.zero;
        }

        private static void AssignMaterialMainTexture(Material material, Texture2D texture)
        {
            if (material == null || texture == null)
                return;

            if (material.HasProperty(BaseMapPropertyId))
                material.SetTexture(BaseMapPropertyId, texture);
            if (material.HasProperty(MainTexPropertyId))
                material.SetTexture(MainTexPropertyId, texture);
            material.mainTexture = texture;
        }

        private static void SetMaterialMainTextureScale(Material material, Vector2 scale)
        {
            if (material == null)
                return;

            if (material.HasProperty(BaseMapPropertyId))
                material.SetTextureScale(BaseMapPropertyId, scale);
            if (material.HasProperty(MainTexPropertyId))
                material.SetTextureScale(MainTexPropertyId, scale);
        }

        private static void SetMaterialMainTextureOffset(Material material, Vector2 offset)
        {
            if (material == null)
                return;

            if (material.HasProperty(BaseMapPropertyId))
                material.SetTextureOffset(BaseMapPropertyId, offset);
            if (material.HasProperty(MainTexPropertyId))
                material.SetTextureOffset(MainTexPropertyId, offset);
        }

        private static bool TryEncodeTextureToBase64(Texture texture, out string pngBase64)
        {
            pngBase64 = null;
            if (texture == null)
                return false;

            int width = Mathf.Max(1, texture.width);
            int height = Mathf.Max(1, texture.height);
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            RenderTexture previous = RenderTexture.active;

            try
            {
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                var readable = new Texture2D(width, height, TextureFormat.RGBA32, false);
                readable.ReadPixels(new Rect(0f, 0f, width, height), 0, 0);
                readable.Apply();
                pngBase64 = Convert.ToBase64String(readable.EncodeToPNG());
                UnityEngine.Object.Destroy(readable);
                return !string.IsNullOrWhiteSpace(pngBase64);
            }
            catch
            {
                pngBase64 = null;
                return false;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        private static Texture2D RestoreTextureFromBase64(string base64)
        {
            if (string.IsNullOrWhiteSpace(base64))
                return null;

            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    name = "PersistedPedestalTexture"
                };
                if (!texture.LoadImage(bytes, markNonReadable: false))
                {
                    UnityEngine.Object.Destroy(texture);
                    return null;
                }

                texture.wrapMode = TextureWrapMode.Repeat;
                texture.filterMode = FilterMode.Bilinear;
                return texture;
            }
            catch
            {
                return null;
            }
        }

        private Vector3 GetPersistedPlacementScale(PersistedPlacement placement)
        {
            if (placement == null)
                return Vector3.one;

            Vector3 worldScale = ToVector3(placement.WorldScale, Vector3.zero);
            if (worldScale != Vector3.zero)
                return worldScale;

            Vector3 localScale = ToVector3(placement.LocalScale, Vector3.one);
            if (_sandboxRoot != null)
            {
                Vector3 sandboxScale = _sandboxRoot.lossyScale;
                return new Vector3(
                    localScale.x * sandboxScale.x,
                    localScale.y * sandboxScale.y,
                    localScale.z * sandboxScale.z);
            }

            return localScale;
        }

        private static string GetPersistedStatePath()
        {
            return Path.Combine(Application.persistentDataPath, "sessions", PersistedStateFileName);
        }

        private void BuildMiniatureOnMainPedestal(bool savePersistedState = false)
        {
            ResolveReferences();

            if (_mainPedestal == null)
            {
                Debug.LogWarning($"[SandboxPedestalModelBuilder] Could not find pedestal named \"{_mainPedestalName}\".");
                return;
            }

            CollectTrackedProps();
            if (_trackedPropsScratch.Count == 0)
            {
                Debug.LogWarning("[SandboxPedestalModelBuilder] No tracked sandbox props were available to combine.");
                ClearRuntimeDisplay();
                return;
            }

            ClearRuntimeDisplay();

            if (!TryBuildCombinedMesh(_trackedPropsScratch, out Mesh combinedMesh, out Material[] combinedMaterials, out Bounds sourceWorldBounds))
            {
                Debug.LogWarning("[SandboxPedestalModelBuilder] Failed to combine sandbox props into a single display mesh.");
                return;
            }

            ShowCombinedMeshOnPedestal(combinedMesh, combinedMaterials);

            if (_runtimeDisplay != null)
            {
                var blockers = FindFirstObjectByType<SandboxViewBlockerController>();
                blockers?.AttachBlockersToPedestalDisplay(_runtimeDisplay.transform, sourceWorldBounds);
            }

            if (savePersistedState)
                StartCoroutine(SaveCurrentSessionStateDeferred(combinedMesh, combinedMaterials));

            if (_hideSandboxPropsAfterBuild)
                HideTrackedSandboxProps();

            Debug.Log($"[SandboxPedestalModelBuilder] Built combined sandbox miniature from {_trackedPropsScratch.Count} placed props.");
        }

        private void CollectTrackedProps()
        {
            _trackedPropsScratch.Clear();
            PropBudget.Instance?.GetTrackedPlacedProps(_trackedPropsScratch);

            if (_trackedPropsScratch.Count > 0 || _sandboxRoot == null)
                return;

            for (int i = 0; i < _sandboxRoot.childCount; i++)
            {
                Transform child = _sandboxRoot.GetChild(i);
                if (child != null && child.gameObject != null)
                    _trackedPropsScratch.Add(child.gameObject);
            }
        }

        private void ShowCombinedMeshOnPedestal(Mesh combinedMesh, Material[] combinedMaterials)
        {
            if (combinedMesh == null || combinedMaterials == null || _mainPedestal == null)
                return;

            if (_useCleanOverlayLayerForPedestal)
                EnsurePedestalOverlaySetup();

            _runtimeDisplay = new GameObject(RuntimeDisplayName);
            int pedestalLayer = _useCleanOverlayLayerForPedestal
                ? PedestalCleanOverlayLayer
                : _mainPedestal.gameObject.layer;
            SetLayerRecursive(_runtimeDisplay, pedestalLayer);

            var filter = _runtimeDisplay.AddComponent<MeshFilter>();
            filter.sharedMesh = combinedMesh;

            var renderer = _runtimeDisplay.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = combinedMaterials;
            renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;

            PositionDisplayOnPedestal(_runtimeDisplay.transform, combinedMesh.bounds.size);
        }

        private bool TryBuildCombinedMesh(
            IReadOnlyList<GameObject> placedProps,
            out Mesh combinedMesh,
            out Material[] combinedMaterials,
            out Bounds sourceWorldBounds)
        {
            combinedMesh = null;
            combinedMaterials = null;
            sourceWorldBounds = default;

            var parts = new List<MeshPart>();
            if (!TryCollectMeshParts(placedProps, parts, out Bounds sourceBounds))
                return false;

            sourceWorldBounds = sourceBounds;
            Vector3 pivot = GetSourcePivot(sourceBounds);
            var groups = new List<MaterialCombineGroup>();

            for (int i = 0; i < parts.Count; i++)
            {
                MeshPart part = parts[i];
                int subMeshCount = Mathf.Max(1, part.Mesh.subMeshCount);
                for (int subMeshIndex = 0; subMeshIndex < subMeshCount; subMeshIndex++)
                {
                    Material material = ResolveMaterial(part.Materials, subMeshIndex);
                    MaterialCombineGroup group = GetOrCreateGroup(groups, material);
                    group.Instances.Add(new CombineInstance
                    {
                        mesh = part.Mesh,
                        subMeshIndex = Mathf.Min(subMeshIndex, part.Mesh.subMeshCount - 1),
                        transform = Matrix4x4.Translate(-pivot) * part.Transform.localToWorldMatrix
                    });
                }
            }

            var perMaterialMeshes = new List<CombineInstance>(groups.Count);
            combinedMaterials = new Material[groups.Count];

            for (int i = 0; i < groups.Count; i++)
            {
                var materialMesh = new Mesh
                {
                    name = $"SandboxMaterialGroup_{i}",
                    indexFormat = IndexFormat.UInt32
                };
                materialMesh.CombineMeshes(groups[i].Instances.ToArray(), true, true, false);
                materialMesh.RecalculateBounds();

                _generatedMeshes.Add(materialMesh);
                perMaterialMeshes.Add(new CombineInstance
                {
                    mesh = materialMesh,
                    subMeshIndex = 0,
                    transform = Matrix4x4.identity
                });
                combinedMaterials[i] = groups[i].Material;
            }

            combinedMesh = new Mesh
            {
                name = "SandboxCombinedMesh",
                indexFormat = IndexFormat.UInt32
            };
            combinedMesh.CombineMeshes(perMaterialMeshes.ToArray(), false, false, false);
            combinedMesh.RecalculateBounds();
            _generatedMeshes.Add(combinedMesh);
            return true;
        }

        private Vector3 GetSourcePivot(Bounds sourceBounds)
        {
            if (TryGetWorldBounds(_sandboxRoot, out Bounds sandboxBounds))
            {
                return new Vector3(
                    sandboxBounds.center.x,
                    sourceBounds.min.y,
                    sandboxBounds.center.z);
            }

            return new Vector3(sourceBounds.center.x, sourceBounds.min.y, sourceBounds.center.z);
        }

        private static bool TryCollectMeshParts(
            IReadOnlyList<GameObject> placedProps,
            List<MeshPart> parts,
            out Bounds sourceBounds)
        {
            sourceBounds = default;
            bool hasBounds = false;

            for (int i = 0; i < placedProps.Count; i++)
            {
                GameObject root = placedProps[i];
                if (root == null || !root.activeInHierarchy)
                    continue;

                var filters = root.GetComponentsInChildren<MeshFilter>(true);
                for (int filterIndex = 0; filterIndex < filters.Length; filterIndex++)
                {
                    MeshFilter filter = filters[filterIndex];
                    if (filter == null || filter.sharedMesh == null)
                        continue;

                    var renderer = filter.GetComponent<MeshRenderer>();
                    if (renderer == null || !renderer.enabled)
                        continue;

                    var part = new MeshPart
                    {
                        Mesh = filter.sharedMesh,
                        Transform = filter.transform,
                        Materials = renderer.sharedMaterials,
                        RendererBounds = renderer.bounds
                    };
                    parts.Add(part);

                    if (!hasBounds)
                    {
                        sourceBounds = part.RendererBounds;
                        hasBounds = true;
                    }
                    else
                    {
                        sourceBounds.Encapsulate(part.RendererBounds);
                    }
                }
            }

            return hasBounds && parts.Count > 0;
        }

        private static Material ResolveMaterial(Material[] materials, int subMeshIndex)
        {
            if (materials == null || materials.Length == 0)
                return null;

            return materials[Mathf.Min(subMeshIndex, materials.Length - 1)];
        }

        private static MaterialCombineGroup GetOrCreateGroup(List<MaterialCombineGroup> groups, Material material)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (groups[i].Material == material)
                    return groups[i];
            }

            var group = new MaterialCombineGroup
            {
                Material = material
            };
            groups.Add(group);
            return group;
        }

        private void PositionDisplayOnPedestal(Transform display, Vector3 sourceSize)
        {
            if (display == null)
                return;

            if (!TryGetWorldBounds(_mainPedestal, out Bounds pedestalBounds))
            {
                display.position = _mainPedestal.position + Vector3.up * _surfaceOffset;
                display.localScale = Vector3.one;
                return;
            }

            float targetFootprint = Mathf.Max(
                0.05f,
                Mathf.Min(pedestalBounds.size.x, pedestalBounds.size.z) * Mathf.Max(0.01f, _pedestalFootprintFill));
            float targetHeight = Mathf.Max(
                0.05f,
                pedestalBounds.size.y * Mathf.Max(0.01f, _pedestalHeightFill));

            float sourceFootprint = GetSourceFootprint(sourceSize);
            float sourceHeight = Mathf.Max(0.01f, sourceSize.y);

            float footprintScale = targetFootprint / sourceFootprint;
            float heightScale = targetHeight / sourceHeight;
            float uniformScale = Mathf.Max(0.0001f, Mathf.Min(footprintScale, heightScale));

            display.position = new Vector3(
                pedestalBounds.center.x,
                pedestalBounds.max.y + _surfaceOffset + (_useCleanOverlayLayerForPedestal ? _cleanOverlayAdditionalLift : 0f),
                pedestalBounds.center.z);
            display.rotation = Quaternion.identity;
            display.localScale = Vector3.one * uniformScale;
            display.SetParent(_mainPedestal, worldPositionStays: true);
        }

        private float GetSourceFootprint(Vector3 fallbackSourceSize)
        {
            if (TryGetWorldBounds(_sandboxRoot, out Bounds sandboxBounds))
                return Mathf.Max(0.01f, Mathf.Max(sandboxBounds.size.x, sandboxBounds.size.z));

            return Mathf.Max(0.01f, Mathf.Max(fallbackSourceSize.x, fallbackSourceSize.z));
        }

        private void HideTrackedSandboxProps()
        {
            for (int i = 0; i < _trackedPropsScratch.Count; i++)
            {
                if (_trackedPropsScratch[i] != null)
                    _trackedPropsScratch[i].SetActive(false);
            }
        }

        private static bool TryGetWorldBounds(Transform root, out Bounds bounds)
        {
            bounds = default;
            if (root == null)
                return false;

            var collider = root.GetComponent<Collider>();
            if (collider != null)
            {
                bounds = collider.bounds;
                return true;
            }

            var renderers = root.GetComponentsInChildren<Renderer>(true);
            if (renderers == null || renderers.Length == 0)
                return false;

            bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++)
                bounds.Encapsulate(renderers[i].bounds);
            return true;
        }

        private void EnsurePedestalOverlaySetup()
        {
            if (_pedestalBaseCamera == null)
                _pedestalBaseCamera = Camera.main;
            if (_pedestalBaseCamera == null)
                return;

            _pedestalBaseCameraData = _pedestalBaseCamera.GetComponent<UniversalAdditionalCameraData>();
            if (_pedestalBaseCameraData == null)
                return;

            int pedestalMask = 1 << PedestalCleanOverlayLayer;
            _pedestalBaseCamera.cullingMask &= ~pedestalMask;

            Transform existing = _pedestalBaseCamera.transform.Find(PedestalOverlayCameraName);
            if (existing != null)
                _pedestalOverlayCamera = existing.GetComponent<Camera>();

            if (_pedestalOverlayCamera == null)
            {
                var overlayGO = new GameObject(PedestalOverlayCameraName);
                overlayGO.transform.SetParent(_pedestalBaseCamera.transform, false);
                _pedestalOverlayCamera = overlayGO.AddComponent<Camera>();
            }

            _pedestalOverlayCameraData = _pedestalOverlayCamera.GetComponent<UniversalAdditionalCameraData>();
            if (_pedestalOverlayCameraData == null)
                _pedestalOverlayCameraData = _pedestalOverlayCamera.gameObject.AddComponent<UniversalAdditionalCameraData>();

            var listener = _pedestalOverlayCamera.GetComponent<AudioListener>();
            if (listener != null)
                Destroy(listener);

            SyncPedestalOverlayCamera();

            _pedestalOverlayCameraData.renderType = CameraRenderType.Overlay;
            _pedestalOverlayCameraData.renderPostProcessing = false;
            TrySetOverlayClearDepth(_pedestalOverlayCameraData, false);
            _pedestalOverlayCameraData.volumeLayerMask = 0;
            _pedestalOverlayCameraData.volumeTrigger = null;
            TrySetRendererIndex(_pedestalOverlayCameraData, CleanRendererIndex);

            var stack = _pedestalBaseCameraData.cameraStack;
            if (!stack.Contains(_pedestalOverlayCamera))
                stack.Add(_pedestalOverlayCamera);
        }

        private void SyncPedestalOverlayCamera()
        {
            if (_pedestalBaseCamera == null || _pedestalOverlayCamera == null)
                return;

            _pedestalOverlayCamera.transform.localPosition = Vector3.zero;
            _pedestalOverlayCamera.transform.localRotation = Quaternion.identity;

            _pedestalOverlayCamera.orthographic = _pedestalBaseCamera.orthographic;
            _pedestalOverlayCamera.fieldOfView = _pedestalBaseCamera.fieldOfView;
            _pedestalOverlayCamera.orthographicSize = _pedestalBaseCamera.orthographicSize;
            _pedestalOverlayCamera.nearClipPlane = _pedestalBaseCamera.nearClipPlane;
            _pedestalOverlayCamera.farClipPlane = _pedestalBaseCamera.farClipPlane;
            _pedestalOverlayCamera.allowHDR = _pedestalBaseCamera.allowHDR;
            _pedestalOverlayCamera.allowMSAA = false;
            _pedestalOverlayCamera.allowDynamicResolution = _pedestalBaseCamera.allowDynamicResolution;
            _pedestalOverlayCamera.clearFlags = CameraClearFlags.Nothing;
            _pedestalOverlayCamera.cullingMask = 1 << PedestalCleanOverlayLayer;
            _pedestalOverlayCamera.depth = _pedestalBaseCamera.depth + 2f;
        }

        private static void TrySetRendererIndex(UniversalAdditionalCameraData cameraData, int rendererIndex)
        {
            if (cameraData == null)
                return;

            var method = typeof(UniversalAdditionalCameraData).GetMethod(
                "SetRenderer",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new[] { typeof(int) },
                null);

            if (method != null)
            {
                method.Invoke(cameraData, new object[] { rendererIndex });
                return;
            }

            var field = typeof(UniversalAdditionalCameraData).GetField(
                "m_RendererIndex",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (field != null)
                field.SetValue(cameraData, rendererIndex);
        }

        private static void TrySetOverlayClearDepth(UniversalAdditionalCameraData cameraData, bool clearDepth)
        {
            if (cameraData == null)
                return;

            var field = typeof(UniversalAdditionalCameraData).GetField(
                "m_ClearDepth",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (field != null)
                field.SetValue(cameraData, clearDepth);
        }

        private static void SetLayerRecursive(GameObject root, int layer)
        {
            if (root == null)
                return;

            root.layer = layer;
            foreach (Transform child in root.transform)
            {
                if (child != null)
                    SetLayerRecursive(child.gameObject, layer);
            }
        }

        private void EnsureRuntimePromptLabel()
        {
            if (_runtimePromptLabel != null && _runtimePromptFront != null && _runtimePromptBack != null)
                return;

            if (_runtimePromptLabel == null)
            {
                _runtimePromptLabel = new GameObject(RuntimePromptLabelName);
                SetLayerRecursive(_runtimePromptLabel, SystemPropCleanOverlaySetup.SystemPropLayer);
            }

            if (_runtimePromptFront == null)
                _runtimePromptFront = CreatePromptTextFace(_runtimePromptLabel.transform, "FrontPrompt", Quaternion.identity);

            if (_runtimePromptBack == null)
                _runtimePromptBack = CreatePromptTextFace(_runtimePromptLabel.transform, "BackPrompt", Quaternion.Euler(0f, 180f, 0f));
        }

        private TextMesh CreatePromptTextFace(Transform parent, string name, Quaternion localRotation)
        {
            var go = new GameObject(name);
            SetLayerRecursive(go, SystemPropCleanOverlaySetup.SystemPropLayer);
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = localRotation;

            Font font = UiFontResolver.LoadVt323OrFallback();
            var textMesh = go.AddComponent<TextMesh>();
            textMesh.font = font;
            textMesh.fontSize = 64;
            textMesh.characterSize = 0.1f;
            textMesh.anchor = TextAnchor.MiddleCenter;
            textMesh.alignment = TextAlignment.Center;
            textMesh.color = _promptTextColor;
            textMesh.text = string.Empty;

            var renderer = go.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                if (font != null && font.material != null)
                    renderer.sharedMaterial = font.material;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }

            return textMesh;
        }

        private void ApplyPromptText(TextMesh textMesh, string text)
        {
            if (textMesh == null)
                return;

            textMesh.text = text;
            textMesh.color = _promptTextColor;
        }

        private void PositionRuntimePromptLabel()
        {
            if (_runtimePromptLabel == null || _plateTextBox == null)
                return;

            if (!TryGetPlateTextBoxSize(out Vector3 plateSize))
                return;

            _runtimePromptLabel.transform.position = _plateTextBox.position;
            _runtimePromptLabel.transform.rotation = _plateTextBox.rotation;
            _runtimePromptLabel.transform.localScale = Vector3.one;

            float targetWidth = Mathf.Max(0.02f, plateSize.x * Mathf.Max(0.1f, _promptWidthFill));
            float targetHeight = Mathf.Max(0.02f, plateSize.y * Mathf.Max(0.1f, _promptHeightFill));

            var frontRenderer = _runtimePromptFront != null ? _runtimePromptFront.GetComponent<MeshRenderer>() : null;
            float widthScale = 1f;
            float heightScale = 1f;

            if (frontRenderer != null)
            {
                Bounds textBounds = frontRenderer.bounds;
                if (textBounds.size.x > 0.0001f)
                    widthScale = targetWidth / textBounds.size.x;
                if (textBounds.size.y > 0.0001f)
                    heightScale = targetHeight / textBounds.size.y;
            }

            float uniformScale = Mathf.Max(0.0001f, Mathf.Min(widthScale, heightScale));
            _runtimePromptLabel.transform.localScale = Vector3.one * uniformScale;

            float halfDepth = plateSize.z * 0.5f;
            float surfaceOffsetLocal = (halfDepth + Mathf.Max(0.0001f, _promptSurfaceOffset)) / uniformScale;
            if (_runtimePromptFront != null)
                _runtimePromptFront.transform.localPosition = Vector3.forward * surfaceOffsetLocal;
            if (_runtimePromptBack != null)
                _runtimePromptBack.transform.localPosition = Vector3.back * surfaceOffsetLocal;
        }

        private bool TryGetPlateTextBoxSize(out Vector3 plateSize)
        {
            plateSize = default;
            if (_plateTextBox == null)
                return false;

            var filter = _plateTextBox.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null)
                return false;

            plateSize = Vector3.Scale(filter.sharedMesh.bounds.size, _plateTextBox.lossyScale);
            return true;
        }

        private string WrapPromptText(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            int maxChars = Mathf.Max(8, _promptWrapWidth);
            string[] words = text.Split(' ');
            var lines = new List<string>();
            string currentLine = string.Empty;

            for (int i = 0; i < words.Length; i++)
            {
                string word = words[i];
                string candidate = string.IsNullOrEmpty(currentLine) ? word : $"{currentLine} {word}";
                if (candidate.Length <= maxChars || string.IsNullOrEmpty(currentLine))
                {
                    currentLine = candidate;
                    continue;
                }

                lines.Add(currentLine);
                currentLine = word;
            }

            if (!string.IsNullOrEmpty(currentLine))
                lines.Add(currentLine);

            return string.Join("\n", lines);
        }

        private void ClearRuntimeDisplay()
        {
            if (_runtimeDisplay != null)
            {
                Destroy(_runtimeDisplay);
                _runtimeDisplay = null;
            }

            for (int i = 0; i < _generatedMeshes.Count; i++)
            {
                if (_generatedMeshes[i] != null)
                    Destroy(_generatedMeshes[i]);
            }
            _generatedMeshes.Clear();

            for (int i = 0; i < _generatedMaterials.Count; i++)
            {
                if (_generatedMaterials[i] != null)
                    Destroy(_generatedMaterials[i]);
            }
            _generatedMaterials.Clear();

            for (int i = 0; i < _generatedTextures.Count; i++)
            {
                if (_generatedTextures[i] != null)
                    Destroy(_generatedTextures[i]);
            }
            _generatedTextures.Clear();
        }

        private void ClearRuntimePromptLabel()
        {
            if (_runtimePromptLabel != null)
            {
                Destroy(_runtimePromptLabel);
                _runtimePromptLabel = null;
            }

            _runtimePromptFront = null;
            _runtimePromptBack = null;
        }
    }
}
