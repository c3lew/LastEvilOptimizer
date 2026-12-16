using System;
using UnityEngine;
using UnityEngine.Profiling;
using LastEvilOptimizer.Patches;

namespace LastEvilOptimizer
{
    internal sealed class PerfHud
    {
        private const int WindowSize = 120;
        private readonly float[] _frameTimes = new float[WindowSize];
        private int _sampleIndex;
        private int _sampleCount;
        private float _smoothedFps = 60f;
        private float _worstFrameMs;
        private float _avgFrameMs;
        private float _uiRefreshTimer;
        private int _lastGc0;
        private int _gc0PerSec;
        private float _gcTimer;
        private int _gc0Accum;
        private GUIStyle _boxStyle;
        private GUIStyle _labelStyle;

        public float SmoothedFps => _smoothedFps;
        public float AvgFrameMs => _avgFrameMs;
        public float WorstFrameMs => _worstFrameMs;
        public int GcCountTotal => GC.CollectionCount(0);
        public int GcPerSec => _gc0PerSec;

        public void Update(float dt)
        {
            if (Input.GetKeyDown(KeyCode.F9))
            {
                Main.Settings.ShowPerformanceHud = !Main.Settings.ShowPerformanceHud;
            }

            float unscaled = Time.unscaledDeltaTime;
            if (unscaled > 0f && unscaled < 1f)
            {
                float ms = unscaled * 1000f;
                _frameTimes[_sampleIndex] = ms;
                _sampleIndex = (_sampleIndex + 1) % WindowSize;
                if (_sampleCount < WindowSize)
                {
                    _sampleCount++;
                }

                float instFps = 1f / unscaled;
                _smoothedFps = Mathf.Lerp(_smoothedFps, instFps, 0.08f);
            }

            int curGc0 = GC.CollectionCount(0);
            if (_lastGc0 == 0)
            {
                _lastGc0 = curGc0;
            }
            else if (curGc0 > _lastGc0)
            {
                _gc0Accum += (curGc0 - _lastGc0);
                _lastGc0 = curGc0;
            }

            _gcTimer += unscaled;
            if (_gcTimer >= 1f)
            {
                _gc0PerSec = _gc0Accum;
                _gc0Accum = 0;
                _gcTimer = 0f;
            }

            _uiRefreshTimer += unscaled;
            if (_uiRefreshTimer >= 0.25f && _sampleCount > 0)
            {
                _uiRefreshTimer = 0f;
                float sum = 0f;
                float worst = 0f;
                for (int i = 0; i < _sampleCount; i++)
                {
                    float v = _frameTimes[i];
                    sum += v;
                    if (v > worst) worst = v;
                }
                _avgFrameMs = sum / _sampleCount;
                _worstFrameMs = worst;
            }
        }

        public void OnGUI()
        {
            if (!Main.Enabled || !Main.Settings.ShowPerformanceHud)
            {
                return;
            }

            if (_boxStyle == null)
            {
                _boxStyle = new GUIStyle(GUI.skin.box);
                _labelStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 13,
                    normal = { textColor = Color.white }
                };
            }

            float monoMb = Profiler.GetMonoUsedSizeLong() / (1024f * 1024f);
            Rect rect = new Rect(12f, 12f, 295f, 118f);
            GUI.Box(rect, GUIContent.none, _boxStyle);
            GUILayout.BeginArea(new Rect(rect.x + 8f, rect.y + 6f, rect.width - 16f, rect.height - 12f));
            GUILayout.Label($"Last Evil Optimizer [F9]  FPS: {_smoothedFps:F1}", _labelStyle);
            GUILayout.Label($"Frame: {_avgFrameMs:F2} ms  (Worst: {_worstFrameMs:F1} ms)", _labelStyle);
            GUILayout.Label($"Mono Heap: {monoMb:F0} MB | GC: {GcCountTotal} ({_gc0PerSec}/s)", _labelStyle);
            GUILayout.Label($"Auto-GC Blocked: {AutoGcAndFrameRatePatch.BlockedAutoGcCount} | Obi Skip: {ObiFluidAndPhysicsPatch.SkippedFluidFrames}", _labelStyle);
            GUILayout.EndArea();
        }
    }
}
