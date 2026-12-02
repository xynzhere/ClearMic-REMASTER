using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using Photon.Voice.Unity;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;

namespace ClearMic
{
    #region indicator state

    public static class IndicatorState
    {
        public static bool Visible
        {
            get => ToggleState.IndicatorVisible;
            set => ToggleState.IndicatorVisible = value;
        }
        public static float DisplayLevel;
        static Recorder cachedMic;
        static MicLimiterBehaviour cachedLimiter;

        public static bool Flashing;
        public static float FlashTimer;
        public const float FlashOnTime = 0.15f;
        public const float FlashOffTime = 0.15f;
        public const int FlashCount = 3;
        public const float HoldAfterFlash = 1.0f;
        public const float FadeAfterHold = 0.6f;

        public static void NotifyQualityChanged()
        {
            Flashing = true;
            FlashTimer = 0f;
        }

        public static float GetDotAlpha()
        {
            if (!Flashing)
                return 0f;

            float cycle = FlashOnTime + FlashOffTime;
            float flashPhaseEnd = cycle * FlashCount;

            if (FlashTimer < flashPhaseEnd)
            {
                float t = FlashTimer % cycle;
                return t < FlashOnTime ? 1f : 0f;
            }

            float holdEnd = flashPhaseEnd + HoldAfterFlash;
            if (FlashTimer < holdEnd)
                return 1f;

            float fadeEnd = holdEnd + FadeAfterHold;
            if (FlashTimer < fadeEnd)
                return 1f - (FlashTimer - holdEnd) / FadeAfterHold;

            Flashing = false;
            return 0f;
        }

        public static void Tick()
        {
            if (Keyboard.current == null)
                return;

            if (Keyboard.current.f8Key.wasPressedThisFrame && Keyboard.current.ctrlKey.isPressed)
            {
                Visible = !Visible;
                if (MicIndicator.Instance != null)
                    MicIndicator.Instance.PlayToggleSound();
            }

            if (Keyboard.current.f5Key.wasPressedThisFrame && Keyboard.current.ctrlKey.isPressed)
            {
                MuteControl.Toggle();
                if (MicIndicator.Instance != null)
                    MicIndicator.Instance.PlayToggleSound();
                Debug.Log("[ClearMic] mic " + (MuteControl.Muted ? "muted" : "unmuted"));
                MicToast.Show(MuteControl.Muted ? "Mic Muted" : "Mic Live", MuteControl.Muted ? new Color(1f, 0.5f, 0.5f) : Color.white);
            }

            float targetLevel = 0f;
            Recorder mic = NetworkSystem.Instance?.VoiceConnection?.PrimaryRecorder;
            if (mic != null && !MuteControl.Muted)
            {
                if (mic != cachedMic || cachedLimiter == null)
                {
                    cachedMic = mic;
                    cachedLimiter = mic.gameObject.GetComponent<MicLimiterBehaviour>();
                }
                if (cachedLimiter != null)
                    targetLevel = cachedLimiter.CurrentLevel;
            }

            DisplayLevel = Mathf.Lerp(DisplayLevel, targetLevel, Time.deltaTime * 10f);

            if (Flashing)
                FlashTimer += Time.deltaTime;
        }
    }

    #endregion

    #region mic indicator

    public class MicIndicator : MonoBehaviour
    {
        public static MicIndicator Instance;

        Texture2D micTex;
        Texture2D dotTex;
        bool texLoaded;

        AudioSource toggleSrc;
        AudioClip toggleClip;

        void Awake()
        {
            Instance = this;
            StartCoroutine(LoadTexture());
            dotTex = MakeCircleTexture(32);

            toggleSrc = gameObject.AddComponent<AudioSource>();
            toggleSrc.spatialBlend = 0f;
            StartCoroutine(LoadToggleSound());
        }

        IEnumerator LoadToggleSound()
        {
            byte[] data = ResLoader.Read("toggle.ogg");
            if (data == null)
            {
                Debug.LogWarning("[ClearMic] toggle.ogg is missing from the resources");
                yield break;
            }

            string tempPath = Path.Combine(Application.temporaryCachePath, "clearmic_toggle.ogg");
            File.WriteAllBytes(tempPath, data);

            using (UnityWebRequest www = UnityWebRequestMultimedia.GetAudioClip("file://" + tempPath, AudioType.OGGVORBIS))
            {
                yield return www.SendWebRequest();

                if (www.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning("[ClearMic] failed to load the toggle sound: " + www.error);
                    yield break;
                }

                toggleClip = DownloadHandlerAudioClip.GetContent(www);
            }
        }

        public void PlayToggleSound()
        {
            if (toggleClip != null)
                toggleSrc.PlayOneShot(toggleClip);
        }

        static Texture2D MakeCircleTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            float r = size / 2f;
            Vector2 center = new Vector2(r, r);

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);
                    float alpha = Mathf.Clamp01(r - dist);
                    tex.SetPixel(x, y, new Color(1f, 1f, 1f, alpha));
                }
            }

            tex.Apply();
            return tex;
        }

        IEnumerator LoadTexture()
        {
            byte[] data = ReadEmbeddedResource("mic.png");
            if (data == null)
            {
                Debug.LogWarning("[ClearMic] couldnt find mic.png");
                yield break;
            }

            micTex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            micTex.LoadImage(data);
            micTex.filterMode = FilterMode.Trilinear;
            micTex.anisoLevel = 4;
            micTex.wrapMode = TextureWrapMode.Clamp;
            micTex.Apply(true, false);
            texLoaded = true;
            yield break;
        }

        static byte[] ReadEmbeddedResource(string fileName)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string resourceName = null;

            foreach (string name in asm.GetManifestResourceNames())
            {
                if (name.EndsWith(fileName))
                {
                    resourceName = name;
                    break;
                }
            }

            if (resourceName == null)
                return null;

            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            using (MemoryStream ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        void Update()
        {
            IndicatorState.Tick();
        }

        void OnGUI()
        {
            if (Event.current.type != EventType.Repaint)
                return;

            if (!IndicatorState.Visible || !texLoaded)
                return;

            const float size = 30f;
            const float margin = 20f;

            float x = Screen.width - size - margin;
            float y = Screen.height - size - margin;

            bool muted = MuteControl.Muted;
            bool speaking = !muted && IndicatorState.DisplayLevel > 0.015f;

            float scale = speaking ? Mathf.Lerp(1f, 1.06f, Mathf.Clamp01(IndicatorState.DisplayLevel * 8f)) : 1f;

            Color iconColor;
            if (muted)
                iconColor = new Color(130f / 255f, 49f / 255f, 49f / 255f, 0.35f);
            else if (speaking)
                iconColor = new Color(1f, 1f, 1f, 0.4f);
            else
                iconColor = new Color(0.55f, 0.55f, 0.55f, 0.35f);

            Rect iconRect = new Rect(x, y, size, size);
            Vector2 pivot = new Vector2(x + size * 0.5f, y + size * 0.5f);

            Matrix4x4 oldMatrix = GUI.matrix;
            GUIUtility.ScaleAroundPivot(new Vector2(scale, scale), pivot);

            Color oldColor = GUI.color;
            GUI.color = iconColor;
            GUI.DrawTexture(iconRect, micTex, ScaleMode.ScaleToFit, true);
            GUI.color = oldColor;

            GUI.matrix = oldMatrix;

            DrawQualityDot(x, y, size);
            MicToast.Draw(x, y, size);
        }

        void DrawQualityDot(float iconX, float iconY, float iconSize)
        {
            float alpha = IndicatorState.GetDotAlpha();
            if (alpha <= 0f)
                return;

            bool pcMode = ToggleState.PcMode;
            Color dotColor = pcMode ? new Color(0.3f, 0.5f, 1f) : new Color(0.3f, 1f, 0.4f);
            dotColor.a = alpha;

            const float dotSize = 7f;
            const float gap = 6f;
            float dotX = iconX - dotSize - gap;
            float dotY = iconY + iconSize * 0.5f - dotSize * 0.5f;

            Color oldColor = GUI.color;
            GUI.color = dotColor;
            GUI.DrawTexture(new Rect(dotX, dotY, dotSize, dotSize), dotTex, ScaleMode.StretchToFill, true);
            GUI.color = oldColor;
        }
    }

    #endregion

    #region toast

    public static class MicToast
    {
        const float FontPx = 16f;
        const float SlideIn = 0.35f;
        const float Hold = 1.8f;
        const float SlideOut = 0.30f;
        const float Travel = 20f;
        const float Gap = 22f;

        static string text = "";
        static Color tint = Color.white;
        static float start = -100f;

        public static void Show(string msg) { Show(msg, Color.white); }

        public static void Show(string msg, Color color)
        {
            float now = Time.unscaledTime;
            float t = now - start;

            text = msg;
            tint = color;

            if (t >= SlideIn && t < SlideIn + Hold)
            {
                start = now - SlideIn;
            }
            else if (t >= SlideIn + Hold && t < SlideIn + Hold + SlideOut)
            {
                float p = (t - SlideIn - Hold) / SlideOut;
                float a = 1f - p * p * (3f - 2f * p);
                start = now - a * SlideIn;
            }
            else if (t < 0f || t >= SlideIn + Hold + SlideOut)
            {
                start = now;
            }
        }

        public static void Draw(float iconX, float iconY, float iconSize)
        {
            float t = Time.unscaledTime - start;
            if (t < 0f || t >= SlideIn + Hold + SlideOut || text.Length == 0)
                return;

            float e;
            if (t < SlideIn)
            {
                float p = t / SlideIn;
                e = 1f - (1f - p) * (1f - p) * (1f - p);
            }
            else if (t < SlideIn + Hold)
            {
                e = 1f;
            }
            else
            {
                float p = (t - SlideIn - Hold) / SlideOut;
                e = 1f - p * p * (3f - 2f * p);
            }

            float w = OutfitFont.Measure(text, FontPx);
            float x = iconX - Gap + (1f - e) * Travel - w;
            float baseline = Mathf.Round(iconY + iconSize * 0.5f + OutfitFont.Cap * FontPx * 0.5f);

            OutfitFont.Draw(text, x + 1f, baseline + 1f, FontPx, new Color(0f, 0f, 0f, 0.55f * e));

            Color c = tint;
            c.a *= e * 0.95f;
            OutfitFont.Draw(text, x, baseline, FontPx, c);
        }
    }

    #endregion

    #region font

    public static class OutfitFont
    {
        struct Glyph { public float X, Y, W, H, XOff, YOff, Adv; }

        static readonly Dictionary<int, Glyph> glyphs = new Dictionary<int, Glyph>();
        static readonly Dictionary<int, float> kerning = new Dictionary<int, float>();
        static Texture2D atlas;
        static bool tablesReady;
        static bool textureTried;
        static bool warned;
        static GUIStyle fallbackStyle;
        static float atlasW = 1024f;
        static float atlasH = 512f;
        static float basePx = 64f;

        public static float Cap { get; private set; } = 0.7f;

        static float F(string s)
        {
            return float.Parse(s, CultureInfo.InvariantCulture);
        }

        internal static void ParseTables()
        {
            if (tablesReady)
                return;
            tablesReady = true;

            byte[] data = ResLoader.Read("outfit.txt");
            if (data == null)
            {
                Debug.LogWarning("[ClearMic] outfit.txt is missing from the resources");
                return;
            }

            string[] lines = Encoding.UTF8.GetString(data).Split('\n');
            string[] head = lines[0].Trim().Split(' ');
            atlasW = F(head[0]);
            atlasH = F(head[1]);
            basePx = F(head[2]);
            Cap = F(head[3]);

            foreach (string row in lines[1].Trim().Split(';'))
            {
                string[] p = row.Split(',');
                if (p.Length < 8)
                    continue;

                glyphs[int.Parse(p[0], CultureInfo.InvariantCulture)] = new Glyph
                {
                    X = F(p[1]), Y = F(p[2]), W = F(p[3]), H = F(p[4]), XOff = F(p[5]), YOff = F(p[6]), Adv = F(p[7])
                };
            }

            foreach (string row in lines[2].Trim().Split(';'))
            {
                string[] p = row.Split(',');
                if (p.Length < 3)
                    continue;

                kerning[(int.Parse(p[0], CultureInfo.InvariantCulture) << 16) | int.Parse(p[1], CultureInfo.InvariantCulture)] = F(p[2]);
            }
        }

        static bool EnsureTexture()
        {
            if (atlas != null)
                return true;
            if (textureTried)
                return false;
            textureTried = true;

            try
            {
                byte[] data = ResLoader.Read("outfit.png");
                if (data == null)
                    return false;

                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
                if (!tex.LoadImage(data))
                    return false;

                tex.filterMode = FilterMode.Trilinear;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.anisoLevel = 2;
                tex.Apply(true, false);
                atlas = tex;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ClearMic] font atlas failed to load: " + e.Message);
                return false;
            }
        }

        static Glyph Get(char ch)
        {
            Glyph g;
            if (glyphs.TryGetValue(ch, out g))
                return g;

            glyphs.TryGetValue('?', out g);
            return g;
        }

        static bool UseAtlas()
        {
            ParseTables();

            if (glyphs.Count > 0 && EnsureTexture())
                return true;

            if (!warned)
            {
                warned = true;
                Debug.LogWarning("[ClearMic] outfit.png / outfit.txt are not embedded in the dll, using the default font. check the Resources entries in the csproj.");
            }

            return false;
        }

        static GUIStyle FallbackStyle(float px)
        {
            if (fallbackStyle == null)
                fallbackStyle = new GUIStyle(GUI.skin.label) { wordWrap = false, alignment = TextAnchor.UpperLeft };

            fallbackStyle.fontSize = Mathf.RoundToInt(px);
            return fallbackStyle;
        }

        static void DrawFallback(string s, float x, float baselineY, float px, Color color)
        {
            GUIStyle style = FallbackStyle(px);
            Color old = GUI.color;

            GUI.color = Color.white;
            style.normal.textColor = color;
            GUI.Label(new Rect(x, baselineY - px, 2000f, px * 1.5f), s, style);
            GUI.color = old;
        }

        public static float Measure(string s, float px)
        {
            ParseTables();

            if (glyphs.Count == 0)
                return FallbackStyle(px).CalcSize(new GUIContent(s)).x;

            float scale = px / basePx;
            float pen = 0f;
            int prev = 0;

            foreach (char ch in s)
            {
                float k;
                if (prev != 0 && kerning.TryGetValue((prev << 16) | ch, out k))
                    pen += k * scale;

                pen += Get(ch).Adv * scale;
                prev = ch;
            }

            return pen;
        }

        public static void Draw(string s, float x, float baselineY, float px, Color color)
        {
            if (!UseAtlas())
            {
                DrawFallback(s, x, baselineY, px, color);
                return;
            }

            float scale = px / basePx;
            float pen = x;
            int prev = 0;

            Color old = GUI.color;
            GUI.color = color;

            foreach (char ch in s)
            {
                Glyph g = Get(ch);
                float k;
                if (prev != 0 && kerning.TryGetValue((prev << 16) | ch, out k))
                    pen += k * scale;

                if (g.W > 0f)
                {
                    Rect r = new Rect(pen + g.XOff * scale, baselineY + g.YOff * scale, g.W * scale, g.H * scale);
                    Rect uv = new Rect(g.X / atlasW, 1f - (g.Y + g.H) / atlasH, g.W / atlasW, g.H / atlasH);
                    GUI.DrawTextureWithTexCoords(r, atlas, uv, true);
                }

                pen += g.Adv * scale;
                prev = ch;
            }

            GUI.color = old;
        }
    }

    #endregion
}
