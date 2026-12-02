using System;
using System.Reflection;
using Photon.Voice;
using Photon.Voice.Unity;
using POpusCodec;
using POpusCodec.Enums;
using UnityEngine;

namespace ClearMic
{
    #region dsp

    public class Biquad
    {
        public bool Active;
        float b0, b1, b2, a1, a2, z1, z2;

        public float Process(float x)
        {
            float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }

        void Set(double B0, double B1, double B2, double A0, double A1, double A2)
        {
            b0 = (float)(B0 / A0); b1 = (float)(B1 / A0); b2 = (float)(B2 / A0);
            a1 = (float)(A1 / A0); a2 = (float)(A2 / A0);
            Active = true;
        }

        static bool Bad(double fs, double f) { return f < 20 || f > fs * 0.45; }

        public void HighPass(double fs, double f, double q)
        {
            if (Bad(fs, f)) { Active = false; return; }
            double w = 2 * Math.PI * f / fs, cs = Math.Cos(w), al = Math.Sin(w) / (2 * q);
            Set((1 + cs) / 2, -(1 + cs), (1 + cs) / 2, 1 + al, -2 * cs, 1 - al);
        }

        public void LowPass(double fs, double f, double q)
        {
            if (Bad(fs, f)) { Active = false; return; }
            double w = 2 * Math.PI * f / fs, cs = Math.Cos(w), al = Math.Sin(w) / (2 * q);
            Set((1 - cs) / 2, 1 - cs, (1 - cs) / 2, 1 + al, -2 * cs, 1 - al);
        }

        public void Peak(double fs, double f, double q, double db)
        {
            if (Bad(fs, f) || Math.Abs(db) < 0.05) { Active = false; return; }
            double A = Math.Pow(10, db / 40), w = 2 * Math.PI * f / fs, cs = Math.Cos(w), al = Math.Sin(w) / (2 * q);
            Set(1 + al * A, -2 * cs, 1 - al * A, 1 + al / A, -2 * cs, 1 - al / A);
        }

        public void LowShelf(double fs, double f, double db)
        {
            if (Bad(fs, f) || Math.Abs(db) < 0.05) { Active = false; return; }
            double A = Math.Pow(10, db / 40), w = 2 * Math.PI * f / fs, cs = Math.Cos(w), sA = Math.Sqrt(A);
            double al = Math.Sin(w) / 2 * Math.Sqrt(2);
            Set(A * ((A + 1) - (A - 1) * cs + 2 * sA * al), 2 * A * ((A - 1) - (A + 1) * cs), A * ((A + 1) - (A - 1) * cs - 2 * sA * al),
                (A + 1) + (A - 1) * cs + 2 * sA * al, -2 * ((A - 1) + (A + 1) * cs), (A + 1) + (A - 1) * cs - 2 * sA * al);
        }

        public void HighShelf(double fs, double f, double db)
        {
            if (Bad(fs, f) || Math.Abs(db) < 0.05) { Active = false; return; }
            double A = Math.Pow(10, db / 40), w = 2 * Math.PI * f / fs, cs = Math.Cos(w), sA = Math.Sqrt(A);
            double al = Math.Sin(w) / 2 * Math.Sqrt(2);
            Set(A * ((A + 1) + (A - 1) * cs + 2 * sA * al), -2 * A * ((A - 1) + (A + 1) * cs), A * ((A + 1) + (A - 1) * cs - 2 * sA * al),
                (A + 1) - (A - 1) * cs + 2 * sA * al, 2 * ((A - 1) - (A + 1) * cs), (A + 1) - (A - 1) * cs - 2 * sA * al);
        }
    }

    public class MicDspFloat : IProcessor<float>, IDisposable
    {
        public bool Disabled;
        public bool ForceModern;

        readonly int sampleRate;
        readonly Biquad highPass = new Biquad();
        readonly Biquad lowShelf = new Biquad();
        readonly Biquad presence = new Biquad();
        readonly Biquad airShelf = new Biquad();
        readonly Biquad sibilance = new Biquad();

        readonly int lookahead;
        readonly float[] delayLine;
        readonly float[] targetGains;
        readonly float[] minGains;

        float gateDetector;
        float gateGain;
        float gateHold;
        float noiseFloor = 0.01f;
        bool gateOpen;

        float levelEnergy;
        float levelGain = 1f;
        int levelTick;

        float sibilanceEnv;
        float broadbandEnv;
        float deEssGain = 1f;

        int delayPos;
        int targetPos;
        int minPos;
        float minSum;
        float limiterGain = 1f;

        public float CurrentLevel { get; private set; }

        public MicDspFloat(int rate)
        {
            sampleRate = rate > 0 ? rate : 48000;

            lookahead = Math.Max(4, (int)(0.0025 * sampleRate));
            delayLine = new float[lookahead - 1];
            targetGains = new float[lookahead];
            minGains = new float[lookahead];

            for (int i = 0; i < lookahead; i++)
            {
                targetGains[i] = 1f;
                minGains[i] = 1f;
            }

            minSum = lookahead;

            highPass.HighPass(sampleRate, Math.Max(40f, Settings.HpHz), 0.7071);
            lowShelf.LowShelf(sampleRate, 130, Settings.WarmthDb);
            presence.Peak(sampleRate, 3200, 0.9, Settings.PresenceDb);
            airShelf.HighShelf(sampleRate, Math.Min(9000.0, sampleRate * 0.3), Settings.AirDb);
            sibilance.HighPass(sampleRate, 5500, 0.7071);
        }

        float Coef(float ms)
        {
            return (float)Math.Exp(-1.0 / (Math.Max(0.01f, ms) * 0.001 * sampleRate));
        }

        public float[] Process(float[] buf)
        {
            if (Settings.Muted)
            {
                CurrentLevel *= 0.8f;
                return null;
            }

            if (Disabled)
                return buf;

            if (Settings.Classic && !ForceModern)
                return buf;

            float loudness = Settings.GainLin;
            float ceiling = Settings.Ceiling;
            float levelerAmount = Settings.LevelerAmount;
            float deEssAmount = Settings.DeEssAmount;
            float levelTarget = Settings.LevelTarget;
            float maxBoost = Settings.LevelMaxBoost;
            int holdSamples = (int)(Settings.GateHoldMs * 0.001f * sampleRate);

            float detectorRelease = Coef(20f);
            float gateAttack = Coef(3f);
            float gateRelease = Coef(60f);
            float levelSmoothing = Coef(50f);
            float levelFall = (float)Math.Pow(Coef(120f), 16);
            float levelRise = (float)Math.Pow(Coef(1500f), 16);
            float sibilanceAttack = Coef(1f);
            float sibilanceRelease = Coef(20f);
            float broadbandAttack = Coef(5f);
            float broadbandRelease = Coef(60f);
            float deEssAttack = Coef(0.5f);
            float deEssRelease = Coef(15f);
            float limiterStep = 1f - Coef(Settings.LimiterReleaseMs);
            float floorRise = 1f + 1f / (sampleRate * 15f);
            float peak = 0f;

            minSum = 0f;
            for (int j = 0; j < lookahead; j++)
                minSum += minGains[j];

            for (int i = 0; i < buf.Length; i++)
            {
                float raw = buf[i];
                float rawAbs = Math.Abs(raw);
                if (rawAbs > peak)
                    peak = rawAbs;

                float x = highPass.Process(raw);

                float xAbs = Math.Abs(x);
                gateDetector = xAbs > gateDetector ? xAbs : gateDetector * detectorRelease;

                if (gateDetector < noiseFloor)
                    noiseFloor = gateDetector;
                else
                    noiseFloor *= floorRise;

                float openThreshold = Math.Min(0.03f, Math.Max(0.0015f, noiseFloor * 1.8f));
                float closeThreshold = openThreshold * 0.6f;

                if (gateDetector > openThreshold)
                {
                    gateOpen = true;
                    gateHold = holdSamples;
                }
                else if (gateOpen)
                {
                    if (gateDetector > closeThreshold)
                        gateHold = holdSamples;
                    else if (--gateHold <= 0)
                        gateOpen = false;
                }

                float gateTarget = gateOpen ? 1f : 0f;
                gateGain = gateTarget + (gateGain - gateTarget) * (gateTarget > gateGain ? gateAttack : gateRelease);

                if (lowShelf.Active) x = lowShelf.Process(x);
                if (presence.Active) x = presence.Process(x);
                if (airShelf.Active) x = airShelf.Process(x);

                float gated = x * gateGain;

                levelEnergy += (gated * gated - levelEnergy) * (1f - levelSmoothing);

                if ((++levelTick & 15) == 0 && gateOpen)
                {
                    float rms = (float)Math.Sqrt(levelEnergy);
                    if (rms > 0.004f)
                    {
                        float wanted = levelTarget / rms;
                        wanted = wanted > maxBoost ? maxBoost : (wanted < 0.4f ? 0.4f : wanted);
                        wanted = (float)Math.Pow(wanted, levelerAmount);
                        levelGain = wanted + (levelGain - wanted) * (wanted < levelGain ? levelFall : levelRise);
                    }
                }

                float voice = gated * levelGain * loudness;

                float highBand = sibilance.Process(voice);
                float highAbs = Math.Abs(highBand);
                float voiceAbs = Math.Abs(voice);
                sibilanceEnv = highAbs + (sibilanceEnv - highAbs) * (highAbs > sibilanceEnv ? sibilanceAttack : sibilanceRelease);
                broadbandEnv = voiceAbs + (broadbandEnv - voiceAbs) * (voiceAbs > broadbandEnv ? broadbandAttack : broadbandRelease);

                float deEssTarget = 1f;
                if (deEssAmount > 0f && broadbandEnv > 0.01f)
                {
                    float ratio = sibilanceEnv / broadbandEnv;
                    if (ratio > 0.4f)
                        deEssTarget = 1f - deEssAmount * (1f - 0.4f / ratio);
                }

                deEssGain = deEssTarget + (deEssGain - deEssTarget) * (deEssTarget < deEssGain ? deEssAttack : deEssRelease);
                voice -= highBand * (1f - deEssGain);

                float voiceLevel = Math.Abs(voice);
                targetGains[targetPos] = voiceLevel > ceiling ? ceiling / voiceLevel : 1f;
                if (++targetPos == lookahead)
                    targetPos = 0;

                float lowest = 1f;
                for (int j = 0; j < lookahead; j++)
                {
                    if (targetGains[j] < lowest)
                        lowest = targetGains[j];
                }

                minSum += lowest - minGains[minPos];
                minGains[minPos] = lowest;
                if (++minPos == lookahead)
                    minPos = 0;

                float smoothed = minSum / lookahead;
                limiterGain = smoothed < limiterGain ? smoothed : limiterGain + (smoothed - limiterGain) * limiterStep;

                float delayed = delayLine[delayPos];
                delayLine[delayPos] = voice;
                if (++delayPos == delayLine.Length)
                    delayPos = 0;

                float limited = delayed * limiterGain;
                buf[i] = limited > 0.98f ? 0.98f : (limited < -0.98f ? -0.98f : limited);
            }

            CurrentLevel += (Mathf.Clamp01(peak) - CurrentLevel) * 0.5f;
            return buf;
        }

        public void Dispose() { }
    }

    public class ClassicMicDsp : IProcessor<float>, IDisposable
    {
        public bool Disabled;
        public float CurrentLevel { get; private set; }

        const float Gain = 30f, Boost = 10f, Ceiling = 0.725f, KneeStart = 0f, GateThreshold = 0f, AttackMs = 0f, ReleaseMs = 900f;
        const int GateFadeSamples = 480;

        readonly int sampleRate;
        float envGain = 1f;
        float gateEnv;

        public ClassicMicDsp(int sr)
        {
            sampleRate = sr > 0 ? sr : 48000;
        }

        public float[] Process(float[] buf)
        {
            if (Settings.Muted) { CurrentLevel *= 0.8f; return null; }
            if (Disabled || !Settings.Classic)
                return buf;

            float knee = Ceiling * KneeStart;
            float kneeRange = Ceiling - knee;

            float attackCoeff = TimeConstantToCoeff(AttackMs, sampleRate);
            float releaseCoeff = TimeConstantToCoeff(ReleaseMs, sampleRate);

            float gateStep = GateFadeSamples > 0 ? 1f / GateFadeSamples : 1f;

            float peak = 0f;
            float loud = Settings.GainLin;

            for (int i = 0; i < buf.Length; i++)
            {
                float rawAbs = Math.Abs(buf[i]);
                if (rawAbs > peak) peak = rawAbs;

                float gained = buf[i] * Gain * loud + Boost;
                float absGained = Math.Abs(gained);

                bool aboveThreshold = absGained >= GateThreshold;
                gateEnv = aboveThreshold ? Math.Min(1f, gateEnv + gateStep) : Math.Max(0f, gateEnv - gateStep);

                float gated = gained * gateEnv;
                float absGated = Math.Abs(gated);

                float targetGain = 1f;
                if (absGated > knee && kneeRange > 0.0001f)
                {
                    float over = (absGated - knee) / kneeRange;
                    float curved = (float)Math.Tanh(over);
                    float desiredMag = knee + curved * kneeRange;
                    targetGain = desiredMag / absGated;
                }

                float coeff = targetGain < envGain ? attackCoeff : releaseCoeff;
                envGain = targetGain + (envGain - targetGain) * coeff;

                buf[i] = gated * envGain;
            }

            CurrentLevel = CurrentLevel + (Mathf.Clamp01(peak) - CurrentLevel) * 0.5f;
            return buf;
        }

        static float TimeConstantToCoeff(float ms, int sr)
        {
            if (ms <= 0f) return 0f;
            return (float)Math.Exp(-1.0 / (ms / 1000f * sr));
        }

        public void Dispose() { }
    }

    public class MicDspShort : IProcessor<short>, IDisposable
    {
        public readonly MicDspFloat Inner;
        float[] tmp = new float[0];
        public MicDspShort(int sr) { Inner = new MicDspFloat(sr); }

        public short[] Process(short[] buf)
        {
            if (Settings.Muted) return null;
            if (Inner.Disabled) return buf;
            if (tmp.Length != buf.Length) tmp = new float[buf.Length];
            for (int i = 0; i < buf.Length; i++) tmp[i] = buf[i] / 32768f;
            Inner.Process(tmp);
            for (int i = 0; i < buf.Length; i++) buf[i] = (short)(Mathf.Clamp(tmp[i], -1f, 1f) * 32767f);
            return buf;
        }

        public void Dispose() { }
    }

    #endregion

    #region opus tuner

    static class OpusTuner
    {
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

        static OpusEncoder Find(LocalVoice voice, out object encoder)
        {
            encoder = null;
            if (voice == null)
                return null;

            encoder = typeof(LocalVoice).GetField("encoder", Flags)?.GetValue(voice);
            if (encoder == null)
                return null;

            for (Type type = encoder.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField("encoder", Flags | BindingFlags.DeclaredOnly);
                if (field != null && field.FieldType == typeof(OpusEncoder))
                    return (OpusEncoder)field.GetValue(encoder);
            }

            return null;
        }

        public static bool SetBitrate(LocalVoice voice, int bitrate)
        {
            try
            {
                object encoder;
                OpusEncoder opus = Find(voice, out encoder);
                if (opus == null)
                    return false;

                lock (encoder)
                    opus.Bitrate = bitrate;

                Debug.Log("[ClearMic] live bitrate -> " + bitrate + " bps (no restart)");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ClearMic] live bitrate failed: " + e.Message);
                return false;
            }
        }

        public static void Tune(LocalVoice voice)
        {
            try
            {
                object encoder;
                OpusEncoder opus = Find(voice, out encoder);
                if (opus == null)
                    return;

                lock (encoder)
                {
                    opus.ExpectedPacketLossPercentage = Settings.PacketLossPct;
                    opus.SignalHint = SignalHint.Voice;
                    opus.Complexity = Complexity.Complexity10;
                    opus.MaxBandwidth = Bandwidth.Fullband;
                }

                Debug.Log("[ClearMic] opus tuned: loss " + Settings.PacketLossPct + "% complexity 10, bitrate " + opus.Bitrate);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ClearMic] opus tune failed: " + e.Message);
            }
        }
    }

    #endregion

    #region limiter

    [RequireComponent(typeof(Recorder))]
    public class MicLimiterBehaviour : VoiceComponent
    {
        MicDspFloat modern;
        ClassicMicDsp classic;
        LocalVoice attached;

        public float CurrentLevel
        {
            get
            {
                if (Settings.Classic && classic != null)
                    return classic.CurrentLevel;

                return modern != null ? modern.CurrentLevel : 0f;
            }
        }

        void OnEnable()
        {
            SetDisabled(false);
        }

        void OnDisable()
        {
            SetDisabled(true);
        }

        void PhotonVoiceRemoved()
        {
            modern = null;
            classic = null;
            attached = null;
        }

        void PhotonVoiceCreated(PhotonVoiceCreatedParams created)
        {
            Attach(created.Voice);
        }

        void SetDisabled(bool disabled)
        {
            if (modern != null)
                modern.Disabled = disabled;

            if (classic != null)
                classic.Disabled = disabled;
        }

        public void Attach(LocalVoice voice)
        {
            if (voice == null || ReferenceEquals(voice, attached))
                return;

            int rate = voice.Info.SamplingRate;

            if (voice is LocalVoiceAudioFloat floatVoice)
            {
                classic = new ClassicMicDsp(rate);
                modern = new MicDspFloat(rate);
                floatVoice.AddPostProcessor(classic);
                floatVoice.AddPostProcessor(modern);
            }
            else if (voice is LocalVoiceAudioShort shortVoice)
            {
                MicDspShort wrapper = new MicDspShort(rate);
                modern = wrapper.Inner;
                modern.ForceModern = true;
                shortVoice.AddPostProcessor(wrapper);
            }
            else
            {
                return;
            }

            attached = voice;
            OpusTuner.Tune(voice);
            SetDisabled(!enabled);

            Debug.Log("[ClearMic] voice attached: " + voice.Info.SamplingRate + "Hz " + voice.Info.Bitrate + "bps " + voice.Info.FrameDurationUs / 1000 + "ms");
        }
    }

    #endregion
}
