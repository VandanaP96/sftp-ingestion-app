"""
utils/xlsx.py
A small, read-only .xlsx reader (standard library only): every sheet's cell text, in order.

Streamlit in Snowflake installs packages from the Snowflake conda channel listed in
environment.yml, and this app keeps that list unchanged (streamlit, pandas, snowpark). pandas'
read_excel needs openpyxl, which is not on it, so the Normalized clients workbook is read here
instead: shared strings, inline strings, numbers and booleans. Formulas show their cached value.
"""

import io
import re
import zipfile
import xml.etree.ElementTree as ET  # nosec B405 - parses a workbook this app's own stage holds
from typing import Dict, List, Tuple

_NS = {"m": "http://schemas.openxmlformats.org/spreadsheetml/2006/main",
       "r": "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
       "rel": "http://schemas.openxmlformats.org/package/2006/relationships"}
_CELL = re.compile(r"^([A-Z]+)(\d+)$")


def _col(letters: str) -> int:
    n = 0
    for ch in letters:
        n = n * 26 + (ord(ch) - 64)
    return n - 1


def _text(node) -> str:
    """All <t> text under a node (rich text runs included)."""
    return "".join(t.text or "" for t in node.iter("{%s}t" % _NS["m"]))


def _number(value: str) -> str:
    try:
        f = float(value)
    except ValueError:
        return value
    return str(int(f)) if f.is_integer() and abs(f) < 1e15 else value


def read_xlsx(data: bytes) -> List[Tuple[str, List[List[str]]]]:
    """[(sheet name, rows of cell text)] for every sheet, in workbook order."""
    z = zipfile.ZipFile(io.BytesIO(data))
    names = set(z.namelist())

    shared: List[str] = []
    if "xl/sharedStrings.xml" in names:
        root = ET.fromstring(z.read("xl/sharedStrings.xml"))  # nosec B314
        shared = [_text(si) for si in root.findall("m:si", _NS)]

    rels: Dict[str, str] = {}
    if "xl/_rels/workbook.xml.rels" in names:
        root = ET.fromstring(z.read("xl/_rels/workbook.xml.rels"))  # nosec B314
        for r in root.findall("rel:Relationship", _NS):
            target = r.get("Target", "")
            target = target.lstrip("/")
            if not target.startswith("xl/"):
                target = "xl/" + target
            rels[r.get("Id", "")] = target

    book = ET.fromstring(z.read("xl/workbook.xml"))  # nosec B314
    sheets = []
    for s in book.findall("m:sheets/m:sheet", _NS):
        name = s.get("name", "Sheet")
        part = rels.get(s.get("{%s}id" % _NS["r"], ""), "")
        if part not in names:
            continue
        root = ET.fromstring(z.read(part))  # nosec B314
        rows: Dict[int, Dict[int, str]] = {}
        for row in root.iter("{%s}row" % _NS["m"]):
            r_index = int(row.get("r", len(rows) + 1)) - 1
            cells: Dict[int, str] = {}
            next_col = 0
            for c in row.findall("m:c", _NS):
                ref = _CELL.match(c.get("r", ""))
                col = _col(ref.group(1)) if ref else next_col
                next_col = col + 1
                kind = c.get("t", "n")
                v = c.find("m:v", _NS)
                if kind == "s" and v is not None and (v.text or "").isdigit():
                    i = int(v.text)
                    value = shared[i] if i < len(shared) else ""
                elif kind == "inlineStr":
                    isn = c.find("m:is", _NS)
                    value = _text(isn) if isn is not None else ""
                elif kind == "b":
                    value = "TRUE" if (v is not None and v.text == "1") else "FALSE"
                elif v is not None and v.text is not None:
                    value = v.text if kind in ("str", "e") else _number(v.text)
                else:
                    value = ""
                cells[col] = value
            rows[r_index] = cells
        if not rows:
            sheets.append((name, []))
            continue
        width = max((max(c.keys()) + 1 for c in rows.values() if c), default=0)
        grid = [[rows.get(i, {}).get(j, "") for j in range(width)] for i in range(max(rows) + 1)]
        # Drop trailing empty rows.
        while grid and not any(x.strip() for x in grid[-1]):
            grid.pop()
        sheets.append((name, grid))
    return sheets
