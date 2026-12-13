using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace YOPO.SIM {
    public sealed class W1Capture : MonoBehaviour {
        private const int BatchFrames = 48;
        private const int ImageWidth = 640;
        private const int ImageHeight = 480;

        [Serializable]
        private sealed class FrameMeta {
            public int frame_id;
            public string rgb;
            public string gt;
            public string target_kind;
            public string target_object;
            public float[] camera_world_position;
            public float[] camera_world_rotation_xyzw;
            public float[] robot_world_position;
            public float robot_ros_yaw_deg;
            public float camera_vertical_fov_deg;
            public float camera_horizontal_fov_deg;
            public int image_width;
            public int image_height;
            public int gt_hazard_pixels;
            public float rgb_pure_black_fraction;
            public float rgb_pure_white_fraction;
        }

        [Serializable]
        private sealed class TerrainMeta {
            public string file;
            public int width;
            public int height;
            public float[] origin_unity;
            public float[] size_unity;
            public string layout;
        }

        private sealed class RenderState {
            public Renderer renderer;
            public Material[] materials;
        }

        private Camera _camera;
        private Transform _robot;
        private Rigidbody _body;
        private Terrain _terrain;
        private bool _running;
        private string _outputDir;
        private Material _black;
        private Material _white;
        private int _lastHazardPixels;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install() {
            if (SceneManager.GetActiveScene().name != "EvaluationScene") {
                return;
            }
            GameObject host = new GameObject("W1Capture");
            host.AddComponent<W1Capture>();
        }

        private void Start() {
            foreach (Camera candidate in FindObjectsOfType<Camera>()) {
                if (candidate.name.IndexOf("RGBCamera", StringComparison.OrdinalIgnoreCase) >= 0) {
                    _camera = candidate;
                    break;
                }
            }
            if (_camera == null) {
                Debug.LogError("W1Capture: RGBCamera_ros not found.");
                enabled = false;
                return;
            }
            _body = _camera.GetComponentInParent<Rigidbody>();
            _robot = _body != null ? _body.transform : _camera.transform.root;
            _terrain = Terrain.activeTerrain;
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) {
                Debug.LogError("W1Capture: URP Unlit shader not found.");
                enabled = false;
                return;
            }
            _black = new Material(shader);
            _white = new Material(shader);
            _black.SetColor("_BaseColor", Color.black);
            _white.SetColor("_BaseColor", Color.white);
            Debug.Log("W1Capture ready: F8 = capture 48 frames, F9 = capture one frame. Output: W1Data.");
        }

        private void Update() {
            if (!_running && Input.GetKeyDown(KeyCode.F8)) {
                StartCoroutine(Capture(BatchFrames));
            }
            if (!_running && Input.GetKeyDown(KeyCode.F9)) {
                StartCoroutine(Capture(1));
            }
        }

        private IEnumerator Capture(int count) {
            if (_terrain == null) {
                Debug.LogError("W1Capture: no active terrain.");
                yield break;
            }
            _running = true;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            _outputDir = Path.Combine(Directory.GetParent(Application.dataPath).FullName,
                Path.Combine("W1Data", "run_" + stamp));
            Directory.CreateDirectory(Path.Combine(_outputDir, "frames"));
            ExportTerrain();
            EnsureConfusers();
            List<Renderer> water = new List<Renderer>();
            List<Renderer> asphalt = new List<Renderer>();
            List<Renderer> shadow = new List<Renderer>();
            CollectTargets(water, asphalt, shadow);
            Debug.Log($"W1Capture targets: water={water.Count}, wet_asphalt={asphalt.Count}, soft_shadow={shadow.Count}");
            if (water.Count == 0) {
                Debug.LogError("W1Capture: no hazard renderers found. Wait for PuddleRandomizer, then press F8 again.");
                _running = false;
                yield break;
            }

            bool wasKinematic = _body != null && _body.isKinematic;
            Quaternion cameraLocalRotation = _camera.transform.localRotation;
            Terrain[] terrains = Terrain.activeTerrains;
            bool[] foliageSettings = new bool[terrains.Length];
            for (int i = 0; i < terrains.Length; i++) {
                foliageSettings[i] = terrains[i].drawTreesAndFoliage;
                terrains[i].drawTreesAndFoliage = false;
            }
            if (_body != null) {
                _body.isKinematic = true;
            }
            UnityEngine.Random.InitState(20261213);
            using (StreamWriter metadata = new StreamWriter(Path.Combine(_outputDir, "metadata.jsonl"))) {
                for (int i = 0; i < count; i++) {
                    string kind = i % 6 == 4 ? "wet_asphalt" : i % 6 == 5 ? "soft_shadow" : "water";
                    List<Renderer> candidates = kind == "wet_asphalt" ? asphalt : kind == "soft_shadow" ? shadow : water;
                    if (candidates.Count == 0) {
                        kind = "water";
                        candidates = water;
                    }
                    Renderer target = candidates[UnityEngine.Random.Range(0, candidates.Count)];
                    PlaceRobot(target);
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForFixedUpdate();
                    yield return new WaitForEndOfFrame();
                    yield return CapturePair(i, kind, target, metadata);
                    Debug.Log($"W1Capture saved frame {i + 1}/{count}, target={kind}, gt_pixels={_lastHazardPixels}");
                }
            }
            if (_body != null) {
                _body.isKinematic = wasKinematic;
            }
            _camera.transform.localRotation = cameraLocalRotation;
            for (int i = 0; i < terrains.Length; i++) {
                terrains[i].drawTreesAndFoliage = foliageSettings[i];
            }
            Debug.Log($"W1Capture COMPLETE: {_outputDir}");
            _running = false;
        }

        private void EnsureConfusers() {
#if UNITY_EDITOR
            List<Renderer> hazards = new List<Renderer>();
            List<Renderer> asphalt = new List<Renderer>();
            List<Renderer> shadow = new List<Renderer>();
            CollectTargets(hazards, asphalt, shadow);
            if (hazards.Count == 0 || (asphalt.Count > 0 && shadow.Count > 0)) {
                return;
            }
            Vector3 center = hazards[0].bounds.center;
            float offset = hazards[0].bounds.extents.x + 3f;
            if (asphalt.Count == 0) {
                GameObject prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(
                    "Assets/Prefabs/WetAsphaltTemp.prefab");
                if (prefab != null) {
                    Vector3 position = center + Vector3.right * offset;
                    position.y = _terrain.SampleHeight(position) + _terrain.GetPosition().y + 0.03f;
                    GameObject instance = Instantiate(prefab, position, Quaternion.identity);
                    instance.name = "W1_WetAsphalt";
                }
            }
            if (shadow.Count == 0) {
                GameObject prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(
                    "Assets/Prefabs/ShadowBlobTemp.prefab");
                if (prefab != null) {
                    Vector3 position = center - Vector3.right * offset;
                    position.y = _terrain.SampleHeight(position) + _terrain.GetPosition().y + 0.035f;
                    GameObject instance = Instantiate(prefab, position, Quaternion.identity);
                    instance.name = "W1_SoftShadow";
                }
            }
#endif
        }

        private void CollectTargets(List<Renderer> water, List<Renderer> asphalt, List<Renderer> shadow) {
            foreach (Renderer renderer in FindObjectsOfType<Renderer>()) {
                foreach (Material material in renderer.sharedMaterials) {
                    if (material == null) {
                        continue;
                    }
                    string name = material.name.ToLowerInvariant();
                    if (name.Contains("vlmwater") || name.Contains("vlmsand") || name.Contains("mud")) {
                        water.Add(renderer);
                    }
                    else if (name.Contains("wetasphalt")) {
                        asphalt.Add(renderer);
                    }
                    else if (name.Contains("softshadow")) {
                        shadow.Add(renderer);
                    }
                    break;
                }
            }
        }

        private static bool IsHazard(Material material) {
            if (material == null) {
                return false;
            }
            string name = material.name.ToLowerInvariant();
            return name.Contains("vlmwater") || name.Contains("vlmsand") || name.Contains("mud");
        }

        private void PlaceRobot(Renderer target) {
            Vector3 center = target.bounds.center;
            float angle = UnityEngine.Random.Range(0f, 2f * Mathf.PI);
            float distance = UnityEngine.Random.Range(6f, 9f);
            Vector3 position = center + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * distance;
            position.y = _terrain.SampleHeight(position) + _terrain.GetPosition().y + 0.05f;
            Vector3 forward = center - position;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.01f) {
                forward = Vector3.forward;
            }
            _robot.SetPositionAndRotation(position, Quaternion.LookRotation(forward.normalized, Vector3.up));
            if (_body != null) {
                _body.position = position;
                _body.rotation = _robot.rotation;
            }
            Vector3 lookDirection = center - _camera.transform.position;
            if (lookDirection.sqrMagnitude > 0.01f) {
                _camera.transform.rotation = Quaternion.LookRotation(lookDirection.normalized, Vector3.up);
            }
        }

        private IEnumerator CapturePair(int index, string kind, Renderer target, StreamWriter metadata) {
            Texture2D rgb = ReadCameraTexture();
            File.WriteAllBytes(Path.Combine(_outputDir, "frames", $"rgb_{index:D4}.png"), rgb.EncodeToPNG());

            RenderState[] states = SaveAndReplaceMaterials();
            Terrain[] terrains = Terrain.activeTerrains;
            Material[] terrainMaterials = new Material[terrains.Length];
            for (int i = 0; i < terrains.Length; i++) {
                terrainMaterials[i] = terrains[i].materialTemplate;
                terrains[i].materialTemplate = _black;
            }
            CameraClearFlags clearFlags = _camera.clearFlags;
            Color background = _camera.backgroundColor;
            bool postProcessing = _camera.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>()?.renderPostProcessing ?? false;
            UnityEngine.Rendering.Universal.UniversalAdditionalCameraData cameraData =
                _camera.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.backgroundColor = Color.black;
            if (cameraData != null) {
                cameraData.renderPostProcessing = false;
            }
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();
            Texture2D gt = ReadCameraTexture();
            File.WriteAllBytes(Path.Combine(_outputDir, "frames", $"gt_{index:D4}.png"), gt.EncodeToPNG());

            foreach (RenderState state in states) {
                state.renderer.sharedMaterials = state.materials;
            }
            for (int i = 0; i < terrains.Length; i++) {
                terrains[i].materialTemplate = terrainMaterials[i];
            }
            _camera.clearFlags = clearFlags;
            _camera.backgroundColor = background;
            if (cameraData != null) {
                cameraData.renderPostProcessing = postProcessing;
            }

            Color32[] rgbPixels = rgb.GetPixels32();
            Color32[] gtPixels = gt.GetPixels32();
            int hazardPixels = 0;
            int blackPixels = 0;
            int whitePixels = 0;
            for (int i = 0; i < rgbPixels.Length; i++) {
                Color32 rp = rgbPixels[i];
                Color32 gp = gtPixels[i];
                if (gp.r >= 128 && gp.g >= 128 && gp.b >= 128) {
                    hazardPixels++;
                }
                if (rp.r == 0 && rp.g == 0 && rp.b == 0) {
                    blackPixels++;
                }
                if (rp.r == 255 && rp.g == 255 && rp.b == 255) {
                    whitePixels++;
                }
            }
            _lastHazardPixels = hazardPixels;
            Vector3 cam = _camera.transform.position;
            Quaternion rotation = _camera.transform.rotation;
            Vector3 robot = _robot.position;
            FrameMeta meta = new FrameMeta {
                frame_id = index,
                rgb = $"frames/rgb_{index:D4}.png",
                gt = $"frames/gt_{index:D4}.png",
                target_kind = kind,
                target_object = target.name,
                camera_world_position = new[] { cam.x, cam.y, cam.z },
                camera_world_rotation_xyzw = new[] { rotation.x, rotation.y, rotation.z, rotation.w },
                robot_world_position = new[] { robot.x, robot.y, robot.z },
                robot_ros_yaw_deg = (360f - _robot.eulerAngles.y) % 360f,
                camera_vertical_fov_deg = _camera.fieldOfView,
                camera_horizontal_fov_deg = Camera.VerticalToHorizontalFieldOfView(
                    _camera.fieldOfView, ImageWidth / (float)ImageHeight),
                image_width = ImageWidth,
                image_height = ImageHeight,
                gt_hazard_pixels = hazardPixels,
                rgb_pure_black_fraction = blackPixels / (float)rgbPixels.Length,
                rgb_pure_white_fraction = whitePixels / (float)rgbPixels.Length,
            };
            metadata.WriteLine(JsonUtility.ToJson(meta));
            metadata.Flush();
            Destroy(rgb);
            Destroy(gt);
            yield return new WaitForEndOfFrame();
        }

        private RenderState[] SaveAndReplaceMaterials() {
            Renderer[] renderers = FindObjectsOfType<Renderer>();
            RenderState[] states = new RenderState[renderers.Length];
            for (int i = 0; i < renderers.Length; i++) {
                Renderer renderer = renderers[i];
                Material[] original = renderer.sharedMaterials;
                Material[] replacement = new Material[original.Length];
                bool hazard = false;
                foreach (Material material in original) {
                    hazard |= IsHazard(material);
                }
                for (int j = 0; j < original.Length; j++) {
                    replacement[j] = hazard ? _white : _black;
                }
                states[i] = new RenderState { renderer = renderer, materials = original };
                renderer.sharedMaterials = replacement;
            }
            return states;
        }

        private Texture2D ReadCameraTexture() {
            RenderTexture source = _camera.targetTexture;
            if (source == null || source.width != ImageWidth || source.height != ImageHeight) {
                throw new InvalidOperationException("W1Capture requires the RGB sensor target texture at 640x480.");
            }
            RenderTexture previous = RenderTexture.active;
            Texture2D texture = new Texture2D(ImageWidth, ImageHeight, TextureFormat.RGB24, false);
            RenderTexture.active = source;
            texture.ReadPixels(new Rect(0, 0, ImageWidth, ImageHeight), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            return texture;
        }

        private void ExportTerrain() {
            TerrainData data = _terrain.terrainData;
            int width = data.heightmapResolution;
            int height = data.heightmapResolution;
            float[,] heights = data.GetHeights(0, 0, width, height);
            string file = "terrain_height.f32";
            using (BinaryWriter writer = new BinaryWriter(File.Open(Path.Combine(_outputDir, file), FileMode.Create))) {
                for (int z = 0; z < height; z++) {
                    for (int x = 0; x < width; x++) {
                        writer.Write(heights[z, x] * data.size.y);
                    }
                }
            }
            Vector3 origin = _terrain.GetPosition();
            Vector3 size = data.size;
            TerrainMeta meta = new TerrainMeta {
                file = file,
                width = width,
                height = height,
                origin_unity = new[] { origin.x, origin.y, origin.z },
                size_unity = new[] { size.x, size.y, size.z },
                layout = "row_major_z_then_x__values_are_relative_height_meters",
            };
            File.WriteAllText(Path.Combine(_outputDir, "terrain.json"), JsonUtility.ToJson(meta, true));
        }

        private void OnDestroy() {
            if (_black != null) {
                Destroy(_black);
            }
            if (_white != null) {
                Destroy(_white);
            }
        }
    }
}
