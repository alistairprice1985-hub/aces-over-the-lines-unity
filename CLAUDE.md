# CLAUDE.md

Run `python3 tools/check_repo.py` before committing (CI runs it too). It checks
the reflection targets used by tests, AIController scene-versus-code tuning
drift, bank-clamp headroom below the Recover trigger, and unread tunables.

EditMode tests, including the five playtest-harness scenarios, need the Unity
Editor, and CI has no Unity licence yet. If you changed C# and could not run
them, say so.

Recover, Climb and Engage all command pitch, with precedence Recover > Climb >
Engage. Do not add a state that commands pitch without an explicit handover
rule.
