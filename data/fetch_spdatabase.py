#!/usr/bin/env python3
"""
SPDatabase 数据抓取工具
从 PRTS Wiki 获取卫戍协议干员、装备、盟约和开局策略数据

数据来源: https://static.prts.wiki/app/spdatabase/index.html
参考项目: https://github.com/Yanstory/SPDatabase
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path
from typing import Optional

try:
    from PIL import Image as _PilImage
    _PIL_AVAILABLE = True
except ImportError:
    _PIL_AVAILABLE = False

# ── 常量 ────────────────────────────────────────────────────────────────────

TORAPPU_ENDPOINT = "https://torappu.prts.wiki"
ARCHIVE_ENDPOINT = "https://static.prts.wiki/app/spdatabase"
MEDIA_ENDPOINT = "https://media.prts.wiki"

PROFESSION_MAP = {
    "PIONEER": "先锋",
    "WARRIOR": "近卫",
    "SNIPER": "狙击",
    "SUPPORT": "辅助",
    "CASTER": "术师",
    "SPECIAL": "特种",
    "MEDIC": "医疗",
    "TANK": "重装",
}

SP_CHAR_REDIRECT = {
    "char_601_cguard": "预备干员-近卫(卫戍协议)",
    "char_607_cspec": "预备干员-特种(卫戍协议)",
    "char_600_cpione": "预备干员-先锋(卫戍协议)",
    "char_605_cmedic": "预备干员-医疗(卫戍协议)",
    "char_604_ccast": "预备干员-术师(卫戍协议)",
    "char_603_csnipe": "预备干员-狙击(卫戍协议)",
    "char_602_cdfend": "预备干员-重装(卫戍协议)",
    "char_606_csuppo": "预备干员-辅助(卫戍协议)",
    "char_612_accast": "Pith(卫戍协议)",
    "char_614_acsupo": "Raidian(卫戍协议)",
    "char_609_acguad": "Sharp(卫戍协议)",
    "char_610_acfend": "Mechanist(卫戍协议)",
    "char_611_acnipe": "Stormeye(卫戍协议)",
    "char_615_acspec": "Misery(卫戍协议)",
    "char_608_acpion": "郁金香(卫戍协议)",
    "char_613_acmedc": "Touch(卫戍协议)",
}

BOND_BAN = {"绝技"}

# 预备干员/协议特供棋子，不会出现在 ban 选角色界面
BAN_SCREEN_EXCLUDE_PREFIXES = ("预备干员-",)
BAN_SCREEN_EXCLUDE_SUFFIXES = ("(卫戍协议)",)

# 手动指定为"转职装备"的装备名称（用于名称中不含盟约名称但属于转职装备的情况，如维多利亚系列）
MANUAL_JOB_CHANGE_EQUIPMENTS: list[str] = ["维氏重锤","战栗维式重锤","坚固维式重锤","加速维式重锤","灼燃维式重锤"]

# 赛季配置
SP_SEASONS = {
    1: {
        "seasonCode": "act3autochess",
        "activityType": "AUTOCHESS",
        "name": "规程",
        "mode": "ACTIVITY_SEASON",
        "equipIconMap": {
            "盟约之币": "幸运硬币",
            "奥术法阵": "口袋法阵",
            "骑士储蓄罐": "竞技投币机",
        },
    },
    2: {
        "seasonCode": "act1autochess",
        "name": "盟约 (Alliance)",
        "mode": "ACTIVITY_SEASON_ARC",
        "archiveFile": "alliance_1st.json",
        "equipIconMap": {
            # "数据中的名称": "Wiki图片中的名称",
        },
    },
    3: {
        "seasonCode": "act2autochess",
        "name": "盟约 下半 (存档)",
        "mode": "ACTIVITY_SEASON_ARC",
        "archiveFile": "alliance_2nd.json",
        "equipIconMap": {
            "盟约之币": "幸运硬币",
            "奥术法阵": "口袋法阵",
            "骑士储蓄罐": "竞技投币机",
        },
    },
}

# ── 工具函数 ──────────────────────────────────────────────────────────────────

def fetch_json(url: str, sources: Optional[list[dict]] = None) -> dict:
    print(f"  正在获取: {url}")
    req = urllib.request.Request(url, headers={"User-Agent": "SPDatabase-Scraper/1.0"})
    with urllib.request.urlopen(req, timeout=30) as resp:
        raw = resp.read()
        data = json.loads(raw.decode("utf-8"))
        if sources is not None:
            sources.append({
                "url": url,
                "fetchedAt": datetime.now(timezone.utc).isoformat(),
                "lastModified": resp.headers.get("Last-Modified"),
                "etag": resp.headers.get("ETag"),
                "sha256": hashlib.sha256(raw).hexdigest(),
            })
        return data


def active_version(versions: dict, activity_id: str, timestamp: float) -> str:
    matches = [key for key, info in versions.items()
               if info["activityId"] == activity_id and info["startTime"] <= int(timestamp) <= info["endTime"]]
    if len(matches) != 1:
        raise ValueError(f"{activity_id} 在 {timestamp} 没有唯一生效的版本：{matches}；已停止更新。")
    return matches[0]


def strip_rich_text(text: str) -> str:
    """Remove styling/link wrappers while preserving gameplay labels like <获得时>."""
    return re.sub(r'<[@$][^>]*>|</>', '', text)


def format_description(
    text: str,
    static_text: Optional[str] = None,
    runtime_values: Optional[dict[str, str]] = None,
) -> str:
    """Use upstream static descriptions instead of pretending to know live counters."""
    result = strip_rich_text(text)
    placeholder = r'\{[^{}]+\}'
    if re.search(placeholder, result) and static_text:
        static_result = strip_rich_text(static_text)
        if not re.search(placeholder, static_result):
            return static_result

    def replace(match: re.Match) -> str:
        key = match.group()[1:-1]
        if runtime_values is None or key not in runtime_values:
            raise ValueError(f"说明中存在未解析的占位符 {match.group()}: {text}")
        return runtime_values[key]

    # Stop before writing either data file if a new upstream format needs support.
    return re.sub(placeholder, replace, result)


def format_equipment_description(effect: dict, buffs: list[dict]) -> str:
    runtime_values = {}
    if any(buff.get("key") == "equip_destory_gain_coin" for buff in buffs):
        # This balance accrues during a match; zero is only the initial value.
        # Preserve the growth rule in effectDesc, without fabricating a current balance.
        runtime_values["showtag_value_1"] = "累计的"
    return format_description(effect.get("effectDesc", ""), runtime_values=runtime_values)


def get_prts_media_url(filename: str) -> str:
    """构造 PRTS Media Wiki 图片 URL（MD5 路径）"""
    md5 = hashlib.md5(filename.encode("utf-8")).hexdigest()
    encoded = urllib.parse.quote(filename)
    return f"{MEDIA_ENDPOINT}/{md5[0]}/{md5[:2]}/{encoded}"


def download_image(url: str, save_path: Path) -> bool:
    """下载图片到本地，已存在则跳过。返回是否新下载。"""
    # if save_path.exists():
    #     return False
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "SPDatabase-Scraper/1.0"})
        with urllib.request.urlopen(req, timeout=15) as resp:
            save_path.write_bytes(resp.read())
        return True
    except Exception as e:
        print(f"    [FAIL] {save_path.name}: {e}")
        return False


# ── 干员处理 ──────────────────────────────────────────────────────────────────

def build_traits(chess_entry: dict, garrison_dict: dict) -> list[dict]:
    """从棋子条目构建特质列表（只保留第一条）"""
    for gar_id in chess_entry.get("garrisonIds", []):
        gar = garrison_dict.get(gar_id)
        if gar:
            return [{
                "traitType": gar["eventTypeDesc"],
                "traitDescription": format_description(gar["garrisonDesc"], chess_entry.get("desc")),
            }]
    return []


def classify_bonds(chess_entry: dict, bond_info_dict: dict) -> tuple[list[str], list[str]]:
    """分类盟约为核心盟约列表和附加盟约列表"""
    core_covenants = []
    additional_covenants = []

    for bond_id in chess_entry.get("bondIds", []):
        bond = bond_info_dict.get(bond_id)
        if not bond:
            continue
        bond_name = bond["name"]
        bond_type = bond["bondType"]

        if bond_type == "SEASON":
            core_covenants.append(bond_name)
        elif bond_type == "REGULAR" and bond_name not in BOND_BAN:
            additional_covenants.append(bond_name)

    return core_covenants, additional_covenants


def get_strategy_units(season_data: dict) -> tuple[set[str], dict[str, str]]:
    granted_chess_ids: set[str] = set()
    map_units: dict[str, str] = {}
    effects = season_data.get("effectBuffInfoDataDict") or {}
    for band in (season_data.get("bandDataListDict") or {}).values():
        for buff in effects.get(band.get("effectId"), []):
            blackboard = buff.get("blackboard") or []
            if buff["key"] == "preparation_start_gain_chess_from_round":
                values = {entry["key"]: entry.get("valueStr") for entry in blackboard}
                if values.get("type") == "char" and values.get("chess"):
                    granted_chess_ids.add(values["chess"])
            elif buff["key"] == "auto_chess_change_map":
                description = strip_rich_text(band["bandDesc"]).partition("】")[2]
                description = description.replace("\\n", "\n").strip()
                for entry in blackboard:
                    char_id, marker, _ = entry["key"].partition("#")
                    if marker and char_id.startswith("char_") and entry["value"] > 0:
                        map_units.setdefault(char_id, description)
    return granted_chess_ids, map_units


def process_operators(
    char_table: dict,
    season_data: dict,
    bond_info_dict: dict,
) -> list[dict]:
    """处理干员数据，返回匹配 C# 模型的列表"""
    char_chess_dict = season_data["charChessDataDict"]
    char_shop_dict = season_data["charShopChessDatas"]
    garrison_dict = season_data["garrisonDataDict"]
    granted_chess_ids, map_units = get_strategy_units(season_data)

    operators = []

    for chess_id, chess in char_chess_dict.items():
        # 只处理有升级路径的非 diy 棋子（即基础版本）
        if "diy" in chess_id or not chess.get("upgradeChessId"):
            continue

        shop_entry = char_shop_dict.get(chess_id)
        if not shop_entry:
            continue
        strategy_only = shop_entry["isHidden"]
        if strategy_only and chess_id not in granted_chess_ids:
            continue

        char_id = shop_entry["charId"]
        tier = shop_entry["chessLevel"]

        # 获取干员名称
        if char_id in SP_CHAR_REDIRECT:
            name = SP_CHAR_REDIRECT[char_id]
        else:
            char_raw = char_table.get(char_id, {})
            name = char_raw.get("name", char_id)

        # 盟约分类
        core_covenants, additional_covenants = classify_bonds(chess, bond_info_dict)

        # 普通版本特质
        normal_traits = build_traits(chess, garrison_dict)

        # 精锐版本特质
        upgrade_id = chess["upgradeChessId"]
        upgrade_chess = char_chess_dict.get(upgrade_id)
        elite_traits = build_traits(upgrade_chess, garrison_dict) if upgrade_chess else []

        operator = {
            "name": name,
            "iconPath": f"icons/operators/{name}.png",
            "_charId": char_id,
            "tier": tier,
            "coreCovenants": core_covenants,
            "additionalCovenants": additional_covenants,
            "normal": {
                "traits": normal_traits,
            },
            "elite": {
                "traits": elite_traits,
            },
        }
        if strategy_only:
            operator["strategyOnly"] = True
            if chess.get("equipSlotNum") == 4:
                operator["equipmentSlotCount"] = 4
        operators.append(operator)

    exported_char_ids = {op["_charId"] for op in operators}
    for char_id, description in map_units.items():
        if char_id in exported_char_ids or char_id not in char_table:
            continue
        name = char_table[char_id]["name"]
        operators.append({
            "name": name,
            "iconPath": f"icons/operators/{name}.png",
            "_charId": char_id,
            "tier": 0,
            "strategyOnly": True,
            "coreCovenants": [],
            "additionalCovenants": [],
            "normal": {"traits": [{"traitType": "开局策略", "traitDescription": description}]},
            "elite": {"traits": []},
        })

    return operators


def process_self_selected_operators(char_table: dict, season_data: dict, bond_info_dict: dict) -> list[dict]:
    """Resolve the season's custom-slot candidates from character powers."""
    rarities = set((season_data.get("diyChessDict") or {}).values())
    if not rarities:
        return []

    fixed_ids = {entry["charId"] for entry in season_data["charShopChessDatas"].values()}
    constants = season_data["constData"]
    system_ids = set(constants.get("systemCustomChar") or [])
    power_bonds = [
        (bond_id, set(bond_info_dict[bond_id]["powerIdList"] or []))
        for bond_id in season_data["bondInfoDict"]
        if bond_info_dict[bond_id]["bondType"] == "SEASON"
    ]
    operators = []
    for char_id, character in char_table.items():
        if char_id in fixed_ids:
            continue
        if char_id not in system_ids and (
            not char_id.startswith("char_") or character["rarity"] not in rarities
            or character["isNotObtainable"]
        ):
            continue

        powers = {
            power for affiliation in [character.get("mainPower") or {}, *(character.get("subPower") or [])]
            for power in affiliation.values() if power
        }
        bond_ids = [bond_id for bond_id, ids in power_bonds if not powers.isdisjoint(ids)]
        core, additional = classify_bonds({"bondIds": bond_ids or [constants["fallbackBondId"]]}, bond_info_dict)
        name = SP_CHAR_REDIRECT.get(char_id, character["name"])
        operators.append({
            "name": name,
            "iconPath": f"icons/operators/{name}.png",
            "_charId": char_id,
            "tier": 0,
            "selfSelected": True,
            "coreCovenants": core,
            "additionalCovenants": additional,
        })
    return sorted(operators, key=lambda op: op["name"])


# ── 装备处理 ──────────────────────────────────────────────────────────────────

def covenant_icon_sources(season_data: dict, bond_info_dict: dict) -> dict[str, str]:
    """Resolve the same original PNGs used by SPDatabase, scoped to the active season."""
    return {
        bond_info_dict[key]["name"]: get_prts_media_url(
            f"卫戍协议：盟约_{bond_info_dict[key]['icon']}.png"
        )
        for key in season_data["bondInfoDict"]
        if key in bond_info_dict and bond_info_dict[key].get("icon")
    }


def process_covenants(season_data: dict, bond_info_dict: dict) -> dict:
    """Include all season covenants, including those without a fixed operator roster."""
    season_bonds = season_data["bondInfoDict"]

    def pool(bond_ids):
        bonds = [bond_info_dict[key] for key in bond_ids if key in season_bonds]
        return {
            "coreCovenants": [b["name"] for b in bonds if b["bondType"] == "SEASON"],
            "additionalCovenants": [b["name"] for b in bonds if b["bondType"] == "REGULAR"],
        }

    catalog = pool(season_bonds)
    activation_rules = {}
    buffs_by_effect = season_data.get("effectBuffInfoDataDict") or {}
    for bond_id, bond in season_bonds.items():
        minimum = bond.get("activeCount")
        template = bond.get("activeConditionTemplate")
        if not minimum or template not in (
            "count_threshold_upward", "count_threshold_downward", "count_threshold_upward_golden",
        ):
            continue
        rule = {"minimumCount": minimum}
        if template == "count_threshold_downward":
            rule["maximumCount"] = int(bond["activeParamList"][1]) - 1
        if template == "count_threshold_upward_golden":
            rule["requiresElite"] = True
        for buff in buffs_by_effect.get(bond.get("effectId"), []):
            if buff["key"] == "other_bond_add_trigger_cnt":
                for entry in buff["blackboard"]:
                    if entry["key"] == "count":
                        rule["coreActivationBonus"] = int(entry["value"])
        activation_rules[bond_info_dict[bond_id]["name"]] = rule
    if activation_rules:
        catalog["activationRules"] = activation_rules

    equipment_chess = season_data.get("trapChessDataDict") or {}
    equipment_effects = season_data.get("effectInfoDataDict") or {}
    activators = []
    job_change_equipment = {}
    for item_id, shop in (season_data.get("trapShopChessDatas") or {}).items():
        if shop.get("itemType") != "EQUIP":
            continue
        item = equipment_chess.get(item_id, {})
        name = equipment_effects.get(item.get("effectId"), {}).get("effectName")
        if not name:
            continue
        if item.get("canGiveBond"):
            activators.append(name)
        bond_id = item.get("giveBondId")
        if bond_id in season_bonds:
            job_change_equipment[name] = bond_info_dict[bond_id]["name"]
    if activators:
        catalog["jobChangeActivators"] = activators
        catalog["jobChangeEquipment"] = job_change_equipment

    # 极速模拟 also presents a core-group choice when GROUP_SINGLE is absent.
    mode_pools = {
        mode["name"]: {
            **pool(mode["activeBondIdList"]),
            **({"selectCoreGroup": True} if (
                "GROUP_SINGLE" in mode.get("groupList", []) or mode["name"] == "极速模拟"
            ) else {}),
        }
        for mode in season_data.get("modeDataDict", {}).values()
        if mode.get("activeBondIdList")
    }
    if mode_pools:
        catalog["modePools"] = mode_pools
    return catalog

def garrison_chess_names(season_data: dict, operator_names: dict) -> dict:
    names = {}
    for chess_id, entry in season_data["charShopChessDatas"].items():
        name = operator_names.get(entry.get("charId"))
        if name:
            names[chess_id] = name
            if golden := entry.get("goldenChessId"):
                names[golden] = f"{name}（精锐）"
    for chess_id, item in season_data["trapChessDataDict"].items():
        effect = season_data["effectInfoDataDict"].get(item.get("effectId"), {})
        if name := effect.get("effectName"):
            names[chess_id] = name
    return dict(sorted(names.items()))


def process_equipment(season_data: dict) -> list[dict]:
    """处理装备数据，返回匹配 C# 模型的列表"""
    trap_chess_dict = season_data["trapChessDataDict"]
    trap_shop_dict = season_data["trapShopChessDatas"]
    effect_info_dict = season_data["effectInfoDataDict"]
    effect_buff_dict = season_data.get("effectBuffInfoDataDict", {})

    equipment_by_id = {}

    for item_id, shop_entry in trap_shop_dict.items():
        if shop_entry.get("itemType") != "EQUIP":
            continue

        tier = shop_entry["itemLevel"]
        golden_item_id = shop_entry.get("goldenItemId")

        # 普通版本
        normal_chess = trap_chess_dict.get(item_id)
        if not normal_chess:
            continue

        normal_effect_id = normal_chess.get("effectId")
        normal_effect = effect_info_dict.get(normal_effect_id, {}) if normal_effect_id else {}
        name = normal_effect.get("effectName", item_id)
        normal_desc = format_equipment_description(normal_effect, effect_buff_dict.get(normal_effect_id, []))

        # 精锐（金色）版本
        elite_desc = ""
        if golden_item_id:
            golden_chess = trap_chess_dict.get(golden_item_id)
            if golden_chess:
                golden_effect_id = golden_chess.get("effectId")
                golden_effect = effect_info_dict.get(golden_effect_id, {}) if golden_effect_id else {}
                elite_desc = format_equipment_description(golden_effect, effect_buff_dict.get(golden_effect_id, []))

        equipment_by_id[item_id] = {
            "name": name,
            "iconPath": f"icons/equipment/{name}.png",
            "tier": tier,
            "normal": {
                "effectDescription": normal_desc,
            },
            "elite": {
                "effectDescription": elite_desc,
            },
        }
    recipes_by_result = {}
    for item_id, equip in equipment_by_id.items():
        chess = trap_chess_dict[item_id]
        partner_id = chess.get("fuseWith")
        result_id = chess.get("fuseResult")
        if not chess.get("canFuse") or partner_id not in equipment_by_id or result_id not in equipment_by_id:
            continue
        partner = equipment_by_id[partner_id]
        # Both ingredients can point to the same result. Keep one formula for the pair.
        pair = tuple(sorted((item_id, partner_id)))
        recipes_by_result.setdefault(result_id, {}).setdefault(pair, f"{equip['name']} + {partner['name']}")

    for result_id, recipes in recipes_by_result.items():
        equipment_by_id[result_id]["fusionFormula"] = "\n".join(recipes.values())

    return list(equipment_by_id.values())


def process_strategies(season_data: dict, band_info: dict) -> list[dict]:
    strategies = []
    for band_id, band in sorted(season_data["bandDataListDict"].items(), key=lambda item: item[1]["sortId"]):
        title, separator, description = strip_rich_text(band["bandDesc"]).strip().partition("】")
        if not separator or not title.startswith("【"):
            raise ValueError(f"无法读取策略名称: {band_id}")
        sponsor = band_info[band_id]["bandName"]
        strategies.append({
            "name": title[1:].strip(),
            "sponsor": sponsor,
            "description": description.replace("\\n", "\n").strip(),
            "iconPath": f"icons/strategies/{band_id}.png",
        })
    return strategies


def strategy_icon_url(sponsor: str) -> str:
    original = get_prts_media_url(f"卫戍协议：盟约_策略发起人_{sponsor}.png")
    path = original.removeprefix(MEDIA_ENDPOINT + "/")
    return f"{MEDIA_ENDPOINT}/thumb/{path}/90px-{path.rsplit('/', 1)[-1]}"


# ── 图片后处理 ────────────────────────────────────────────────────────────────

def apply_white_background(img: "_PilImage.Image") -> "_PilImage.Image":
    """将透明背景合成为白色，返回完全不透明的 RGBA 图像。"""
    img = img.convert("RGBA")
    white_bg = _PilImage.new("RGBA", img.size, (255, 255, 255, 255))
    return _PilImage.alpha_composite(white_bg, img)


def apply_white_background_to_dir(skin_dir: Path) -> None:
    """对 skin_dir 目录内所有 PNG 文件原地应用白色背景。"""
    if not _PIL_AVAILABLE:
        print("  [ERROR] 需要 Pillow 库：pip install Pillow")
        return

    pngs = list(skin_dir.glob("*.png"))
    if not pngs:
        print(f"  [WARN] 目录中无 PNG 文件: {skin_dir}")
        return

    for path in pngs:
        img = _PilImage.open(path)
        img = apply_white_background(img)
        img.save(path)

    print(f"  白色背景已应用: {len(pngs)} 张图片 ({skin_dir})")


# ── 皮肤头像处理 ──────────────────────────────────────────────────────────────

def process_skin_avatars(
    operators: list[dict],
    skin_table: dict,
    data_dir: Path,
) -> dict[str, str]:
    """为干员池中的干员下载所有皮肤头像，返回 {filename: operator_name} 映射。

    跳过 BAN_SCREEN_EXCLUDE 中的特殊干员（预备干员/卫戍协议棋子）。
    """
    char_skins: dict = skin_table.get("charSkins", {})

    char_id_to_name: dict[str, str] = {}
    for op in operators:
        if op.get("strategyOnly"):
            continue
        name = op["name"]
        if any(name.startswith(p) for p in BAN_SCREEN_EXCLUDE_PREFIXES):
            continue
        if any(name.endswith(s) for s in BAN_SCREEN_EXCLUDE_SUFFIXES):
            continue
        char_id = op.get("_charId", "")
        if char_id:
            char_id_to_name[char_id] = name

    skin_dir = data_dir / "icons" / "skin_avatars"
    skin_dir.mkdir(parents=True, exist_ok=True)

    avatar_map: dict[str, str] = {}
    dl_new, dl_skip, dl_fail = 0, 0, 0

    for skin_id, skin in char_skins.items():
        char_id = skin.get("charId", "")
        if char_id not in char_id_to_name:
            continue

        avatar_id = skin.get("avatarId", "")
        if not avatar_id:
            continue

        op_name = char_id_to_name[char_id]
        filename = f"{avatar_id}.png"
        safe_filename = filename.replace("#", "_")

        avatar_map[safe_filename] = op_name

        url_avatar = urllib.parse.quote(avatar_id, safe="")
        url = f"{TORAPPU_ENDPOINT}/assets/char_avatar/{url_avatar}.png"
        save_path = skin_dir / safe_filename

        result = download_image(url, save_path)
        if result:
            dl_new += 1
            if _PIL_AVAILABLE:
                img = _PilImage.open(save_path)
                img = apply_white_background(img)
                img.save(save_path)
        elif save_path.exists():
            dl_skip += 1
        else:
            dl_fail += 1

    print(f"  皮肤头像: {dl_new} 新下载, {dl_skip} 已存在, {dl_fail} 失败")
    print(f"  映射条目: {len(avatar_map)} (覆盖 {len(char_id_to_name)} 名干员)")

    return avatar_map


# ── 主流程 ────────────────────────────────────────────────────────────────────

def main():
    parser = argparse.ArgumentParser(description="SPDatabase 数据抓取工具")
    parser.add_argument(
        "--season",
        type=int,
        default=1,
        choices=SP_SEASONS.keys(),
        help="赛季编号 (默认: 1 = 最新赛季)",
    )
    parser.add_argument("--skip-icons", action="store_true", help="跳过图标下载")
    parser.add_argument("--download-skins", action="store_true", help="下载皮肤头像并生成映射文件")
    parser.add_argument("--apply-mask", action="store_true",
                        help="对 skin_avatars/ 目录内所有现有 PNG 原地补白色背景（需要 Pillow）")
    args = parser.parse_args()

    # --apply-mask 是独立操作，不需要拉取网络数据
    if args.apply_mask:
        data_dir = Path(__file__).parent
        print("=== 皮肤头像后处理 ===")
        apply_white_background_to_dir(data_dir / "icons" / "skin_avatars")
        return

    season_no = args.season
    season_cfg = SP_SEASONS[season_no]
    season_code = season_cfg["seasonCode"]
    data_dir = Path(__file__).parent
    sources: list[dict] = []

    print(f"=== SPDatabase 数据抓取工具 ===")
    print(f"赛季: {season_cfg['name']} (season {season_no})\n")

    # 1. 获取干员名称表
    print("[1/2] 获取干员数据 (character_table.json)...")
    char_table = fetch_json(
        f"{TORAPPU_ENDPOINT}/gamedata/latest/excel/character_table.json", sources
    )
    print(f"      共 {len(char_table)} 名干员\n")

    # 2. 获取活动/存档数据
    if season_cfg["mode"] == "ACTIVITY_SEASON_ARC":
        archive_file = season_cfg["archiveFile"]
        print(f"[2/2] 获取存档数据 ({archive_file})...")
        act_data = fetch_json(f"{ARCHIVE_ENDPOINT}/archive/{archive_file}", sources)
    else:
        print("[2/2] 获取活动数据 (activity_table.json)...")
        act_data = fetch_json(
            f"{TORAPPU_ENDPOINT}/gamedata/latest/excel/activity_table.json", sources
        )

    print()

    # 3. 定位赛季数据和全局盟约信息
    bond_info_dict = act_data["autoChessData"]["bondInfoDict"]
    activity_type = season_cfg.get("activityType", "AUTOCHESS_SEASON")
    season_data = act_data["activity"][activity_type][season_code]
    version_code = None
    season_name = season_cfg["name"]
    if season_cfg["mode"] == "ACTIVITY_SEASON":
        version_code = active_version(act_data["autoChessData"]["versionInfoDict"], season_code,
                                      datetime.now(timezone.utc).timestamp())
        season_data = season_data[version_code]
        season_name = f"{season_name} ({version_code})"
        print(f"当前生效版本: {version_code}")

    # 4. 处理干员
    print("处理干员数据...")
    operators = process_operators(char_table, season_data, bond_info_dict)
    # Deduplicate by name (keep first occurrence)
    seen_names: set[str] = set()
    unique_operators = []
    for op in operators:
        if op["name"] not in seen_names:
            seen_names.add(op["name"])
            unique_operators.append(op)
    if len(unique_operators) < len(operators):
        print(f"  重复干员 (已去重): {len(operators) - len(unique_operators)}")
    operators = unique_operators
    print(f"  干员数: {len(operators)}")
    self_selected = [op for op in process_self_selected_operators(char_table, season_data, bond_info_dict)
                     if op["name"] not in seen_names]
    print(f"  自选干员数: {len(self_selected)}")

    # 5. 处理装备
    print("处理装备数据...")
    equipment = process_equipment(season_data)
    covenants = process_covenants(season_data, bond_info_dict)
    strategies = process_strategies(season_data, act_data["autoChessData"]["bandDataDict"])
    print(f"  装备数: {len(equipment)}")
    print(f"  开局策略数: {len(strategies)}")
    if not operators or not equipment or not strategies:
        raise ValueError("上游干员、装备或策略数据为空，停止更新以保留已有数据。")

    battle_names = {key: SP_CHAR_REDIRECT.get(key, value["name"])
                    for key, value in sorted(char_table.items()) if key.startswith("char_")}

    # 6. 下载图标
    if not args.skip_icons:
        op_icon_dir = data_dir / "icons" / "operators"
        eq_icon_dir = data_dir / "icons" / "equipment"
        op_icon_dir.mkdir(parents=True, exist_ok=True)
        eq_icon_dir.mkdir(parents=True, exist_ok=True)

        print("下载干员图标...")
        dl_new, dl_skip, dl_fail = 0, 0, 0
        for op in [*operators, *self_selected]:
            char_id = op.get("_charId", "")
            if not char_id:
                dl_fail += 1
                continue
            url = f"{TORAPPU_ENDPOINT}/assets/char_avatar/{char_id}.png"
            save_path = op_icon_dir / f"{op['name']}.png"
            result = download_image(url, save_path)
            if result:
                dl_new += 1
            elif save_path.exists():
                dl_skip += 1
            else:
                dl_fail += 1
        print(f"  干员图标: {dl_new} 新下载, {dl_skip} 已存在, {dl_fail} 失败")

        # 战斗统计也会显示不在本赛季商店和自选目录中的干员。
        for char_id, name in battle_names.items():
            path = op_icon_dir / f"{name}.png"
            if not path.exists():
                download_image(f"{TORAPPU_ENDPOINT}/assets/char_avatar/{char_id}.png", path)

        print("下载装备图标...")
        dl_new, dl_skip, dl_fail = 0, 0, 0
        equip_icon_map = season_cfg.get("equipIconMap", {})
        for eq in equipment:
            icon_name = equip_icon_map.get(eq["name"], eq["name"])
            filename = f"卫戍协议_道具_{icon_name}.png"
            url = get_prts_media_url(filename)
            save_path = eq_icon_dir / f"{eq['name']}.png"
            result = download_image(url, save_path)
            if result:
                dl_new += 1
            elif save_path.exists():
                dl_skip += 1
            else:
                dl_fail += 1
        print(f"  装备图标: {dl_new} 新下载, {dl_skip} 已存在, {dl_fail} 失败")
        covenant_icon_dir = data_dir / "icons" / "covenants"
        covenant_icon_dir.mkdir(parents=True, exist_ok=True)
        print("下载盟约图标...")
        for name, url in covenant_icon_sources(season_data, bond_info_dict).items():
            download_image(url, covenant_icon_dir / f"{name}.png")
        print("下载策略头像...")
        (data_dir / "icons" / "strategies").mkdir(parents=True, exist_ok=True)
        for strategy in strategies:
            download_image(strategy_icon_url(strategy["sponsor"]), data_dir / strategy["iconPath"])
    else:
        print("跳过图标下载 (--skip-icons)")

    # 7. 下载皮肤头像并生成映射
    if args.download_skins:
        print("\n获取皮肤数据 (skin_table.json)...")
        skin_table = fetch_json(
            f"{TORAPPU_ENDPOINT}/gamedata/latest/excel/skin_table.json", sources
        )
        print("下载皮肤头像...")
        avatar_map = process_skin_avatars(operators, skin_table, data_dir)

        avatar_map_path = data_dir / "skin_avatar_map.json"
        with open(avatar_map_path, "w", encoding="utf-8") as f:
            json.dump(avatar_map, f, ensure_ascii=False, indent=2)
        print(f"  映射已保存: {avatar_map_path.name} ({avatar_map_path.stat().st_size / 1024:.1f} KB)")

    with open(data_dir / "garrison_chess_names.json", "w", encoding="utf-8") as f:
        json.dump({season_code: garrison_chess_names(season_data, battle_names)}, f, ensure_ascii=False, indent=2)
        f.write("\n")
    with open(data_dir / "battle_operator_names.json", "w", encoding="utf-8") as f:
        json.dump(battle_names, f, ensure_ascii=False, indent=2)
        f.write("\n")

    # 清理临时字段
    for op in [*operators, *self_selected]:
        op.pop("_charId", None)

    # 8. 输出 JSON
    operators_path = data_dir / "operators.json"
    equipment_path = data_dir / "equipment.json"

    with open(operators_path, "w", encoding="utf-8") as f:
        json.dump({"operators": operators}, f, ensure_ascii=False, indent=2)

    with open(data_dir / "self-selected-operators.json", "w", encoding="utf-8") as f:
        json.dump({"operators": self_selected}, f, ensure_ascii=False, indent=2)

    with open(equipment_path, "w", encoding="utf-8") as f:
        json.dump(
            {
                "manualJobChangeEquipments": MANUAL_JOB_CHANGE_EQUIPMENTS,
                "equipment": equipment,
            },
            f,
            ensure_ascii=False,
            indent=2,
        )

    metadata_path = data_dir / "source_metadata.json"
    with open(data_dir / "covenants.json", "w", encoding="utf-8") as f:
        json.dump(covenants, f, ensure_ascii=False, indent=2)

    with open(data_dir / "strategies.json", "w", encoding="utf-8") as f:
        json.dump({"strategies": strategies}, f, ensure_ascii=False, indent=2)

    with open(metadata_path, "w", encoding="utf-8") as f:
        json.dump({
            "season": season_name,
            "seasonCode": season_code,
            "versionCode": version_code,
            "operatorCount": len(operators),
            "equipmentCount": len(equipment),
            "strategyCount": len(strategies),
            "sources": sources,
        }, f, ensure_ascii=False, indent=2)

    print(f"\n完成！")
    print(f"  {operators_path.resolve()} ({operators_path.stat().st_size / 1024:.1f} KB)")
    print(f"  {equipment_path.resolve()} ({equipment_path.stat().st_size / 1024:.1f} KB)")
    print(f"\n概要: {len(operators)} 名干员, {len(equipment)} 件装备, {len(strategies)} 项开局策略")


if __name__ == "__main__":
    main()
