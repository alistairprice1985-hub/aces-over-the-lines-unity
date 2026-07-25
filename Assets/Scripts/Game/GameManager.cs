using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using AcesOverTheLines.Flight;
using AcesOverTheLines.Input;

namespace AcesOverTheLines.Game
{
    // Closes the gameplay loop around the 1v1 dogfight: ground-crash
    // detection, win/lose resolution, player input lockout on death, and
    // scene-reload restart. Sits on the DogfightSystems GameObject next to
    // AirToAirCollisionSystem.
    //
    // Downed rules are asymmetric on purpose:
    //   * Player is down on crash, pilot kill, or both wings gone. An
    //     engine-out player keeps gliding — the fight ends when they hit
    //     the ground or the AI finishes the job.
    //   * Enemy additionally counts engine-out as down ("driven down" was
    //     a credited WW1 victory category, and waiting minutes for a
    //     dead-stick AI to glide to the terrain is not gameplay).
    //
    // Ground contact is a centre-height threshold rather than a collision
    // callback: the body BoxCollider physically stops the Rigidbody centre
    // above the ground mesh (the enemy's 3m-tall box rests at ~1.5m), so
    // AircraftEntity.RegisterCrashIfBelow(0) would never fire. The
    // threshold must sit above the tallest body-collider half-height in
    // the scene. Any contact counts — no landing-gear logic (see
    // AircraftEntity.RegisterCrashIfBelow).
    public class GameManager : MonoBehaviour
    {
        public enum Outcome { Undecided, Victory, Defeat, Draw }

        [SerializeField] AircraftController player;
        [SerializeField] FlightInput playerInput;
        [SerializeField] AircraftController enemy;
        // Optional bonus objective (Phase E). Destroying it never ends the
        // sortie by itself — balloon busting is recorded in the outcome
        // banner as a credited extra, WW1-style.
        [SerializeField] ObservationBalloon balloon;

        // Flat-plane terrain height. Replace with a terrain raycast when
        // real terrain lands.
        [SerializeField] float groundHeightM = 0f;
        [SerializeField] float groundContactClearanceM = 1.6f;
        // Ignore the restart key briefly after the outcome lands so a
        // fire/throttle key mashed at the moment of death can't skip the
        // banner before the player reads it.
        [SerializeField] float restartHoldoffS = 1f;
        // Brief slow-motion beat when the outcome lands, so the kill (or
        // your own demise) registers before normal speed resumes. Duration
        // is real time; scale 1 disables the effect.
        [SerializeField] float outcomeSlowMoScale = 0.4f;
        [SerializeField] float outcomeSlowMoDurationS = 1.5f;

        Outcome _outcome = Outcome.Undecided;
        string _banner = "";
        string _detail = "";
        float _outcomeAtRealtime;
        bool _playerInputLocked;
        bool _playerWreckFrozen;
        bool _enemyWreckFrozen;

        public Outcome CurrentOutcome => _outcome;

        void FixedUpdate()
        {
            StepGroundAndWreck(player, ref _playerWreckFrozen);
            StepGroundAndWreck(enemy, ref _enemyWreckFrozen);

            // Input lockout runs even after the outcome is latched — a
            // post-victory crash should still take the controls away.
            bool playerDown = IsDownedNow(player, engineOutCounts: false);
            if (playerDown && !_playerInputLocked && playerInput != null)
            {
                playerInput.SetInputDisabled(true);
                _playerInputLocked = true;
            }

            if (_outcome != Outcome.Undecided) return;

            bool enemyDown = IsDownedNow(enemy, engineOutCounts: true);
            Outcome resolved = ResolveOutcome(playerDown, enemyDown);
            if (resolved == Outcome.Undecided) return;

            _outcome = resolved;
            _outcomeAtRealtime = Time.realtimeSinceStartup;
            Time.timeScale = Mathf.Clamp(outcomeSlowMoScale, 0.1f, 1f);
            switch (resolved)
            {
                case Outcome.Victory:
                    _banner = "VICTORY";
                    _detail = $"{enemy.Config.Name} down — {ReasonFor(enemy)}.";
                    break;
                case Outcome.Defeat:
                    _banner = "AIRCRAFT LOST";
                    _detail = $"{player.Config.Name} lost — {ReasonFor(player)}.";
                    break;
                case Outcome.Draw:
                    _banner = "MUTUAL DESTRUCTION";
                    _detail = $"You: {ReasonFor(player)}. {enemy.Config.Name}: {ReasonFor(enemy)}.";
                    break;
            }
            if (balloon != null && balloon.Destroyed)
            {
                _detail += "  Observation balloon destroyed — extra victory credited.";
            }
        }

        void Update()
        {
            if (_outcome == Outcome.Undecided) return;

            float sinceOutcome = Time.realtimeSinceStartup - _outcomeAtRealtime;
            if (Time.timeScale < 1f && sinceOutcome >= outcomeSlowMoDurationS)
            {
                Time.timeScale = 1f;
            }

            if (sinceOutcome < restartHoldoffS) return;
            var kb = Keyboard.current;
            if (kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame))
            {
                // timeScale survives scene loads — restore it before the
                // reload or the fresh dogfight starts in slow motion.
                Time.timeScale = 1f;
                SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
            }
        }

        // Safety net: never leave a modified timeScale behind (editor
        // stop, scene swap from elsewhere).
        void OnDestroy()
        {
            Time.timeScale = 1f;
        }

        // Ground-contact crash registration plus wreck freeze. The freeze
        // is deferred until the wreck is at ground level so a mid-air
        // fuel-fire burnout (AircraftEntity zeroes velocity but leaves
        // gravity on) still falls to the terrain before being pinned.
        void StepGroundAndWreck(AircraftController ctrl, ref bool wreckFrozen)
        {
            if (ctrl == null || ctrl.Entity == null) return;
            var entity = ctrl.Entity;
            float contactY = groundHeightM + groundContactClearanceM;
            if (!entity.Crashed) entity.RegisterCrashIfBelow(contactY);
            if (entity.Crashed && !wreckFrozen && entity.Rb.position.y <= contactY + 0.5f)
            {
                entity.Rb.isKinematic = true;
                wreckFrozen = true;
            }
        }

        static bool IsDownedNow(AircraftController ctrl, bool engineOutCounts)
        {
            if (ctrl == null || ctrl.Entity == null) return false;
            var s = ctrl.Entity.Status();
            return IsDowned(ctrl.Entity.Crashed, s.PilotIncapacitated, s.BothWingsOut,
                            s.EngineDestroyed, engineOutCounts);
        }

        static string ReasonFor(AircraftController ctrl)
        {
            if (ctrl == null || ctrl.Entity == null) return "";
            var s = ctrl.Entity.Status();
            return DownReason(ctrl.Entity.Crashed, s.PilotIncapacitated, s.BothWingsOut, s.EngineDestroyed);
        }

        // ============================================================
        // Pure outcome logic — static and Unity-free for EditMode tests.
        // ============================================================

        public static bool IsDowned(bool crashed, bool pilotOut, bool bothWingsOut,
                                    bool engineOut, bool engineOutCounts)
        {
            return crashed || pilotOut || bothWingsOut || (engineOutCounts && engineOut);
        }

        public static Outcome ResolveOutcome(bool playerDown, bool enemyDown)
        {
            if (playerDown && enemyDown) return Outcome.Draw;
            if (enemyDown) return Outcome.Victory;
            if (playerDown) return Outcome.Defeat;
            return Outcome.Undecided;
        }

        // Most-specific cause first: a pilot kill or wing loss usually
        // precedes (and explains) the crash that follows it.
        public static string DownReason(bool crashed, bool pilotOut, bool bothWingsOut, bool engineOut)
        {
            if (pilotOut) return "pilot killed";
            if (bothWingsOut) return "wings sheared off";
            if (crashed) return "crashed";
            if (engineOut) return "engine destroyed";
            return "";
        }

        // ============================================================
        // Outcome banner
        // ============================================================

        void OnGUI()
        {
            if (_outcome == Outcome.Undecided) return;
            const int W = 520;
            const int H = 110;
            int x = (Screen.width - W) / 2;
            int y = (Screen.height - H) / 3;
            GUI.Box(new Rect(x, y, W, H), GUIContent.none);
            var title = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 28,
                fontStyle = FontStyle.Bold,
            };
            var body = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 14,
            };
            GUI.Label(new Rect(x, y + 8, W, 40), _banner, title);
            GUI.Label(new Rect(x, y + 50, W, 24), _detail, body);
            GUI.Label(new Rect(x, y + 76, W, 24), "PRESS ENTER TO FLY AGAIN", body);
        }
    }
}
