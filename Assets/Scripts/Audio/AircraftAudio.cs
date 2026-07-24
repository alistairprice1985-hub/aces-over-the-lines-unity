using UnityEngine;
using AcesOverTheLines.Flight;
using AcesOverTheLines.Weapons;

namespace AcesOverTheLines.Audio
{
    // Per-aircraft sound: engine drone, gunfire, and (player only) wind
    // plus hit feedback. Sibling component next to AircraftController —
    // all AudioSources are created at runtime, all clips come from
    // ProceduralAudio, nothing is referenced from the asset database.
    //
    // Mix layout:
    //   * Engine — looping drone; pitch and volume track throttle, cut
    //     when the engine is destroyed, fuel runs dry, or the aircraft
    //     crashes. 2D for the player ("your" engine), 3D positional with
    //     doppler for the enemy so fly-bys read audibly.
    //   * Guns — one-shot per round via WeaponSystem.OnShotFired, small
    //     random pitch spread so a 450 rpm burst doesn't machine-stamp.
    //   * Wind (player only) — looping slipstream scaled by airspeed;
    //     doubles as a stall/dive speed cue.
    //   * Hit feedback (player only) — bright tink when your rounds land
    //     (own WeaponSystem.OnHit), low airframe thud when the enemy's
    //     rounds hit you (incomingFire.OnHit). Distinct timbres so the
    //     two directions are unmistakable without looking at the HUD.
    public class AircraftAudio : MonoBehaviour
    {
        [SerializeField] bool isPlayer = false;
        // The opposing aircraft's WeaponSystem — its OnHit means "this
        // aircraft was hit". Only wired on the player.
        [SerializeField] WeaponSystem incomingFire;
        [SerializeField] float engineVolume = 0.45f;
        [SerializeField] float gunVolume = 0.7f;
        [SerializeField] float windVolume = 0.6f;
        [SerializeField] float hitTinkVolume = 0.5f;
        [SerializeField] float hitThudVolume = 0.9f;

        AircraftController _ctrl;
        Rigidbody _rb;
        WeaponSystem _ownWeapons;
        AudioSource _engineSrc;
        AudioSource _windSrc;
        AudioSource _gunSrc;
        AudioSource _feedbackSrc;

        void Awake()
        {
            _ctrl = GetComponent<AircraftController>();
            _rb = GetComponent<Rigidbody>();
            _ownWeapons = GetComponent<WeaponSystem>();

            _engineSrc = CreateSource(spatial: !isPlayer);
            _engineSrc.clip = ProceduralAudio.EngineLoop();
            _engineSrc.loop = true;
            _engineSrc.volume = 0f;
            _engineSrc.Play();

            _gunSrc = CreateSource(spatial: !isPlayer);

            if (isPlayer)
            {
                _windSrc = CreateSource(spatial: false);
                _windSrc.clip = ProceduralAudio.WindLoop();
                _windSrc.loop = true;
                _windSrc.volume = 0f;
                _windSrc.Play();

                _feedbackSrc = CreateSource(spatial: false);
            }
        }

        AudioSource CreateSource(bool spatial)
        {
            var src = gameObject.AddComponent<AudioSource>();
            src.playOnAwake = false;
            if (spatial)
            {
                src.spatialBlend = 1f;
                src.dopplerLevel = 1f;
                src.rolloffMode = AudioRolloffMode.Logarithmic;
                src.minDistance = 30f;
                src.maxDistance = 2000f;
            }
            else
            {
                src.spatialBlend = 0f;
            }
            return src;
        }

        void Start()
        {
            // Subscribed in Start, not Awake: WeaponSystem.Initialize runs
            // from AircraftController.Awake and event fields are safe to
            // touch at any point after AddComponent, but keeping all
            // cross-component wiring post-Awake matches the codebase habit.
            if (_ownWeapons != null)
            {
                _ownWeapons.OnShotFired += HandleShotFired;
                if (isPlayer) _ownWeapons.OnHit += HandleOutgoingHit;
            }
            if (isPlayer && incomingFire != null)
            {
                incomingFire.OnHit += HandleIncomingHit;
            }
        }

        void OnDestroy()
        {
            if (_ownWeapons != null)
            {
                _ownWeapons.OnShotFired -= HandleShotFired;
                if (isPlayer) _ownWeapons.OnHit -= HandleOutgoingHit;
            }
            if (isPlayer && incomingFire != null)
            {
                incomingFire.OnHit -= HandleIncomingHit;
            }
        }

        void HandleShotFired(Vector3 muzzleWorld)
        {
            _gunSrc.pitch = 1f + UnityEngine.Random.Range(-0.06f, 0.06f);
            _gunSrc.PlayOneShot(ProceduralAudio.Gunshot(), gunVolume);
        }

        void HandleOutgoingHit(Vector3 hitWorld, string componentName)
        {
            _feedbackSrc.pitch = 1f + UnityEngine.Random.Range(-0.08f, 0.08f);
            _feedbackSrc.PlayOneShot(ProceduralAudio.HitTink(), hitTinkVolume);
        }

        void HandleIncomingHit(Vector3 hitWorld, string componentName)
        {
            _feedbackSrc.pitch = 1f + UnityEngine.Random.Range(-0.05f, 0.05f);
            _feedbackSrc.PlayOneShot(ProceduralAudio.HitThud(), hitThudVolume);
        }

        void Update()
        {
            var entity = _ctrl != null ? _ctrl.Entity : null;
            if (entity == null) return;

            var status = entity.Status();
            bool engineAlive = !entity.Crashed && !status.EngineDestroyed && entity.FuelKg > 0.0;
            float throttle = (float)_ctrl.LastControls.Throttle;

            _engineSrc.pitch = EnginePitch(throttle);
            float engineTarget = engineAlive ? engineVolume * EngineVolume01(throttle) : 0f;
            // Fade rather than snap so an engine kill winds down instead
            // of clicking off.
            _engineSrc.volume = Mathf.MoveTowards(_engineSrc.volume, engineTarget, Time.deltaTime * 0.9f);

            if (_windSrc != null && _rb != null)
            {
                float speed = _rb.linearVelocity.magnitude;
                _windSrc.volume = windVolume * WindVolume01(speed);
                _windSrc.pitch = WindPitch(speed);
            }
        }

        // ============================================================
        // Pure mapping helpers — static and Unity-free for EditMode tests.
        // ============================================================

        // Idle chug at zero throttle, ~1.25× at full power.
        public static float EnginePitch(float throttle)
        {
            return 0.75f + 0.5f * Mathf.Clamp01(throttle);
        }

        // Never fully silent while running — an idling rotary is loud.
        public static float EngineVolume01(float throttle)
        {
            return 0.35f + 0.65f * Mathf.Clamp01(throttle);
        }

        // Inaudible below ~15 m/s (near stall), full roar by ~85 m/s
        // (steep dive). The audible ramp doubles as a speed/energy cue.
        public static float WindVolume01(float speedMs)
        {
            return Mathf.Clamp01((speedMs - 15f) / 70f);
        }

        public static float WindPitch(float speedMs)
        {
            return 0.8f + 0.5f * Mathf.Clamp01(speedMs / 120f);
        }
    }
}
