#!/usr/bin/env python3
"""Repo invariants that used to live as prose in CLAUDE.md / docs.

Runs without Unity (stdlib only), so it works in CI with no licence and in
any agent sandbox:  python3 tools/check_repo.py

Checks
  1. Reflection targets. Every typeof(X).GetMethod/GetField/GetProperty("name")
     in Assets/Tests must name a member that X's source file declares.
     (Otherwise a rename only fails at runtime, on the first harness scenario.)
  2. AIController Inspector drift. Serialized values baked into scenes and
     prefabs override code defaults, so a default changed in code alone does
     nothing in play. Every AIController value in scene YAML must equal the
     [SerializeField] default in AIController.cs.
  3. Recover headroom. Every bank clamp a state applies to its setpoint must
     stay inside recoverBankTriggerRad, or that state trips Recover on its own
     command and the FSM bounces. The check reads the clamp the code applies,
     whether that is a literal, a const or a serialized field.
  4. Dead tunables (warning). An AIController field that nothing reads has no
     effect, whatever the Inspector shows.
"""
import re
import sys
from pathlib import Path

# Scene values allowed to differ from the code default on purpose.
# Format: {"fieldName": "why"}.
INTENTIONAL_AI_OVERRIDES = {
    "logStateTransitions": "debug logging is on in SampleScene; found by the 2026-12 audit, not confirmed deliberate",
}

AI_CONTROLLER = "Assets/Scripts/AI/AIController.cs"

REFLECT_RE = re.compile(
    r'typeof\(\s*(\w+)\s*\)\s*\.\s*Get(Method|Field|Property)\(\s*"(\w+)"')
FIELD_DEFAULT_RE = re.compile(
    r'(?:\[SerializeField[^\]]*\]|^[ \t]*public(?![ \t]+(?:static|const|readonly)\b))'
    r'[ \t]*[\w<>\.\[\]\?]+[ \t]+(\w+)[ \t]*(?:=(?!>)[ \t]*([^;{}()]+))?;', re.M)
CONST_RE = re.compile(r'\bconst\s+(?:float|double|int)\s+(\w+)\s*=\s*([^;]+);')
BANK_CLAMP_RE = re.compile(
    r'\bbank\s*=\s*Mathf\.Clamp\((?P<expr>[^;]*?),\s*-\s*(?P<lo>[\w.]+)\s*,\s*(?P<hi>[\w.]+)\s*\)\s*;')
STATE_METHOD_RE = re.compile(r'\bFlightSetpoint\s+(Do\w+)\s*\(')
YAML_KV_RE = re.compile(r'^  (\w+): (.*)$')


def strip_comments(src):
    src = re.sub(r'/\*.*?\*/', '', src, flags=re.S)
    return re.sub(r'//[^\n]*', '', src)


def find_class_file(root, cls):
    pat = re.compile(r'\b(?:class|struct)\s+' + re.escape(cls) + r'\b')
    for path in sorted((root / "Assets" / "Scripts").rglob("*.cs")):
        if pat.search(strip_comments(path.read_text(encoding="utf-8-sig"))):
            return path
    return None


def declares(src, kind, name):
    n = re.escape(name)
    if kind == "Method":
        pat = r'[\w<>\.\[\]\?,]+\s+' + n + r'\s*\('
    elif kind == "Field":
        pat = r'[\w<>\.\[\]\?,]+\s+' + n + r'\s*(?:=[^=]|;)'
    else:  # Property
        pat = r'[\w<>\.\[\]\?,]+\s+' + n + r'\s*(?:\{|=>)'
    for m in re.finditer(pat, src):
        line = src[src.rfind("\n", 0, m.start()) + 1:m.start()]
        # A declaration, not `return Foo(` / `x = Foo(` / `new Foo(`.
        if not re.search(r'\b(return|new|await|throw)\b|[=(.,]', line):
            return True
    return False


def check_reflection(root):
    errors = []
    for path in sorted((root / "Assets" / "Tests").rglob("*.cs")):
        text = strip_comments(path.read_text(encoding="utf-8-sig"))
        for cls, kind, name in REFLECT_RE.findall(text):
            target = find_class_file(root, cls)
            rel = path.relative_to(root)
            if target is None:
                errors.append(f"{rel}: reflects on {cls}.{name} but no class {cls} exists under Assets/Scripts")
                continue
            src = strip_comments(target.read_text(encoding="utf-8-sig"))
            if not declares(src, kind, name):
                errors.append(
                    f"{rel}: reflects on {cls}.{name} ({kind.lower()}) but "
                    f"{target.relative_to(root)} no longer declares it. "
                    f"Update the string in {rel.name} to the new name.")
    return errors


def parse_literal(raw):
    raw = (raw or "").strip()
    if raw in ("true", "false"):
        return 1.0 if raw == "true" else 0.0
    m = re.fullmatch(r'(-?\d+(?:\.\d+)?)[fFdD]?', raw)
    return float(m.group(1)) if m else None


def code_defaults(root):
    src = strip_comments((root / AI_CONTROLLER).read_text(encoding="utf-8-sig"))
    out = {}
    for name, raw in FIELD_DEFAULT_RE.findall(src):
        out[name] = parse_literal(raw)  # None = non-numeric (enum, object ref)
    return out


def ai_components(root):
    """Yield (file, {key: raw value}) for each serialized AIController."""
    meta = (root / (AI_CONTROLLER + ".meta")).read_text(encoding="utf-8")
    guid = re.search(r'^guid: (\w+)', meta, flags=re.M).group(1)
    assets = root / "Assets"
    for path in sorted(list(assets.rglob("*.unity")) + list(assets.rglob("*.prefab"))):
        text = path.read_text(encoding="utf-8", errors="replace")
        for doc in text.split("\n--- ")[1:]:
            if f"guid: {guid}" not in doc:
                continue
            values = {}
            for line in doc.splitlines():
                m = YAML_KV_RE.match(line)
                if m and not m.group(1).startswith("m_"):
                    values[m.group(1)] = m.group(2).strip()
            yield path.relative_to(root), values


def check_ai_tuning(root):
    errors, warnings = [], []
    defaults = code_defaults(root)
    effective = [("code defaults", dict(defaults))]
    for rel, values in ai_components(root):
        eff = dict(defaults)
        for key, raw in values.items():
            if key not in defaults:
                warnings.append(f"{rel}: AIController.{key} is serialized but the field no longer exists (harmless; Unity drops it on next save)")
                continue
            default = defaults[key]
            try:
                scene_val = float(raw)
            except ValueError:
                continue  # object reference etc.
            if default is None:
                continue
            eff[key] = scene_val
            if abs(scene_val - default) > 1e-6 and key not in INTENTIONAL_AI_OVERRIDES:
                errors.append(
                    f"{rel}: AIController.{key} is {raw} in the scene but the code default is {default:g}. "
                    f"The scene value wins at runtime. Set both to the same value, "
                    f"or list the field in INTENTIONAL_AI_OVERRIDES in tools/check_repo.py.")
        effective.append((str(rel), eff))

    src = strip_comments((root / AI_CONTROLLER).read_text(encoding="utf-8-sig"))
    consts = {name: parse_literal(raw) for name, raw in CONST_RE.findall(src)}

    for name in defaults:
        if len(re.findall(r'\b' + re.escape(name) + r'\b', src)) == 1:
            warnings.append(
                f"{AI_CONTROLLER}: {name} is declared but never read, so neither its default "
                f"nor its Inspector value does anything. Wire it in or delete it.")

    clamps = []
    for m in BANK_CLAMP_RE.finditer(src):
        methods = STATE_METHOD_RE.findall(src[:m.start()])
        clamps.append((methods[-1] if methods else "?", m.group("hi")))
    if not any(method.startswith("DoEngage") for method, _ in clamps):
        errors.append(
            f"{AI_CONTROLLER}: cannot find the Engage bank clamp "
            f"(expected `bank = Mathf.Clamp(..., -X, X);` in a DoEngage* method). "
            f"Update BANK_CLAMP_RE in tools/check_repo.py to match the new code.")

    for where, v in effective:
        trigger = v.get("recoverBankTriggerRad")
        if trigger is None:
            errors.append(f"{where}: cannot read recoverBankTriggerRad; update tools/check_repo.py if it was renamed")
            continue
        for method, token in clamps:
            limit = parse_literal(token)
            if limit is None:
                limit = v.get(token, consts.get(token))
            if limit is None:
                errors.append(f"{AI_CONTROLLER}: {method} clamps bank to `{token}`, which this check cannot resolve to a number")
            elif abs(limit) >= abs(trigger):
                errors.append(
                    f"{where}: {method} clamps bank to {token} = {limit:g} rad, which is not inside "
                    f"recoverBankTriggerRad = {trigger:g}. The state would trip Recover on its own "
                    f"setpoint and the FSM bounces. Keep the clamp below the trigger.")
    return errors, warnings


def run(root):
    errors = check_reflection(root)
    e2, warnings = check_ai_tuning(root)
    return errors + e2, warnings


def main():
    root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent
    errors, warnings = run(root)
    for w in warnings:
        print(f"warning: {w}")
    for e in errors:
        print(f"ERROR: {e}")
    print(f"check_repo: {len(errors)} error(s), {len(warnings)} warning(s)")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
