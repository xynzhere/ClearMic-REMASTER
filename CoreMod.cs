using System.Collections;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Photon.Pun;
using Photon.Voice;
using Photon.Voice.Unity;
using Photon.Voice.Unity.UtilityScripts;
using POpusCodec.Enums;
using UnityEngine;
using UnityEngine.InputSystem;

namespace ClearMic
{
    #region plugin

    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        void Awake()
        {
            new Harmony("com.xynz.clearmicremaster.patch").PatchAll();

            ToggleState.Init(Config);

            GameObject go = new GameObject("ClearMicRemaster");
            go.AddComponent<ClearMicBehaviour>();
            go.AddComponent<MicEchoToggle>();
            go.AddComponent<QualityToggle>();
            go.AddComponent<MicIndicator>();
            go.AddComponent<OwnerFeature>();
            go.AddComponent<ClearMicDetection>();
            Object.DontDestroyOnLoad(go);

            Debug.Log("[ClearMic] Loaded.");
        }
    }

    #endregion

    #region toggle state

    public static class ToggleState
    {
        static ConfigEntry<bool> muted;
        static ConfigEntry<bool> pcMode;
        static ConfigEntry<bool> indicatorVisible;
        static ConfigEntry<bool> echoOn;
        static ConfigEntry<bool> ownerFeature;
        static ConfigEntry<float> micVolume;
        static ConfigEntry<bool> voiceTweaks;
        static ConfigEntry<bool> reliableDelivery;

        public static bool Muted
        {
            get => muted.Value;
            set
            {
                muted.Value = value;
                Settings.Muted = value;
            }
        }

        public static bool PcMode
        {
            get => pcMode.Value;
            set => pcMode.Value = value;
        }

        public static bool IndicatorVisible
        {
            get => indicatorVisible.Value;
            set => indicatorVisible.Value = value;
        }

        public static bool EchoOn
        {
            get => echoOn.Value;
            set => echoOn.Value = value;
        }

        public static bool OwnerFeature => ownerFeature.Value;

        public static float MicVolume => micVolume.Value;

        public static bool VoiceTweaks => voiceTweaks.Value;

        public static bool ReliableDelivery => reliableDelivery.Value;

        public static void Init(ConfigFile config)
        {
            const string section = "Toggles";

            muted = config.Bind(section, "Muted", false,
                "Whether your mic starts muted when u start the game.");
            Settings.Muted = muted.Value;

            pcMode = config.Bind(section, "PcMode", false,
                "The quality mode of the mic. (using pc mode is not really reccommended but still, if u dont want questies to hear you, you can use this.)");

            indicatorVisible = config.Bind(section, "IndicatorVisible", true,
                "The mic indicator at the bottom right side of your screen.");

            echoOn = config.Bind(section, "EchoOn", false,
                "The mic feedback toggle that lets you hear yourself.");

            ownerFeature = config.Bind(section, "OwnerFeature", true,
                "Shows the owner's badge above their head and plays a sound when the owner joins your room. Set this to false if u dont wanna see or hear anything about the owner.");

            micVolume = config.Bind("Audio", "MicVolume", 15f,
                new ConfigDescription("How much louder your mic is, in dB. 0 means no boost, higher is louder but too high gets squashed.", new AcceptableValueRange<float>(-12f, 30f)));
            micVolume.SettingChanged += (sender, args) => Settings.SetLoudness(micVolume.Value);

            voiceTweaks = config.Bind("Voice", "VoiceTweaks", true,
                "Master switch. Set this to false and ClearMic leaves your voice completely alone, the game sends your mic exactly like it normally does. Restart the game after changing it.");

            reliableDelivery = config.Bind("Voice", "ReliableDelivery", true,
                "Guaranteed delivery for your voice packets. Photon's default for voice is off. Restart the game after changing it.");
        }

        public static void ApplyQuality()
        {
            if (PcMode)
            {
                Settings.SampleRate = SamplingRate.Sampling48000;
                Settings.FrameUs = 10000;
                Settings.Bitrate = 96000;
                Settings.Classic = true;
            }
            else
            {
                Settings.SampleRate = SamplingRate.Sampling24000;
                Settings.FrameUs = 60000;
                Settings.Bitrate = 30000;
                Settings.Classic = false;
            }

            Settings.SetLoudness(MicVolume);

            Debug.Log("[ClearMic] " + (PcMode ? "pc" : "quest") + " mode: " + (int)Settings.SampleRate + "Hz " + Settings.Bitrate + "bps " + Settings.FrameUs / 1000 + "ms classic=" + Settings.Classic);
        }
    }

    #endregion

    #region settings

    public static class Settings
    {
        public static volatile bool Muted;
        public static volatile bool Classic;

        public static SamplingRate SampleRate = SamplingRate.Sampling24000;
        public static int FrameUs = 60000;
        public static int Bitrate = 128000;
        public static int PacketLossPct = 8;
        public static float VadThreshold = 0.0001f;

        public static float LoudnessDb;
        public static float GainLin = 1f;

        public static float HpHz = 70f;
        public static float WarmthDb = 3f;
        public static float PresenceDb = 2.5f;
        public static float AirDb = 1.5f;
        public static float LevelerAmount = 0.8f;
        public static float DeEssAmount = 0.7f;
        public static float LevelTarget = 0.12f;
        public static float LevelMaxBoost = 4f;
        public static float GateHoldMs = 150f;
        public static float Ceiling = 0.9f;
        public static float LimiterReleaseMs = 90f;

        public static void SetLoudness(float db)
        {
            LoudnessDb = db;
            GainLin = Mathf.Pow(10f, db / 20f);
        }
    }

    #endregion

    #region mic settings

    public class ClearMicBehaviour : MonoBehaviour
    {
        bool applied;

        void Update()
        {
            if (!PhotonNetwork.InRoom)
            {
                applied = false;
                return;
            }

            if (!applied)
            {
                applied = true;
                StartCoroutine(ApplyWhenReady());
            }
        }

        IEnumerator ApplyWhenReady()
        {
            Recorder mic = null;
            float timeout = 10f;
            float elapsed = 0f;

            while (mic == null && elapsed < timeout)
            {
                yield return new WaitForSeconds(0.5f);
                elapsed += 0.5f;

                if (!PhotonNetwork.InRoom)
                {
                    applied = false;
                    yield break;
                }

                try
                {
                    if (NetworkSystem.Instance != null &&
                        NetworkSystem.Instance.VoiceConnection != null &&
                        NetworkSystem.Instance.VoiceConnection.PrimaryRecorder != null)
                        mic = NetworkSystem.Instance.VoiceConnection.PrimaryRecorder;
                }
                catch { }
            }

            if (mic == null)
            {
                Debug.LogWarning("[ClearMic] where mic at yo");
                applied = false;
                yield break;
            }

            MicSettings.Apply(mic);
        }
    }

    public static class MicSettings
    {
        static readonly FieldInfo normalizedMax = typeof(GorillaSpeakerLoudness).GetField("normalizedMax", BindingFlags.NonPublic | BindingFlags.Instance);

        public static void PreApply(Recorder mic)
        {
            if (!ToggleState.VoiceTweaks)
                return;

            mic.SamplingRate = Settings.SampleRate;
            mic.FrameDuration = (OpusCodec.FrameDuration)Settings.FrameUs;
            mic.Bitrate = Settings.Bitrate;
            mic.VoiceDetection = true;
            mic.VoiceDetectionThreshold = Settings.VadThreshold;
            EnableReliable(mic);
        }

        public static void Apply(Recorder mic)
        {
            if (!ToggleState.VoiceTweaks)
                return;

            bool sameRate = mic.IsRecording && mic.SamplingRate == Settings.SampleRate;

            mic.SamplingRate = Settings.SampleRate;
            mic.FrameDuration = (OpusCodec.FrameDuration)Settings.FrameUs;

            if (!(sameRate && OpusTuner.SetBitrate(mic.Voice, Settings.Bitrate)))
                mic.Bitrate = Settings.Bitrate;

            mic.VoiceDetection = true;
            mic.VoiceDetectionThreshold = Settings.VadThreshold;
            EnableReliable(mic);

            DisableStockProcessing(mic);

            MicLimiterBehaviour limiter = mic.gameObject.GetComponent<MicLimiterBehaviour>();
            if (limiter == null)
                limiter = mic.gameObject.AddComponent<MicLimiterBehaviour>();
            limiter.enabled = true;

            if (mic.Voice != null)
                limiter.Attach(mic.Voice);

            RaiseSpeakerLoudness();

            Debug.Log("[ClearMic] applied: " + (int)Settings.SampleRate + "Hz " + Settings.Bitrate + "bps");

            if (!RecorderStartPatch.Ignore)
            {
                RecorderStartPatch.Ignore = true;
                try { mic.RestartRecording(); }
                finally { RecorderStartPatch.Ignore = false; }
            }

            if (ToggleState.Muted && mic.IsRecording)
                mic.IsRecording = false;
        }

        static void EnableReliable(Recorder mic)
        {
            try { mic.ReliableMode = ToggleState.ReliableDelivery; } catch { }
        }

        static void DisableStockProcessing(Recorder mic)
        {
            WebRtcAudioDsp dsp = mic.gameObject.GetComponent<WebRtcAudioDsp>();
            if (dsp != null)
            {
                dsp.NoiseSuppression = false;
                dsp.HighPass = false;
                dsp.AEC = false;
                dsp.enabled = false;
            }

            MicAmplifier amplifier = mic.gameObject.GetComponent<MicAmplifier>();
            if (amplifier != null)
                amplifier.enabled = false;
        }

        static void RaiseSpeakerLoudness()
        {
            if (normalizedMax == null)
                return;

            foreach (GorillaSpeakerLoudness speaker in Object.FindObjectsByType<GorillaSpeakerLoudness>(FindObjectsSortMode.None))
                normalizedMax.SetValue(speaker, 10f);
        }
    }

    #endregion

    #region quality toggle

    public class QualityToggle : MonoBehaviour
    {
        public static QualityToggle Instance;

        bool onCooldown;

        void Awake()
        {
            Instance = this;
            ToggleState.ApplyQuality();
        }

        void Update()
        {
            if (Keyboard.current == null)
                return;

            if (!Keyboard.current.f7Key.wasPressedThisFrame)
                return;

            if (!Keyboard.current.ctrlKey.isPressed)
                return;

            if (onCooldown)
                return;

            Toggle();
        }

        void Toggle()
        {
            ToggleState.PcMode = !ToggleState.PcMode;
            ToggleState.ApplyQuality();

            if (MicIndicator.Instance != null)
                MicIndicator.Instance.PlayToggleSound();

            Debug.Log("[ClearMic] switched to " + (ToggleState.PcMode ? "pc mode" : "quest mode"));
            MicToast.Show(ToggleState.PcMode ? "PC Mode" : "Quest Mode", ToggleState.PcMode ? new Color(0.45f, 0.65f, 1f) : new Color(0.45f, 1f, 0.55f));

            ReloadMic();

            if (MicIndicator.Instance != null)
                IndicatorState.NotifyQualityChanged();

            StartCoroutine(Cooldown());
        }

        IEnumerator Cooldown()
        {
            onCooldown = true;
            yield return new WaitForSeconds(0.5f);
            onCooldown = false;
        }

        void ReloadMic()
        {
            if (NetworkSystem.Instance == null || !NetworkSystem.Instance.InRoom)
                return;

            Recorder mic = NetworkSystem.Instance.VoiceConnection?.PrimaryRecorder;
            if (mic == null)
                return;

            MicSettings.Apply(mic);
        }
    }

    #endregion

    #region mute

    public static class MuteControl
    {
        public static bool Muted => ToggleState.Muted;

        public static void Set(bool mute)
        {
            ToggleState.Muted = mute;

            if (NetworkSystem.Instance == null || !NetworkSystem.Instance.InRoom)
                return;

            Recorder mic = NetworkSystem.Instance.VoiceConnection?.PrimaryRecorder;
            if (mic == null)
                return;

            mic.IsRecording = !mute;
        }

        public static void Toggle()
        {
            Set(!Muted);
        }
    }

    #endregion

    #region echo

    public class MicEchoToggle : MonoBehaviour
    {
        bool appliedToCurrentRecorder;

        void Update()
        {
            Recorder mic = NetworkSystem.Instance?.VoiceConnection?.PrimaryRecorder;
            if (mic != null && mic.IsRecording && !appliedToCurrentRecorder)
            {
                mic.DebugEchoMode = ToggleState.EchoOn;
                appliedToCurrentRecorder = true;
            }
            else if (mic == null || !mic.IsRecording)
            {
                appliedToCurrentRecorder = false;
            }

            if (Keyboard.current == null)
                return;

            if (!Keyboard.current.f6Key.wasPressedThisFrame)
                return;

            if (!Keyboard.current.ctrlKey.isPressed)
                return;

            bool live = NetworkSystem.Instance != null && NetworkSystem.Instance.InRoom && mic != null && mic.IsRecording;

            bool echoOn = live ? !mic.DebugEchoMode : !ToggleState.EchoOn;
            if (live)
                mic.DebugEchoMode = echoOn;
            ToggleState.EchoOn = echoOn;

            if (MicIndicator.Instance != null)
                MicIndicator.Instance.PlayToggleSound();

            Debug.Log("[ClearMic] ear tumor " + (echoOn ? "on" : "off"));
            MicToast.Show(echoOn ? (live ? "Echo On" : "Echo On") : "Echo Off");
        }
    }

    #endregion

    #region patches

    [HarmonyPatch(typeof(Recorder), nameof(Recorder.StartRecording))]
    public class RecorderStartPatch
    {
        public static bool Ignore = false;

        static void Postfix(Recorder __instance)
        {
            if (Ignore) return;
            if (!PhotonNetwork.InRoom) return;
            if (NetworkSystem.Instance?.VoiceConnection?.PrimaryRecorder != __instance) return;

            MicSettings.Apply(__instance);
        }
    }

    [HarmonyPatch(typeof(Recorder), "StartRecordingInternal")]
    public class RecorderPrePatch
    {
        static void Prefix(Recorder __instance)
        {
            try
            {
                Recorder primary = NetworkSystem.Instance?.VoiceConnection?.PrimaryRecorder;
                if (primary != null && primary != __instance) return;
                MicSettings.PreApply(__instance);
                Debug.Log("[ClearMic] pre-start: " + (int)Settings.SampleRate + "Hz " + Settings.Bitrate + "bps (first voice created with these)");
            }
            catch (System.Exception e) { Debug.LogWarning("[ClearMic] pre-start failed: " + e.Message); }
        }
    }

    [HarmonyPatch(typeof(GorillaSpeakerLoudness), "UpdateLoudness")]
    public class LoudnessPatch
    {
        static bool Prefix(GorillaSpeakerLoudness __instance)
        {
            if (!ToggleState.VoiceTweaks)
                return true;

            return __instance.gameObject.name != "Local Gorilla Player";
        }
    }

    #endregion
}
