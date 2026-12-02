"""Render the shipped boss patrol waypoints from the pinned CN level cache.

python scripts/quick_chat/refresh_enemies.py
python scripts/export_boss_waypoints.py [same cache directory]
Only patrol stops are drawn. The path between them depends on the battlefield.
"""
import argparse
import json
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont
from quick_chat.refresh_enemies import REV, SEASON, VERSION

ROOT = Path(__file__).resolve().parents[1]
# Spawn routes, not the similar patrols assigned to minions in the hidden gunner level.
LEVELS = {"h07_02": "enemy_9017_achunt", "h07_10": "enemy_9037_aceel", "h07_11": "enemy_2124_dyjsfg",
          "h08_02": "enemy_9017_achunt_2", "h08_06": "enemy_9037_aceel_2"}
COLORS = {"tile_floor": "#66747e", "tile_wall": "#526270", "tile_road": "#485761",
          "tile_end": "#3675ab", "tile_telout": "#886546", "tile_telin": "#886546",
          "tile_fence_bound": "#333e48", "tile_forbidden": "#202830"}


def read(path):
    return json.loads(path.read_bytes())


def xy(pos):
    return pos["col"], pos["row"]


def stops(route):
    return tuple(xy(step["position"]) for step in route["checkpoints"] or [] if step["type"] == "PATROL_MOVE")


def common_routes(path):
    pairs = set()
    for level, enemy in LEVELS.items():
        for solo in (False, True):
            data = read(path / f"level_{SEASON}_{level}{'_s' if solo else ''}.json")
            indices = {a["routeIndex"] for wave in data["waves"] for fragment in wave["fragments"]
                       for a in fragment["actions"] if a["actionType"] == "SPAWN" and a["key"] == enemy}
            if len(indices) != 1:
                raise ValueError(f"Ambiguous boss spawn: {level}")
            left = data["routes"][indices.pop()]
            right = [r for r in data["extraRoutes"] or [] if stops(r)]
            if len(stops(left)) != 2 or (not solo and (len(right) != 1 or len(stops(right[0])) != 2)):
                raise ValueError(f"Patrol changed: {level}")
            pair = (xy(left["endPosition"]), stops(left))
            if not solo:
                pairs.add((pair, (xy(right[0]["endPosition"]), stops(right[0]))))
            elif not any(p[0] == pair for p in pairs):
                raise ValueError(f"Solo route differs: {level}")
    if len(pairs) != 1:
        raise ValueError("Bosses no longer share a waypoint chart")
    return pairs.pop()


def render(data, routes):
    tiles = data["mapData"]["tiles"]
    rows = [[tiles[i]["tileKey"] for i in row] for row in reversed(data["mapData"]["map"])]
    exits = sorted((x, y) for y, row in enumerate(rows) for x, tile in enumerate(row) if tile == "tile_end")
    if len(exits) != 2:
        raise ValueError("Expected a pair of battlefield exits")
    offsets = {(x - end[0], y - end[1]) for (x, y), (end, _) in zip(exits, routes)}
    if len(offsets) != 1:
        raise ValueError("Battlefield does not align with the wave template")
    dx, dy = offsets.pop()
    # Five combat rows starting at the exit lane (exclude the bench and the remote staging area).
    bottom = exits[0][1]
    cell = 52
    img = Image.new("RGB", (len(rows[bottom]) * cell, 5 * cell), "#202830")
    pen = ImageDraw.Draw(img)
    for y in range(bottom, bottom + 5):
        for x, tile in enumerate(rows[y]):
            left, top = x * cell, (bottom + 4 - y) * cell
            pen.rectangle((left+1, top+1, left+cell-2, top+cell-2), fill=COLORS.get(tile, "#57685e"))
            if tile == "tile_end":
                pen.regular_polygon(((left+cell//2, top+cell//2), 12), 3, fill="#bce4ff")
    font = ImageFont.load_default(size=23)
    for (side, color), (_, points) in zip([("L", "#68d5e7"), ("R", "#ffbc72")], routes):
        for n, (x, y) in enumerate(points, 1):
            col, row = x+dx, y+dy
            if not (0 <= col < len(rows[bottom]) and bottom <= row < bottom + 5):
                raise ValueError("Waypoint outside chart")
            cx, cy = (col+.5)*cell, (bottom+4-row+.5)*cell
            pen.ellipse((cx-22, cy-22, cx+22, cy+22), fill="#17212a", outline=color, width=4)
            pen.text((cx, cy), f"{side}{n}", font=font, anchor="mm", fill=color)
    return img


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cache", nargs="?", type=Path, default=ROOT / "artifacts" / f"quick-chat-{REV}")
    cache = parser.parse_args().cache
    meta = read(ROOT / "data/source_metadata.json")
    if (meta["seasonCode"], meta["versionCode"]) != (SEASON, VERSION):
        raise ValueError("Refresh the pinned level cache for this catalog first")
    season = read(cache / "activity_table.json")["activity"]["AUTOCHESS"][SEASON][VERSION]
    root = cache / SEASON
    routes = common_routes(root)
    out = ROOT / "data/boss-routes"
    out.mkdir(parents=True, exist_ok=True)
    for stage in season["stageDatasDict"]:
        field = stage.removeprefix(SEASON + "_m")
        level, = root.rglob(f"level_{stage}_sub_03.json")
        render(read(level), routes).save(out / f"{field}-waypoints.png")


if __name__ == "__main__":
    main()
