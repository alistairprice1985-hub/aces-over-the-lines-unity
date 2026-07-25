using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using AcesOverTheLines.Flight;

namespace AcesOverTheLines.Game
{
    // Preflight aircraft selection. Freezes the scene (timeScale 0 — both
    // aircraft hang mid-air behind the menu) at load, lists the roster on
    // number keys, and launches on Enter. Picking a different aircraft
    // stores it in AircraftController.PendingPlayerAircraftId (static, so
    // it survives the reload) and reloads the scene; the player's
    // AircraftController consumes it in Awake via its
    // acceptPlayerAircraftOverride flag. Selection persists across
    // restarts within the play session.
    //
    // Known limit, stated on the menu: only the Camel (player) and D.VII
    // (enemy) have 3D models wired, so a selected aircraft flies with its
    // own physics, guns, fuel and HUD but may render as the placed model
    // until per-aircraft visuals land.
    public class PreflightMenu : MonoBehaviour
    {
        [SerializeField] AircraftController player;

        bool _active = true;

        void Start()
        {
            Time.timeScale = 0f;
        }

        void Update()
        {
            if (!_active) return;
            var kb = Keyboard.current;
            if (kb == null) return;

            var ids = AircraftRoster.ListAircraftIds();
            var digits = new[]
            {
                kb.digit1Key, kb.digit2Key, kb.digit3Key,
                kb.digit4Key, kb.digit5Key, kb.digit6Key,
                kb.digit7Key, kb.digit8Key, kb.digit9Key,
            };
            for (int i = 0; i < ids.Count && i < digits.Length; i++)
            {
                if (!digits[i].wasPressedThisFrame) continue;
                string chosen = ids[i];
                string current = player != null ? player.AircraftId : null;
                if (chosen != current)
                {
                    AircraftController.PendingPlayerAircraftId = chosen;
                    Time.timeScale = 1f;   // never reload with a frozen clock
                    SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
                }
                return;
            }

            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                Launch();
            }
        }

        void Launch()
        {
            _active = false;
            Time.timeScale = 1f;
        }

        // Never leave the scene frozen if this object dies mid-menu (scene
        // reload from the selection path, editor stop, etc.).
        void OnDestroy()
        {
            if (_active) Time.timeScale = 1f;
        }

        void OnGUI()
        {
            if (!_active) return;

            var ids = AircraftRoster.ListAircraftIds();
            const int W = 460;
            int h = 150 + ids.Count * 22;
            int x = (Screen.width - W) / 2;
            int y = (Screen.height - h) / 3;
            GUI.Box(new Rect(x, y, W, h), GUIContent.none);

            var title = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 22,
                fontStyle = FontStyle.Bold,
            };
            var row = new GUIStyle(GUI.skin.label) { fontSize = 14 };
            var foot = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 12,
                wordWrap = true,
            };

            GUI.Label(new Rect(x, y + 8, W, 32), "SELECT YOUR AIRCRAFT", title);

            string currentId = player != null ? player.AircraftId : "";
            int rowY = y + 48;
            for (int i = 0; i < ids.Count; i++)
            {
                var config = AircraftRoster.GetAircraftConfig(ids[i]);
                string marker = ids[i] == currentId ? "  ◄" : "";
                GUI.Label(new Rect(x + 40, rowY, W - 60, 20),
                    $"{i + 1}.  {config.Name}  ({config.Nation}, {config.Year}){marker}", row);
                rowY += 22;
            }

            var launch = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleCenter,
                fontSize = 15,
                fontStyle = FontStyle.Bold,
            };
            GUI.Label(new Rect(x + 12, rowY + 6, W - 24, 24), "PRESS ENTER TO FLY", launch);
            GUI.Label(new Rect(x + 12, rowY + 30, W - 24, 44),
                "Flight model, guns, fuel and HUD match your selection; 3D model may show the default airframe until per-aircraft visuals land.", foot);
        }
    }
}
