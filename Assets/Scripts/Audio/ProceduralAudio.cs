using System;
using UnityEngine;

namespace AcesOverTheLines.Audio
{
    // Runtime-synthesized AudioClips. The project ships no audio assets —
    // every other visual (tracers, muzzle flash, smoke) is constructed in
    // code at startup, and audio follows the same convention: short PCM
    // buffers generated once and cached for the scene's lifetime.
    //
    // All generators are deterministic (fixed-seed System.Random) so two
    // runs sound identical. Loop clips are built from integer numbers of
    // cycles (engine) or head/tail crossfades (wind noise) so they wrap
    // without clicks.
    public static class ProceduralAudio
    {
        const int SAMPLE_RATE = 44100;

        static AudioClip _engineLoop;
        static AudioClip _windLoop;
        static AudioClip _gunshot;
        static AudioClip _hitTink;
        static AudioClip _hitThud;

        // Rotary-engine drone: harmonic stack on a 50 Hz fundamental with a
        // 12.5 Hz amplitude "chug" (cylinder-firing beat). 2 s = 100 / 25
        // whole cycles of every component, so the loop point is seamless.
        public static AudioClip EngineLoop()
        {
            if (_engineLoop != null) return _engineLoop;
            const float seconds = 2f;
            int n = (int)(SAMPLE_RATE * seconds);
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / SAMPLE_RATE;
                float harmonics =
                    0.50f * Mathf.Sin(2f * Mathf.PI *  50f * t) +
                    0.26f * Mathf.Sin(2f * Mathf.PI * 100f * t) +
                    0.16f * Mathf.Sin(2f * Mathf.PI * 150f * t) +
                    0.08f * Mathf.Sin(2f * Mathf.PI * 200f * t) +
                    0.05f * Mathf.Sin(2f * Mathf.PI * 300f * t);
                float chug = 0.72f + 0.28f * Mathf.Sin(2f * Mathf.PI * 12.5f * t);
                data[i] = harmonics * chug * 0.55f;
            }
            _engineLoop = MakeClip("engine_loop", data);
            return _engineLoop;
        }

        // Slipstream: one-pole low-passed white noise. The head of the
        // buffer is crossfaded from tail-extension samples so the wrap
        // from the last sample into the first is continuous.
        public static AudioClip WindLoop()
        {
            if (_windLoop != null) return _windLoop;
            const float seconds = 2f;
            int n = (int)(SAMPLE_RATE * seconds);
            int fade = SAMPLE_RATE / 10;    // 100 ms crossfade region
            var rng = new System.Random(2026);
            var raw = new float[n + fade];
            float state = 0f;
            const float alpha = 0.045f;     // ~320 Hz one-pole cutoff — deep whoosh
            for (int i = 0; i < raw.Length; i++)
            {
                float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                state += alpha * (white - state);
                raw[i] = state * 4.0f;      // one-pole attenuates hard; bring level back up
            }
            var data = new float[n];
            Array.Copy(raw, data, n);
            for (int j = 0; j < fade; j++)
            {
                float t = (float)j / fade;
                data[j] = raw[n + j] * (1f - t) + raw[j] * t;
            }
            _windLoop = MakeClip("wind_loop", data);
            return _windLoop;
        }

        // Single machine-gun report: sharp noise crack with a fast
        // exponential decay over a low-frequency muzzle thump.
        public static AudioClip Gunshot()
        {
            if (_gunshot != null) return _gunshot;
            const float seconds = 0.14f;
            int n = (int)(SAMPLE_RATE * seconds);
            var rng = new System.Random(1917);
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / SAMPLE_RATE;
                float crack = (float)(rng.NextDouble() * 2.0 - 1.0) * Mathf.Exp(-t * 55f);
                float thump = Mathf.Sin(2f * Mathf.PI * 110f * t) * Mathf.Exp(-t * 30f);
                data[i] = (crack * 0.75f + thump * 0.45f) * 0.9f;
            }
            _gunshot = MakeClip("gunshot", data);
            return _gunshot;
        }

        // Outgoing-hit feedback: short bright metallic tink (rounds
        // striking the other airframe, heard at a distance).
        public static AudioClip HitTink()
        {
            if (_hitTink != null) return _hitTink;
            const float seconds = 0.09f;
            int n = (int)(SAMPLE_RATE * seconds);
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / SAMPLE_RATE;
                float ring =
                    0.6f * Mathf.Sin(2f * Mathf.PI * 2600f * t) +
                    0.4f * Mathf.Sin(2f * Mathf.PI * 3900f * t);
                data[i] = ring * Mathf.Exp(-t * 70f) * 0.5f;
            }
            _hitTink = MakeClip("hit_tink", data);
            return _hitTink;
        }

        // Incoming-hit feedback: low wooden thud — rounds punching through
        // your own spruce-and-fabric airframe. Louder and darker than the
        // tink so the two directions are unmistakable.
        public static AudioClip HitThud()
        {
            if (_hitThud != null) return _hitThud;
            const float seconds = 0.22f;
            int n = (int)(SAMPLE_RATE * seconds);
            var rng = new System.Random(1918);
            var data = new float[n];
            float state = 0f;
            for (int i = 0; i < n; i++)
            {
                float t = (float)i / SAMPLE_RATE;
                float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                state += 0.08f * (white - state);
                float body = Mathf.Sin(2f * Mathf.PI * 85f * t) * Mathf.Exp(-t * 20f);
                float splinter = state * 2.5f * Mathf.Exp(-t * 35f);
                data[i] = (body * 0.8f + splinter * 0.5f) * 0.95f;
            }
            _hitThud = MakeClip("hit_thud", data);
            return _hitThud;
        }

        static AudioClip MakeClip(string name, float[] data)
        {
            // Hard-limit to the valid PCM range — the noise-based mixes
            // (gunshot crack, wind gusts) can peak a few percent over ±1.
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = Mathf.Clamp(data[i], -1f, 1f);
            }
            var clip = AudioClip.Create(name, data.Length, 1, SAMPLE_RATE, false);
            clip.SetData(data, 0);
            return clip;
        }
    }
}
