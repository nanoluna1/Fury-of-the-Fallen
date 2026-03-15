using System;
using System.Reflection;
using HarmonyLib;
using Il2CppRUMBLE.Managers;
using Il2CppRUMBLE.Players.Subsystems;
using Il2CppRUMBLE.Utilities;
using MelonLoader;
using RumbleModUI;
using UnityEngine;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(FuryOfTheFallen.FuryOfTheFallenMod), "Fury of the Fallen", "1.0.0", "Nano")]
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
        private const float OverlayFadeSpeed = 3.5f;
        private const float HmdMaskScaleMultiplier = 0.2f; // SpeedEffects default (In-Game Multiplier = 5)

        internal static FuryOfTheFallenMod Instance { get; private set; }

        private readonly Mod _modUi = new Mod();
        private readonly System.Collections.Generic.List<ModSetting> _settings = new System.Collections.Generic.List<ModSetting>();

        private bool _effectEnabled = true;
        private bool _alwaysOn;
        private int _activationHealth = 1;
        private float _overlayStrength = 0.85f;

        private short _lastKnownHealth = short.MaxValue;
        private bool _furyVisualShouldBeActive;
        private float _currentOverlayAlpha;
        private bool? _lastLoggedActivationState;
        private bool? _lastLoggedVisualVisibility;

        private float _nextModUiRegisterTryTime;
        private bool _modUiRegistered;
        private bool _modUiBuilt;
        private float _nextReferenceCheckTime;
        private float _nextMissingSpeedLinesLogTime;
        private Transform _playerHead;
        private float _nextHealthPollTime;
        private float _nextHealthPollWarningTime;
        private bool _healthMemberResolved;
        private bool _healthMemberResolutionFailed;
        private MemberInfo _healthMember;

        private bool _speedLinesReady;
        private float _animatedPhase;
        private GameObject _furySpeedLinesRoot;
        private GameObject _furySpeedLinesOverlay;
        private GameObject _furyHmdSpeedLinesOverlay;
        private Material _speedLinesMaterial;
        private Material _hmdSpeedLinesMaterial;

        public override void OnInitializeMelon()
        {
            Instance = this;
            HarmonyInstance.PatchAll(typeof(LocalHealthPatch));
            LoggerInstance.Msg("Harmony patch applied: PlayerHealth.SetHealth");
        }

        public override void OnLateInitializeMelon()
        {
            TrySubscribeUiInitialized();
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _nextReferenceCheckTime = 0f;
            _speedLinesReady = false;
            _playerHead = null;
            _lastLoggedVisualVisibility = null;
            LoggerInstance.Msg($"Scene loaded: {sceneName}. Waiting for SpeedEffects lines.");
        }

        public override void OnSceneWasUnloaded(int buildIndex, string sceneName)
        {
            _furyVisualShouldBeActive = false;
            _lastKnownHealth = short.MaxValue;
            _lastLoggedActivationState = null;
            _lastLoggedVisualVisibility = null;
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

            if (Time.unscaledTime >= _nextHealthPollTime)
            {
                PollLocalHealthFallback();
                _nextHealthPollTime = Time.unscaledTime + 0.1f;
            }

            float targetAlpha = _furyVisualShouldBeActive ? _overlayStrength : 0f;
            _currentOverlayAlpha = Mathf.MoveTowards(_currentOverlayAlpha, targetAlpha, OverlayFadeSpeed * Time.unscaledDeltaTime);

            float pulseMultiplier = _furyVisualShouldBeActive ? 0.88f + 0.12f * Mathf.Sin(Time.unscaledTime * 9f) : 1f;
            float animatedAlpha = _currentOverlayAlpha * pulseMultiplier;

            if (_furyVisualShouldBeActive)
            {
                _animatedPhase += Time.unscaledDeltaTime;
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

            if (!IsLocalHealthFromControllerType(health) && !IsLocalPlayerHealth(health))
            {
                return;
            }

            _lastKnownHealth = newHealth;
            LoggerInstance.Msg($"Health changed: {previousHealth} -> {newHealth} (useEffects={useEffects})");
            RecomputeActivationState();
        }

        private void SetupModUi()
        {
            if (_modUiBuilt)
            {
                return;
            }

            _modUi.ModName = "Fury of the Fallen";
            _modUi.ModVersion = "1.0.0";
            _modUi.SetFolder("FuryOfTheFallen");
            _modUi.AddDescription("Summary", "", "Uses SpeedEffects lines, tinted red, on low health.", new Tags { IsSummary = true });

            _settings.Clear();
            _settings.Add((ModSetting)(object)_modUi.AddToList("Enable Fury Visual", true, 0, "Toggles the visual effect.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Always On", false, 0, "When enabled, the effect is always active regardless of health.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Fury Visual Activation Health", 1, "Turns on when health is less than or equal to this value.", new Tags()));
            _settings.Add((ModSetting)(object)_modUi.AddToList("Overlay Strength", 0.85f, "Opacity of the red speed lines. 0 to 1.", new Tags()));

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
            catch (Exception ex)
            {
                LoggerInstance.Warning($"Could not subscribe to ModUI init event: {ex.Message}");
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
            catch (Exception ex)
            {
                LoggerInstance.Warning($"Fury of the Fallen: ModUI registration failed, retrying. {ex.Message}");
            }
        }

        private void SaveSettings()
        {
            if (_settings.Count < 4)
            {
                return;
            }

            _effectEnabled = ReadBool(_settings[EnabledSettingIndex].SavedValue, true);
            _alwaysOn = ReadBool(_settings[AlwaysOnSettingIndex].SavedValue, false);
            _activationHealth = Mathf.Max(1, ReadInt(_settings[ActivationHealthSettingIndex].SavedValue, 1));
            _overlayStrength = Mathf.Clamp01(ReadFloat(_settings[OverlayStrengthSettingIndex].SavedValue, 0.85f));

            _settings[ActivationHealthSettingIndex].Value = _activationHealth;
            _settings[ActivationHealthSettingIndex].SavedValue = _activationHealth;
            _settings[OverlayStrengthSettingIndex].Value = _overlayStrength;
            _settings[OverlayStrengthSettingIndex].SavedValue = _overlayStrength;

            LoggerInstance.Msg($"Settings saved | enabled={_effectEnabled} alwaysOn={_alwaysOn} threshold={_activationHealth} strength={_overlayStrength:0.00}");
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
                if (Time.unscaledTime >= _nextMissingSpeedLinesLogTime)
                {
                    LoggerInstance.Warning("SpeedEffects object 'Speed Lines' not found yet. Keep SpeedEffects enabled.");
                    _nextMissingSpeedLinesLogTime = Time.unscaledTime + 10f;
                }
                return;
            }

            try
            {
                _furySpeedLinesRoot = UnityEngine.Object.Instantiate(source);
                _furySpeedLinesRoot.name = "Fury Speed Lines";
                UnityEngine.Object.DontDestroyOnLoad(_furySpeedLinesRoot);

                _furySpeedLinesOverlay = ((Component)_furySpeedLinesRoot.transform.GetChild(0)).gameObject;
                _furyHmdSpeedLinesOverlay = ((Component)_furySpeedLinesRoot.transform.GetChild(1)).gameObject;

                Image flatImage = ((Component)_furySpeedLinesOverlay.transform.GetChild(0)).GetComponent<Image>();
                MeshRenderer hmdRenderer = ((Component)_furyHmdSpeedLinesOverlay.transform.GetChild(0)).GetComponent<MeshRenderer>();
                if (flatImage == null || hmdRenderer == null || flatImage.material == null || hmdRenderer.material == null)
                {
                    LoggerInstance.Warning("Fury of the Fallen: found Speed Lines object but failed to get materials.");
                    return;
                }

                _speedLinesMaterial = new Material(flatImage.material);
                _hmdSpeedLinesMaterial = new Material(hmdRenderer.material);
                flatImage.material = _speedLinesMaterial;
                hmdRenderer.material = _hmdSpeedLinesMaterial;

                _speedLinesMaterial.SetFloat("_RenderSpace", 1f);
                ((Component)_furyHmdSpeedLinesOverlay.transform.GetChild(0)).gameObject.layer = LayerMask.NameToLayer("PlayerFade");

                _speedLinesReady = true;
                LoggerInstance.Msg("Fury of the Fallen: cloned SpeedEffects lines successfully.");
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning($"Fury of the Fallen: failed to clone SpeedEffects lines: {ex.Message}");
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
                return;
            }

            // Match SpeedEffects look: same shader/materials, animated by driving mask scale over time.
            float wave = 0.5f + 0.5f * Mathf.Sin(_animatedPhase * 8.5f);
            float maskScale = Mathf.Lerp(0.95f, 0.58f, wave);
            SetBothMaterials("_MaskScale", maskScale);
            SetBothMaterials("_Colour", new Color(1f, 0f, 0f, Mathf.Clamp01(alpha)));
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

        private void PollLocalHealthFallback()
        {
            PlayerHealth localHealth = GetLocalPlayerHealth();
            if (localHealth == null)
            {
                return;
            }

            if (!_healthMemberResolved && !_healthMemberResolutionFailed)
            {
                ResolveHealthMember(localHealth.GetType());
            }

            if (_healthMember == null)
            {
                if (Time.unscaledTime >= _nextHealthPollWarningTime)
                {
                    LoggerInstance.Warning("Health polling fallback could not resolve a readable health member on PlayerHealth.");
                    _nextHealthPollWarningTime = Time.unscaledTime + 10f;
                }
                return;
            }

            if (!TryReadHealthValue(localHealth, out short polledHealth))
            {
                return;
            }

            if (polledHealth != _lastKnownHealth)
            {
                short previous = _lastKnownHealth;
                _lastKnownHealth = polledHealth;
                LoggerInstance.Msg($"Health polled: {previous} -> {polledHealth}");
                RecomputeActivationState();
            }
        }

        private PlayerHealth GetLocalPlayerHealth()
        {
            try
            {
                var manager = Singleton<PlayerManager>.Instance;
                if (manager == null || manager.localPlayer == null || manager.localPlayer.Controller == null)
                {
                    return null;
                }

                return ((Component)manager.localPlayer.Controller).GetComponent<PlayerHealth>();
            }
            catch
            {
                return null;
            }
        }

        private void ResolveHealthMember(Type playerHealthType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string[] memberCandidates =
            {
                "CurrentHealth", "Health", "_currentHealth", "currentHealth", "_health", "health", "m_health"
            };

            foreach (string name in memberCandidates)
            {
                FieldInfo field = playerHealthType.GetField(name, flags);
                if (field != null && IsNumericHealthType(field.FieldType))
                {
                    _healthMember = field;
                    _healthMemberResolved = true;
                    LoggerInstance.Msg($"Health fallback member resolved: field {name}");
                    return;
                }

                PropertyInfo property = playerHealthType.GetProperty(name, flags);
                if (property != null && property.GetIndexParameters().Length == 0 && IsNumericHealthType(property.PropertyType))
                {
                    _healthMember = property;
                    _healthMemberResolved = true;
                    LoggerInstance.Msg($"Health fallback member resolved: property {name}");
                    return;
                }
            }

            string[] methodCandidates =
            {
                "GetHealth", "get_CurrentHealth", "get_Health"
            };

            foreach (string name in methodCandidates)
            {
                MethodInfo method = playerHealthType.GetMethod(name, flags, null, Type.EmptyTypes, null);
                if (method != null && IsNumericHealthType(method.ReturnType))
                {
                    _healthMember = method;
                    _healthMemberResolved = true;
                    LoggerInstance.Msg($"Health fallback member resolved: method {name}()");
                    return;
                }
            }

            _healthMemberResolutionFailed = true;
        }

        private bool TryReadHealthValue(PlayerHealth localHealth, out short value)
        {
            value = 0;
            try
            {
                object raw = null;
                if (_healthMember is FieldInfo field)
                {
                    raw = field.GetValue(localHealth);
                }
                else if (_healthMember is PropertyInfo property)
                {
                    raw = property.GetValue(localHealth, null);
                }
                else if (_healthMember is MethodInfo method)
                {
                    raw = method.Invoke(localHealth, null);
                }

                if (raw == null)
                {
                    return false;
                }

                value = Convert.ToInt16(raw);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsNumericHealthType(Type type)
        {
            return type == typeof(short) || type == typeof(int) || type == typeof(byte) || type == typeof(float);
        }

        private bool IsLocalHealthFromControllerType(PlayerHealth health)
        {
            try
            {
                return (int)((PlayerControllerSubsystem)health).ParentController.controllerType == 1;
            }
            catch
            {
                return false;
            }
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
        private static void Postfix(PlayerHealth __instance, short newHealth, short previousHealth, bool useEffects)
        {
            FuryOfTheFallenMod.Instance?.HandleHealthChanged(__instance, newHealth, previousHealth, useEffects);
        }
    }
}
