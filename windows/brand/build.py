"""Builds the Cue for Windows media kit: SVG sources, icons, UI mockups, social graphics, brand guide.

Usage: python windows/brand/build.py   (needs Pillow and Microsoft Edge)
Everything except this file is generated.
"""
import json
import math
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent
LOGO, ICONS, TRAY, MOCK, SOCIAL, SRC = (ROOT / n for n in ("logo", "icons", "tray", "mockups", "social", "src"))
EDGE = next(p for p in (
    Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
    Path(r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"),
) if p.exists())

C = {
    "ink": "#0B0F18", "surface": "#151D2A", "raised": "#1D2736", "line": "#2A3547",
    "text": "#F2F5F9", "muted": "#9AA6B8", "paper": "#F6F8FB", "inkOnPaper": "#0F1726",
    "teal": "#14B8A6", "cyan": "#22D3EE", "cue": "#FAB329",
    # Card kinds: same values the HUD uses (macos/Sources/CueApp/HUD/HUDTheme.swift).
    "answer": "#3CD3FE", "nudge": "#FFD60A", "contradiction": "#FF9F0A",
    "research": "#30D158", "preempt": "#DB34F2", "dossier": "#0091FF", "danger": "#E5383F",
}
FONT = "'Segoe UI Variable Display','Segoe UI Variable','Segoe UI',system-ui,sans-serif"


# ---------------------------------------------------------------- mark and wordmark
def polar(cx, cy, r, deg):
    a = math.radians(deg)
    return cx + r * math.cos(a), cy + r * math.sin(a)


def arc(cx, cy, r, start, end):
    x1, y1 = polar(cx, cy, r, start)
    x2, y2 = polar(cx, cy, r, end)
    large = 1 if (end - start) % 360 > 180 else 0
    return f"M{x1:.1f} {y1:.1f} A{r} {r} 0 {large} 1 {x2:.1f} {y2:.1f}"


def mark(ring="url(#g)", dot=C["cue"], tail=True):
    """The mark on a 1024 grid: a C that is also a speech bubble, with the cue light in its mouth."""
    out = f'<path d="{arc(496, 500, 270, 46, 314)}" fill="none" stroke="{ring}" stroke-width="132" stroke-linecap="round"/>'
    if tail:
        out += (f'<path d="M262 600 L214 820 Q205 858 242 844 L452 766 Z" fill="{ring}" stroke="{ring}" '
                'stroke-width="30" stroke-linejoin="round"/>')
    return out + f'<circle cx="778" cy="500" r="78" fill="{dot}"/>'


GRAD = (f'<linearGradient id="g" gradientUnits="userSpaceOnUse" x1="180" y1="180" x2="760" y2="860">'
        f'<stop offset="0" stop-color="{C["cyan"]}"/><stop offset="1" stop-color="{C["teal"]}"/></linearGradient>')


def svg(body, w=1024, h=1024, vb=None, defs=""):
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="{vb or f"0 0 {w} {h}"}">'
            f"<defs>{defs}</defs>{body}</svg>")


def app_icon(simple=False):
    tile = ('<rect x="32" y="32" width="960" height="960" rx="216" fill="url(#bg)"/>'
            '<rect x="34" y="34" width="956" height="956" rx="214" fill="none" stroke="#FFFFFF" stroke-opacity=".10" stroke-width="4"/>')
    bg = ('<linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">'
          '<stop offset="0" stop-color="#1B2638"/><stop offset="1" stop-color="#0B0F18"/></linearGradient>')
    if simple:  # 16-32 px: heavier strokes, no tail
        glyph = (f'<path d="{arc(480, 512, 270, 50, 310)}" fill="none" stroke="url(#g)" stroke-width="170" stroke-linecap="round"/>'
                 f'<circle cx="772" cy="512" r="108" fill="{C["cue"]}"/>')
    else:
        glyph = f'<g transform="translate(82 82) scale(.84)">{mark()}</g>'
    return svg(tile + glyph, defs=GRAD + bg)


def tray_icon(ring, dot):
    body = f'<path d="{arc(462, 512, 330, 52, 308)}" fill="none" stroke="{ring}" stroke-width="190" stroke-linecap="round"/>'
    body += f'<circle cx="826" cy="512" r="158" fill="{dot}"/>'
    return svg(body)


def wordmark(color):
    """'cue' drawn as strokes, so the SVG needs no font. 700 x 300 grid, baseline 250."""
    st = f'fill="none" stroke="{color}" stroke-width="52" stroke-linecap="round" stroke-linejoin="round"'
    c = f'<path d="{arc(110, 150, 84, 45, 315)}" {st}/>'
    u = f'<path d="M258 68 V150 A80 80 0 0 0 418 150 M418 68 V230" {st}/>'
    e_end = polar(590, 150, 84, 42)
    e = (f'<path d="M506 150 H674 A84 84 0 1 0 {e_end[0]:.1f} {e_end[1]:.1f}" {st}/>')
    return c + u + e


def lockup(word_color, ring="url(#g)"):
    body = (f'<g transform="translate(-8 0) scale(.30)">{mark(ring)}</g>'
            f'<g transform="translate(300 12) scale(.96)">{wordmark(word_color)}</g>')
    return svg(body, 980, 308, defs=GRAD)


# ---------------------------------------------------------------- rendering
def render(html_or_svg: str, out: Path, w: int, h: int, transparent=False):
    SRC.mkdir(parents=True, exist_ok=True)
    out.parent.mkdir(parents=True, exist_ok=True)
    page = SRC / (out.stem + ".html")
    doc = html_or_svg
    if doc.lstrip().startswith("<svg"):
        doc = f"<!doctype html><meta charset=utf-8><style>html,body{{margin:0;background:transparent}}svg{{display:block;width:{w}px;height:{h}px}}</style>{doc}"
    page.write_text(doc, encoding="utf-8")
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as profile:
        shot = Path(profile) / "shot.png"
        subprocess.run([
            str(EDGE), "--headless=new", "--disable-gpu", "--no-first-run", f"--user-data-dir={profile}",
            "--hide-scrollbars", "--force-device-scale-factor=1",
            f"--window-size={max(w, 600)},{h + 200}",
            *(["--default-background-color=00000000"] if transparent else []),
            f"--screenshot={shot}", page.as_uri(),
        ], check=True, capture_output=True, timeout=90)
        # msedge.exe can return before its child process has finished writing the screenshot.
        deadline = time.monotonic() + 60
        while True:
            try:
                with Image.open(shot) as im:
                    im.convert("RGBA").crop((0, 0, w, h)).save(out)
                break
            except (OSError, SyntaxError):
                if time.monotonic() > deadline:
                    raise
                time.sleep(0.2)
    page.unlink()


def build_logos():
    LOGO.mkdir(parents=True, exist_ok=True)
    files = {
        "cue-mark": svg(mark(), defs=GRAD),
        "cue-mark-mono-dark": svg(mark(C["inkOnPaper"], C["inkOnPaper"])),
        "cue-mark-mono-light": svg(mark("#FFFFFF", "#FFFFFF")),
        "cue-lockup-on-dark": lockup(C["text"]),
        "cue-lockup-on-light": lockup(C["inkOnPaper"]),
    }
    for name, content in files.items():
        (LOGO / f"{name}.svg").write_text(content, encoding="utf-8")
        w, h = (980, 308) if "lockup" in name else (1024, 1024)
        render(content, LOGO / f"{name}.png", w, h, transparent=True)


def build_icons():
    ICONS.mkdir(parents=True, exist_ok=True)
    full, simple = app_icon(), app_icon(simple=True)
    (ICONS / "app-icon.svg").write_text(full, encoding="utf-8")
    (ICONS / "app-icon-small.svg").write_text(simple, encoding="utf-8")
    render(full, ICONS / "app-icon-1024.png", 1024, 1024, transparent=True)
    render(simple, ICONS / "app-icon-small-1024.png", 1024, 1024, transparent=True)
    big = Image.open(ICONS / "app-icon-1024.png")
    small = Image.open(ICONS / "app-icon-small-1024.png")
    frames = []
    for s in (16, 20, 24, 32, 40, 48, 64, 128, 256):
        frames.append((small if s <= 32 else big).resize((s, s), Image.LANCZOS))
    frames[-1].save(ICONS / "cue.ico", format="ICO", sizes=[f.size for f in frames], append_images=frames[:-1])
    for s in (44, 71, 150, 300, 310, 512):  # Store / winget / Start tile sizes
        big.resize((s, s), Image.LANCZOS).save(ICONS / f"app-icon-{s}.png")
    (ICONS / "app-icon-small-1024.png").unlink()


def build_tray():
    TRAY.mkdir(parents=True, exist_ok=True)
    states = {"idle": None, "listening": C["research"], "ending": C["cue"], "attention": C["danger"]}
    for theme, ring in (("dark-taskbar", "#FFFFFF"), ("light-taskbar", C["inkOnPaper"])):
        for state, dot in states.items():
            name = f"tray-{state}-{theme}"
            content = tray_icon(ring, dot or ring)
            (TRAY / f"{name}.svg").write_text(content, encoding="utf-8")
            tmp = TRAY / f"{name}-1024.png"
            render(content, tmp, 1024, 1024, transparent=True)
            big = Image.open(tmp)
            frames = [big.resize((s, s), Image.LANCZOS) for s in (16, 20, 24, 32, 48)]
            frames[-1].save(TRAY / f"{name}.ico", format="ICO", sizes=[f.size for f in frames], append_images=frames[:-1])
            tmp.unlink()


def build_tokens():
    tokens = {
        "color": C,
        "font": {"ui": "Segoe UI Variable", "fallback": "Segoe UI", "mono": "Cascadia Code, Consolas"},
        "type": {"display": [40, 700], "title": [20, 600], "cardTitle": [14, 600], "body": [13, 400],
                 "caption": [11, 400], "badge": [10, 700]},
        "radius": {"panel": 16, "card": 12, "inner": 8},
        "space": {"base": 4, "panelPadding": 12, "section": 10},
    }
    (ROOT / "tokens.json").write_text(json.dumps(tokens, indent=2) + "\n", encoding="utf-8")
    css = ":root{\n" + "".join(f"  --cue-{k}: {v};\n" for k, v in C.items()) + "}\n"
    (ROOT / "tokens.css").write_text(css, encoding="utf-8")


# ---------------------------------------------------------------- UI mockups
def mini(size=22):
    return svg(mark(), size, size, "0 0 1024 1024", GRAD)


def page(w, h, body, bg=None):
    bg = bg or "radial-gradient(120% 90% at 15% 0%,#12323A 0%,#0B0F18 55%,#0A0D15 100%)"
    return f"""<!doctype html><meta charset=utf-8><style>
*{{box-sizing:border-box;margin:0;padding:0}}
html,body{{width:{w}px;height:{h}px;overflow:hidden}}
body{{background:{bg};font:13px/1.45 {FONT};color:{C['text']};-webkit-font-smoothing:antialiased}}
.panel{{background:rgba(19,25,37,.96);border:1px solid rgba(255,255,255,.13);border-radius:16px;box-shadow:0 30px 80px rgba(0,0,0,.55);overflow:hidden}}
.row{{display:flex;align-items:center;gap:8px}} .grow{{flex:1}} .muted{{color:{C['muted']}}}
.hd{{padding:12px 14px;border-bottom:1px solid rgba(255,255,255,.08)}}
.dot{{width:9px;height:9px;border-radius:50%;background:{C['research']};box-shadow:0 0 0 4px rgba(48,209,88,.18)}}
.title{{font-size:14px;font-weight:600}}
.chip{{display:inline-flex;align-items:center;gap:6px;padding:3px 10px;border-radius:99px;font-size:11px;font-weight:600;border:1px solid color-mix(in srgb,var(--c) 35%,transparent);background:color-mix(in srgb,var(--c) 14%,transparent);color:var(--c)}}
.btn{{display:inline-block;padding:5px 14px;border-radius:99px;font-size:12px;font-weight:600;background:rgba(255,255,255,.09);border:1px solid rgba(255,255,255,.12);white-space:nowrap}}
.btn.primary{{background:linear-gradient(135deg,{C['cyan']},{C['teal']});color:{C['ink']};border:0}}
.btn.danger{{background:{C['danger']};border:0}}
.card{{margin:10px 12px 0;padding:12px 14px;border-radius:12px;background:rgba(255,255,255,.05);border:1px solid rgba(255,255,255,.09);border-left:3px solid var(--c)}}
.card h3{{font-size:14px;font-weight:600;margin:8px 0 6px}}
.badge{{font-size:10px;font-weight:700;letter-spacing:.07em}}
.metrics{{display:grid;grid-template-columns:repeat(3,1fr);gap:8px;margin:8px 0}}
.metric{{padding:8px 10px;border-radius:8px;background:color-mix(in srgb,var(--c) 13%,transparent);border:1px solid color-mix(in srgb,var(--c) 30%,transparent)}}
.metric b{{display:block;font-size:18px;color:var(--c)}} .metric small{{font-size:10px;color:{C['muted']}}}
</style>{body}"""


def header(title, actions):
    return (f'<div class="hd row">{mini()}<span class="dot"></span><span class="title">{title}</span>'
            f'<span class="grow"></span>{actions}</div>')


def card(kind, label, title, inner, age="now"):
    return (f'<div class="card" style="--c:{C[kind]}"><div class="row"><span class="chip badge" style="--c:{C[kind]}">{label}</span>'
            f'<span class="muted" style="font-size:11px">{age}</span></div><h3>{title}</h3>{inner}</div>')


def hud_live(width=460):
    metrics = "".join(f'<div class="metric" style="--c:{C[c]}"><small>{k}</small><b>{v}</b><small>{s}</small></div>' for c, k, v, s in (
        ("research", "UPTIME", "99.94%", "90-day SLA"), ("answer", "LATENCY", "42ms", "p95 gateway"), ("dossier", "ACCOUNT ARR", "$1.84M", "+28% YoY")))
    likely = (f'<div class="card" style="--c:{C["preempt"]}"><span class="badge" style="color:{C["preempt"]}">LIKELY NEXT</span>'
              '<h3>Can we commit to a 99.95% SLA before renewal?</h3><div class="muted">90-day uptime is 99.94%; multi-region failover ships Oct 18.</div></div>')
    return (f'<div class="panel" style="width:{width}px">'
            + header("Northwind Labs: Q3 Review", '<span class="chip" style="--c:#30D158">Stealth</span><span class="btn danger">End</span>')
            + likely
            + card("dossier", "CALL BRIEF", "Q3 Platform Review", f'<div class="metrics">{metrics}</div><div class="muted">Renewing a 140-seat plan; evaluating the multi-region tier.</div>', "3m")
            + card("answer", "ANSWER", "Gateway latency", '<div class="muted">Edge caching cut GraphQL p95 by 24ms ahead of the canary rollout.</div>', "1m")
            + card("contradiction", "CHECK THIS", "Rollout date differs", '<div class="muted">You said Nov 11; the approved RFC says canary starts Nov 4.</div>')
            + f'<div style="margin:12px;padding:9px 14px;border-radius:99px;background:rgba(255,255,255,.06);border:1px solid rgba(255,255,255,.1)" class="muted">Ask Cue anything…</div></div>')


def hud_idle(width=460):
    rows = "".join(f'<div class="row" style="padding:7px 0;border-bottom:1px solid rgba(255,255,255,.07)"><span class="grow">{a}</span><span class="chip" style="--c:{C["muted"]}">{k}</span></div>' for a, k in (
        ("Start live call assist", "Ctrl+Shift+L"), ("Show or focus the HUD", "Ctrl+Shift+H"), ("Clear the HUD", "Ctrl+Shift+K"), ("End call and export", "Ctrl+Shift+E")))
    return (f'<div class="panel" style="width:{width}px"><div class="hd row">{mini()}<span class="title">Cue</span><span class="grow"></span><span class="muted">Ready</span></div>'
            f'<div style="padding:26px 22px;text-align:center">{mini(76)}<div style="font-size:20px;font-weight:600;margin-top:10px">Ready for your next call</div>'
            '<div class="muted" style="margin:6px 0 16px">Cue listens to both sides and surfaces what you need.</div><span class="btn primary">Start Live Call Assist</span></div>'
            f'<div style="padding:0 22px 18px">{rows}</div></div>')


def banner(title, sub, primary, secondary, width=420):
    return (f'<div class="panel" style="width:{width}px;padding:14px 16px"><div class="row" style="gap:12px">{mini(34)}'
            f'<div class="grow"><div class="title">{title}</div><div class="muted" style="font-size:12px">{sub}</div></div></div>'
            f'<div class="row" style="justify-content:flex-end;margin-top:12px"><span class="btn">{secondary}</span><span class="btn primary">{primary}</span></div></div>')


def tray_menu(width=360):
    def item(text, key="", dim=False):
        return (f'<div class="row" style="padding:6px 12px;opacity:{.45 if dim else 1}"><span class="grow">{text}</span>'
                f'<span class="muted" style="font-size:11px">{key}</span></div>')
    sep = '<div style="height:1px;background:rgba(255,255,255,.1);margin:5px 0"></div>'
    return (f'<div class="panel" style="width:{width}px;padding:6px 0;border-radius:8px">'
            + item("Show / Focus Cue HUD", "Ctrl+Shift+H") + item("Start Live Call Assist", "Ctrl+Shift+L")
            + item("End Call &amp; Export Markdown", "Ctrl+Shift+E", True) + item("Clear HUD", "Ctrl+Shift+K") + sep
            + "".join(item(t) for t in ("Open Saved Call Notes Folder", "Open Memory Folder", "Open Diagnostic Log (cue.log)", "Open Logs &amp; Traces Folder", "Settings…", "Check for Updates…"))
            + sep + item("Quit Cue") + "</div>")


def settings(width=640):
    def toggle(label, sub, on=True):
        knob = f'<span style="width:38px;height:20px;border-radius:99px;background:{C["teal"] if on else C["line"]};position:relative;flex:none"><i style="position:absolute;top:3px;{"right" if on else "left"}:3px;width:14px;height:14px;border-radius:50%;background:#fff"></i></span>'
        return f'<div class="row" style="padding:10px 14px;border-bottom:1px solid rgba(255,255,255,.07)"><div class="grow"><div>{label}</div><div class="muted" style="font-size:12px">{sub}</div></div>{knob}</div>'
    tabs = ('<div class="row" style="padding:0 20px;gap:22px;border-bottom:1px solid rgba(255,255,255,.08)">'
            f'<span style="padding:8px 0;border-bottom:2px solid {C["cyan"]};font-weight:600">General</span><span class="muted">Prompts</span><span class="muted">System Readiness</span></div>')
    group = lambda title, inner: (f'<div style="font-size:14px;font-weight:600;margin:16px 0 8px">{title}</div>'
                                  f'<div style="border:1px solid rgba(255,255,255,.09);border-radius:8px;background:rgba(255,255,255,.035)">{inner}</div>')
    return (f'<div class="panel" style="width:{width}px;border-radius:10px;background:#161C28"><div class="row" style="padding:10px 14px">{mini(16)}<span style="font-size:12px">Cue Settings</span><span class="grow"></span><span class="muted">&#x2013;&#160;&#160;&#x25A1;&#160;&#160;&#x2715;</span></div>'
            + tabs + '<div style="padding:4px 20px 20px">'
            + group("During calls", toggle("Auto-detect video calls", "Prompts when a call app uses your mic and audio.")
                    + toggle("Auto-end when call finishes", "Stops listening and saves notes automatically.")
                    + toggle("Stealth mode", "Hide the HUD from screen shares and screenshots.")
                    + toggle("Live web search", "Allow read-only web lookups during calls.", False))
            + group("Memory", toggle("Remember across calls", "A local Markdown vault of people, orgs, topics and vocabulary.")
                    + toggle("Auto-update after calls", "Extracts facts and commitments, with 1-click Undo."))
            + "</div></div>")


def centered(w, h, inner):
    return page(w, h, f'<div style="width:{w}px;height:{h}px;display:flex;align-items:center;justify-content:center;gap:28px;flex-wrap:wrap">{inner}</div>')


def build_mockups():
    render(centered(620, 800, hud_live()), MOCK / "hud-live.png", 620, 800)
    render(centered(620, 640, hud_idle()), MOCK / "hud-idle.png", 620, 640)
    stack = ('<div style="display:flex;flex-direction:column;gap:20px">'
             + banner("Zoom call detected", "Start live assist for this call?", "Start", "Dismiss")
             + banner("Call looks finished", "Saving notes in 12s", "End now", "Keep listening") + "</div>")
    render(centered(620, 440, stack), MOCK / "banners.png", 620, 440)
    render(centered(620, 500, tray_menu()), MOCK / "tray-menu.png", 620, 500)
    render(centered(760, 640, settings()), MOCK / "settings.png", 760, 640)


# ---------------------------------------------------------------- social and store graphics
def hero(w, h, headline_px, show_hud=True):
    word = svg(lockup_inner(), int(headline_px * 3.2), int(headline_px * 1.0), "0 0 980 308", GRAD)
    hud = (f'<div style="position:absolute;right:{int(w*.05)}px;top:{int(h*.09)}px;transform:scale({h/760:.3f});transform-origin:top right">{hud_live(440)}</div>') if show_hud else ""
    return page(w, h, f"""<div style="position:absolute;left:{int(w*.06)}px;top:0;height:{h}px;width:{int(w*(.50 if show_hud else .88))}px;display:flex;flex-direction:column;justify-content:center">
{word}<div style="font-size:{headline_px}px;line-height:1.08;font-weight:700;margin:{int(headline_px*.6)}px 0 {int(headline_px*.35)}px">Your cue,<br>right when you need it.</div>
<div class="muted" style="font-size:{int(headline_px*.36)}px;line-height:1.45">A meeting coach for Windows. Speech is transcribed on your PC; coaching runs through your own Claude Code or Codex CLI.</div>
<div class="muted" style="font-size:{max(13, int(headline_px*.25))}px;margin-top:{int(headline_px*.5)}px">Unofficial Windows port of maccman/cue &#183; MIT</div></div>{hud}""")


def lockup_inner():
    return (f'<g transform="translate(-8 0) scale(.30)">{mark()}</g>'
            f'<g transform="translate(300 12) scale(.96)">{wordmark(C["text"])}</g>')


def build_social():
    render(hero(1280, 640, 56), SOCIAL / "github-social-1280x640.png", 1280, 640)
    render(hero(1920, 1080, 84), SOCIAL / "hero-1920x1080.png", 1920, 1080)
    render(hero(1200, 630, 52), SOCIAL / "link-preview-1200x630.png", 1200, 630)
    render(hero(1080, 1080, 80, show_hud=False), SOCIAL / "square-1080.png", 1080, 1080)


# ---------------------------------------------------------------- brand guide
def build_guide():
    sw = "".join(f'<figure><div style="background:{v}"></div><figcaption><b>{k}</b><code>{v}</code></figcaption></figure>' for k, v in C.items())
    shots = "".join(f'<figure><img src="mockups/{n}.png" alt="{a}"><figcaption>{a}</figcaption></figure>' for n, a in (
        ("hud-live", "HUD during a call"), ("hud-idle", "HUD idle"), ("banners", "Detected-call and auto-end banners"), ("tray-menu", "Tray menu"), ("settings", "Settings")))
    social = "".join(f'<figure><img src="social/{n}.png" alt="{n}"><figcaption>{n}.png</figcaption></figure>' for n in (
        "github-social-1280x640", "link-preview-1200x630", "hero-1920x1080", "square-1080"))
    trays = "".join(f'<span class="tr {t}">' + "".join(f'<img src="tray/tray-{s}-{t}.svg" width="24" alt="{s}">' for s in ("idle", "listening", "ending", "attention")) + "</span>"
                    for t in ("dark-taskbar", "light-taskbar"))
    html = f"""<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Cue for Windows: media kit</title>
<style>body{{margin:0;background:{C['ink']};color:{C['text']};font:15px/1.6 {FONT}}}main{{max-width:1080px;margin:auto;padding:48px 24px}}
h1{{font-size:40px;margin:0}}h2{{margin:48px 0 14px;font-size:22px}}.g{{display:grid;grid-template-columns:repeat(auto-fill,minmax(300px,1fr));gap:18px;align-items:start}}
figure{{margin:0}}img{{max-width:100%}}figcaption{{color:{C['muted']};font-size:13px}}.sw{{display:grid;grid-template-columns:repeat(auto-fill,minmax(130px,1fr));gap:12px}}
.sw div{{height:64px;border-radius:12px;border:1px solid {C['line']}}}.sw code{{display:block}}.box{{border-radius:12px;padding:28px;display:flex;justify-content:center;align-items:center}}
.dk{{background:{C['surface']}}}.lt{{background:{C['paper']}}}.tr{{display:inline-flex;gap:18px;padding:14px 18px;border-radius:8px;margin-right:14px}}.dark-taskbar{{background:#1F1F1F}}.light-taskbar{{background:#F3F3F3}}</style>
<main><h1>Cue for Windows</h1><p style="color:{C['muted']}">Media kit. UI images are design mockups with fictional data, not screenshots of the running app.</p>
<h2>Logo</h2><p>A C that is also a speech bubble, with the amber cue light in its mouth. Keep clear space of one dot diameter around it. Minimum size 24 px; below that use the tray or small app icon.</p>
<div class="g"><div class="box dk"><img src="logo/cue-lockup-on-dark.svg" alt="Lockup on dark" width="320"></div><div class="box lt"><img src="logo/cue-lockup-on-light.svg" alt="Lockup on light" width="320"></div>
<div class="box dk"><img src="icons/app-icon.svg" alt="App icon" width="160"></div><div class="box lt"><img src="logo/cue-mark-mono-dark.svg" alt="Mono mark" width="160"></div></div>
<h2>Tray icons</h2><p>Idle, listening, ending, needs attention.</p>{trays}
<h2>Color</h2><p>Teal to cyan is the brand; amber is reserved for the cue light and pending states. Card-kind colors match the HUD and always appear with a text label.</p><div class="sw">{sw}</div>
<h2>Type</h2><p style="font-size:40px;font-weight:700;margin:0">Segoe UI Variable</p><p>Display 40/700, title 20/600, card title 14/600, body 13/400, caption 11/400. Code: Cascadia Code, then Consolas.</p>
<h2>Voice</h2><p>Short, calm, concrete. Say what Cue did or what you can do next. No hype, no exclamation marks. Do not state that the HUD is invisible in a given meeting app until that app has been checked.</p>
<h2>UI</h2><div class="g">{shots}</div><h2>Social and store</h2><div class="g">{social}</div>
<h2>Attribution</h2><p>Cue for Windows is an unofficial fork of maccman/cue under the MIT License. Keep "unofficial" in public material. This mark is original to the Windows port and is not the upstream icon.</p></main></html>"""
    (ROOT / "index.html").write_text(html, encoding="utf-8")


if __name__ == "__main__":
    for step in (build_tokens, build_logos, build_icons, build_tray, build_mockups, build_social, build_guide):
        step()
        print("done:", step.__name__)
    shutil.rmtree(SRC, ignore_errors=True)
