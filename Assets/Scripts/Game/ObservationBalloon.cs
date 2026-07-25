using UnityEngine;
using AcesOverTheLines.Weapons;

namespace AcesOverTheLines.Game
{
    // Tethered observation balloon (Drachen) over the enemy lines — the
    // classic WW1 secondary objective. Balloon busting was a credited
    // victory category and notoriously dangerous work; here it is a bonus
    // objective the GameManager records in the outcome banner.
    //
    // Built at runtime from primitives in the project's no-asset style:
    // hydrogen envelope (stretched sphere), observer basket, and a tether
    // line down to the transform's ground position. The envelope carries
    // a trigger SphereCollider on the EnemyHitbox layer plus an
    // IDamageReceiver, so the player's bullets hit it through the normal
    // weapon path (hit markers and the audio tink come along for free).
    // Trigger, not solid: raycasts still register, but an aircraft flying
    // through doesn't bounce off physics-style.
    //
    // On destruction the hydrogen goes up: flame particles, then the
    // wreck sinks to the ground and smoulders. Uses the Drone pattern of
    // a public idempotent Initialize() so EditMode tests can drive it.
    public class ObservationBalloon : MonoBehaviour, IDamageReceiver
    {
        [SerializeField] float altitudeM = 750f;
        [SerializeField] double envelopeHp = 120.0;   // hydrogen: big target, fragile
        [SerializeField] float sinkRateMs = 12f;
        [SerializeField] string hitboxLayer = "EnemyHitbox";

        public bool Destroyed { get; private set; }
        public double Hp => _hp;
        public string ComponentName => "balloon_envelope";

        double _hp;
        bool _initialized;
        Transform _body;
        Transform _tether;
        ParticleSystem _flame;
        ParticleSystem _smoke;

        static readonly Color ENVELOPE = new Color(0.72f, 0.66f, 0.52f);
        static readonly Color BASKET   = new Color(0.35f, 0.26f, 0.15f);

        void Awake() => Initialize();

        // Public + idempotent so EditMode tests can construct and damage a
        // balloon without a scene load (same pattern as Drone.Initialize).
        public void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            _hp = envelopeHp;

            int layer = LayerMask.NameToLayer(hitboxLayer);
            if (layer < 0) layer = 0;

            // Envelope: stretched sphere at altitude.
            var body = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            body.name = "Envelope";
            body.transform.SetParent(transform, worldPositionStays: false);
            body.transform.localPosition = new Vector3(0f, altitudeM, 0f);
            body.transform.localScale = new Vector3(22f, 13f, 13f);
            body.layer = layer;
            var sphere = body.GetComponent<SphereCollider>();
            if (sphere != null) sphere.isTrigger = true;
            Tint(body, ENVELOPE);
            // Route bullet hits on the envelope collider to this component.
            body.AddComponent<BalloonHitboxRelay>().Owner = this;
            _body = body.transform;

            // Observer basket under the envelope.
            var basket = GameObject.CreatePrimitive(PrimitiveType.Cube);
            basket.name = "Basket";
            basket.transform.SetParent(body.transform, worldPositionStays: false);
            // Local space of the stretched sphere — compensate the scale.
            basket.transform.localScale = new Vector3(0.10f, 0.12f, 0.12f);
            basket.transform.localPosition = new Vector3(0f, -0.75f, 0f);
            RemoveCollider(basket);
            Tint(basket, BASKET);

            // Tether from the ground anchor up to the envelope.
            var tether = GameObject.CreatePrimitive(PrimitiveType.Cube);
            tether.name = "Tether";
            tether.transform.SetParent(transform, worldPositionStays: false);
            tether.transform.localPosition = new Vector3(0f, altitudeM * 0.5f, 0f);
            tether.transform.localScale = new Vector3(0.3f, altitudeM, 0.3f);
            RemoveCollider(tether);
            Tint(tether, new Color(0.1f, 0.1f, 0.1f));
            _tether = tether.transform;

            _flame = CreateParticles("Flame", new Color(1f, 0.55f, 0.12f), additive: true,
                lifetime: 0.6f, size: 6f, rate: 90f, riseMin: 2f, riseMax: 5f);
            _smoke = CreateParticles("Smoke", new Color(0.15f, 0.15f, 0.14f, 0.6f), additive: false,
                lifetime: 4.0f, size: 4f, rate: 20f, riseMin: 1.5f, riseMax: 2.5f);
        }

        public DamageInfo TakeDamage(double damage)
        {
            if (!_initialized) Initialize();
            if (Destroyed || _hp <= 0.0)
                return new DamageInfo { Applied = 0.0, Destroyed = false };

            double applied = System.Math.Min(damage, _hp);
            _hp -= applied;
            bool destroyedNow = _hp <= 0.0;
            if (destroyedNow)
            {
                Destroyed = true;
                OnEnvelopeIgnited();
            }
            return new DamageInfo { Applied = applied, Destroyed = destroyedNow };
        }

        void OnEnvelopeIgnited()
        {
            if (_flame != null)
            {
                _flame.transform.position = _body.position;
                _flame.Play();
            }
            if (_smoke != null)
            {
                _smoke.transform.position = _body.position;
                _smoke.Play();
            }
        }

        void Update()
        {
            if (!Destroyed || _body == null) return;

            // Burning wreck sinks to the ground, then smoulders.
            Vector3 p = _body.localPosition;
            if (p.y > 8f)
            {
                p.y = Mathf.Max(8f, p.y - sinkRateMs * Time.deltaTime);
                _body.localPosition = p;
                // Tether collapses with it.
                if (_tether != null)
                {
                    _tether.localPosition = new Vector3(0f, p.y * 0.5f, 0f);
                    _tether.localScale = new Vector3(0.3f, p.y, 0.3f);
                }
                if (_flame != null) _flame.transform.position = _body.position;
                if (_smoke != null) _smoke.transform.position = _body.position;
            }
            else if (_flame != null && _flame.isPlaying)
            {
                // Grounded: fire burns out, smoke lingers.
                _flame.Stop(false, ParticleSystemStopBehavior.StopEmitting);
            }
        }

        // Destroy is illegal in edit mode; EditMode tests drive Initialize
        // directly (Drone pattern), so pick the destroyer per mode.
        static void RemoveCollider(GameObject go)
        {
            var collider = go.GetComponent<Collider>();
            if (collider == null) return;
            if (Application.isPlaying) Destroy(collider);
            else DestroyImmediate(collider);
        }

        static void Tint(GameObject go, Color color)
        {
            var rend = go.GetComponent<MeshRenderer>();
            if (rend == null) return;
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) return;
            var mat = new Material(shader);
            mat.SetColor("_BaseColor", color);
            mat.color = color;
            rend.material = mat;
        }

        ParticleSystem CreateParticles(string name, Color color, bool additive,
            float lifetime, float size, float rate, float riseMin, float riseMax)
        {
            var go = new GameObject(name);
            go.transform.SetParent(transform, worldPositionStays: false);
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = ps.main;
            main.startLifetime = lifetime;
            main.startSize = size;
            main.startSpeed = 0f;
            main.startColor = color;
            main.maxParticles = 300;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.playOnAwake = false;

            var emission = ps.emission;
            emission.rateOverTime = rate;

            var velocityOverLifetime = ps.velocityOverLifetime;
            velocityOverLifetime.enabled = true;
            velocityOverLifetime.y = new ParticleSystem.MinMaxCurve(riseMin, riseMax);

            var colorOverLifetime = ps.colorOverLifetime;
            colorOverLifetime.enabled = true;
            var gradient = new Gradient();
            gradient.SetKeys(
                new[] { new GradientColorKey(color, 0f), new GradientColorKey(color, 1f) },
                new[] { new GradientAlphaKey(color.a, 0f), new GradientAlphaKey(0f, 1f) });
            colorOverLifetime.color = gradient;

            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader != null)
            {
                var mat = new Material(shader);
                if (additive) UrpMaterialUtils.ConfigureUrpParticleAdditive(mat);
                else UrpMaterialUtils.ConfigureUrpParticleAlphaBlended(mat);
                mat.color = color;
                renderer.material = mat;
            }
            return ps;
        }
    }

    // Sits on the envelope collider child so the bullet system's
    // GetComponent<IDamageReceiver>() on the HIT COLLIDER resolves. Plain
    // relay — all state lives on the parent ObservationBalloon.
    public class BalloonHitboxRelay : MonoBehaviour, IDamageReceiver
    {
        public ObservationBalloon Owner;
        public string ComponentName => Owner != null ? Owner.ComponentName : "balloon_envelope";
        public DamageInfo TakeDamage(double damage)
        {
            return Owner != null ? Owner.TakeDamage(damage) : default;
        }
    }
}
