using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Il2CppRUMBLE.Managers;
using Il2CppRUMBLE.Players.Subsystems;
using Il2CppRUMBLE.Utilities;
using MelonLoader;
using RumbleModUI;
using UnityEngine;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(FuryOfTheFallen.FuryOfTheFallenMod), "Fury of the Fallen", "1.0.1", "Nano")]
[assembly: MelonColor(127, 52, 235, 131)]
[assembly: MelonGame("Buckethead Entertainment", "RUMBLE")]

namespace FuryOfTheFallen
{
    public sealed class FuryOfTheFallenMod : MelonMod
    {
        private const int EnabledSettingIndex = 0;
        private const int AlwaysOnSettingIndex = 1;
        private const int ActivationHealthSettingIndex = 2;
        private const int OverlayStrengthSettingIndex = 3;
        private const int PanicScaleAmountSettingIndex = 4;
        private const float OverlayFadeSpeed = 3.5f;
        private const float HmdMaskScaleMultiplier = 0.2f; // SpeedEffects default (In-Game Multiplier = 5)
        private const float DefaultPanicScaleStrength = 0.15f;
        private const float PanicScaleSpeed = 8.5f;
        private const float HeartbeatVolume = 0.8f;

        internal static FuryOfTheFallenMod Instance { get; private set; }

        private readonly Mod _modUi = new Mod();
        private readonly System.Collections.Generic.List<ModSetting> _settings = new System.Collections.Generic.List<ModSetting>();

        private bool _effectEnabled = true;
        private bool _alwaysOn;
        private int _activationHealth = 1;
        private float _overlayStrength = 0.85f;
        private float _panicScaleStrength = DefaultPanicScaleStrength;

        private short _lastKnownHealth = short.MaxValue;
        private bool _furyVisualShouldBeActive;
        private float _currentOverlayAlpha;
        private bool? _lastLoggedActivationState;
        private bool? _lastLoggedVisualVisibility;

        private float _nextModUiRegisterTryTime;
        private bool _modUiRegistered;
        private bool _modUiBuilt;
        private float _nextReferenceCheckTime;
        private Transform _playerHead;

        private bool _speedLinesReady;
        private float _animatedPhase;
        private GameObject _furySpeedLinesRoot;
        private GameObject _furySpeedLinesOverlay;
        private GameObject _furyHmdSpeedLinesOverlay;
        private Material _speedLinesMaterial;
        private Material _hmdSpeedLinesMaterial;
        private Vector3 _furyFlatBaseScale = Vector3.one;
        private Vector3 _furyHmdBaseScale = Vector3.one;
        private object _heartbeatCall;
        private object _heartbeatSource;
        private bool _heartbeatLoopRunning;
        private string _heartbeatPath;
        private string _heartbeatRelativePath;
        private MethodInfo _audioCreateCallMethod;
        private MethodInfo _audioPlaySoundMethod;
        private float _nextHeartbeatInitTryTime;

        public override void OnInitializeMelon()
        {
            Instance = this;
            HarmonyInstance.PatchAll(typeof(LocalHealthPatch));
            LoggerInstance.Msg("Harmony patch applied: PlayerHealth.SetHealth");
        }

        public override void OnLateInitializeMelon()
        {
            TrySubscribeUiInitialized();
            LoadHeartbeatAudio();
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _nextReferenceCheckTime = 0f;
            _speedLinesReady = false;
            _playerHead = null;
            _lastLoggedVisualVisibility = null;
            _nextHeartbeatInitTryTime = 0f;
        }

        public override void OnSceneWasUnloaded(int buildIndex, string sceneName)
        {
            _furyVisualShouldBeActive = false;
            _lastKnownHealth = short.MaxValue;
            _lastLoggedActivationState = null;
            _lastLoggedVisualVisibility = null;
            StopHeartbeat();
            ApplySpeedLinesVisuals(0f);
        }

        public override void OnUpdate()
        {
            if (!_modUiRegistered && _modUiBuilt && Time.unscaledTime >= _nextModUiRegisterTryTime)
            {
                TryRegisterModUi();
                _nextModUiRegisterTryTime = Time.unscaledTime + 1f;
            }

            if (!_speedLinesReady)
            {
                EnsureSpeedLinesClone();
            }

            if (Time.unscaledTime >= _nextReferenceCheckTime)
            {
                RefreshPlayerHeadReference();
                _nextReferenceCheckTime = Time.unscaledTime + 1f;
            }

            float targetAlpha = _furyVisualShouldBeActive ? _overlayStrength : 0f;
            _currentOverlayAlpha = Mathf.MoveTowards(_currentOverlayAlpha, targetAlpha, OverlayFadeSpeed * Time.unscaledDeltaTime);

            float pulseMultiplier = _furyVisualShouldBeActive ? 0.88f + 0.12f * Mathf.Sin(Time.unscaledTime * 9f) : 1f;
            float animatedAlpha = _currentOverlayAlpha * pulseMultiplier;

            if (_furyVisualShouldBeActive)
            {
                _animatedPhase += Time.unscaledDeltaTime;
            }
            else
            {
                StopHeartbeat();
            }

            if (_furyVisualShouldBeActive)
            {
                EnsureHeartbeatAudioCall();
                EnsureHeartbeatLoop();
            }

            UpdateHmdOverlayPose();
            ApplySpeedLinesVisuals(animatedAlpha);
        }

        internal void HandleHealthChanged(PlayerHealth health, short newHealth, short previousHealth, bool useEffects)
        {
            if (health == null)
            {
                return;
            }

            if (!IsLocalPlayerHealth(health))
            {
                return;
            }

            _lastKnownHealth = newHealth;
            RecomputeActivationState();
        }

        private void SetupModUi()
        {
            if (_modUiBuilt)
            {
                return;
            }

            _modUi.ModName = "Fury of the Fallen";
            _modUi.ModVersion = "1.0.1";
            _modUi.SetFolder("FuryOfTheFallen");
            _modUi.AddDescription("Summary", "", "Uses SpeedEffects lines, tinted red, on low health.", new Tags { IsSummary = true });

            _settings.Clear();
            _settings.Add((ModSetting)(object)_modUi.AddToList("Enable Fury Visual", true, 0, "Toggles the visual effect.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Always On", false, 0, "When enabled, the effect is always active regardless of health.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Fury Visual Activation Health", 1, "Turns on when health is less than or equal to this value.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Overlay Strength", 0.85f, "Opacity of the red speed lines. 0 to 1.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Panic Scale Amount", DefaultPanicScaleStrength, "How strong the scale is. 0 to 0.5", new Tags()));

            _modUi.GetFromFile();
            _modUi.ModSaved += SaveSettings;
            _modUiBuilt = true;
        }

        private void OnUiInitialized()
        {
            SetupModUi();
            SaveSettings();
            TryRegisterModUi();
        }

        private void TrySubscribeUiInitialized()
        {
            try
            {
                if (UI.instance != null)
                {
                    UI.instance.UI_Initialized -= OnUiInitialized;
                    UI.instance.UI_Initialized += OnUiInitialized;
                }
            }
            catch (Exception)
            {
            }
        }

        private void TryRegisterModUi()
        {
            if (_modUiRegistered || !_modUiBuilt || UI.instance == null)
            {
                return;
            }

            try
            {
                UI.instance.AddMod(_modUi);
                _modUiRegistered = true;
                LoggerInstance.Msg("Fury of the Fallen: registered in ModUI.");
            }
            catch (Exception)
            {
            }
        }

        private void SaveSettings()
        {
            if (_settings.Count < 5)
            {
                return;
            }

            _effectEnabled = ReadBool(_settings[EnabledSettingIndex].SavedValue, true);
            _alwaysOn = ReadBool(_settings[AlwaysOnSettingIndex].SavedValue, false);
            _activationHealth = Mathf.Max(1, ReadInt(_settings[ActivationHealthSettingIndex].SavedValue, 1));
            _overlayStrength = Mathf.Clamp01(ReadFloat(_settings[OverlayStrengthSettingIndex].SavedValue, 0.85f));
            _panicScaleStrength = Mathf.Clamp(ReadFloat(_settings[PanicScaleAmountSettingIndex].SavedValue, DefaultPanicScaleStrength), 0f, 0.5f);

            _settings[ActivationHealthSettingIndex].Value = _activationHealth;
            _settings[ActivationHealthSettingIndex].SavedValue = _activationHealth;
            _settings[OverlayStrengthSettingIndex].Value = _overlayStrength;
            _settings[OverlayStrengthSettingIndex].SavedValue = _overlayStrength;
            _settings[PanicScaleAmountSettingIndex].Value = _panicScaleStrength;
            _settings[PanicScaleAmountSettingIndex].SavedValue = _panicScaleStrength;

            RecomputeActivationState();
        }

        private void RecomputeActivationState()
        {
            bool wasActive = _furyVisualShouldBeActive;
            bool lowHealthActive = _lastKnownHealth > 0 && _lastKnownHealth <= _activationHealth;
            _furyVisualShouldBeActive = _effectEnabled && (_alwaysOn || lowHealthActive);
            if (_lastLoggedActivationState == null || _lastLoggedActivationState.Value != _furyVisualShouldBeActive || wasActive != _furyVisualShouldBeActive)
            {
                LoggerInstance.Msg($"Fury visual {(_furyVisualShouldBeActive ? "ENABLED" : "DISABLED")} | reason={GetActivationReason(lowHealthActive)} | health={_lastKnownHealth} threshold={_activationHealth}");
                _lastLoggedActivationState = _furyVisualShouldBeActive;
            }
        }

        private string GetActivationReason(bool lowHealthActive)
        {
            if (!_effectEnabled)
            {
                return "setting_disabled";
            }

            if (_alwaysOn)
            {
                return "always_on";
            }

            return lowHealthActive ? "low_health" : "health_above_threshold";
        }

        private void RefreshPlayerHeadReference()
        {
            try
            {
                var manager = Singleton<PlayerManager>.Instance;
                if (manager == null || manager.localPlayer == null || manager.localPlayer.Controller == null || manager.localPlayer.Controller.PlayerCamera == null)
                {
                    _playerHead = null;
                    return;
                }

                _playerHead = ((Component)manager.localPlayer.Controller.PlayerCamera).transform;
            }
            catch
            {
                _playerHead = null;
            }
        }

        private void UpdateHmdOverlayPose()
        {
            if (_furyHmdSpeedLinesOverlay == null || _playerHead == null)
            {
                return;
            }

            _furyHmdSpeedLinesOverlay.transform.position = _playerHead.position;
            _furyHmdSpeedLinesOverlay.transform.rotation = _playerHead.rotation * Quaternion.Euler(0f, -90f, 0f);
        }

        private void EnsureSpeedLinesClone()
        {
            if (_speedLinesReady && _furySpeedLinesRoot != null && _speedLinesMaterial != null && _hmdSpeedLinesMaterial != null)
            {
                return;
            }

            GameObject source = GameObject.Find("Speed Lines");
            if (source == null)
            {
                return;
            }

            try
            {
                _furySpeedLinesRoot = UnityEngine.Object.Instantiate(source);
                _furySpeedLinesRoot.name = "Fury Speed Lines";
                UnityEngine.Object.DontDestroyOnLoad(_furySpeedLinesRoot);

                _furySpeedLinesOverlay = ((Component)_furySpeedLinesRoot.transform.GetChild(0)).gameObject;
                _furyHmdSpeedLinesOverlay = ((Component)_furySpeedLinesRoot.transform.GetChild(1)).gameObject;
                _furyFlatBaseScale = _furySpeedLinesOverlay.transform.localScale;
                _furyHmdBaseScale = _furyHmdSpeedLinesOverlay.transform.localScale;

                Image flatImage = ((Component)_furySpeedLinesOverlay.transform.GetChild(0)).GetComponent<Image>();
                MeshRenderer hmdRenderer = ((Component)_furyHmdSpeedLinesOverlay.transform.GetChild(0)).GetComponent<MeshRenderer>();
                if (flatImage == null || hmdRenderer == null || flatImage.material == null || hmdRenderer.material == null)
                {
                    return;
                }

                _speedLinesMaterial = new Material(flatImage.material);
                _hmdSpeedLinesMaterial = new Material(hmdRenderer.material);
                flatImage.material = _speedLinesMaterial;
                hmdRenderer.material = _hmdSpeedLinesMaterial;

                _speedLinesMaterial.SetFloat("_RenderSpace", 1f);
                ((Component)_furyHmdSpeedLinesOverlay.transform.GetChild(0)).gameObject.layer = LayerMask.NameToLayer("PlayerFade");

                _speedLinesReady = true;
            }
            catch (Exception)
            {
            }
        }

        private void ApplySpeedLinesVisuals(float alpha)
        {
            if (!_speedLinesReady || _speedLinesMaterial == null || _hmdSpeedLinesMaterial == null)
            {
                return;
            }

            bool visible = alpha > 0.001f;
            if (_lastLoggedVisualVisibility == null || _lastLoggedVisualVisibility.Value != visible)
            {
                LoggerInstance.Msg($"Speed lines {(visible ? "ENABLED" : "DISABLED")} | alpha={alpha:0.000}");
                _lastLoggedVisualVisibility = visible;
            }

            if (_furySpeedLinesOverlay != null)
            {
                _furySpeedLinesOverlay.SetActive(visible);
            }
            if (_furyHmdSpeedLinesOverlay != null)
            {
                _furyHmdSpeedLinesOverlay.SetActive(visible);
            }

            if (!visible)
            {
                SetBothMaterials("_MaskScale", 10f);
                SetBothMaterials("_Colour", new Color(1f, 0f, 0f, 0f));
                ApplyPanicScale(1f);
                return;
            }

            // Match SpeedEffects look: same shader/materials, animated by driving mask scale over time.
            float wave = 0.5f + 0.5f * Mathf.Sin(_animatedPhase * 8.5f);
            float maskScale = Mathf.Lerp(0.95f, 0.58f, wave);
            SetBothMaterials("_MaskScale", maskScale);
            SetBothMaterials("_Colour", new Color(1f, 0f, 0f, Mathf.Clamp01(alpha)));
            ApplyPanicScale(1f + _panicScaleStrength * (0.5f + 0.5f * Mathf.Sin(_animatedPhase * PanicScaleSpeed)));
        }

        private void ApplyPanicScale(float multiplier)
        {
            if (_furySpeedLinesOverlay != null)
            {
                _furySpeedLinesOverlay.transform.localScale = _furyFlatBaseScale * multiplier;
            }
            if (_furyHmdSpeedLinesOverlay != null)
            {
                _furyHmdSpeedLinesOverlay.transform.localScale = _furyHmdBaseScale * multiplier;
            }
        }

        private void SetBothMaterials(string property, float value)
        {
            _speedLinesMaterial.SetFloat(property, value);
            _hmdSpeedLinesMaterial.SetFloat(property, value * HmdMaskScaleMultiplier);
        }

        private void SetBothMaterials(string property, Color value)
        {
            _speedLinesMaterial.SetColor(property, value);
            _hmdSpeedLinesMaterial.SetColor(property, value);
        }

        private bool IsLocalPlayerHealth(PlayerHealth health)
        {
            try
            {
                var manager = Singleton<PlayerManager>.Instance;
                if (manager == null || manager.localPlayer == null || manager.localPlayer.Controller == null)
                {
                    return false;
                }

                PlayerHealth localHealth = ((Component)manager.localPlayer.Controller).GetComponent<PlayerHealth>();
                return localHealth != null && localHealth == health;
            }
            catch
            {
                return false;
            }
        }

        private void LoadHeartbeatAudio()
        {
            try
            {
                string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                string gameRoot = Path.GetDirectoryName(assemblyDir) ?? assemblyDir;
                string userDataDir = Path.Combine(gameRoot, "UserData", "FuryOfTheFallen");
                Directory.CreateDirectory(userDataDir);

                string[] runtimeSourceDirs =
                {
                    Path.Combine(assemblyDir, "Sounds"),
                    Path.Combine(gameRoot, "Mods", "Sounds"),
                    Path.Combine(gameRoot, "UserData", "FuryOfTheFallen", "Sounds"),
                    @"C:\Users\nanol\Downloads\Rumble Stuff\Rumble Mod\Fury of the Fallen\Sounds"
                };

                string sourceFile = null;
                foreach (string dir in runtimeSourceDirs)
                {
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    string[] wav = Directory.GetFiles(dir, "*.wav");
                    if (wav.Length > 0)
                    {
                        sourceFile = wav[0];
                        break;
                    }

                    string[] mp3 = Directory.GetFiles(dir, "*.mp3");
                    if (mp3.Length > 0)
                    {
                        sourceFile = mp3[0];
                        break;
                    }
                }

                if (sourceFile == null)
                {
                    LoggerInstance.Warning("Heartbeat source audio not found. Expected .wav or .mp3 in Sounds folder.");
                    return;
                }

                string targetFile = Path.Combine(userDataDir, Path.GetFileName(sourceFile));
                if (!File.Exists(targetFile))
                {
                    File.Copy(sourceFile, targetFile, true);
                    LoggerInstance.Msg($"Copied heartbeat audio to UserData: {targetFile}");
                }
                else
                {
                    FileInfo srcInfo = new FileInfo(sourceFile);
                    FileInfo dstInfo = new FileInfo(targetFile);
                    if (srcInfo.Length != dstInfo.Length || srcInfo.LastWriteTimeUtc > dstInfo.LastWriteTimeUtc)
                    {
                        File.Copy(sourceFile, targetFile, true);
                        LoggerInstance.Msg($"Updated heartbeat audio in UserData: {targetFile}");
                    }
                }

                _heartbeatPath = targetFile;
                _heartbeatRelativePath = Path.Combine("UserData", "FuryOfTheFallen", Path.GetFileName(targetFile));

                if (!IsValidWavFile(_heartbeatPath))
                {
                    string fallbackWav = Path.Combine(userDataDir, "heartbeat_auto.wav");
                    WriteFallbackHeartbeatWav(fallbackWav);
                    _heartbeatPath = fallbackWav;
                    _heartbeatRelativePath = Path.Combine("UserData", "FuryOfTheFallen", Path.GetFileName(fallbackWav));
                    LoggerInstance.Warning("Heartbeat source was not a valid WAV file. Generated fallback heartbeat_auto.wav.");
                }

                LoggerInstance.Msg($"Heartbeat file ready: {_heartbeatPath}");
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"Heartbeat load failed: {ex.Message}");
            }
        }

        private static bool IsValidWavFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return false;
                }

                using (FileStream fs = File.OpenRead(path))
                {
                    if (fs.Length < 12)
                    {
                        return false;
                    }

                    byte[] header = new byte[12];
                    int read = fs.Read(header, 0, 12);
                    if (read < 12)
                    {
                        return false;
                    }

                    string riff = Encoding.ASCII.GetString(header, 0, 4);
                    string wave = Encoding.ASCII.GetString(header, 8, 4);
                    return riff == "RIFF" && wave == "WAVE";
                }
            }
            catch
            {
                return false;
            }
        }

        private static void WriteFallbackHeartbeatWav(string path)
        {
            const int sampleRate = 22050;
            const int channels = 1;
            const short bitsPerSample = 16;
            const float durationSeconds = 0.8f;
            int sampleCount = Mathf.CeilToInt(sampleRate * durationSeconds);
            short[] samples = new short[sampleCount];

            // Two heartbeat pulses in one clip.
            AddPulse(samples, sampleRate, 0.06f, 0.10f, 70f, 0.85f);
            AddPulse(samples, sampleRate, 0.30f, 0.08f, 62f, 0.70f);

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            using (FileStream fs = File.Create(path))
            using (BinaryWriter bw = new BinaryWriter(fs))
            {
                int dataSize = sampleCount * (bitsPerSample / 8) * channels;
                int byteRate = sampleRate * channels * (bitsPerSample / 8);
                short blockAlign = (short)(channels * (bitsPerSample / 8));

                bw.Write(Encoding.ASCII.GetBytes("RIFF"));
                bw.Write(36 + dataSize);
                bw.Write(Encoding.ASCII.GetBytes("WAVE"));

                bw.Write(Encoding.ASCII.GetBytes("fmt "));
                bw.Write(16); // PCM chunk size
                bw.Write((short)1); // PCM
                bw.Write((short)channels);
                bw.Write(sampleRate);
                bw.Write(byteRate);
                bw.Write(blockAlign);
                bw.Write(bitsPerSample);

                bw.Write(Encoding.ASCII.GetBytes("data"));
                bw.Write(dataSize);
                for (int i = 0; i < sampleCount; i++)
                {
                    bw.Write(samples[i]);
                }
            }
        }

        private static void AddPulse(short[] buffer, int sampleRate, float startSeconds, float lengthSeconds, float frequency, float amplitude)
        {
            int start = Mathf.Max(0, Mathf.FloorToInt(startSeconds * sampleRate));
            int len = Mathf.Max(1, Mathf.FloorToInt(lengthSeconds * sampleRate));
            int end = Mathf.Min(buffer.Length, start + len);

            for (int i = start; i < end; i++)
            {
                float t = (i - start) / (float)len;
                float env = 1f - t; // quick decay
                float s = Mathf.Sin(2f * Mathf.PI * frequency * ((i - start) / (float)sampleRate));
                float v = s * env * amplitude;
                int mixed = buffer[i] + Mathf.RoundToInt(v * short.MaxValue * 0.55f);
                buffer[i] = (short)Mathf.Clamp(mixed, short.MinValue, short.MaxValue);
            }
        }

        private void EnsureHeartbeatLoop()
        {
            if (_heartbeatLoopRunning || _heartbeatCall == null || _audioPlaySoundMethod == null)
            {
                return;
            }

            _heartbeatLoopRunning = true;
            MelonCoroutines.Start(HeartbeatLoop());
        }

        private IEnumerator HeartbeatLoop()
        {
            while (_furyVisualShouldBeActive && _heartbeatCall != null && _audioPlaySoundMethod != null)
            {
                Vector3 position = _playerHead != null ? _playerHead.position : Vector3.zero;
                try
                {
                    object[] playArgs = BuildPlaySoundArgs(_audioPlaySoundMethod, _heartbeatCall, position);
                    _heartbeatSource = _audioPlaySoundMethod.Invoke(null, playArgs);
                }
                catch (Exception ex)
                {
                    LoggerInstance.Warning($"Heartbeat play failed: {ex.Message}");
                }

                // Keep this fixed to avoid touching clip/audioSource types not present in compile refs.
                yield return (object)new WaitForSeconds(0.85f);
            }

            _heartbeatLoopRunning = false;
            _heartbeatSource = null;
        }

        private void StopHeartbeat()
        {
            if (_heartbeatSource != null)
            {
                try
                {
                    MethodInfo returnToPool = _heartbeatSource.GetType().GetMethod("ReturnToPool", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    returnToPool?.Invoke(_heartbeatSource, null);
                }
                catch
                {
                }
                _heartbeatSource = null;
            }

            _heartbeatLoopRunning = false;
        }

        private void EnsureHeartbeatAudioCall()
        {
            if (_heartbeatCall != null)
            {
                return;
            }

            if (Time.unscaledTime < _nextHeartbeatInitTryTime)
            {
                return;
            }
            _nextHeartbeatInitTryTime = Time.unscaledTime + 2f;

            if (string.IsNullOrWhiteSpace(_heartbeatPath) || !File.Exists(_heartbeatPath))
            {
                LoadHeartbeatAudio();
                if (string.IsNullOrWhiteSpace(_heartbeatPath) || !File.Exists(_heartbeatPath))
                {
                    LoggerInstance.Warning("Heartbeat missing: no audio file in UserData\\FuryOfTheFallen.");
                    return;
                }
            }

            CacheAudioManagerMethods();
            if (_audioCreateCallMethod == null)
            {
                LoggerInstance.Warning("Heartbeat unavailable: no compatible CreateAudioCall method found yet.");
                return;
            }

            if (_audioPlaySoundMethod == null)
            {
                LoggerInstance.Warning("Heartbeat unavailable: no compatible PlaySound method found yet.");
                return;
            }

            try
            {
                string relativePath = !string.IsNullOrWhiteSpace(_heartbeatRelativePath)
                    ? _heartbeatRelativePath
                    : _heartbeatPath;
                object[] createArgs = BuildCreateAudioCallArgs(_audioCreateCallMethod, relativePath);
                _heartbeatCall = _audioCreateCallMethod.Invoke(null, createArgs);

                if (_heartbeatCall == null && !string.Equals(relativePath, _heartbeatPath, StringComparison.OrdinalIgnoreCase))
                {
                    object[] fallbackArgs = BuildCreateAudioCallArgs(_audioCreateCallMethod, _heartbeatPath);
                    _heartbeatCall = _audioCreateCallMethod.Invoke(null, fallbackArgs);
                }

                if (_heartbeatCall == null)
                {
                    LoggerInstance.Warning($"Heartbeat create call returned null for: {relativePath} and {_heartbeatPath}. Try .wav if .mp3 fails.");
                    return;
                }

                LoggerInstance.Msg($"Heartbeat audio loaded: {relativePath}");
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                LoggerInstance.Warning($"Heartbeat create inner failure: {tie.InnerException.GetType().Name}: {tie.InnerException.Message}");
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"Heartbeat create call failed: {ex.Message}");
            }
        }

        private void CacheAudioManagerMethods()
        {
            if (_audioCreateCallMethod != null && _audioPlaySoundMethod != null)
            {
                return;
            }

            var createCandidates = new System.Collections.Generic.List<MethodInfo>();
            var playCandidates = new System.Collections.Generic.List<MethodInfo>();

            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] allTypes;
                try
                {
                    allTypes = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    allTypes = Array.FindAll(e.Types, t => t != null);
                }

                foreach (Type type in allTypes)
                {
                    if (type == null)
                    {
                        continue;
                    }
                    if (type.Name.IndexOf("AudioManager", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    MethodInfo[] methods;
                    try
                    {
                        methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (MethodInfo method in methods)
                    {
                        ParameterInfo[] p;
                        Type returnType;
                        try
                        {
                            p = method.GetParameters();
                            returnType = method.ReturnType;
                        }
                        catch
                        {
                            continue;
                        }

                        if (p.Length == 0)
                        {
                            continue;
                        }

                        if (method.Name.IndexOf("CreateAudioCall", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            p[0].ParameterType == typeof(string) &&
                            returnType != typeof(void))
                        {
                            createCandidates.Add(method);
                            continue;
                        }

                        if (method.Name.IndexOf("PlaySound", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            Array.Exists(p, a => a.ParameterType == typeof(Vector3)))
                        {
                            playCandidates.Add(method);
                        }
                    }
                }
            }

            MethodInfo chosenCreate = null;
            MethodInfo chosenPlay = null;

            System.Collections.Generic.List<MethodInfo> preferredCreateCandidates = createCandidates.FindAll(m =>
                m.DeclaringType != null &&
                m.DeclaringType.FullName != null &&
                m.DeclaringType.FullName.IndexOf("Il2CppRUMBLE.Audio.AudioManager", StringComparison.OrdinalIgnoreCase) >= 0);

            System.Collections.Generic.List<MethodInfo> preferredPlayCandidates = playCandidates.FindAll(m =>
                m.DeclaringType != null &&
                m.DeclaringType.FullName != null &&
                m.DeclaringType.FullName.IndexOf("Il2CppRUMBLE.Audio.AudioManager", StringComparison.OrdinalIgnoreCase) >= 0);

            // Best: exact create/play pair in the same declaring type.
            foreach (MethodInfo create in preferredCreateCandidates.Count > 0 ? preferredCreateCandidates : createCandidates)
            {
                foreach (MethodInfo play in preferredPlayCandidates.Count > 0 ? preferredPlayCandidates : playCandidates)
                {
                    if (play.DeclaringType != create.DeclaringType)
                    {
                        continue;
                    }

                    ParameterInfo[] pp;
                    try
                    {
                        pp = play.GetParameters();
                    }
                    catch
                    {
                        continue;
                    }

                    if (pp.Length > 0 && pp[0].ParameterType == create.ReturnType)
                    {
                        chosenCreate = create;
                        chosenPlay = play;
                        break;
                    }
                }

                if (chosenCreate != null)
                {
                    break;
                }
            }

            // Fallback: same declaring type, first arg looks like an AudioCall type.
            if (chosenCreate == null)
            {
                foreach (MethodInfo create in preferredCreateCandidates.Count > 0 ? preferredCreateCandidates : createCandidates)
                {
                    foreach (MethodInfo play in preferredPlayCandidates.Count > 0 ? preferredPlayCandidates : playCandidates)
                    {
                        if (play.DeclaringType != create.DeclaringType)
                        {
                            continue;
                        }

                        ParameterInfo[] pp;
                        try
                        {
                            pp = play.GetParameters();
                        }
                        catch
                        {
                            continue;
                        }

                        if (pp.Length > 0 &&
                            pp[0].ParameterType.Name.IndexOf("AudioCall", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            chosenCreate = create;
                            chosenPlay = play;
                            break;
                        }
                    }

                    if (chosenCreate != null)
                    {
                        break;
                    }
                }
            }

            // Last fallback: any create + any play that accepts AudioCall-like first parameter.
            if (chosenCreate == null && createCandidates.Count > 0)
            {
                chosenCreate = (preferredCreateCandidates.Count > 0 ? preferredCreateCandidates[0] : createCandidates[0]);
                foreach (MethodInfo play in preferredPlayCandidates.Count > 0 ? preferredPlayCandidates : playCandidates)
                {
                    ParameterInfo[] pp;
                    try
                    {
                        pp = play.GetParameters();
                    }
                    catch
                    {
                        continue;
                    }

                    if (pp.Length > 0 &&
                        pp[0].ParameterType.Name.IndexOf("AudioCall", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        chosenPlay = play;
                        break;
                    }
                }
            }

            _audioCreateCallMethod = chosenCreate;
            _audioPlaySoundMethod = chosenPlay;

            if (_audioCreateCallMethod != null)
            {
                LoggerInstance.Msg($"Heartbeat found create method: {_audioCreateCallMethod.DeclaringType?.FullName}.{_audioCreateCallMethod.Name}");
            }
            if (_audioPlaySoundMethod != null)
            {
                LoggerInstance.Msg($"Heartbeat found play method: {_audioPlaySoundMethod.DeclaringType?.FullName}.{_audioPlaySoundMethod.Name}");
            }
        }

        private object[] BuildCreateAudioCallArgs(MethodInfo method, string path)
        {
            ParameterInfo[] p = method.GetParameters();
            object[] args = new object[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                Type t = p[i].ParameterType;
                if (i == 0 && t == typeof(string))
                {
                    args[i] = path;
                }
                else if (t == typeof(float))
                {
                    args[i] = HeartbeatVolume;
                }
                else if (t == typeof(bool))
                {
                    args[i] = false;
                }
                else
                {
                    args[i] = p[i].HasDefaultValue ? p[i].DefaultValue : GetDefault(t);
                }
            }

            return args;
        }

        private object[] BuildPlaySoundArgs(MethodInfo method, object audioCall, Vector3 position)
        {
            ParameterInfo[] p = method.GetParameters();
            object[] args = new object[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                Type t = p[i].ParameterType;
                if (i == 0)
                {
                    args[i] = audioCall;
                }
                else if (t == typeof(Vector3))
                {
                    args[i] = position;
                }
                else if (t == typeof(bool))
                {
                    args[i] = false;
                }
                else if (t == typeof(float))
                {
                    args[i] = HeartbeatVolume;
                }
                else
                {
                    args[i] = p[i].HasDefaultValue ? p[i].DefaultValue : GetDefault(t);
                }
            }

            return args;
        }

        private static object GetDefault(Type type)
        {
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        private static int ReadInt(object value, int fallback)
        {
            if (value is int asInt)
            {
                return asInt;
            }

            if (value is float asFloat)
            {
                return Mathf.RoundToInt(asFloat);
            }

            return int.TryParse(value?.ToString(), out int parsed) ? parsed : fallback;
        }

        private static float ReadFloat(object value, float fallback)
        {
            if (value is float asFloat)
            {
                return asFloat;
            }

            if (value is int asInt)
            {
                return asInt;
            }

            return float.TryParse(value?.ToString(), out float parsed) ? parsed : fallback;
        }

        private static bool ReadBool(object value, bool fallback)
        {
            if (value is bool asBool)
            {
                return asBool;
            }

            return bool.TryParse(value?.ToString(), out bool parsed) ? parsed : fallback;
        }
    }

    [HarmonyPatch(typeof(PlayerHealth), "SetHealth", new Type[] { typeof(short), typeof(short), typeof(bool) })]
    internal static class LocalHealthPatch
    {
        private static void Postfix(ref PlayerHealth __instance, short newHealth, short previousHealth, bool useEffects)
        {
            FuryOfTheFallenMod.Instance?.HandleHealthChanged(__instance, newHealth, previousHealth, useEffects);
        }
    }
}
