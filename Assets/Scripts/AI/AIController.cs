using System;
using UnityEngine;
using AcesOverTheLines.Flight;
using AcesOverTheLines.Weapons;

namespace AcesOverTheLines.AI
{
    // Basic AI opponent. Implements IFlightControlSource so AircraftController
    // discovers it the same way it discovers FlightInput; flight physics is
    // identical between player and AI — no cheating.
    //
    // Two-tier control architecture (Stage 6 Round 5):
    //   * Tier 1 (this class): FSM emits a FlightSetpoint per state.
    //   * Tier 2 (FlightStabilizer): cos(bank)-gated PIDs translate the
    //     setpoint into a ControlInput, with rate-limited actuator output.
    //
    // The "safety override" stack from rounds 4a–4h (forced stall dive,
    // altitude-floor pull-up, climb hard-interrupt, cos-loss elevator
    // compensation, wings-level helper) is gone from the runtime path —
    // they were all workarounds for an architectural defect the stabilizer
    // now solves mathematically via the cos(bank) pitch-authority gate.
    //
    // The static helper functions (ApplyAltitudeFloor, ClampForLowAltitude,
    // ShouldEnterClimb, ShouldExitClimb) are retained because their tests
    // continue to pass and they're harmless pure-math. ShouldExitClimb
    // is the only one still called from the live code.
    public class AIController : MonoBehaviour, IFlightControlSource
    {
        public enum State { Patrol, Search, Engage, Evade, Disengage, RTB, Climb, Recover }

        // Engagement pursuit modes selected by SelectPursuitMode (§6.2 of
        // docs/AI-STATE-OF-PLAY.md). Lead = nose ahead of target for gun
        // solution; Lag = nose behind target's track, preserve energy and
        // re-position; Pure = nose on target, close range fast at the cost
        // of energy. Round 6 Commit 1.
        public enum PursuitMode { Lead, Lag, Pure }

        // Phase 2 engage-doctrine selector. BoomZoom is the default; the
        // selector switches to Angles when the target sustains a hard
        // bank or when B&Z has failed to produce a firing solution. The
        // selector evaluates at the 5 Hz strategic tick inside the Engage
        // branch of UpdateStateTransitions. See EvaluateEngageDoctrineSelector.
        internal enum EngageDoctrine { BoomZoom, Angles }

        // Phase 3: pilot skill tier. Veteran is the IDENTITY tier — the
        // serialized defaults below are the Veteran values and Awake applies
        // no scaling for it, so existing scenes and the playtest harness
        // (which instantiates with code defaults) behave byte-identically.
        // Rookie/Ace scale reaction rate and gunnery discipline via
        // GetSkillTierParams; see that method for the doctrine rationale.
        public enum SkillTier { Rookie, Veteran, Ace }

        [SerializeField] Transform target;
        [SerializeField] SkillTier skillTier = SkillTier.Veteran;
        [SerializeField] float decisionRateHz = 5f;
        [SerializeField] bool showAIDebug = true;
        // Diagnostic: log every state machine transition with range, altitude,
        // descent rate, and dwell time. Public so PlayMode runs can toggle
        // it without recompile; default off to avoid log spam in production.
        public bool logStateTransitions = false;

        // Engagement geometry thresholds. (frontHemisphereDeg was removed —
        // ShouldEnterEngageFromPatrol made detection unconditional in the
        // 2026-05-17 Issue-1 fix and nothing read the field since.)
        [SerializeField] float visualRangeM = 1000f;

        // Setpoint clamps (per state).
        [SerializeField] float engageBankClampRad  = 0.7f;  // ±40° — leaves headroom below recoverBankTriggerRad=1.05 to avoid spurious Recover triggers
        [SerializeField] float engagePitchClampRad = 0.50f; // ±28.6° — leaves headroom below recoverPitchTriggerRad=-0.785 to avoid spurious Recover triggers
        [SerializeField] float engageAirspeedMs    = 55f;
        [SerializeField] float patrolBankClampRad   = 0.45f;  // ±25.8°
        [SerializeField] float patrolPitchRad       = 0.15f;  // ≈8.6° — pitch at full bank (target tracking)
        [SerializeField] float patrolCruisePitchRad = 0.05f;  // ≈2.9° — pitch at wings level (cruise, no bank-coupled lift loss)
        [SerializeField] float patrolAirspeedMs     = 55f;   // matches engageAirspeedMs — keep throttle PID active
        [SerializeField] float climbPitchRad       = 0.3f;
        // 2026-05-17 playtest fix (Issue 3a): bumped from 45 to 60 so the
        // throttle PID commands ~full power during Climb. The previous 45
        // setpoint was below typical Engage→Climb entry speed (~53–55 m/s),
        // so the PID idled the throttle (logged thr=0.00) just when the AI
        // needed to climb out hardest.
        [SerializeField] float climbAirspeedMs     = 60f;

        // Three firing windows (any matching window fires when burst is on).
        [SerializeField] float farFireRangeM = 300f;
        [SerializeField] float farFireDeflectionDeg = 25f;   // widened — AI clamp saturation prevents tighter geometry
        [SerializeField] float closeFireRangeM = 100f;
        [SerializeField] float closeFireDeflectionDeg = 15f;   // widened — allow close-range bursts during maneuver fights
        [SerializeField] float snapFireRangeM = 50f;
        [SerializeField] float snapFireDeflectionDeg = 60f;   // widened — WW1-realistic close-range spray fire

        // Disengage / energy / health thresholds.
        [SerializeField] float ammoLowFraction = 0.30f;
        [SerializeField] float componentLowFraction = 0.50f;
        [SerializeField] float energyLowSpeedMs = 25f;
        [SerializeField] float energyLowAltitudeM = 200f;
        [SerializeField] float lostGeometrySeconds = 4f;
        [SerializeField] float disengageDurationS = 5f;
        [SerializeField] float disengageAltitudeFloorM = 1000f;   // dive branch only safe above 1000m; 600 caused terminal dive
        [SerializeField] float engageBreakOffRangeM = 60f;   // force break-off before head-on collision
        [SerializeField] float evadeDurationS = 3f;

        // Climb→Patrol exit threshold (state-machine transition, not a
        // runtime control override). 700m chosen so Climb exits when
        // re-engagement is viable, not when full patrol altitude is
        // recovered — the difference between a 20-second pass cycle and
        // a 60-second one.
        [SerializeField] float climbExitAltitudeM = 700f;

        // Engage tactical abandon: transitions Engage→Climb when pursuit
        // costs too much altitude. This is a state-machine decision, not a
        // per-tick safety override — it stays.
        [SerializeField] float engageAbandonAltitudeDropM = 500f;
        [SerializeField] float engageAbandonDescentRateMs = 45f;   // allow committed dive into firing range; 25 caused bailout before farFireRangeM

        // Recover state: attitude-based hard interrupt that replaces the
        // altitude-floor and stall-recovery overrides deleted in Commit 2.
        // Triggers on dangerous attitude regardless of current state;
        // exits when wings near level, not descending hard, above the
        // hard-floor altitude.
        [SerializeField] float recoverBankTriggerRad     = 1.05f;   // ≈ 60°
        [SerializeField] float recoverPitchTriggerRad    = -0.785f; // ≈ -45°
        [SerializeField] float recoverDescentTriggerMs   = 30f;
        [SerializeField] float recoverDescentTriggerAltM = 500f;
        [SerializeField] float recoverBankExitRad        = 0.26f;   // ≈ 15°
        [SerializeField] float recoverVyExitMs           = -5f;
        [SerializeField] float recoverExitAltitudeM      = 300f;
        [SerializeField] float recoverAirspeedMs         = 70f;
        [SerializeField] float recoverPitchRad           = 0.3f;    // killer-test setpoint

        // Round 6 Commit 2 — pathological-behaviour fixes from 2026-05-17 playtest.

        [Header("Engage limits")]
        // Iteration 3 (Phase 1 B&Z): bumped from 25→60. With a 90° turn-in
        // taking ~10s plus closing time, 25s was firing before the AI
        // could complete a pursuit cycle on Scenario 1.
        [SerializeField] float engageStalemateTimeout = 60f;   // seconds — forced reset if Engage dwells without a firing solution
        [SerializeField] float noFiringSolutionTimeout = 12f;  // seconds — entry-cone gap that counts as "no firing solution"

        [Header("Engage doctrine")]
        // Altitude the AI aims to hold ABOVE the target before committing
        // to a firing pass. The "boom" of boom-and-zoom — without it, the
        // AI commits at parity and loses altitude in the turn-in. Added
        // for Phase 1 revision (perch-altitude active pursuit).
        // Iteration rev-#2: 100→60. With 100m perch, AI ended up 10m
        // ABOVE target at min range — diving 10° down, still outside
        // 2° entry cone. Lower perch → shallower dive → closer to parity
        // at firing range.
        [SerializeField] float perchAdvantageM = 60f;

        [Header("Disengage exit gates")]
        [SerializeField] float disengageMinRange = 600f;        // metres
        [SerializeField] float disengageMinDwell = 8f;          // seconds
        [SerializeField] float disengageMinHeadingDelta = 70f;  // degrees off bandit bearing

        [Header("Pursuit-mode hysteresis")]
        [SerializeField] float modeSwitchHoldTime = 0.5f;   // seconds the raw mode must persist before committing
        [SerializeField] float lagBleedMaxDeltaE = 100f;    // metres — above this ΔE, Lag re-positions instead of bleeding energy

        [Header("Gunnery (cone-latch fire)")]
        [SerializeField] float burstMinDuration = 0.40f;   // seconds — minimum trigger-hold once entry cone is satisfied
        [SerializeField] float entryConeDeg     = 2.0f;    // degrees — angle-off required to START a burst
        [SerializeField] float holdConeDeg      = 4.5f;    // degrees — angle-off allowed to CONTINUE a started burst
        [SerializeField] float maxFireRangeM    = 250f;    // metres — hard range cap for any firing

        [Header("Recovery floors")]
        [SerializeField] float climbFloorAltitude = 700f;  // metres AGL — altitude triggers Engage → Climb (target-relative when the target flies below it, see EffectiveClimbFloor)
        [SerializeField] float climbFloorVy       = -20f;  // m/s — descent rate triggers Engage → Climb (less negative than the legacy abandon trigger)
        // First-live-playtest fix (2026-07-25): with the player spawning at
        // 500m, the absolute 700m floor made the target unreachable — the
        // AI dived toward the perch, tripped the floor within ~2s, climbed
        // back to 701m (climbExitAltitudeM = 700 gives zero hysteresis),
        // and looped Engage→Climb→Patrol forever without a single shot.
        // When the target is below the floor, the floor drops to
        // (target alt − climbFloorBelowTargetM), never below the hard deck.
        [SerializeField] float climbFloorBelowTargetM = 150f;  // how far below a low target the AI may fight
        [SerializeField] float climbFloorHardDeckM    = 250f;  // absolute minimum floor, just above energyLowAltitudeM
        // Second live-playtest fix (2026-07-25): the descent-rate floor
        // (climbFloorVy = -20) aborted every committed dive from altitude
        // advantage — descending 1000m → 500m the AI hit -20 m/s within
        // seconds and bounced to Climb, stepping down ~40m per cycle for
        // two minutes instead of executing one attacking dive. While WELL
        // ABOVE the target the AI is converting altitude on purpose, so a
        // steeper floor applies (the legacy committed-dive value); the
        // shallow -20 floor still guards the co-altitude/below regime.
        [SerializeField] float diveCommitAboveTargetM = 100f;  // altitude advantage that marks a deliberate diving attack
        [SerializeField] float diveCommitVy           = -45f;  // m/s — descent floor while in a committed dive

        AircraftController _ctrl;
        Rigidbody _rb;
        Rigidbody _targetRb;
        WeaponSystem _weaponSystem;
        FlightStabilizer _stabilizer;

        State _state = State.Patrol;
        float _stateEnteredTime;
        float _lastDecisionTime;
        float _noFiringSolutionTime;
        float _engageEntryAltitude;
        float _lastCmdLogTime = -10f;

        // Round 6 Commit 2 — stalemate-timeout tracker and burst-fire latch.
        float _timeSinceFiringSolution;
        float _burstUntil;
        PursuitMode _committedMode = PursuitMode.Lead;
        PursuitMode _modeCandidate = PursuitMode.Lead;
        float _modeCandidateSince;

        // Phase 1 boom-and-zoom doctrine. Tracked across DoEngage calls so
        // the closing-rate-driven throttle gate can compare frames, and so
        // UpdateStateTransitions can detect the "ran past target and now
        // outside fire range" post-pass extension condition.
        float _engagePrevRange;
        bool _hasMadeFiringPass;
        // Revision C: NowSeconds at which range last started opening (null
        // while range is closing). The post-pass extension fires only after
        // range has been continuously opening for 1.5s, not on a
        // single-frame jitter. Nullable rather than 0f-as-sentinel: the
        // playtest harness clock starts at 0, so a real timestamp of 0
        // must be distinguishable from "unset".
        float? _rangeOpeningSince;

        // Phase 3: head-on merge tracker (Engage → Evade). Counts
        // consecutive strategic ticks of near-head-on closure; requiring 2
        // (0.4 s at 5 Hz) filters single-tick geometry transients.
        int _headOnTicks;

        // Phase 2 doctrine selector state. _engageDoctrine is the currently
        // committed doctrine; _doctrineCandidate / _doctrineCandidateSince
        // tracks the pending switch during the 1s hysteresis hold;
        // _doctrineLastSwitch enforces the 3s reverse-lockout that prevents
        // flapping between doctrines.
        EngageDoctrine _engageDoctrine = EngageDoctrine.BoomZoom;
        float _doctrineEnteredTime;
        float? _doctrineCandidateSince;
        float? _doctrineLastSwitch;
        // Latched timestamps for target-bank detection. _targetHardTurnSince
        // marks the rising edge when the target enters a > 30° bank;
        // _targetCalmSince marks the rising edge when the target falls
        // back below that threshold. At most one is non-null at any time.
        // Nullable rather than 0f-as-sentinel — see _rangeOpeningSince.
        // _targetEverHardTurned is a sticky flag (reset only on Engage
        // entry) that prevents "target has extended" from firing against
        // a target that has never hard-turned in this engagement —
        // otherwise a never-banking decoy would trigger the condition
        // 4s after Engage entry and cancel any switch to Angles.
        float? _targetHardTurnSince;
        float? _targetCalmSince;
        bool _targetEverHardTurned;

        // Diagnostic state cached per-tick for the OnGUI overlay.
        float _diagRange;
        float _diagDeflectionDeg;
        float _diagSpeed;
        float _diagAltitude;
        double _diagThrottle;
        PursuitMode _diagPursuitMode = PursuitMode.Lead;
        double _diagDeltaE = 0.0;
        float _lastFireTime = -10f;
        int _initialAmmoTotal;

        public State CurrentState => _state;
        public Transform Target { get => target; set { target = value; _targetRb = target != null ? target.GetComponent<Rigidbody>() : null; } }

        // Testability hook (added 2026-05-17 alongside the playtest harness
        // work). NowSecondsSource defaults to UnityEngine.Time.time so
        // production behaviour is byte-identical to before the indirection.
        // EditMode playtest harnesses replace it with a deterministic
        // counter so every clock-driven gate (decision rate, dwell timers,
        // mode-switch hysteresis, burst-fire latch) advances under explicit
        // control instead of wall-clock. Instance-level (not static) so
        // parallel test fixtures cannot pollute each other's clocks.
        public System.Func<float> NowSecondsSource { get; set; } = () => UnityEngine.Time.time;
        float NowSeconds => NowSecondsSource();

        // Internal observable for the clock-injection test; never read
        // from production code. Promoted from a bare _stateEnteredTime
        // read via InternalsVisibleTo rather than going public.
        internal float StateEnteredTime => _stateEnteredTime;

        // Phase 2 selector observables for unit tests. None of these are
        // read from production code — they exist to let the harness and
        // EditMode tests assert on selector internals without going
        // through public API.
        internal EngageDoctrine CurrentDoctrine => _engageDoctrine;
        internal float DoctrineEnteredTime => _doctrineEnteredTime;
        internal float? DoctrineCandidateSince => _doctrineCandidateSince;
        internal float? DoctrineLastSwitch => _doctrineLastSwitch;
        internal float? TargetHardTurnSince => _targetHardTurnSince;

        void Awake()
        {
            _ctrl = GetComponent<AircraftController>();
            _rb = GetComponent<Rigidbody>();
            _weaponSystem = GetComponent<WeaponSystem>();
            _stabilizer = new FlightStabilizer();

            // Phase 3: apply the skill tier once, up front, by rewriting the
            // affected tunables. Veteran is the identity mapping.
            var tier = GetSkillTierParams(skillTier,
                decisionRateHz, entryConeDeg, holdConeDeg, maxFireRangeM, burstMinDuration);
            decisionRateHz   = tier.DecisionRateHz;
            entryConeDeg     = tier.EntryConeDeg;
            holdConeDeg      = tier.HoldConeDeg;
            maxFireRangeM    = tier.MaxFireRangeM;
            burstMinDuration = tier.BurstMinDuration;
            if (target == null)
            {
                var playerGo = GameObject.FindWithTag("Player");
                if (playerGo != null) target = playerGo.transform;
            }
            if (target != null) _targetRb = target.GetComponent<Rigidbody>();
        }

        void Start()
        {
            var ws = _weaponSystem;
            if (ws != null && ws.Guns != null)
            {
                _initialAmmoTotal = 0;
                foreach (var g in ws.Guns) _initialAmmoTotal += g.Spec.Rounds;
            }
        }

        public ControlInput ReadControls(double dt)
        {
            // Strategic-level decisions tick at 5 Hz.
            if (NowSeconds - _lastDecisionTime >= 1f / decisionRateHz)
            {
                _lastDecisionTime = NowSeconds;
                UpdateStateTransitions();
            }

            FlightSetpoint setpoint = ComputeDesiredSetpoint();

            ControlInput cmd = _rb != null
                ? _stabilizer.Stabilize(setpoint, _rb, dt)
                : new ControlInput { Throttle = 0.7, Fire = setpoint.Fire };
            cmd.Fire = setpoint.Fire;

            // 2026-05-17 playtest fix (Issue 3b): cap aileron during Climb.
            // Climb inherits whatever bank the aircraft was carrying out of
            // Engage. FlightStabilizer.Reset already zeros the roll PID on
            // state change, but the rate-limited output still ramped to
            // ail=0.80 in playtest as the PID worked to null a large bank
            // error. Clamping the output during the recovery state prevents
            // the stick-slam without changing the PID's internal behaviour.
            if (_state == State.Climb)
            {
                if (cmd.Aileron >  0.30) cmd.Aileron =  0.30;
                if (cmd.Aileron < -0.30) cmd.Aileron = -0.30;
            }

            // Cache diagnostic state for the OnGUI overlay.
            if (_rb != null)
            {
                _diagSpeed = _rb.linearVelocity.magnitude;
                _diagAltitude = _rb.position.y;
            }
            _diagThrottle = cmd.Throttle;
            if (cmd.Fire) _lastFireTime = NowSeconds;

            // Throttled per-tick log: setpoint → stabilizer output. Same
            // 0.5 Hz cadence and logStateTransitions gate as before.
            if (logStateTransitions && NowSeconds - _lastCmdLogTime >= 0.5f)
            {
                _lastCmdLogTime = NowSeconds;
                float speed = _rb != null ? _rb.linearVelocity.magnitude : 0f;
                string engageDiag = _state == State.Engage
                    ? $"  mode={_diagPursuitMode}  ΔE={_diagDeltaE:F0}m"
                    : "";
                Debug.Log($"[AI-CMD] state={_state}  set(bnk={setpoint.DesiredBankRad:F2} ptc={setpoint.DesiredPitchRad:F2} spd={setpoint.DesiredAirspeedMs:F0} fire={(setpoint.Fire ? 1 : 0)})  out(ail={cmd.Aileron:F2} elv={cmd.Elevator:F2} thr={cmd.Throttle:F2})  alt={_diagAltitude:F0}  vy={_rb?.linearVelocity.y ?? 0f:F1}  v={speed:F1}{engageDiag}");
            }

            return cmd;
        }

        // ============================================================
        // State transitions (called at 5 Hz)
        // ============================================================

        void UpdateStateTransitions()
        {
            if (_rb == null) return;

            // Recover is the highest-priority state. Attitude-based hard
            // interrupt that supersedes any tactical decision. Replaces
            // the climb-from-anywhere and altitude-floor pull-up triggers
            // that were deleted in Commit 2.
            if (_state != State.Recover
                && ShouldEnterRecover(
                    ExtractBankAndPitch(_rb.rotation),
                    _rb.linearVelocity.y,
                    _rb.position.y,
                    recoverBankTriggerRad, recoverPitchTriggerRad,
                    recoverDescentTriggerMs, recoverDescentTriggerAltM))
            {
                TransitionIfChanged(State.Recover);
                return;
            }

            if (target == null) { TransitionIfChanged(State.Patrol); return; }

            float range = Vector3.Distance(target.position, _rb.position);

            switch (_state)
            {
                case State.Recover:
                    if (ShouldExitRecover(
                            ExtractBankAndPitch(_rb.rotation).bank,
                            _rb.linearVelocity.y, _rb.position.y,
                            recoverBankExitRad, recoverVyExitMs, recoverExitAltitudeM))
                    {
                        TransitionIfChanged(State.Patrol);
                    }
                    break;

                case State.Climb:
                    if (ShouldExitClimb(_rb.position.y, _rb.linearVelocity.y, climbExitAltitudeM))
                        TransitionIfChanged(State.Patrol);
                    break;

                case State.Patrol:
                case State.Search:
                    // 2026-05-17 playtest fix (Issue 1): the legacy
                    // (range < visualRangeM && bearing < frontHemisphereDeg)
                    // gate turned Patrol into a permanent dead-end once
                    // the target drifted past 1000 m. ShouldEnterEngage
                    // FromPatrol now expresses the policy: target alone
                    // is sufficient. The earlier-out above already routes
                    // back to Patrol when target == null, so target is
                    // non-null here.
                    if (ShouldEnterEngageFromPatrol(target != null))
                        TransitionIfChanged(State.Engage);
                    break;

                case State.Engage:
                {
                    float engageDwell = NowSeconds - _stateEnteredTime;

                    // Phase 2: doctrine selector. Runs at 5 Hz (the strategic
                    // tick rate). May switch _engageDoctrine BoomZoom ↔ Angles
                    // based on target behaviour, energy state, altitude, and
                    // stalemate timers. Subsequent gates in this branch are
                    // either doctrine-gated (energy discipline, post-pass
                    // extension — both BoomZoom-only) or shared (stalemate
                    // timeout, collision avoidance, climb floor, ShouldDisengage).
                    EvaluateEngageDoctrineSelector();

                    // Phase 3: head-on merge → Evade. §6.2 deferred head-on
                    // convergence to Evade-mode behaviour; this wires that
                    // entry. Thresholds are deliberately strict — the AI on
                    // the target's nose line (geometric aspect < 30°, see
                    // IsHeadOnMerge's convention note), inside a turn
                    // radius, mutually closing far faster than any tail
                    // chase can produce — and must hold for 2 consecutive
                    // strategic ticks, so ordinary pursuit geometry
                    // (including all five harness scenarios' scripted
                    // trajectories) cannot trip it.
                    float aspectDeg = ComputeAspectAngleDeg(
                        target.rotation * new Vector3(1f, 0f, 0f),
                        _rb.position - target.position);
                    float closingSpeed = ComputeClosingSpeed(
                        _rb.position, _rb.linearVelocity,
                        target.position,
                        _targetRb != null ? _targetRb.linearVelocity : Vector3.zero);
                    if (IsHeadOnMerge(aspectDeg, range, closingSpeed))
                    {
                        _headOnTicks++;
                        if (_headOnTicks >= 2)
                        {
                            TransitionIfChanged(State.Evade);
                            return;
                        }
                    }
                    else
                    {
                        _headOnTicks = 0;
                    }

                    // Phase 1 boom-and-zoom: energy discipline.
                    // If the AI is more than 100m of energy DEFICIT AND
                    // the target is far enough (range > 800m) to climb-
                    // out productively, force Climb. Below 800m the AI
                    // commits despite deficit — extending the merge gives
                    // back kinetic energy from altitude trade.
                    // Iteration rev-#8: added `range > 800f` gate. Pinned by
                    // harness Scenario 4 (DivingExtender): without it the AI
                    // loops Engage→Climb→Patrol every ~500ms and never pursues.
                    // Phase 2: gated behind BoomZoom doctrine. In Angles
                    // mode, energy management is the selector's job.
                    double selfEnergyE = ComputeEnergyState(_rb.position.y, _rb.linearVelocity.magnitude);
                    double targetEnergyE = ComputeEnergyState(
                        target.position.y,
                        _targetRb != null ? _targetRb.linearVelocity.magnitude : 0.0);
                    double deltaE = selfEnergyE - targetEnergyE;
                    if (_engageDoctrine == EngageDoctrine.BoomZoom
                        && deltaE < -100.0 && range > 800f)
                    {
                        TransitionIfChanged(State.Climb);
                        return;
                    }

                    // Phase 1 boom-and-zoom: post-pass extension (Revision C).
                    // Once the AI has been inside the firing-range envelope
                    // (250m) AND range has been continuously opening for
                    // 1.5s afterwards, the pass is over — climb out.
                    // Phase 2: gated behind BoomZoom doctrine. In Angles
                    // mode, the AI never voluntarily breaks off pursuit;
                    // the selector switches back to BoomZoom when needed.
                    if (_engageDoctrine == EngageDoctrine.BoomZoom
                        && _hasMadeFiringPass && range > 250f
                        && _rangeOpeningSince.HasValue
                        && NowSeconds - _rangeOpeningSince.Value >= 1.5f)
                    {
                        TransitionIfChanged(State.Climb);
                        return;
                    }

                    // Fix 1: forced reset if Engage has dwelled past the
                    // stalemate timeout AND no firing solution has been
                    // produced for too long. Without this, Engage has no
                    // upper bound and the 2026-05-17 playtest saw 40s and
                    // 197s Engage dwells with no resolution.
                    if (engageDwell > engageStalemateTimeout
                        && _timeSinceFiringSolution > noFiringSolutionTimeout)
                    {
                        TransitionIfChanged(State.Disengage);
                        return;
                    }

                    // Collision avoidance: if we've closed inside the break-off
                    // range, force Disengage immediately. Prevents the AI from
                    // flying head-on into the target on overshoot.
                    // Phase 2 iter #3: gated behind BoomZoom. In Angles, the
                    // AI is sustaining a banked-turn tail chase — close range
                    // is the goal, not a head-on collision risk. Allowing
                    // close approach is necessary for the firing solution.
                    if (_engageDoctrine == EngageDoctrine.BoomZoom
                        && range < engageBreakOffRangeM)
                    {
                        TransitionIfChanged(State.Disengage);
                    }
                    // Fix 5: Engage → Climb floor on altitude or descent
                    // rate. Replaces the legacy (entryAltitudeDrop > 500m)
                    // OR (vy < -45m/s) predicate, which only caught
                    // catastrophic descents. Below Fix 1 so a stalemated AI
                    // does not oscillate Engage↔Climb. The altitude floor is
                    // target-relative for low-flying targets — see
                    // EffectiveClimbFloor and the field comments.
                    else if (_rb.linearVelocity.y <= EffectiveDescentFloor(
                            _rb.position.y, target.position.y,
                            diveCommitAboveTargetM, climbFloorVy, diveCommitVy)
                        || _rb.position.y <= EffectiveClimbFloor(
                            climbFloorAltitude, target.position.y,
                            climbFloorBelowTargetM, climbFloorHardDeckM))
                    {
                        TransitionIfChanged(State.Climb);
                    }
                    else if (ShouldDisengage())
                    {
                        TransitionIfChanged(State.Disengage);
                    }
                    break;
                }

                case State.Evade:
                    if (NowSeconds - _stateEnteredTime > evadeDurationS)
                        TransitionIfChanged(State.Engage);
                    break;

                case State.Disengage:
                {
                    // Fix 2: require real geometric separation, not just
                    // own-ship recovery time. The legacy exit fired ~5s
                    // after entry regardless of whether the AI was still
                    // co-located with the bandit. BearingToTargetDeg()
                    // returns the angle between body-forward and the
                    // direction to target, which is the same scalar as
                    // |DeltaAngle(ownHeading, bearingToTarget)|.
                    float disengageDwell = NowSeconds - _stateEnteredTime;
                    float headingDelta = BearingToTargetDeg();
                    if (range > disengageMinRange
                        && disengageDwell > disengageMinDwell
                        && headingDelta > disengageMinHeadingDelta)
                    {
                        TransitionIfChanged(State.Search);
                    }
                    break;
                }

                case State.RTB:
                    break;
            }
        }

        void TransitionIfChanged(State newState)
        {
            if (_state == newState) return;
            var prevState = _state;
            float elapsedInPrev = NowSeconds - _stateEnteredTime;
            _state = newState;
            _stateEnteredTime = NowSeconds;
            _noFiringSolutionTime = 0f;
            _timeSinceFiringSolution = 0f;
            if (newState == State.Engage && _rb != null)
            {
                _engageEntryAltitude = _rb.position.y;
                _engagePrevRange = (target != null)
                    ? Vector3.Distance(target.position, _rb.position)
                    : 0f;
                _hasMadeFiringPass = false;
                _rangeOpeningSince = null;
                _headOnTicks = 0;

                // Phase 2: reset doctrine selector. Each new engagement
                // begins in BoomZoom; selector re-evaluates from scratch.
                _engageDoctrine = EngageDoctrine.BoomZoom;
                _doctrineEnteredTime = NowSeconds;
                _doctrineCandidateSince = null;
                _doctrineLastSwitch = null;
                _targetHardTurnSince = null;
                _targetCalmSince = null;
                _targetEverHardTurned = false;
            }

            // Reset stabilizer history on state change. Setpoint
            // discontinuities (e.g., Patrol→Engage jumps bank from
            // ±0.3 to ±0.7) should not smear through PID derivative
            // and integral terms.
            _stabilizer?.Reset();

            if (logStateTransitions)
            {
                float range = (target != null && _rb != null)
                    ? Vector3.Distance(target.position, _rb.position) : -1f;
                float altitude = _rb != null ? _rb.position.y : 0f;
                float vy = _rb != null ? _rb.linearVelocity.y : 0f;
                Debug.Log($"[AI] {prevState} → {newState}  range={range:F0}m  alt={altitude:F0}m  vy={vy:F1}m/s  dwelled={elapsedInPrev:F2}s");
            }
        }

        // ============================================================
        // Per-state setpoint emitters
        // ============================================================

        FlightSetpoint ComputeDesiredSetpoint()
        {
            switch (_state)
            {
                case State.Recover:   return DoRecover();
                case State.Engage:    return DoEngage();
                case State.Evade:     return DoEvade();
                case State.Disengage: return DoDisengage();
                case State.Climb:     return DoClimb();
                case State.Patrol:
                case State.Search:
                default:              return DoPatrol();
            }
        }

        // Maximum-aggression recovery: wings level, hard pitch up, full
        // airspeed. Same setpoint shape that the Commit 1 killer test
        // verified can recover a 170° inverted descent at 30 m/s in
        // 6 seconds with the chosen PID gains.
        FlightSetpoint DoRecover()
        {
            return new FlightSetpoint
            {
                DesiredBankRad    = 0.0,
                DesiredPitchRad   = recoverPitchRad,
                DesiredAirspeedMs = recoverAirspeedMs,
                Fire = false,
            };
        }

        FlightSetpoint DoClimb()
        {
            return new FlightSetpoint
            {
                DesiredBankRad    = 0.0,
                DesiredPitchRad   = climbPitchRad,
                DesiredAirspeedMs = climbAirspeedMs,
                Fire = false,
            };
        }

        FlightSetpoint DoPatrol()
        {
            // Bank gently toward target if it's within sight; otherwise
            // straight and level. The stabilizer's roll PID drives toward
            // this bank setpoint and naturally smooths transitions.
            double bank = 0.0;
            if (target != null && _rb != null)
            {
                Vector3 toTargetWorld = target.position - _rb.position;
                float trackRange = visualRangeM * 1.5f;
                if (toTargetWorld.sqrMagnitude < trackRange * trackRange)
                {
                    Vector3 toTargetBody = Quaternion.Inverse(_rb.rotation) * toTargetWorld;
                    bank = Mathf.Atan2(toTargetBody.z, toTargetBody.x);
                    bank = Mathf.Clamp((float)bank, -patrolBankClampRad, patrolBankClampRad);
                }
            }
            // Bank-dependent pitch: a banked turn loses vertical lift in
            // proportion to (1 - cos(bank)). To hold altitude across bank
            // states, raise pitch as bank magnitude grows. At wings level
            // use cruise pitch (near-level flight). At full bank use the
            // higher tracking pitch. Linear interpolation is an empirical
            // approximation to the cos(bank)-driven relationship that fits
            // the observed playtest data well enough for tactical purposes.
            double bankFraction = Mathf.Abs((float)bank) / patrolBankClampRad;
            double pitch = Mathf.Lerp(patrolCruisePitchRad, patrolPitchRad, (float)bankFraction);
            return new FlightSetpoint
            {
                DesiredBankRad    = bank,
                DesiredPitchRad   = pitch,
                DesiredAirspeedMs = patrolAirspeedMs,
                Fire = false,
            };
        }

        // Phase 2: Engage dispatches on the currently committed doctrine.
        // BoomZoom is the legacy Phase 1 behaviour (perch-and-dive). Angles
        // is the new doctrine added in Phase 2 (sustained banked turn at
        // corner speed). The selector in UpdateStateTransitions decides
        // which doctrine drives the setpoint emission this tick.
        FlightSetpoint DoEngage()
        {
            if (target == null || _rb == null)
                return new FlightSetpoint { DesiredAirspeedMs = patrolAirspeedMs };
            return _engageDoctrine == EngageDoctrine.Angles
                ? DoEngageAngles()
                : DoEngageBoomZoom();
        }

        // Phase 1 Engage rewrite (2026-05-17). Boom-and-zoom doctrine: maintain
        // energy state ≥ target's, approach from altitude advantage, commit to
        // a single pure-pursuit attack pass, climb out after. Energy-management
        // transitions (deltaE < -100m → Climb, post-pass extension → Climb)
        // live in UpdateStateTransitions and are gated behind BoomZoom; this
        // method is pure setpoint emission.
        //
        // Setpoint rules:
        //   pitch  — altitude-driven. Above target → dive (gentler when close).
        //            Below target → climb. Within ±30m → level.
        //   bank   — signed-angle-off-nose to target, linear ramp from 0° → 30°
        //            angle-off → 0 → 0.7 rad bank.
        //   speed  — closing-rate driven. Opening → max pursuit. Closing far →
        //            cruise. Closing close & on-axis → 47 m/s to extend tracking.
        //   fire   — shared cone-latch helper.
        FlightSetpoint DoEngageBoomZoom()
        {
            // --- Energy state (telemetry only — gating lives in the FSM) ---
            double selfAlt = _rb.position.y;
            double selfSpd = _rb.linearVelocity.magnitude;
            double targetAlt = target.position.y;
            double targetSpdMs = _targetRb != null ? _targetRb.linearVelocity.magnitude : 0.0;
            double deltaE = ComputeEnergyState(selfAlt, selfSpd) - ComputeEnergyState(targetAlt, targetSpdMs);

            // --- Geometry ---
            float range = Vector3.Distance(target.position, _rb.position);
            Vector3 toTargetWorld = (target.position - _rb.position).normalized;
            Vector3 toTargetBody  = Quaternion.Inverse(_rb.rotation) * toTargetWorld;

            // Body frame: +x forward, +y up, +z right.
            // Signed angle-off-nose around the vertical (yaw) axis.
            // Positive = target is to the right → bank right.
            float signedAngleOffDeg = Mathf.Atan2(toTargetBody.z, toTargetBody.x) * Mathf.Rad2Deg;
            float absAngleOffDeg = Mathf.Abs(signedAngleOffDeg);

            // --- Closing rate (consumed by pitch's perch lead AND speed setpoint) ---
            float closingRate = (_engagePrevRange - range) / Time.fixedDeltaTime;

            // --- Pitch setpoint: project target altitude forward, aim for perch ---
            // Revision B: lead the perch. By the time the AI gets to where
            // the target currently is, the target has moved — for a climbing
            // or diving target this matters by hundreds of metres.
            float targetVy = _targetRb != null ? _targetRb.linearVelocity.y : 0f;
            float closingForLead = Mathf.Max(closingRate, 5f);  // floor avoids div-by-zero when range is stable or opening
            float estimatedTimeToCloseS = range / closingForLead;
            float projectedTargetAlt = (float)targetAlt + targetVy * estimatedTimeToCloseS;
            float perchAlt = projectedTargetAlt + perchAdvantageM;
            float relToPerch = perchAlt - (float)selfAlt;

            // Revision A: perch-altitude active pursuit. The "boom" — gain
            // altitude advantage before committing to the dive, rather
            // than chasing parity.
            // Final config (per revision spec + iter rev-#4 tuning):
            //   - Above-target dive threshold 30→5 (flight model ceiling
            //     allows ~16m max above target; 30 would never trigger).
            //   - Dive-aggressiveness range threshold 400→200 (commit
            //     longer before easing off).
            // Close-range parity override (iter rev-#5/6) removed — it
            // induced pitch oscillation that prevented stable firing
            // geometry.
            double pitch;
            if (relToPerch > 20f)
                pitch = 0.30;                                  // below perch — climb actively
            else if ((float)selfAlt > (float)targetAlt + 5f)
                pitch = (range > 200f) ? -0.20 : -0.05;        // above target — committed dive
            else
                pitch = 0.0;                                   // merge band — on the firing line

            // --- Bank setpoint (ramped angle-off-nose) ---
            double bank = Mathf.Clamp(signedAngleOffDeg / 30f, -0.7f, 0.7f);

            // --- Closing-rate-driven speed setpoint ---
            double airspeed;
            if (closingRate < 0f)
                airspeed = Mathf.Max((float)selfSpd + 5f, 60f);  // opening: full pursuit
            else if (range > 250f)
                airspeed = 55.0;                                 // closing far: cruise pursuit
            else if (absAngleOffDeg < 5f)
                airspeed = 47.0;                                 // close & on-axis: extend tracking time
            else
                airspeed = 55.0;                                 // close but off-axis: keep cruising

            // Revision C: track when range last started opening, for the
            // state-machine's post-pass extension hysteresis. Latch on the
            // rising edge only; clear whenever range closes again.
            if (closingRate < 0f)
            {
                if (!_rangeOpeningSince.HasValue) _rangeOpeningSince = NowSeconds;
            }
            else
            {
                _rangeOpeningSince = null;
            }

            // Track post-pass for the state-machine extension trigger.
            if (range < 250f) _hasMadeFiringPass = true;

            // Update prev-range AT THE END so all consumers used previous-frame value.
            _engagePrevRange = range;

            // --- Firing decision (cone-latch burst, shared helper) ---
            float deflectionDeg = Vector3.Angle(
                _rb.rotation * new Vector3(1f, 0f, 0f), toTargetWorld);
            bool fire = ComputeFiringDecision(deflectionDeg, range);

            // --- Diagnostic state cache ---
            _diagRange = range;
            _diagDeflectionDeg = deflectionDeg;
            _diagPursuitMode = PursuitMode.Lead;   // Phase 1 forces lead-toward-target
            _diagDeltaE = deltaE;

            return new FlightSetpoint
            {
                DesiredBankRad    = bank,
                DesiredPitchRad   = pitch,
                DesiredAirspeedMs = airspeed,
                Fire = fire,
            };
        }

        // Phase 2 Angles doctrine. Sustained banked turn at corner speed.
        // No perch logic, no post-pass extension, no energy gate — those
        // are all BoomZoom behaviours that the selector turns off when
        // committed to Angles.
        //
        // Setpoint rules:
        //   bank   — signed-angle-off-nose with a SHARPER ramp than B&Z
        //            (max bank reached at 15° off vs 30°). Stays on the
        //            target's tail through hard manoeuvres.
        //   pitch  — coordinated-turn lift compensation (offsets the
        //            cos(bank) loss during the turn) plus vy damping
        //            (keeps altitude steady).
        //   speed  — corner speed (~50 m/s for the Sopwith airframe);
        //            the airspeed where sustained turn rate is maximised.
        //   fire   — same cone-latch helper as B&Z.
        FlightSetpoint DoEngageAngles()
        {
            // --- Geometry ---
            float range = Vector3.Distance(target.position, _rb.position);
            Vector3 toTargetWorld = (target.position - _rb.position).normalized;
            Vector3 toTargetBody = Quaternion.Inverse(_rb.rotation) * toTargetWorld;
            float signedAngleOffDeg = Mathf.Atan2(toTargetBody.z, toTargetBody.x) * Mathf.Rad2Deg;

            // --- Bank setpoint: sharper ramp than B&Z, saturates at 15° off ---
            double bank = Mathf.Clamp(signedAngleOffDeg / 15f, -0.7f, 0.7f);

            // --- Pitch setpoint: coordinated-turn lift compensation + vy
            //     damp + altitude tracking (iter #2) ---
            // Bank costs vertical lift proportional to (1 - cos(bank)); the AI
            // needs MORE pitch in a turn to hold altitude. The vy damping
            // term keeps altitude steady against accumulated drift. The
            // altitude-tracking term (added in iter #2) closes any altitude
            // differential inherited from the previous doctrine — without
            // it, Angles holds whatever altitude the AI was at when the
            // selector switched, which can leave the AI 10m below target
            // and unable to align the pitch axis with the line of sight.
            // Iter #5: tighter altitude tracking. vyDamping /30 → /15
            // and altTracking /100 → /50 — twice the gain on both. The
            // weaker version oscillated around target altitude (AI
            // climbed past, then dived past) instead of converging.
            var (bankRadSigned, _) = FlightStabilizer.ExtractAttitude(_rb.rotation);
            float currentBankRad = Mathf.Abs((float)bankRadSigned);
            double coordTurnPitch = (1.0 - Mathf.Cos(currentBankRad)) * 0.5;
            double vyDamping = Mathf.Clamp(-_rb.linearVelocity.y / 15f, -0.15f, 0.15f);
            float relAlt = (float)(target.position.y - _rb.position.y);
            double altTrackingPitch = Mathf.Clamp(relAlt / 50f, -0.10f, 0.10f);
            double pitch = coordTurnPitch + vyDamping + altTrackingPitch;

            // --- Airspeed setpoint: corner speed ---
            // Hardcoded 50 m/s for the Sopwith Camel airframe. If iteration
            // shows this needs tuning per-aircraft, promote to a SerializeField.
            double airspeed = 50.0;

            // --- Firing decision (shared cone-latch helper) ---
            float deflectionDeg = Vector3.Angle(
                _rb.rotation * new Vector3(1f, 0f, 0f), toTargetWorld);
            bool fire = ComputeFiringDecision(deflectionDeg, range);

            // --- Diagnostic state cache ---
            double targetSpdMs = _targetRb != null ? _targetRb.linearVelocity.magnitude : 0.0;
            _diagRange = range;
            _diagDeflectionDeg = deflectionDeg;
            _diagPursuitMode = PursuitMode.Lead;
            _diagDeltaE = ComputeEnergyState(_rb.position.y, _rb.linearVelocity.magnitude)
                       - ComputeEnergyState(target.position.y, targetSpdMs);

            return new FlightSetpoint
            {
                DesiredBankRad    = bank,
                DesiredPitchRad   = pitch,
                DesiredAirspeedMs = airspeed,
                Fire = fire,
            };
        }

        // Shared firing-decision helper used by both DoEngageBoomZoom and
        // DoEngageAngles. Mutates the burst latch and the firing-solution
        // timers (used by the stalemate timeout and selector). The cone
        // thresholds are the existing entryConeDeg / holdConeDeg / max
        // FireRangeM — firing behaviour is doctrine-independent.
        bool ComputeFiringDecision(float deflectionDeg, float range)
        {
            float dt = Time.fixedDeltaTime;
            if (deflectionDeg > 30f) _noFiringSolutionTime += dt;
            else _noFiringSolutionTime = Mathf.Max(0f, _noFiringSolutionTime - dt);

            bool inEntryCone = deflectionDeg <= entryConeDeg && range <= maxFireRangeM;
            bool inHoldCone  = deflectionDeg <= holdConeDeg  && range <= maxFireRangeM;
            if (inEntryCone)
            {
                _burstUntil = Mathf.Max(_burstUntil, NowSeconds + burstMinDuration);
                _timeSinceFiringSolution = 0f;
                return true;
            }
            bool fire = NowSeconds < _burstUntil && inHoldCone;
            if (!fire) _timeSinceFiringSolution += dt;
            return fire;
        }

        // Phase 2 doctrine selector. Runs at the 5 Hz strategic tick inside
        // the Engage branch of UpdateStateTransitions. Evaluates whether
        // the currently committed doctrine should switch. Uses a 1s
        // hysteresis hold on the candidate and a 3s reverse-lockout to
        // prevent flapping.
        void EvaluateEngageDoctrineSelector()
        {
            if (target == null || _rb == null) return;

            // 1. Update target-bank latched timestamps.
            // Note: the spec called for `target.right.y` to derive bank
            // magnitude, but this codebase has body forward = +X, so
            // Unity Transform.right is the body forward in world — not
            // body right. Using FlightStabilizer.ExtractAttitude for the
            // canonical bank computation that respects the codebase's
            // body convention.
            var (targetBankRadSigned, _) = FlightStabilizer.ExtractAttitude(target.rotation);
            float targetBankDeg = Mathf.Abs((float)targetBankRadSigned) * Mathf.Rad2Deg;
            bool isBanked = targetBankDeg > 30f;
            if (isBanked)
            {
                if (!_targetHardTurnSince.HasValue) _targetHardTurnSince = NowSeconds;  // rising edge
                _targetCalmSince = null;
            }
            else
            {
                if (!_targetCalmSince.HasValue) _targetCalmSince = NowSeconds;  // rising edge
                _targetHardTurnSince = null;
            }
            bool targetIsHardTurning = _targetHardTurnSince.HasValue
                && (NowSeconds - _targetHardTurnSince.Value) > 2.0f;
            if (targetIsHardTurning) _targetEverHardTurned = true;
            // "Target extended" only meaningful if the target was previously
            // hard-turning. A never-banking decoy doesn't count as having
            // extended from a turn.
            bool targetIsExtended = _targetEverHardTurned
                && _targetCalmSince.HasValue
                && (NowSeconds - _targetCalmSince.Value) > 4.0f;

            // 2. Reverse-lockout: skip evaluation entirely if a switch
            //    happened in the last 3 seconds.
            if (_doctrineLastSwitch.HasValue && (NowSeconds - _doctrineLastSwitch.Value) < 3.0f)
                return;

            // 3. Compute shared inputs.
            double selfEnergy = ComputeEnergyState(_rb.position.y, _rb.linearVelocity.magnitude);
            double targetEnergy = ComputeEnergyState(
                target.position.y,
                _targetRb != null ? _targetRb.linearVelocity.magnitude : 0.0);
            double deltaE = selfEnergy - targetEnergy;
            float timeInDoctrine = NowSeconds - _doctrineEnteredTime;
            float aiAltitude = _rb.position.y;

            // 4. Per-doctrine candidate evaluation. The altitude gates use
            // the same target-relative floor as the Engage → Climb check —
            // an absolute 700m locked the Angles doctrine out of low
            // fights entirely (second live playtest: 60s of Lead-mode
            // chasing at 450m, closed to 182m, no shot, stalemate
            // Disengage — the sustained-turn doctrine built for exactly
            // that chase could never engage below 700m). For targets at
            // 850m+ the floor evaluates to the absolute 700m, so the
            // harness scenarios and selector tests are unchanged.
            float doctrineAltFloor = EffectiveClimbFloor(
                climbFloorAltitude, target.position.y,
                climbFloorBelowTargetM, climbFloorHardDeckM);
            EngageDoctrine? candidate = null;
            if (_engageDoctrine == EngageDoctrine.BoomZoom)
            {
                bool stalemate = timeInDoctrine > 20f && _timeSinceFiringSolution > 12f;
                bool safe = aiAltitude > doctrineAltFloor && deltaE > -100.0;
                if ((targetIsHardTurning || stalemate) && safe)
                    candidate = EngageDoctrine.Angles;
            }
            else // Angles
            {
                bool altitudeBreach = aiAltitude < doctrineAltFloor;
                bool energyDeficit = deltaE < -200.0;
                // Iter #6: Angles stalemate bumped 30s/15s → 60s/30s.
                // The shorter timers fired before Angles could complete a
                // close-range pass; AI was making progress (24m min range
                // on S1) but the back-switch interrupted it.
                bool stalemate = timeInDoctrine > 60f && _timeSinceFiringSolution > 30f;
                if (altitudeBreach || energyDeficit || stalemate || targetIsExtended)
                    candidate = EngageDoctrine.BoomZoom;
            }

            // 5. Hysteresis: candidate must hold continuously for ≥1.0s
            //    before committing.
            if (candidate.HasValue && candidate.Value != _engageDoctrine)
            {
                if (!_doctrineCandidateSince.HasValue)
                {
                    _doctrineCandidateSince = NowSeconds;
                }
                else if ((NowSeconds - _doctrineCandidateSince.Value) >= 1.0f)
                {
                    _engageDoctrine = candidate.Value;
                    _doctrineEnteredTime = NowSeconds;
                    _doctrineLastSwitch = NowSeconds;
                    _doctrineCandidateSince = null;
                }
            }
            else
            {
                _doctrineCandidateSince = null;
            }
        }

        FlightSetpoint DoEvade()
        {
            // Hard right turn with slight nose-down, full airspeed.
            return new FlightSetpoint
            {
                DesiredBankRad    = 0.7,
                DesiredPitchRad   = -0.2,
                DesiredAirspeedMs = 55.0,
            };
        }

        FlightSetpoint DoDisengage()
        {
            // Low altitude: lateral escape with gentle climb (no diving).
            if (_rb != null && _rb.position.y < disengageAltitudeFloorM)
            {
                return new FlightSetpoint
                {
                    DesiredBankRad    = 0.5,
                    DesiredPitchRad   = 0.10,
                    DesiredAirspeedMs = 55.0,
                };
            }
            // Standard: dive away straight ahead.
            return new FlightSetpoint
            {
                DesiredBankRad    = 0.0,
                DesiredPitchRad   = -0.3,
                DesiredAirspeedMs = 60.0,
            };
        }

        // ============================================================
        // Debug overlay
        // ============================================================

        void OnGUI()
        {
            if (!showAIDebug) return;
            const int W = 240;
            const int H = 150;
            const int LH = 18;
            int x = 12, y = 12;
            GUI.Box(new Rect(x, y, W, H), "AI Debug");
            y += 22;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"State:      {_state}"); y += LH;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"Range:      {_diagRange,6:F0} m"); y += LH;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"Deflection: {_diagDeflectionDeg,6:F1}°"); y += LH;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"Speed:      {_diagSpeed,6:F1} m/s"); y += LH;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"Altitude:   {_diagAltitude * 3.28084f,6:F0} ft"); y += LH;
            bool firedRecently = NowSeconds - _lastFireTime < 1.0f;
            GUI.Label(new Rect(x + 8, y, W - 16, LH), $"Throttle:   {_diagThrottle,6:F2}   Fire: {(firedRecently ? "●" : "○")}");
        }

        // ============================================================
        // Disengage trigger (any 2 of 4 conditions)
        // ============================================================

        public bool ShouldDisengage()
        {
            int conditions = 0;

            var ws = _weaponSystem;
            int currentAmmo = 0;
            if (ws != null && ws.Guns != null)
                foreach (var g in ws.Guns) currentAmmo += g.Rounds;
            if (_initialAmmoTotal > 0 && (float)currentAmmo / _initialAmmoTotal < ammoLowFraction)
                conditions++;

            if (_ctrl != null && _ctrl.Entity != null && _ctrl.Entity.Components != null)
            {
                foreach (var key in new[] { "engine", "pilot", "left_wing_spar", "right_wing_spar", "fuel_tank" })
                {
                    if (_ctrl.Entity.Components.TryGetValue(key, out var c)
                        && c.hpMax > 0 && c.hp / c.hpMax < componentLowFraction)
                    {
                        conditions++;
                        break;
                    }
                }
            }

            if (_rb != null && _rb.linearVelocity.magnitude < energyLowSpeedMs
                            && _rb.position.y < energyLowAltitudeM)
                conditions++;

            if (_noFiringSolutionTime > lostGeometrySeconds)
                conditions++;

            return conditions >= 2;
        }

        // ============================================================
        // Helpers
        // ============================================================

        float BearingToTargetDeg()
        {
            if (target == null || _rb == null) return 180f;
            Vector3 bodyForward = _rb.rotation * new Vector3(1f, 0f, 0f);
            Vector3 toTarget = (target.position - _rb.position).normalized;
            return Vector3.Angle(bodyForward, toTarget);
        }

        // ============================================================
        // Static testable helpers — preserved with their tests. The
        // first three are no longer called from runtime code; the
        // stabilizer's cos(bank) gate and PID rate limits handle what
        // they used to handle. ShouldExitClimb is still live.
        // ============================================================

        public static Vector3 ComputeLeadPoint(Vector3 targetPos, Vector3 targetVel, Vector3 firerPos, float muzzleVelocity)
        {
            float range = Vector3.Distance(targetPos, firerPos);
            float bulletTime = range / Mathf.Max(1f, muzzleVelocity);
            return targetPos + targetVel * bulletTime;
        }

        public static bool ShouldFire(float deflectionDeg, float rangeM, float maxDeflectionDeg, float maxRangeM, bool burstOn)
        {
            return burstOn && deflectionDeg < maxDeflectionDeg && rangeM < maxRangeM;
        }

        // No longer called from runtime — the stabilizer's pitch PID
        // with cos(bank) gate replaces the per-state hard interrupt
        // for "below floor" recovery. Kept here because its tests
        // exercise correct pure-math behaviour.
        public static bool ShouldEnterClimb(
            float altitudeAGL, float verticalVelocityMs, float excessDescentSustainS,
            float entryAltitudeM, float entryDescentRateMs, float entryDescentSustainS)
        {
            if (altitudeAGL < entryAltitudeM) return true;
            if (verticalVelocityMs < -entryDescentRateMs && excessDescentSustainS > entryDescentSustainS) return true;
            return false;
        }

        // Live: drives the Climb→Patrol state transition.
        public static bool ShouldExitClimb(float altitudeAGL, float verticalVelocityMs, float exitAltitudeM)
        {
            return altitudeAGL > exitAltitudeM && verticalVelocityMs > 0f;
        }

        // Live: Recover state hard interrupt. Fires from any state when
        // attitude is dangerous (deep bank, deep nose-down) or when the
        // aircraft is descending fast below a hard altitude threshold.
        public static bool ShouldEnterRecover(
            (float bank, float pitch) attitude,
            float vy, float altitudeAGL,
            float bankTriggerRad, float pitchTriggerRad,
            float descentTriggerMs, float descentTriggerAltM)
        {
            if (Mathf.Abs(attitude.bank) > bankTriggerRad) return true;
            if (attitude.pitch < pitchTriggerRad) return true;
            if (vy < -descentTriggerMs && altitudeAGL < descentTriggerAltM) return true;
            return false;
        }

        // Live: Recover→Patrol state transition once the aircraft is
        // safely recovered (wings near level, no longer descending hard,
        // safely above the hard-floor altitude).
        public static bool ShouldExitRecover(
            float bank, float vy, float altitudeAGL,
            float bankExitRad, float vyExitMs, float exitAltitudeM)
        {
            return Mathf.Abs(bank) < bankExitRad
                && vy > vyExitMs
                && altitudeAGL > exitAltitudeM;
        }

        // Convenience wrapper: cast the stabilizer's double tuple to
        // floats so the public static triggers don't need to take
        // doubles. The conversion only ever loses precision beyond the
        // 0.001 rad / 0.06° threshold, well below the triggers' bands.
        static (float bank, float pitch) ExtractBankAndPitch(Quaternion bodyToWorld)
        {
            var (bank, pitch) = FlightStabilizer.ExtractAttitude(bodyToWorld);
            return ((float)bank, (float)pitch);
        }

        // No longer called from runtime — the stabilizer's PID + rate
        // limits keep pitch and bank within structural envelope without
        // a per-tick post-hoc clamp.
        public static ControlInput ApplyAltitudeFloor(
            ControlInput input, float altitudeAGL, float floorAGL, float forcedElevatorMin)
        {
            if (altitudeAGL >= floorAGL) return input;
            var output = input;
            if (output.Elevator < forcedElevatorMin) output.Elevator = forcedElevatorMin;
            output.Aileron = 0.0;
            output.Throttle = 1.0;
            return output;
        }

        // No longer called from runtime — see ApplyAltitudeFloor.
        public static ControlInput ClampForLowAltitude(
            ControlInput input, float altitudeAGL, float threshold,
            float elevatorMin, float elevatorMax, float aileronCap)
        {
            if (altitudeAGL >= threshold) return input;
            var output = input;
            if (output.Elevator < elevatorMin) output.Elevator = elevatorMin;
            if (output.Elevator > elevatorMax) output.Elevator = elevatorMax;
            if (output.Aileron < -aileronCap) output.Aileron = -aileronCap;
            if (output.Aileron >  aileronCap) output.Aileron =  aileronCap;
            return output;
        }

        public static bool ShouldFireMultiWindow(
            float deflectionDeg, float rangeM, bool burstOn,
            float farRangeM, float farDeflectionDeg,
            float closeRangeM, float closeDeflectionDeg,
            float snapRangeM, float snapDeflectionDeg)
        {
            if (!burstOn) return false;
            if (rangeM < snapRangeM  && deflectionDeg < snapDeflectionDeg)  return true;
            if (rangeM < closeRangeM && deflectionDeg < closeDeflectionDeg) return true;
            if (rangeM < farRangeM   && deflectionDeg < farDeflectionDeg)   return true;
            return false;
        }

        public static bool IsLowEnergy(float speedMs, float v0StallMs)
        {
            return speedMs < 1.5f * v0StallMs;
        }

        public static int CountDisengageConditions(
            int currentAmmo, int initialAmmo, float ammoLowFraction,
            float lowestComponentHpFraction, float componentLowFraction,
            float speedMs, float altitudeM, float energyLowSpeedMs, float energyLowAltitudeM,
            float noSolutionTimeS, float lostGeometrySeconds)
        {
            int conditions = 0;
            if (initialAmmo > 0 && (float)currentAmmo / initialAmmo < ammoLowFraction) conditions++;
            if (lowestComponentHpFraction < componentLowFraction) conditions++;
            if (speedMs < energyLowSpeedMs && altitudeM < energyLowAltitudeM) conditions++;
            if (noSolutionTimeS > lostGeometrySeconds) conditions++;
            return conditions;
        }

        // ============================================================
        // §6 DoEngage rewrite — static testable helpers (Round 6 Commit 1)
        // ============================================================

        // Specific energy in altitude-equivalent metres: E_s = h + v² / (2g).
        // Collapses altitude and airspeed into a single comparable scalar so
        // two aircraft's relative energy state can be expressed as a delta.
        // Per §6.1 of docs/AI-STATE-OF-PLAY.md.
        public static double ComputeEnergyState(double altitudeM, double speedMs)
        {
            const double G = 9.81;
            return altitudeM + (speedMs * speedMs) / (2.0 * G);
        }

        // Aspect angle: off-tail angle of attacker as seen from target's velocity
        // vector. 0° = directly astern of target (best gun position), 90° = beam,
        // 180° = head-on. Per §6.2 of docs/AI-STATE-OF-PLAY.md.
        public static float ComputeAspectAngleDeg(Vector3 targetForward, Vector3 targetToSelf)
        {
            return Vector3.Angle(targetForward, targetToSelf);
        }

        // Pursuit-mode selection per §6.2's decision tree (first match wins):
        //   1. aspect > 120°                              → Lag (doctrinal floor)
        //   2. ΔE < 0                                     → Lag (preserve energy)
        //   3. aspect > 90° AND range > closeFireRangeM   → Lag (re-position)
        //   4. range > 0.4 × visualRangeM AND ΔE > 50m    → Pure (close)
        //   5. else                                       → Lead (gun)
        public static PursuitMode SelectPursuitMode(
            double deltaE, float aspectDeg, float rangeM,
            float closeFireRangeM, float visualRangeM)
        {
            if (aspectDeg > 120f)                                       return PursuitMode.Lag;
            if (deltaE < 0.0)                                           return PursuitMode.Lag;
            if (aspectDeg > 90f && rangeM > closeFireRangeM)            return PursuitMode.Lag;
            if (rangeM > 0.4f * visualRangeM && deltaE > 50.0)          return PursuitMode.Pure;
            return PursuitMode.Lead;
        }

        // ============================================================
        // Phase 3 static helpers — skill tiers and head-on merge
        // ============================================================

        // Tier-scaled copies of the tunables a pilot's skill plausibly
        // moves. Passed the current (serialized) values and returns the
        // effective set, so the table reads as multipliers on Veteran.
        public readonly struct SkillTierParams
        {
            public readonly float DecisionRateHz;
            public readonly float EntryConeDeg;
            public readonly float HoldConeDeg;
            public readonly float MaxFireRangeM;
            public readonly float BurstMinDuration;

            public SkillTierParams(float decisionRateHz, float entryConeDeg,
                float holdConeDeg, float maxFireRangeM, float burstMinDuration)
            {
                DecisionRateHz = decisionRateHz;
                EntryConeDeg = entryConeDeg;
                HoldConeDeg = holdConeDeg;
                MaxFireRangeM = maxFireRangeM;
                BurstMinDuration = burstMinDuration;
            }
        }

        // Veteran is the identity (research note §5.3: the current AI is
        // implicitly Veteran). Rookie reacts slower and fires at sloppy
        // geometry from too far away — with straight-line ballistics that
        // means more misses and wasted ammo, the historical rookie failure
        // mode. Ace reacts faster and holds fire for firm close solutions
        // (Boelcke Dictum #3: "fire only at close range, and only when
        // your opponent is properly in your sights").
        public static SkillTierParams GetSkillTierParams(SkillTier tier,
            float decisionRateHz, float entryConeDeg, float holdConeDeg,
            float maxFireRangeM, float burstMinDuration)
        {
            switch (tier)
            {
                case SkillTier.Rookie:
                    return new SkillTierParams(
                        decisionRateHz   * 0.6f,    // 5 Hz → 3 Hz reaction lag
                        entryConeDeg     * 2.5f,    // fires at poorly aligned geometry
                        holdConeDeg      * 2.0f,
                        maxFireRangeM    * 1.4f,    // sprays from too far out
                        burstMinDuration * 1.5f);   // long undisciplined bursts
                case SkillTier.Ace:
                    return new SkillTierParams(
                        decisionRateHz   * 1.2f,    // 5 Hz → 6 Hz
                        entryConeDeg     * 0.75f,   // only firm solutions
                        holdConeDeg      * 0.9f,
                        maxFireRangeM    * 0.6f,    // 250 m → 150 m discipline
                        burstMinDuration);
                case SkillTier.Veteran:
                default:
                    return new SkillTierParams(
                        decisionRateHz, entryConeDeg, holdConeDeg,
                        maxFireRangeM, burstMinDuration);
            }
        }

        // Engage → Climb altitude floor, target-aware. The absolute floor
        // (700m) is the right energy-discipline behaviour when the fight is
        // up high — regain altitude before re-committing. But when the
        // TARGET flies below the floor, an absolute floor makes it
        // unreachable: the AI dives, trips the floor seconds later, climbs
        // back, and cycles Engage→Climb→Patrol forever (first live
        // playtest, 2026-07-25 — player at 500m vs the 700m floor). So the
        // effective floor follows a low target down, allowing pursuit to
        // belowTargetM under it (enough to dive through and zoom), but
        // never below the hard deck. For every harness scenario (targets
        // at 1000m+) this returns the absolute floor unchanged.
        public static float EffectiveClimbFloor(
            float absoluteFloorM, float targetAltM, float belowTargetM, float hardDeckM)
        {
            return Mathf.Max(hardDeckM, Mathf.Min(absoluteFloorM, targetAltM - belowTargetM));
        }

        // Engage → Climb descent-rate floor, altitude-advantage-aware. The
        // shallow floor (-20 m/s) is correct at or near the target's
        // altitude — sinking that fast there means the fight is going
        // wrong. But while well ABOVE the target the AI is deliberately
        // converting altitude into speed, and -20 m/s aborted every
        // attacking dive within seconds (second live playtest: descending
        // 1000m → 500m took ~10 truncated dive/climb cycles). Above
        // (target + commitAboveM) the steeper committed-dive floor
        // applies. Both floors are negative (descent rates).
        public static float EffectiveDescentFloor(
            float selfAltM, float targetAltM, float commitAboveM,
            float shallowVy, float steepVy)
        {
            return selfAltM > targetAltM + commitAboveM ? steepVy : shallowVy;
        }

        // Radial closing speed in m/s: positive when the two aircraft are
        // approaching each other along the line between them.
        public static float ComputeClosingSpeed(
            Vector3 selfPos, Vector3 selfVel, Vector3 targetPos, Vector3 targetVel)
        {
            Vector3 toTarget = targetPos - selfPos;
            float dist = toTarget.magnitude;
            if (dist < 1e-3f) return 0f;
            return -Vector3.Dot(toTarget / dist, targetVel - selfVel);
        }

        // Head-on merge predicate for the Engage → Evade entry.
        //
        // NOTE ON CONVENTION: ComputeAspectAngleDeg is pinned (by
        // AIControllerTests.ComputeAspectAngleDeg_HeadOn_ReturnsZero) to
        // the GEOMETRIC aspect angle — 0° = self ahead of the target on
        // its nose line, 180° = directly astern. That is the INVERSE of
        // the conventional dogfight aspect angle used in prose elsewhere.
        //
        // Thresholds chosen so only a genuine mutual head-on pass
        // qualifies:
        //   aspect < 30°     — attacker within 30° of the target's nose
        //   range < 350 m    — inside roughly one turn radius
        //   closing > 60 m/s — needs opposed velocity vectors; the fastest
        //                      tail-chase closure this roster produces is
        //                      ~25 m/s and a beam crossing ~50 m/s
        // The FSM additionally requires 2 consecutive strategic ticks.
        public static bool IsHeadOnMerge(float aspectDeg, float rangeM, float closingSpeedMs)
        {
            return aspectDeg < 30f && rangeM < 350f && closingSpeedMs > 60f;
        }

        // 2026-05-17 playtest fix (Issue 1). Patrol/Search → Engage policy.
        // The legacy gate (range < visualRangeM && bearing < frontHemisphereDeg)
        // deadlocked Patrol once the target drifted past visual range — the AI
        // would fly straight indefinitely while the bandit escaped. Policy now:
        // a target reference is sufficient. UpdateStateTransitions routes back
        // to Patrol when target == null at its top-of-tick early-out.
        public static bool ShouldEnterEngageFromPatrol(bool targetExists)
        {
            return targetExists;
        }

        // 2026-05-17 playtest fix (Issue 2). Energy-bleed gate, mode-independent.
        // When the AI has an energy advantage above lagBleedMaxDeltaE, soften
        // the pitch/airspeed setpoint to reposition horizontally rather than
        // dump altitude. Pre-fix this gate lived only in the Lag branch, so
        // Lead and Pure could command ptc=-0.50 spd=47 with +498m of energy
        // already ahead of the target.
        public static (double pitch, double airspeed) ApplyEnergyBleedGate(
            double deltaE, float lagBleedMaxDeltaE)
        {
            bool allowEnergyBleed = deltaE < lagBleedMaxDeltaE;
            return (
                allowEnergyBleed ? -0.50 : -0.10,
                allowEnergyBleed ?  47.0 :  55.0
            );
        }

        // Compute the world-frame point the attacker should point its nose at,
        // given the pursuit mode. Lead extrapolates the target's track forward
        // by bullet time-of-flight (existing math). Lag extrapolates BACKWARD
        // by the same magnitude so the nose tracks behind the target. Pure
        // points directly at the target's current position. Per §6.3.
        public static Vector3 ComputePursuitPoint(
            PursuitMode mode,
            Vector3 targetPos, Vector3 targetVel,
            Vector3 firerPos, float muzzleVelocity)
        {
            switch (mode)
            {
                case PursuitMode.Pure:
                    return targetPos;
                case PursuitMode.Lag:
                {
                    float range = Vector3.Distance(targetPos, firerPos);
                    float bulletTime = range / Mathf.Max(1f, muzzleVelocity);
                    return targetPos - targetVel * bulletTime;
                }
                case PursuitMode.Lead:
                default:
                    return ComputeLeadPoint(targetPos, targetVel, firerPos, muzzleVelocity);
            }
        }
    }
}
