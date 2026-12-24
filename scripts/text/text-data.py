"""Writes engine/src/text_data.stv from three files of the Unicode Character Database.

    python3 -I scripts/text/text-data.py DerivedBidiClass.txt BidiBrackets.txt Scripts.txt > engine/src/text_data.stv

https://www.unicode.org/Public/<version>/ucd/ has BidiBrackets.txt and Scripts.txt, and DerivedBidiClass.txt in extracted/.
"""

import re
import sys

# engine/src/text.stv has the same order, and compares with it.
CLASSES = "L R AL EN ES ET AN CS NSM B S WS ON BN LRE LRO RLE RLO PDF LRI RLI FSI PDI".split()
# One rule set of a font does for them all, so a change from one to another needs no new run. The others are shaped in their own ways.
SIMPLE = """Latin Greek Cyrillic Armenian Georgian Han Hiragana Katakana Bopomofo Yi Cherokee Ethiopic Canadian_Aboriginal Ogham Runic Braille
Coptic Glagolitic Lisu Vai Tifinagh Ol_Chiki Bamum""".split()
LONG = {
    "Left_To_Right": "L", "Right_To_Left": "R", "Arabic_Letter": "AL", "European_Terminator": "ET", "Boundary_Neutral": "BN",
}


def main():
    text = open(sys.argv[1], encoding="utf-8").read()
    version = re.search(r"DerivedBidiClass-([\d.]+)\.txt", text)[1]
    of = ["L"] * 0x110000

    def fill(match, name):
        first = int(match[1], 16)
        last = int(match[2] or match[1], 16)
        of[first:last + 1] = [name] * (last + 1 - first)

    # The later lines count, first those for characters that are not assigned.
    for m in re.finditer(r"^# @missing: ([0-9A-F]+)\.\.([0-9A-F]+); (\w+)", text, re.M):
        fill(m, LONG[m[3]])
    for m in re.finditer(r"^([0-9A-F]+)(?:\.\.([0-9A-F]+))?\s*; (\w+)", text, re.M):
        fill(m, m[3])

    ranges = [c << 5 | CLASSES.index(of[c]) for c in range(0x110000) if c == 0 or of[c] != of[c - 1]]
    pairs = [(int(m[1], 16), int(m[2], 16)) for m in re.finditer(r"^([0-9A-F]+); ([0-9A-F]+); o", open(sys.argv[2], encoding="utf-8").read(), re.M)]

    print(f"""// Made by scripts/text/text-data.py from the Unicode Character Database {version}. Its license is in native/licenses/UNICODE.txt.

// Where a range of characters with one class begins, times 32, plus the class.""")
    table("CLASSES", "u32", ranges)
    print("""
// The classes of ASCII, which stands between the letters of all scripts.""")
    table("ASCII_CLASSES", "u8", [CLASSES.index(of[c]) for c in range(128)])
    print("""
// Opening and closing brackets in turn.""")
    table("BRACKETS", "u16", [x for pair in pairs for x in pair], "0x{:04X}")
    print("""
// Where a range of characters with one script begins, times 256, plus 0 for characters of any script, 1 for the simple scripts, and a number for each other one.""")
    script = scripts(open(sys.argv[3], encoding="utf-8").read())
    table("SCRIPTS", "u32", [c << 8 | script[c] for c in range(0x110000) if c == 0 or script[c] != script[c - 1]])
    print("""
// The scripts of ASCII.""")
    table("ASCII_SCRIPTS", "u8", script[:128])


def scripts(text):
    of = [None] * 0x110000
    numbers = {"Common": 0, "Inherited": 0} | dict.fromkeys(SIMPLE, 1)
    for m in re.finditer(r"^([0-9A-F]+)(?:\.\.([0-9A-F]+))?\s*; (\w+)", text, re.M):
        first = int(m[1], 16)
        last = int(m[2] or m[1], 16)
        number = numbers.setdefault(m[3], len(set(numbers.values())))
        of[first:last + 1] = [number] * (last + 1 - first)
    assert max(numbers.values()) < 256

    # Characters that are not assigned go with those before them.
    for c in range(1, 0x110000):
        if of[c] is None:
            of[c] = of[c - 1]
    return of


def table(name, kind, values, form="{}"):
    print(f"pub static {name}: [{kind}; {len(values)}] = [")
    line = ""
    for value in values:
        item = form.format(value) + ","
        if len(line) + len(item) > 140:
            print("    " + line.rstrip())
            line = ""
        line += item + " "
    print("    " + line.rstrip())
    print("];")


main()
