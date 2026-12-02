#!/usr/bin/env python3
# SPDX-FileCopyrightText: 2026 Lukas Körber
# SPDX-License-Identifier: AGPL-3.0-only

# Usage: python tools/check-contrast.py [--table]
# Reads the colour tokens from src/StudyLife.Client/wwwroot/css/base.css and asserts the WCAG 2.2
# contrast ratios of the role tokens for every accent preset in both themes, and under
# prefers-contrast: more:
#   text, text2, text3             >= 4.5:1 on --bg, --bg2 and --bg3
#   accent-text                    >= 4.5:1 on every surface (the accent as link or text colour)
#   accent-tint-text               >= 4.5:1 on a tinted chip (18% of --accent / --accent2 over a surface)
#   on-accent                      >= 4.5:1 on --accent-fill (white text on the solid accent fill)
#   success / warning / danger     >= 4.5:1 on every surface and on their own -bg tint
#   control-border                 >= 3:1 on every surface (non-text UI component, WCAG 1.4.11)
#   focus-ring                     >= 3:1 on every surface (WCAG 1.4.11 / 2.4.11)
# Under prefers-contrast: more every text token must reach 7:1.
# It also fails when the two light-theme blocks (media query and [data-theme="light"]) differ, and
# when a rule puts --on-accent text on var(--accent) instead of var(--accent-fill), or when a component stylesheet or Razor file holds one of the retired status hex values or a
# fallback for a role token: components reference tokens, only base.css holds colour values.
# --table prints the minimum ratios per preset and theme as a Markdown table.

import re
import sys
from pathlib import Path

CSS_DIR = Path("src/StudyLife.Client/wwwroot/css")
BASE_CSS = CSS_DIR / "base.css"
CLIENT_DIR = Path("src/StudyLife.Client")

PRESETS = ["coral", "blue", "green", "purple", "red", "teal", "amber"]
THEMES = ["dark", "light"]
SURFACES = ["--bg", "--bg2", "--bg3"]
REQUIRED = ["--bg", "--bg2", "--bg3", "--text", "--text2", "--text3", "--accent", "--accent-fill", "--on-accent", "--accent2",
            "--accent-text", "--accent-tint-text", "--success", "--success-bg", "--warning", "--warning-bg",
            "--danger", "--danger-bg", "--control-border", "--focus-ring"]
STATUS = ["--success", "--warning", "--danger"]
TINT_ALPHA = 0.18

# Colour values that used to be hard-coded per component and must not come back, and role tokens
# that must be used without a fallback value.
RETIRED_HEX = ["#00b894", "#55efc4", "#fdcb6e", "#e17055", "#e74c3c", "#e6a23c", "#e1a93c", "#b02e21", "#e33"]
NO_FALLBACK = re.compile(r"var\(\s*--(success|warning|danger|accent-text|on-accent|control-border|focus-ring)\s*,")
# The colour picker of a study programme offers a fixed palette of course colours: user data, not UI roles.
DATA_COLOUR_FILES = {"AddStudyProgramModal.razor"}
UNDEFINED_TOKENS = re.compile(r"var\(\s*--(fg|fg-muted|card-bg)\b")


# --- CSS parsing ------------------------------------------------------------------------------

def strip_comments(css):
    return re.sub(r"/\*.*?\*/", "", css, flags=re.S)


def split_top(text, sep):
    parts, depth, cur = [], 0, ""
    for ch in text:
        if ch == "(":
            depth += 1
        elif ch == ")":
            depth -= 1
        if ch == sep and depth == 0:
            parts.append(cur)
            cur = ""
        else:
            cur += ch
    parts.append(cur)
    return parts


def parse_decls(body):
    decls = {}
    for item in split_top(body, ";"):
        if ":" not in item:
            continue
        name, value = item.split(":", 1)
        name = name.strip()
        if name.startswith("--"):
            decls[name] = " ".join(value.split())
    return decls


def walk(text, ctx, out):
    pos = 0
    while True:
        o = text.find("{", pos)
        if o < 0:
            return
        prelude = " ".join(text[pos:o].split())
        depth, j = 1, o + 1
        while depth:
            depth += (text[j] == "{") - (text[j] == "}")
            j += 1
        body = text[o + 1:j - 1]
        if prelude.startswith("@media") or prelude.startswith("@supports"):
            walk(body, ctx + (prelude,), out)
        elif not prelude.startswith("@"):
            for sel in split_top(prelude, ","):
                out.append((ctx, sel.replace(" ", ""), parse_decls(body)))
        pos = j


def parse_rules(path):
    out = []
    walk(strip_comments(path.read_text(encoding="utf-8")), (), out)
    return out


# --- colours ----------------------------------------------------------------------------------

def parse_color(value):
    """Returns (r, g, b, a) with r, g, b in 0..255 and a in 0..1."""
    v = value.strip().lower()
    if v == "white":
        return (255.0, 255.0, 255.0, 1.0)
    if v == "black":
        return (0.0, 0.0, 0.0, 1.0)
    if v == "transparent":
        return (0.0, 0.0, 0.0, 0.0)
    m = re.fullmatch(r"#([0-9a-f]{3})", v)
    if m:
        h = m.group(1)
        return (*(float(int(c * 2, 16)) for c in h), 1.0)
    m = re.fullmatch(r"#([0-9a-f]{6})", v)
    if m:
        h = m.group(1)
        return (*(float(int(h[i:i + 2], 16)) for i in (0, 2, 4)), 1.0)
    m = re.fullmatch(r"rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)\s*(?:,\s*([\d.]+)\s*)?\)", v)
    if m:
        a = float(m.group(4)) if m.group(4) else 1.0
        return (float(m.group(1)), float(m.group(2)), float(m.group(3)), a)
    m = re.fullmatch(r"color-mix\(\s*in\s+srgb\s*,(.*)\)", v)
    if m:
        (c1, p1), (c2, p2) = [_mix_part(p) for p in split_top(m.group(1), ",")]
        if p1 is None and p2 is None:
            p1, p2 = 50.0, 50.0
        elif p1 is None:
            p1 = 100.0 - p2
        elif p2 is None:
            p2 = 100.0 - p1
        total = p1 + p2
        w1, w2 = p1 / total, p2 / total
        a = (c1[3] * w1 + c2[3] * w2) * min(1.0, total / 100.0)
        if a == 0:
            return (0.0, 0.0, 0.0, 0.0)
        ch = [(c1[i] * c1[3] * w1 + c2[i] * c2[3] * w2) / (c1[3] * w1 + c2[3] * w2) for i in range(3)]
        return (*ch, a)
    raise ValueError(f"unsupported colour value: {value!r}")


def _mix_part(part):
    part = part.strip()
    m = re.fullmatch(r"(.*?)(?:\s+([\d.]+)%)?", part)
    return parse_color(m.group(1)), (float(m.group(2)) if m.group(2) else None)


def over(fg, bg):
    """Composite fg (with alpha) over an opaque bg."""
    a = fg[3]
    return (*(fg[i] * a + bg[i] * (1 - a) for i in range(3)), 1.0)


def luminance(c):
    def lin(x):
        x /= 255.0
        return x / 12.92 if x <= 0.03928 else ((x + 0.055) / 1.055) ** 2.4
    return 0.2126 * lin(c[0]) + 0.7152 * lin(c[1]) + 0.0722 * lin(c[2])


def ratio(a, b):
    la, lb = luminance(a), luminance(b)
    if la < lb:
        la, lb = lb, la
    return (la + 0.05) / (lb + 0.05)


# --- token resolution -------------------------------------------------------------------------

VAR = re.compile(r"var\(\s*(--[\w-]+)\s*(?:,\s*([^()]*))?\)")


def resolve(name, decls, seen=()):
    if name in seen:
        raise ValueError(f"cyclic custom property {name}")
    if name not in decls:
        raise KeyError(name)
    value = decls[name]
    while True:
        m = VAR.search(value)
        if not m:
            return value
        ref, fallback = m.group(1), m.group(2)
        if ref in decls:
            inner = resolve(ref, decls, seen + (name,))
        elif fallback is not None:
            inner = fallback
        else:
            raise KeyError(f"{name} uses undefined {ref}")
        value = value[:m.start()] + inner + value[m.end():]


def tokens_for(rules, preset, theme, more):
    """The custom properties the browser computes on <html> for one preset, theme and contrast mode."""
    decls = {}
    for ctx, sel, d in rules:
        if ctx == () and sel == ":root":
            decls.update(d)
    for ctx, sel, d in rules:
        if theme == "light" and ctx == () and sel == ':root[data-theme="light"]':
            decls.update(d)
        if theme == "dark" and ctx == () and sel == ':root[data-theme="dark"]':
            decls.update(d)
    for ctx, sel, d in rules:
        if ctx == () and sel == f':root[data-accent="{preset}"]':
            decls.update(d)
    if more:
        for ctx, sel, d in rules:
            if ctx == ("@media (prefers-contrast: more)",) and sel == ":root:root":
                decls.update(d)
    return {name: parse_color(resolve(name, decls)) for name in decls if name in REQUIRED}


def check_light_blocks_identical(rules):
    media = [d for ctx, sel, d in rules
             if ctx == ("@media (prefers-color-scheme: light)",) and sel == ':root:not([data-theme="dark"])']
    attr = [d for ctx, sel, d in rules if ctx == () and sel == ':root[data-theme="light"]']
    if len(media) != 1 or len(attr) != 1:
        return ["base.css must have exactly one light block in the prefers-color-scheme media query and one "
                ':root[data-theme="light"] block']
    if media[0] == attr[0]:
        return []
    errors = []
    for name in sorted(set(media[0]) | set(attr[0])):
        if media[0].get(name) != attr[0].get(name):
            errors.append(f"the two light blocks differ at {name}: media={media[0].get(name)!r} attribute={attr[0].get(name)!r}")
    return errors


# --- the assertions ---------------------------------------------------------------------------

def evaluate(rules):
    """Yields (preset, theme, mode, results) where results maps a label to (minimum ratio, target)."""
    for more in (False, True):
        for theme in THEMES:
            for preset in PRESETS:
                tok = tokens_for(rules, preset, theme, more)
                missing = [n for n in REQUIRED if n not in tok]
                if missing:
                    raise SystemExit(f"base.css does not define {', '.join(missing)} for {preset}/{theme}")
                surfaces = [tok[s] for s in SURFACES]
                text_target = 7.0 if more else 4.5
                res = {}

                def add(label, fg, backgrounds, target):
                    res[label] = (min(ratio(fg, b) for b in backgrounds), target)

                for t in ("--text", "--text2", "--text3"):
                    add(t[2:], tok[t], surfaces, text_target)
                add("accent-text", tok["--accent-text"], surfaces, text_target)
                add("on-accent", tok["--on-accent"], [tok["--accent-fill"]], 4.5)
                tints = [over((*tok[a][:3], TINT_ALPHA), s) for a in ("--accent", "--accent2") for s in surfaces]
                add("accent-tint-text", tok["--accent-tint-text"], tints, text_target)
                for s in STATUS:
                    tint = [over(tok[s + "-bg"], x) for x in surfaces]
                    add(s[2:], tok[s], surfaces + tint, 4.5)
                add("control-border", tok["--control-border"], surfaces, 3.0)
                add("focus-ring", tok["--focus-ring"], surfaces, 3.0)
                yield preset, theme, ("more" if more else "normal"), res


def scan_components():
    errors = []
    files = [p for p in CSS_DIR.glob("*.css") if p.name != "base.css"]
    files += [p for p in CLIENT_DIR.rglob("*.razor")]
    for path in sorted(set(files)):
        if any(part in ("bin", "obj") for part in path.parts) or path.name in DATA_COLOUR_FILES:
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        for n, line in enumerate(text.splitlines(), 1):
            low = line.lower()
            for hx in RETIRED_HEX:
                if re.search(re.escape(hx) + r"(?![0-9a-f])", low):
                    errors.append(f"{path}:{n}: {hx} is a status colour, use --success, --warning or --danger")
            if NO_FALLBACK.search(line):
                errors.append(f"{path}:{n}: role tokens are always defined, drop the fallback value")
            if UNDEFINED_TOKENS.search(line):
                errors.append(f"{path}:{n}: --fg, --fg-muted and --card-bg are not defined; use --text, --text3, --bg2")
    return errors


def scan_on_accent():
    errors = []
    for path in sorted(CSS_DIR.glob("*.css")):
        css = strip_comments(path.read_text(encoding="utf-8"))
        for m in re.finditer(r"([^{}]+)\{([^{}]*)\}", css):
            body = m.group(2)
            if re.search(r"(?<![\w-])color:\s*var\(--on-accent\)", body) and re.search(r"background(-color)?:[^;]*var\(--accent\)", body):
                errors.append(f"{path}: {' '.join(m.group(1).split())}: --on-accent text needs background: var(--accent-fill), not var(--accent)")
    return errors


def main():
    rules = parse_rules(BASE_CSS)
    errors = check_light_blocks_identical(rules)
    table = ["| Preset | Theme | text3 | accent text | chip text | on accent | success | warning | danger | control border | focus ring |",
             "|---|---|---|---|---|---|---|---|---|---|---|"]
    keys = ["text3", "accent-text", "accent-tint-text", "on-accent", "success", "warning", "danger", "control-border", "focus-ring"]
    for preset, theme, mode, res in evaluate(rules):
        for label, (got, target) in res.items():
            if got + 1e-9 < target:
                errors.append(f"{preset}/{theme}/{mode}: {label} is {got:.2f}:1, needs {target}:1")
        if mode == "normal":
            table.append(f"| {preset} | {theme} | " + " | ".join(f"{res[k][0]:.2f}" for k in keys) + " |")
    errors += scan_components()
    errors += scan_on_accent()
    if "--table" in sys.argv:
        print("\n".join(table))
    if errors:
        print("Contrast check failed:", file=sys.stderr)
        for e in errors:
            print("  " + e, file=sys.stderr)
        return 1
    print(f"Contrast check OK: {len(PRESETS)} presets x {len(THEMES)} themes x 2 contrast modes")
    return 0


if __name__ == "__main__":
    sys.exit(main())
