"""Download mod tier ladders from poe2db.tw and write Data/poe2db_mods.json.

The data is embedded in each item-class page as `new ModsView({...})`; no API is used.
Usage: python tools/fetch_poe2db.py   (needs only the standard library)
"""
import json, re, sys, time, html, urllib.request
from pathlib import Path

BASE = "https://poe2db.tw/us/"
KINDS = ["normal", "desecrated", "essence", "perfect_essence", "corrupted"]
UA = {"User-Agent": "Mozilla/5.0 (IFLFilterMaker2 data fetch)"}
NUM = r"-?\d+(?:\.\d+)?"


def get(url):
    with urllib.request.urlopen(urllib.request.Request(url, headers=UA), timeout=60) as r:
        return r.read().decode("utf-8")


def plain(s):
    s = re.sub(r"<[^>]+>", "", s or "")
    return html.unescape(s).replace("—", "-").strip()


def ranges(s):
    # "(5—8)" -> [5,8]; a bare "5" -> [5,5]; only the numbers inside mod-value spans
    out = []
    for m in re.finditer(r"<span class='mod-value'>(.*?)</span>(?=\s|<|$)", s or ""):
        t = plain(m.group(1))
        for r in re.finditer(r"\((%s)-(%s)\)|(%s)" % (NUM, NUM, NUM), t):
            if r.group(1) is not None:
                out.append([float(r.group(1)), float(r.group(2))])
            else:
                v = float(r.group(3)); out.append([v, v])
    return [[int(a) if a == int(a) else a, int(b) if b == int(b) else b] for a, b in out]


def parse_page(text):
    i = text.find("new ModsView(")
    if i < 0:
        return None
    start = i + len("new ModsView(")
    end = text.find("});\n});", start) + 1
    return json.loads(text[start:end])


def main():
    idx = get(BASE + "Modifiers")
    classes = sorted(set(re.findall(r'href="(?:/us/)?([A-Za-z_]+)#ModifiersCalc', idx)))
    print(len(classes), "item classes")
    result = {"source": "https://poe2db.tw/", "fetched": time.strftime("%Y-%m-%d"), "classes": {}}
    for n, cls in enumerate(classes, 1):
        try:
            mv = parse_page(get(BASE + cls))
        except Exception as e:
            print("FAIL", cls, e, file=sys.stderr); continue
        if not mv:
            print("no data", cls, file=sys.stderr); continue
        mods = []
        for kind in KINDS:
            for m in mv.get(kind) or []:
                mods.append({
                    "kind": kind, "name": plain(m.get("Name")), "level": int(m.get("Level") or 0),
                    "gen": int(m.get("ModGenerationTypeID") or 0), "family": m.get("ModFamilyList") or [],
                    "text": plain(m.get("str")), "ranges": ranges(m.get("str")),
                })
        result["classes"][cls] = mods
        print(f"[{n}/{len(classes)}] {cls}: {len(mods)} mods")
        time.sleep(1.0)
    out = Path(__file__).resolve().parent.parent / "Data" / "poe2db_mods.json"
    out.write_text(json.dumps(result, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print("wrote", out, out.stat().st_size // 1024, "KiB")


if __name__ == "__main__":
    main()
