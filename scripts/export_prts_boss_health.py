"""Export the offline multiplayer HP lookup from PRTS's activity_table.json.

Source: https://torappu.prts.wiki/gamedata/latest/excel/activity_table.json
Cross-check: https://prts.wiki/w/卫戍协议·规程/PRTS盟约记录#领袖
Run: python scripts/export_prts_boss_health.py path/to/activity_table.json
"""
import json
import sys
from pathlib import Path


def export(source: Path) -> dict:
    meta = json.loads((Path(__file__).resolve().parents[1] / "data/source_metadata.json").read_bytes())
    season = json.loads(source.read_bytes())["activity"]["AUTOCHESS"][meta["seasonCode"]][meta["versionCode"]]
    modes = season["modeGroupDataDict"]["GROUP_ROOM"]["modeIds"]
    expected = {"mode_multi_funny", "mode_multi_normal", "mode_multi_hard", "mode_multi_abyss"}
    if set(modes) != expected:
        raise ValueError("Multiplayer modes changed; check the Wiki before updating.")
    bosses = {}
    for key, boss in season["bossInfoDict"].items():
        hidden = boss["isHidingBoss"]
        # The game data also contains unused configurations. Standard simulation
        # has no hidden core; only export cells present in the Wiki multiplayer table.
        hp = {m: boss["bloodDataDict"][m] for m in modes if not (hidden and m == "mode_multi_funny")}
        if not all(type(n) is int and n > 0 for n in hp.values()):
            raise ValueError(f"Invalid HP for {key}")
        bosses[key] = {"Hidden": hidden, "Hp": hp}
    return {"Stages": sorted(k for k, stage in season["stageDatasDict"].items()
                             if expected.intersection(stage["mode"])), "Bosses": bosses}


if __name__ == "__main__":
    target = Path(__file__).resolve().parents[1] / "src/ASPAssistant.Core/Resources/PrtsBossHealth.json"
    target.write_text(json.dumps(export(Path(sys.argv[1])), indent=2) + "\n", encoding="utf-8")
