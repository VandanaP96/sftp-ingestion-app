"""
Unit tests for the pure rules ported from the Meduit MDM desktop app (its StageFileNamingTests,
Release2170Tests): the same inputs must give the same answers here.

    python -m pytest tests -q
"""

import sys
from datetime import date
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from utils.intake_rules import (RouteTarget, copy_path,  # noqa: E402
                                feed_key, pattern_key, pattern_of, related_targets, rename_problem,
                                route_config_key, route_copy, route_missed_by, route_move,
                                route_parse, route_serialize, stage_relative_path,
                                with_converted_twin)
from utils.stage_rules import (business_date, exact_pattern, level, name_date,  # noqa: E402
                               parse_upload_path, StageEntry, strip_prefix, upload_plan,
                               validator_date)

TODAY = date(2026, 10, 23)


def plan(path, name):
    p, _ = parse_upload_path(path)
    return upload_plan(p, name, TODAY)


def test_enable_prefix_and_business_date():
    p = plan("MCD1 / MCD1_ST_LUKES / SLUPD", "EGEC 022825.csv")
    assert p.file_name == "SLUPD_EGEC_022825_20250228.csv"
    assert p.folder == "MCD1/MCD1_ST_LUKES/SLUPD/2025_02/"


def test_landing_screenshot_name():
    p = plan("MCD2/MCD2_VALLEY_HOPE_ASSOCIATION/VALHNBP/2026_10", "RMP Collections List 20260930 Sunwave.csv")
    assert p.file_name == "VALHNBP_RMP_Collections_List_20260930_Sunwave_20260930.csv"
    assert p.folder == "MCD2/MCD2_VALLEY_HOPE_ASSOCIATION/VALHNBP/2026_10/"


@pytest.mark.parametrize("name", ["inventory.csv", "COREWELL HEALTH WEST DESTINATION DUP RPT.xlsx",
                                  "DATA_XMVAA2511015037961.txt", "SMRMC_RMP_Withdrawal_10110102_0000.txt",
                                  "Acct 103045.csv", "report v2.csv"])
def test_no_date_no_upload(name):
    assert validator_date(name, TODAY) is None
    assert plan("MCD1/MCD1_ST_LUKES/SLUPD", name) is None


@pytest.mark.parametrize("name", [
    "f 20250704.txt", "f 07042025.txt", "f 070425.txt", "f 2025-07-04.txt", "f 2025_07_04.txt",
    "f 07-04-2025.txt", "f 07-04-25.txt", "f 07.04.2025.txt", "f 07.04.25.txt", "f 7-4-2025.txt",
    "f 7.4.25.txt", "f 04_07_25.txt", "f 2025-0704.txt", "f 20250704_1945.txt",
    "f 2025_07_04_194510.txt", "f 07_04_25_19_45_10.txt", "f Jul2025.txt", "f July2025.txt",
    "f Jul 2025.txt", "f July 2025.txt", "f 2025Aug04.txt", "f 2025August04.txt", "f Aug042025.txt",
    "f 04Aug2025.txt", "f 04August2025.txt", "f Jul-04-2025.txt", "f 2025.Jul.04.txt",
    "f 2025_Jul_04.txt", "f 07-2025.txt", "f 07.2025.txt", "f 07_2025.txt", "COL202607031.txt",
    "BRA_20260624114659.csv", "Meduit ACOLWNPAY 1 5 26.xlsx", "CMRE Atlantic 4.28.26_RELIST.xlsx",
    "Commercial Account FormNewAccounts 102324.txt", "260113.csv", "PHQC_PAXX_OFC_JPR_ACCTS-021526"])
def test_validator_accepts(name):
    assert validator_date(name, TODAY) is not None


def test_naming_reader_only():
    assert validator_date("Recall 04-Apr-26.csv", TODAY) is None
    assert plan("MCD1/MCD1_ST_LUKES/SLUPD", "Recall 04-Apr-26.csv").file_name == "SLUPD_Recall_04_Apr_26_20260404.csv"
    assert name_date("Report 123199.csv", TODAY) is None


@pytest.mark.parametrize("name,staged", [
    ("Meduit ACOLWNPAY 1 5 26.xlsx", "SLUPD_Meduit_ACOLWNPAY_1_5_26_20260105.xlsx"),
    ("CMRE Atlantic 4.28.26_RELIST.xlsx", "SLUPD_CMRE_Atlantic_4_28_26_RELIST_20260428.xlsx"),
    ("Collections 04Aug2025.csv", "SLUPD_Collections_04Aug2025_20250804.csv"),
    ("SLUPD EGEC 022825.csv", "SLUPD_EGEC_022825_20250228.csv"),
    ("ST LUKES - placement 07012026.txt", "SLUPD_placement_07012026_20260701.txt"),
    ("MCD1_ST_LUKES_placement_2026-07-01.txt", "SLUPD_placement_2026_07_01_20260701.txt"),
    ("EGEC (copy) #2 022825.CSV", "SLUPD_EGEC_copy_2_022825_20250228.CSV")])
def test_staged_names(name, staged):
    assert plan("MCD1/MCD1_ST_LUKES/SLUPD", name).file_name == staged


def test_strip_prefix_trailing_code():
    assert strip_prefix("ST JOE EMS placement 07012026", "ST_JOE_EMS_1787") == "placement_07012026"
    assert strip_prefix("ST JOE EMS 1787 placement 07012026", "ST_JOE_EMS_1787") == "placement_07012026"
    assert strip_prefix("Other name", "ST_JOE_EMS_1787") == "Other_name"


@pytest.mark.parametrize("name,expected", [
    ("a_20260930.csv", date(2026, 9, 30)), ("a 2026-9-3.csv", date(2026, 9, 3)),
    ("a_09302026.csv", date(2026, 9, 30)), ("a_093026.csv", date(2026, 9, 30)),
    ("a 04-Apr-26.csv", date(2026, 4, 4)), ("Collections March 2025.xlsx", date(2025, 3, 1)),
    ("Collections Mar 2025.xlsx", date(2025, 3, 1)), ("a_09302026_20261001.csv", date(2026, 10, 1))])
def test_business_dates(name, expected):
    assert business_date(name) == expected


def test_upload_path():
    p, _ = parse_upload_path("mcd2 / Mcd2_Valley_Hope_Association / valhnbp")
    assert (p.system, p.client, p.enable, p.year_month) == ("MCD2", "MCD2_VALLEY_HOPE_ASSOCIATION", "VALHNBP", None)
    assert parse_upload_path("MCD2/X/Y/2026_10")[0].year_month == "2026_10"
    for bad in ["", "MCD2", "MCD2/MCD2_X", "MCD2/X/Y/2026_13", "MCD2/X/Y/OCT", "MCD2/X/Y/2026_10/extra", "MCD2/X/Y Z"]:
        p, err = parse_upload_path(bad)
        assert p is None and err


MANKATO = ["RMP PM Placements 030926-031526 (DETAIL).xlsx", "RMP PM Placements 031626-032226 (DETAIL).xlsx",
           "RMP PM Placements 032326-032926 (DETAIL) (2).xlsx", "RMP  PM Placements 033026-040526 (DETAIL).xlsx",
           "RMP PM Placements 1-2 (DETAIL).xlsx", "RMP PM Placements 030926-031526 (export custom).xlsx"]


def test_patterns():
    assert pattern_of(MANKATO[0]) == "RMP PM Placements ######-###### (DETAIL).xlsx"
    assert pattern_of(MANKATO[5]) == "RMP PM Placements ######-###### (export custom).xlsx"
    assert pattern_key(MANKATO[4]) == "RMP PM PLACEMENTS #-# (DETAIL).XLSX"
    assert pattern_key(MANKATO[5]) == "RMP PM PLACEMENTS #-# (EXPORT CUSTOM).XLSX"
    assert len({pattern_key(n) for n in MANKATO[:5]}) == 1


def test_routes():
    t = RouteTarget("MCD2_MANKATO_CLINIC_B", "MANNB")
    r = route_move(MANKATO[0], t, "me")
    back = route_parse(route_serialize(r))
    assert back.pattern == pattern_of(MANKATO[0]) and back.targets == (t,) and not back.keep_default
    c = route_copy(None, MANKATO[0], t, "me")
    assert c.keep_default and c.text == "Today's folder and MCD2_MANKATO_CLINIC_B"
    k = route_config_key("MCD2_MANKATO_CLINIC", "MANNB", MANKATO[0])
    assert k.startswith("intake_route:MCD2_MANKATO_CLINIC:MANNB:") and len(k.split(":")[-1]) == 8
    assert route_missed_by(r, "@LANDING_STAGE/MCD2/MCD2_MANKATO_CLINIC/MANNB/2026_03/x.xlsx") == "MCD2_MANKATO_CLINIC"
    assert route_missed_by(r, "@LANDING_STAGE/MCD2/MCD2_MANKATO_CLINIC_B/MANNB/2026_03/x.xlsx") is None


def test_paths_and_misc():
    assert stage_relative_path("@LANDING_STAGE/MCD2/C/E/2026_10/a b.txt") == "MCD2/C/E/2026_10/a b.txt"
    assert stage_relative_path("@LANDING_STAGE/MCD2/C/2026_10/a.txt") == ""
    assert copy_path("Staged copy: @LANDING_STAGE/MCD2/C/F/2026_06/x.xlsx") == "MCD2/C/F/2026_06/x.xlsx"
    assert with_converted_twin("a/b.xlsx") == ["a/b.xlsx", "a/b.xlsx.converted.csv"]
    assert with_converted_twin("a/b.xlsx.converted.csv") == ["a/b.xlsx.converted.csv", "a/b.xlsx"]
    assert feed_key("mannb_2026.txt") == "MANNB"
    assert rename_problem("a.zip", "b.zip").startswith("a.zip is an archive")
    assert rename_problem("a.txt", "a.txt") == "a.txt has not been renamed."
    assert "not a valid file name" in rename_problem("a.txt", "b?.txt")
    assert rename_problem("a.txt", "b.txt") is None
    assert exact_pattern("a/b.txt") == "^(.*/)?a/b\\\\.txt$"
    cands = [("MCD2_ST_ELIZABETH_EPIC", "EPICSTE", ""), ("MCD2_X_B", "OTHER", "")]
    assert [t.client_id for t in related_targets(cands, "EPIC STE")] == ["MCD2_ST_ELIZABETH_EPIC"]
    rows = level([StageEntry("A/1.txt", 5, None), StageEntry("A/B/2.txt", 7, None), StageEntry("3.txt", 1, None)], "")
    assert [(r.name, r.is_folder, r.size, r.files) for r in rows] == [("A", True, 12, 2), ("3.txt", False, 1, 1)]
