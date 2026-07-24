using UnityEngine;
using AcesOverTheLines.Flight;
using AcesOverTheLines.Weapons;

namespace AcesOverTheLines.Aircraft
{
    // Visible damage state for a FLYING aircraft (AircraftEntity-backed) —
    // the airborne counterpart of the static Drone's soot/smoke treatment.
    //
    //   * Engine smoke — thin grey plume once the engine drops below half
    //     HP, thickening to heavy black smoke when it is destroyed. Stays
    //     on after a crash (burning wreck).
    //   * Fuel fire — additive orange flame at the tank while
    //     AircraftEntity.FuelFireActive; the entity owns the 8 s burn /
    //     dive-extinguish logic, this component only renders it.
    //
    // Both systems are runtime-constructed with world-space simulation, so
    // the plume trails behind the moving aircraft for free. URP material
    // setup via UrpMaterialUtils (alpha-blended smoke, additive flame) —
    // see that class for why runtime particle materials need it.
    public class AircraftDamageVisuals : MonoBehaviour
    {
        // Engine-HP fraction below which the light smoke plume starts.
        [SerializeField] float smokeThresholdFraction = 0.5f;

        static readonly Color LIGHT_SMOKE = new Color(0.58f, 0.58f, 0.55f, 0.45f);
        static readonly Color HEAVY_SMOKE = new Color(0.16f, 0.16f, 0.15f, 0.65f);
        static readonly Color FLAME       = new Color(1.00f, 0.55f, 0.15f, 1.00f);

        AircraftController _ctrl;
        ParticleSystem _smoke;
        ParticleSystem _flame;

        enum SmokeState { Off, Light, Heavy }
        SmokeState _smokeState = SmokeState.Off;
        bool _flameOn;

        void Awake()
        {
            _ctrl = GetComponent<AircraftController>();
            _smoke = CreateSmoke();
            _flame = CreateFlame();
        }

        void Update()
        {
            var entity = _ctrl != null ? _ctrl.Entity : null;
            if (entity == null) return;

            // ---- engine smoke ----
            SmokeState wanted = SmokeState.Off;
            if (entity.Components.TryGetValue("engine", out var engine) && engine.hpMax > 0)
            {
                double frac = engine.hp / engine.hpMax;
                if (frac <= 0.0) wanted = SmokeState.Heavy;
                else if (frac < smokeThresholdFraction) wanted = SmokeState.Light;
            }
            if (wanted != _smokeState)
            {
                _smokeState = wanted;
                ApplySmokeState(wanted);
            }

            // ---- fuel fire ----
            bool flameWanted = entity.FuelFireActive;
            if (flameWanted != _flameOn)
            {
                _flameOn = flameWanted;
                if (flameWanted) _flame.Play();
                else _flame.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
        }

        void ApplySmokeState(SmokeState state)
        {
            if (state == SmokeState.Off)
            {
                _smoke.Stop(false, ParticleSystemStopBehavior.StopEmitting);
                return;
            }
            var main = _smoke.main;
            var emission = _smoke.emission;
            if (state == SmokeState.Light)
            {
                main.startColor = LIGHT_SMOKE;
                emission.rateOverTime = 14f;
            }
            else
            {
                main.startColor = HEAVY_SMOKE;
                emission.rateOverTime = 32f;
            }
            if (!_smoke.isPlaying) _smoke.Play();
        }

        // Same construction pattern as Drone.CreateSmokeParticleSystem —
        // duplicated rather than shared because Drone owns its own tuning
        // and the two will drift apart (wreck smoke vs in-flight trail).
        ParticleSystem CreateSmoke()
        {
            var go = new GameObject("DamageSmoke");
            go.transform.SetParent(transform, worldPositionStays: false);
            go.transform.localPosition = new Vector3(2.5f, 0f, 0f);   // engine, body +x forward
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = ps.main;
            main.startLifetime = 3.5f;
            main.startSize = 0.9f;
            main.startSpeed = 0f;
            main.startColor = LIGHT_SMOKE;
            main.maxParticles = 250;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.playOnAwake = false;

            var emission = ps.emission;
            emission.rateOverTime = 14f;

            var velocityOverLifetime = ps.velocityOverLifetime;
            velocityOverLifetime.enabled = true;
            velocityOverLifetime.y = new ParticleSystem.MinMaxCurve(1.2f, 2.0f);   // rise

            var sizeOverLifetime = ps.sizeOverLifetime;
            sizeOverLifetime.enabled = true;
            var grow = new AnimationCurve(new Keyframe(0f, 0.5f), new Keyframe(1f, 2.6f));
            sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, grow);

            var colorOverLifetime = ps.colorOverLifetime;
            colorOverLifetime.enabled = true;
            var gradient = new Gradient();
            gradient.SetKeys(
                new[]
                {
                    new GradientColorKey(Color.white, 0.0f),
                    new GradientColorKey(Color.white, 1.0f),
                },
                new[]
                {
                    new GradientAlphaKey(0.85f, 0.0f),
                    new GradientAlphaKey(0.00f, 1.0f),
                });
            colorOverLifetime.color = gradient;

            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader != null)
            {
                var mat = new Material(shader);
                UrpMaterialUtils.ConfigureUrpParticleAlphaBlended(mat);
                mat.color = LIGHT_SMOKE;
                renderer.material = mat;
            }
            return ps;
        }

        ParticleSystem CreateFlame()
        {
            var go = new GameObject("FuelFire");
            go.transform.SetParent(transform, worldPositionStays: false);
            go.transform.localPosition = new Vector3(1.1f, 0.1f, 0f);   // fuel tank, ahead of the cockpit
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = ps.main;
            main.startLifetime = 0.45f;
            main.startSize = 1.5f;
            main.startSpeed = 0f;
            main.startColor = FLAME;
            main.maxParticles = 120;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.playOnAwake = false;

            var emission = ps.emission;
            emission.rateOverTime = 70f;

            var velocityOverLifetime = ps.velocityOverLifetime;
            velocityOverLifetime.enabled = true;
            velocityOverLifetime.y = new ParticleSystem.MinMaxCurve(1.5f, 3.0f);

            var sizeOverLifetime = ps.sizeOverLifetime;
            sizeOverLifetime.enabled = true;
            var shrink = new AnimationCurve(new Keyframe(0f, 1.2f), new Keyframe(1f, 0.2f));
            sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, shrink);

            var colorOverLifetime = ps.colorOverLifetime;
            colorOverLifetime.enabled = true;
            var gradient = new Gradient();
            gradient.SetKeys(
                new[]
                {
                    new GradientColorKey(new Color(1.00f, 0.80f, 0.30f), 0.0f),
                    new GradientColorKey(new Color(0.95f, 0.30f, 0.05f), 1.0f),
                },
                new[]
                {
                    new GradientAlphaKey(1.0f, 0.0f),
                    new GradientAlphaKey(0.0f, 1.0f),
                });
            colorOverLifetime.color = gradient;

            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            renderer.sortingOrder = 998;
            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader != null)
            {
                var mat = new Material(shader);
                UrpMaterialUtils.ConfigureUrpParticleAdditive(mat);
                mat.color = FLAME;
                renderer.material = mat;
            }
            return ps;
        }
    }
}
