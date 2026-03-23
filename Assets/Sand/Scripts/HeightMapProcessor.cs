using System.Collections.Generic;
using UnityEngine;
using System.Linq;

namespace Sand.Scripts
{
    public class HeightMapProcessor : MonoBehaviour
    {
        [Header("Inputs")]
        [SerializeField] private Texture2D sourceHeightMap;
        [SerializeField] private RenderTexture footprintRenderTexture;

        [Header("Output")] 
        [SerializeField] private int outputPixelWidth = 8;
        [SerializeField] private Renderer targetRenderer;
        [SerializeField] private string heightMapProperty = "_RuntimeDIST";

        [Header("Behavior")]
        [SerializeField, Range(0f, 1f)] private float collapseValue = 0.0f;
        [SerializeField, Min(0f)] private float recoverDelay = 3f;
        [SerializeField, Range(0f, 1f)] private float footprintThreshold = 0.01f;

        private struct RestoreEvent
        {
            public int PixelIndex;
            public float ExpireTime;
        }

        public Texture2D _runtimeHeightMap;
        private Texture2D _footprintReadTexture;
        private Material _targetMaterial;
        private bool _debugOutputAvailable;

        private float[] _originalR;
        private float[] _currentR;

        private readonly Queue<RestoreEvent> _restoreQueue = new Queue<RestoreEvent>();
        private readonly Dictionary<int, float> _latestExpireByPixel = new Dictionary<int, float>();
        private readonly HashSet<int> _changedPixels = new HashSet<int>();
        private readonly HashSet<int> _touchedPixelsThisFrame = new HashSet<int>();

        private int _heightWidth;
        private int _heightHeight;
        private bool _initialized;

        private void Awake()
        {
            Initialize();
        }

        private void Update()
        {
            if (!_initialized)
            {
                return;
            }

            ReadFootprintAndCollapse(Time.time);
            ProcessRecoveries(Time.time);
            ApplyChangedPixels();
        }

        private void OnDestroy()
        {
            if (Application.isPlaying)
            {
                if (_runtimeHeightMap != null)
                {
                    Destroy(_runtimeHeightMap);
                }

                if (_footprintReadTexture != null)
                {
                    Destroy(_footprintReadTexture);
                }
            }
            else
            {
                if (_runtimeHeightMap != null)
                {
                    DestroyImmediate(_runtimeHeightMap);
                }

                if (_footprintReadTexture != null)
                {
                    DestroyImmediate(_footprintReadTexture);
                }
            }
        }

        private void Initialize()
        {
            if (sourceHeightMap == null || footprintRenderTexture == null)
            {
                Debug.LogWarning("HeightMapProcessor is missing sourceHeightMap or footprintRenderTexture.", this);
                return;
            }

            if (!sourceHeightMap.isReadable)
            {
                Debug.LogError("sourceHeightMap must be Read/Write enabled so original R data can be cached.", this);
                return;
            }

            if (targetRenderer == null)
            {
                targetRenderer = GetComponent<Renderer>();
            }

            if (targetRenderer != null)
            {
                _targetMaterial = targetRenderer.material;
            }

            if (_targetMaterial == null)
            {
                Debug.LogWarning("No target material found. Runtime heightmap will update internally but not be pushed to a material.", this);
            }

            _heightWidth = sourceHeightMap.width;
            _heightHeight = sourceHeightMap.height;

            var sourcePixels = sourceHeightMap.GetPixels();
            var pixelCount = sourcePixels.Length;

            _originalR = new float[pixelCount];
            _currentR = new float[pixelCount];

            _runtimeHeightMap = new Texture2D(_heightWidth, _heightHeight, TextureFormat.R16, false, true)
            {
                wrapMode = sourceHeightMap.wrapMode,
                filterMode = sourceHeightMap.filterMode,
                name = sourceHeightMap.name + "_Runtime"
            };

            for (int i = 0; i < pixelCount; i++)
            {
                var r = sourcePixels[i].r;
                _originalR[i] = r;
                _currentR[i] = r;
                sourcePixels[i] = new Color(r, 0f, 0f, 1f);
            }

            _runtimeHeightMap.SetPixels(sourcePixels);
            _runtimeHeightMap.Apply(false, false);

            _footprintReadTexture = new Texture2D(footprintRenderTexture.width, footprintRenderTexture.height, TextureFormat.RGBA32, false, true)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Point,
                name = "FootprintReadback"
            };

            if (_targetMaterial != null && !string.IsNullOrEmpty(heightMapProperty))
            {
                if (!_targetMaterial.HasProperty(heightMapProperty))
                {
                    Debug.LogWarning($"Target material does not have a property named {heightMapProperty}. Runtime heightmap will not be set on the material.", this);
                }
                else
                {
                    _targetMaterial.SetTexture(heightMapProperty, _runtimeHeightMap);
                }
            }
            
            _initialized = true;
         }

        private void ReadFootprintAndCollapse(float now)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = footprintRenderTexture;
            _footprintReadTexture.ReadPixels(new Rect(0, 0, footprintRenderTexture.width, footprintRenderTexture.height), 0, 0, false);
            _footprintReadTexture.Apply(false, false);
            RenderTexture.active = previous;

            var footprintPixels = _footprintReadTexture.GetPixels32();
            var footprintSize = footprintRenderTexture.width;

            _touchedPixelsThisFrame.Clear();

            for (int fy = 0; fy < footprintSize; fy++)
            {
                for (int fx = 0; fx < footprintSize; fx++)
                {
                    var footPixel = footprintPixels[fy * footprintSize + fx];
                    var maxChannel = Mathf.Max(footPixel.r, Mathf.Max(footPixel.g, footPixel.b)) / 255f;
                    if (maxChannel <= footprintThreshold)
                    {
                        continue;
                    }

                    // Map footprint pixel center -> normalized UV -> heightmap pixel.
                    var u = 1.0f - (fx + 0.5f) / footprintSize;
                    var v = (fy + 0.5f) / footprintSize;
                    var hx = Mathf.Clamp((int)(u * _heightWidth), 0, _heightWidth - 1);
                    var hy = Mathf.Clamp((int)(v * _heightHeight), 0, _heightHeight - 1);
                    var hIndex = hy * _heightWidth + hx;

                    if (!_touchedPixelsThisFrame.Add(hIndex))
                    {
                        continue;
                    }

                    CollapsePixel(hIndex, now);
                }
            }
        }

        private void CollapsePixel(int pixelIndex, float now)
        {
            if (!Mathf.Approximately(_currentR[pixelIndex], collapseValue))
            {
                _currentR[pixelIndex] = collapseValue;
                _changedPixels.Add(pixelIndex);
            }

            var expire = now + recoverDelay;
            _latestExpireByPixel[pixelIndex] = expire;
            _restoreQueue.Enqueue(new RestoreEvent
            {
                PixelIndex = pixelIndex,
                ExpireTime = expire
            });
        }

        private void ProcessRecoveries(float now)
        {
            while (_restoreQueue.Count > 0 && _restoreQueue.Peek().ExpireTime <= now)
            {
                var evt = _restoreQueue.Dequeue();

                if (!_latestExpireByPixel.TryGetValue(evt.PixelIndex, out var latestExpire))
                {
                    continue;
                }

                // Ignore stale queue items when the same pixel has been stepped on again.
                if (Mathf.Abs(latestExpire - evt.ExpireTime) > 0.0001f)
                {
                    continue;
                }

                _latestExpireByPixel.Remove(evt.PixelIndex);
                var restoreValue = _originalR[evt.PixelIndex];
                if (!Mathf.Approximately(_currentR[evt.PixelIndex], restoreValue))
                {
                    _currentR[evt.PixelIndex] = restoreValue;
                    _changedPixels.Add(evt.PixelIndex);
                }
            }
        }

        private void ApplyChangedPixels()
        {
            if (_changedPixels.Count == 0)
            {
                return;
            }

            foreach (var pixelIndex in _changedPixels)
            {
                var x = pixelIndex % _heightWidth;
                var y = pixelIndex / _heightWidth;
                // _runtimeHeightMap.SetPixel(x, y, new Color(_currentR[pixelIndex], 0f, 0f, 1f));
                // _runtimeHeightMap.SetPixels(x, y, outputPixelWidth, outputPixelWidth, Enumerable.Repeat(new Color(_currentR[pixelIndex], 0f, 0f, 1f), 64).ToArray());
                SetCirclePixels(_runtimeHeightMap, x, y, outputPixelWidth / 2, _currentR[pixelIndex]);
            }

            _runtimeHeightMap.Apply(false, false);
            _changedPixels.Clear();
        }

        private static void SetCirclePixels(Texture2D tex, int x, int y, int radius, float color)
        {
            int x0 = Mathf.Max(x - radius, 0);
            int x1 = Mathf.Min(x + radius, tex.width - 1);
            int y0 = Mathf.Max(y - radius, 0);
            int y1 = Mathf.Min(y + radius, tex.height - 1);
            int r2 = radius * radius;

            for (int j = y0; j <= y1; j++)
            {
                for (int i = x0; i <= x1; i++)
                {
                    int d2 = (i - x) * (i - x) + (j - y) * (j - y);
                    float c = SampleColor(d2, r2, color, tex.GetPixel(i, j).r);
                    if (d2 <= r2)
                    {
                        tex.SetPixel(i, j, new Color(c, 0f, 0f, 1f));
                    }
                }
            }
        }

        private static float SampleColor(int dist2, int radius2, float color, float origin)
        {
            if (dist2 <= 0)
            {
                return origin;
            }

            if (radius2 <= 0 || dist2 >= radius2)
            {
                return color;
            }

            float t = Mathf.Clamp01(dist2 / (float)radius2);
            float smoothT = t * t * t * (t * (t * 6f - 15f) + 10f);
            return Mathf.Lerp(origin, color, smoothT);
        }
     }
 }
