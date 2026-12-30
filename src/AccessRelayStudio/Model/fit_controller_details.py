"""Seat the center button and shape the rear paddles against the exported shell.

Run this last, on XboxOne.glb and EliteSeries2Articulated.glb. It reads the
finished GLB, measures the shell and replaces only those meshes, so it needs
Python's standard library and no Blender. Use --check to measure without writing.
"""
from __future__ import annotations

import argparse
import json
import math
import struct
from pathlib import Path


BUTTON = "Unmarked center button"
BUTTON_CENTER = (0.0, .4868)
BUTTON_RADIUS = .0735
BUTTON_CROWN = .004  # Height of the dome above the surrounding shell.
PADDLES = ("SmallRight", "SmallLeft", "LargeRight", "LargeLeft")
PRESS_TRAVEL = .017  # Keep in step with the paddle press in Viewer/viewer.js.
CLEARANCE = .024  # Resting gap. It must stay larger than PRESS_TRAVEL.
CELL = .004
STATIONS = 72
SECTION = 32

# Paths on the controller's right half, from the socket near the middle to the
# tip, as (across, up, half width). The left paddles mirror them.
SHAPES = {
    "Small": {"thickness": .013, "twist": .45, "path": [
        (.236, -.022, .040), (.290, -.022, .040), (.345, -.022, .040), (.395, -.027, .042),
        (.440, -.037, .045), (.482, -.052, .046)]},
    "Large": {"thickness": .013, "twist": .75, "path": [
        (.236, -.120, .038), (.290, -.120, .038), (.340, -.126, .038), (.385, -.150, .037),
        (.417, -.195, .036), (.438, -.250, .034), (.455, -.305, .032), (.470, -.362, .030)]},
}


def add(a, b, scale=1.0):
    return tuple(x + y * scale for x, y in zip(a, b))


def dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def cross(a, b):
    return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])


def unit(v):
    length = math.sqrt(dot(v, v))
    return tuple(x / length for x in v) if length > 1e-12 else (0.0, 0.0, 1.0)


class Glb:
    def __init__(self, path):
        data = path.read_bytes()
        magic, version, _ = struct.unpack_from("<4s2I", data)
        if magic != b"glTF" or version != 2:
            raise ValueError(f"{path.name} is not a glTF 2.0 binary.")
        size, _ = struct.unpack_from("<I4s", data, 12)
        self.doc = json.loads(data[20:20 + size])
        self.binary = data[28 + size:]
        self.views = [self.binary[view.get("byteOffset", 0):view.get("byteOffset", 0) + view["byteLength"]]
                      for view in self.doc["bufferViews"]]
        self.nodes = {node["name"]: node for node in self.doc["nodes"]}

    def rows(self, index):
        accessor = self.doc["accessors"][index]
        width = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}[accessor["type"]]
        code, size = {5121: ("B", 1), 5123: ("H", 2), 5125: ("I", 4), 5126: ("f", 4)}[accessor["componentType"]]
        start = accessor.get("byteOffset", 0)
        data = self.views[accessor["bufferView"]][start:start + accessor["count"] * width * size]
        return list(struct.iter_unpack(f"<{width}{code}", data))

    def faces(self, node):
        """Yield a mesh node's triangles in scene space. Its parent adds only a translation."""
        parent = next((item for item in self.doc["nodes"]
                       if self.doc["nodes"].index(node) in item.get("children", ())), {})
        if "rotation" in parent or "scale" in parent or "rotation" in node or "scale" in node:
            raise ValueError(f"{node['name']} has an unexpected rotation or scale.")
        shift = add(parent.get("translation", (0, 0, 0)), node.get("translation", (0, 0, 0)))
        for primitive in self.doc["meshes"][node["mesh"]]["primitives"]:
            points = [add(point, shift) for point in self.rows(primitive["attributes"]["POSITION"])]
            order = [row[0] for row in self.rows(primitive["indices"])]
            for first in range(0, len(order), 3):
                yield tuple(points[index] for index in order[first:first + 3])

    def shell(self):
        """Every fixed part of the housing, without the controls and the center button."""
        controls = {child for node in self.doc["nodes"] if node.get("extras", {}).get("controlId")
                    for child in node.get("children", ())}
        for index, node in enumerate(self.doc["nodes"]):
            if "mesh" in node and index not in controls and node["name"] != BUTTON:
                yield from self.faces(node)

    def accessor(self, rows, kind, code, target):
        component = {"f": 5126, "H": 5123}[code]
        width = len(rows[0])
        self.views.append(b"".join(struct.pack(f"<{width}{code}", *row) for row in rows))
        self.doc["bufferViews"].append({"buffer": 0, "byteLength": len(self.views[-1]), "target": target})
        item = {"bufferView": len(self.views) - 1, "componentType": component, "count": len(rows), "type": kind}
        if kind == "VEC3":
            stored = list(struct.iter_unpack(f"<{width}{code}", self.views[-1]))
            item["min"] = [min(row[axis] for row in stored) for axis in range(width)]
            item["max"] = [max(row[axis] for row in stored) for axis in range(width)]
        self.doc["accessors"].append(item)
        return len(self.doc["accessors"]) - 1

    def replace(self, node, surfaces):
        """Swap a node's mesh for (vertices, triangles, material) surfaces with smooth normals."""
        primitives = []
        for vertices, triangles, material in surfaces:
            normals = [(0.0, 0.0, 0.0)] * len(vertices)
            for face in triangles:
                a, b, c = (vertices[index] for index in face)
                normal = cross(add(b, a, -1), add(c, a, -1))
                for index in face:
                    normals[index] = add(normals[index], normal)
            primitives.append({
                "attributes": {"POSITION": self.accessor(vertices, "VEC3", "f", 34962),
                               "NORMAL": self.accessor([unit(normal) for normal in normals], "VEC3", "f", 34962)},
                "indices": self.accessor([(index,) for face in triangles for index in face], "SCALAR", "H", 34963),
                "material": material})
        self.doc["meshes"][node["mesh"]] = {"name": node["name"], "primitives": primitives}

    def write(self, path):
        used = sorted({index for mesh in self.doc["meshes"] for primitive in mesh["primitives"]
                       for index in (*primitive["attributes"].values(), primitive["indices"])})
        renumber = {old: new for new, old in enumerate(used)}
        accessors, views, binary = [], [], bytearray()
        view_index = {}
        kept = [self.doc["accessors"][index]["bufferView"] for index in used]
        kept += [image["bufferView"] for image in self.doc.get("images", ()) if "bufferView" in image]
        for old in kept:
            if old in view_index:
                continue
            view_index[old] = len(views)
            binary.extend(b"\x00" * (-len(binary) % 4))
            views.append({**self.doc["bufferViews"][old], "byteOffset": len(binary)})
            binary.extend(self.views[old])
        for index in used:
            accessor = self.doc["accessors"][index]
            accessors.append({**accessor, "bufferView": view_index[accessor["bufferView"]]})
        for mesh in self.doc["meshes"]:
            for primitive in mesh["primitives"]:
                primitive["indices"] = renumber[primitive["indices"]]
                primitive["attributes"] = {key: renumber[value] for key, value in primitive["attributes"].items()}
        for image in self.doc.get("images", ()):
            if "bufferView" in image:
                image["bufferView"] = view_index[image["bufferView"]]
        binary.extend(b"\x00" * (-len(binary) % 4))
        self.doc.update(accessors=accessors, bufferViews=views, buffers=[{"byteLength": len(binary)}])
        text = json.dumps(self.doc, separators=(",", ":")).encode()
        text += b" " * (-len(text) % 4)
        path.write_bytes(struct.pack("<4s2I", b"glTF", 2, 28 + len(text) + len(binary))
                         + struct.pack("<I4s", len(text), b"JSON") + text
                         + struct.pack("<I4s", len(binary), b"BIN\x00") + bytes(binary))


class Relief:
    """How far the shell reaches toward one side of the controller, on a grid."""

    def __init__(self, triangles, left, bottom, right, top, facing):
        self.left, self.bottom, self.facing = left, bottom, facing
        self.columns = round((right - left) / CELL) + 1
        self.rows = round((top - bottom) / CELL) + 1
        self.cells = [-math.inf] * (self.columns * self.rows)
        for a, b, c in triangles:
            area = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])
            if abs(area) < 1e-12:
                continue
            first = max(0, math.ceil((min(a[0], b[0], c[0]) - left) / CELL))
            last = min(self.columns - 1, math.floor((max(a[0], b[0], c[0]) - left) / CELL))
            low = max(0, math.ceil((min(a[1], b[1], c[1]) - bottom) / CELL))
            high = min(self.rows - 1, math.floor((max(a[1], b[1], c[1]) - bottom) / CELL))
            for row in range(low, high + 1):
                y = bottom + row * CELL
                for column in range(first, last + 1):
                    x = left + column * CELL
                    v = ((x - a[0]) * (c[1] - a[1]) - (y - a[1]) * (c[0] - a[0])) / area
                    w = ((b[0] - a[0]) * (y - a[1]) - (b[1] - a[1]) * (x - a[0])) / area
                    if v < -1e-9 or w < -1e-9 or v + w > 1 + 1e-9:
                        continue
                    height = facing * (a[2] + v * (b[2] - a[2]) + w * (c[2] - a[2]))
                    index = row * self.columns + column
                    if height > self.cells[index]:
                        self.cells[index] = height

    def at(self, x, y):
        """The highest of the four surrounding samples, so a steep wall is never underestimated."""
        column, row = math.floor((x - self.left) / CELL), math.floor((y - self.bottom) / CELL)
        return max((self.cells[r * self.columns + c] for r in (row, row + 1) for c in (column, column + 1)
                    if 0 <= r < self.rows and 0 <= c < self.columns), default=-math.inf)


def resample(path, count):
    """Follow the control points with a centripetal-style spline at even spacing."""
    ends = [add(path[0], add(path[0], path[1], -1)), *path, add(path[-1], add(path[-1], path[-2], -1))]
    dense = []
    for a, b, c, d in zip(ends, ends[1:], ends[2:], ends[3:]):
        for step in range(40):
            t = step / 40
            dense.append(tuple(.5 * (2 * q + (r - p) * t + (2 * p - 5 * q + 4 * r - s) * t * t
                                     + (3 * q - p - 3 * r + s) * t ** 3) for p, q, r, s in zip(a, b, c, d)))
    dense.append(path[-1])
    lengths = [0.0]
    for a, b in zip(dense, dense[1:]):
        lengths.append(lengths[-1] + math.hypot(b[0] - a[0], b[1] - a[1]))
    result, segment = [], 0
    for index in range(count):
        distance = lengths[-1] * index / (count - 1)
        while segment < len(dense) - 2 and lengths[segment + 1] < distance:
            segment += 1
        mix = (distance - lengths[segment]) / max(1e-9, lengths[segment + 1] - lengths[segment])
        result.append(add(dense[segment], add(dense[segment + 1], dense[segment], -1), mix))
    return result, lengths[-1]


def smooth(values, passes):
    for _ in range(passes):
        values = [values[0], *((a + 2 * b + c) / 4 for a, b, c in zip(values, values[1:], values[2:])), values[-1]]
    return values


def paddle(relief, shape):
    """Sweep a rounded blade that follows the shell without touching it. Built for the right side."""
    stations, length = resample(shape["path"], STATIONS)
    thickness, corner = shape["thickness"], .026
    headings = [unit(add(stations[min(i + 1, STATIONS - 1)], stations[max(i - 1, 0)], -1)[:2] + (0,))
                for i in range(STATIONS)]
    # The blade leans with the grip so that its face, not its edge, meets the finger.
    leans = []
    for (x, y, half), heading in zip(stations, headings):
        side = (heading[1], -heading[0])
        outer, inner = relief.at(x + side[0] * half, y + side[1] * half), relief.at(x - side[0] * half, y - side[1] * half)
        slope = (outer - inner) / (2 * half) if math.isfinite(outer) and math.isfinite(inner) else 0.0
        leans.append(max(-1.0, min(1.0, slope)) * shape["twist"])
    leans = smooth(leans, 60)
    corners = []
    for step in range(SECTION):
        angle = math.tau * (step + .5) / SECTION
        corners.append((math.copysign(abs(math.cos(angle)) ** .5, math.cos(angle)),
                        math.copysign(abs(math.sin(angle)) ** .5, math.sin(angle))))

    def sections(heights):
        rings = []
        for index, ((x, y, half), heading, lean) in enumerate(zip(stations, headings, leans)):
            distance = length * index / (STATIONS - 1)
            edge = min(distance, length - distance)
            half -= corner - math.sqrt(max(0.0, corner ** 2 - max(0.0, corner - edge) ** 2))
            depth = thickness * (1 - .45 * max(0.0, 1 - edge / .010) ** 2)
            before, after = max(index - 1, 0), min(index + 1, STATIONS - 1)
            along = unit((stations[after][0] - stations[before][0], stations[after][1] - stations[before][1],
                          heights[after] - heights[before]))
            across = unit((heading[1], -heading[0], lean))
            across = unit(add(across, along, -dot(across, along)))
            out = cross(along, across)
            if out[2] < 0:
                out = tuple(-value for value in out)
            middle = (x, y, heights[index])
            rings.append([add(add(middle, across, half * u), out, depth * v) for u, v in corners])
        return rings

    # Raise the blade until every point clears the shell, then keep the curve gentle.
    heights = [max(relief.at(x, y), 0.0) + CLEARANCE + thickness for x, y, _ in stations]
    for _ in range(12):
        short = [max(CLEARANCE + relief.at(x, y) - z for x, y, z in ring) for ring in sections(heights)]
        if max(short) <= 1e-4:
            break
        need = [height + max(0.0, gap) for height, gap in zip(heights, short)]
        step = length / (STATIONS - 1)
        # A parabola over each high point gives one continuous bend instead of local bumps.
        heights = smooth([max(value - 7 * ((i - j) * step) ** 2 for j, value in enumerate(need))
                          for i in range(STATIONS)], 6)
    rings = sections(heights)
    vertices = [point for ring in rings for point in ring]
    triangles = []
    for level in range(STATIONS - 1):
        for index in range(SECTION):
            a, b = level * SECTION + index, level * SECTION + (index + 1) % SECTION
            triangles += [(a, b, b + SECTION), (a, b + SECTION, a + SECTION)]
    for start, reverse in ((0, True), ((STATIONS - 1) * SECTION, False)):
        ring = vertices[start:start + SECTION]
        center = len(vertices)
        vertices.append(tuple(sum(point[axis] for point in ring) / SECTION for axis in range(3)))
        for index in range(SECTION):
            a, b = start + index, start + (index + 1) % SECTION
            triangles.append((b, a, center) if reverse else (a, b, center))
    return vertices, triangles, stations, heights


def post(relief, stations, heights):
    """The socket stem that carries the blade. It alone is meant to enter the shell."""
    index = round(.17 * (STATIONS - 1))
    x, y, _ = stations[index]
    # End inside the blade at its lowest point over the stem, so the stem never shows through it.
    top, bottom = min(heights[:2 * index + 1]), relief.at(x, y) - .02
    vertices, triangles, steps = [], [], 24
    for level in (bottom, top):
        for step in range(steps):
            angle = math.tau * step / steps
            vertices.append((x + .022 * math.cos(angle), y + .017 * math.sin(angle), level))
    for step in range(steps):
        a, b = step, (step + 1) % steps
        triangles += [(a, b, b + steps), (a, b + steps, a + steps)]
    return vertices, triangles


def outward(vertices, triangles):
    """Face a closed surface outward whichever way it was mirrored."""
    volume = sum(dot(vertices[a], cross(vertices[b], vertices[c])) for a, b, c in triangles)
    return triangles if volume > 0 else [(a, c, b) for a, b, c in triangles]


def fit_button(model):
    node = model.nodes[BUTTON]
    material = model.doc["meshes"][node["mesh"]]["primitives"][0]["material"]
    x, y = BUTTON_CENTER
    rim = Relief(model.shell(), x - .12, y - .12, x + .12, y + .12, 1)
    lip = sorted(rim.at(x + .088 * math.cos(math.tau * i / 48), y + .088 * math.sin(math.tau * i / 48))
                 for i in range(48))[24]
    # A shallow dome in the opening, with a rounded edge just below the lip.
    radius, edge = BUTTON_RADIUS, lip - .003
    profile = [(radius, edge - .045), (radius, edge - .006), (radius - .001, edge - .0025), (radius - .004, edge)]
    rise = lip + BUTTON_CROWN - edge
    profile += [((radius - .004) * math.cos(angle), edge + rise * math.sin(angle))
                for angle in (math.pi / 2 * step / 10 for step in range(1, 10))]
    steps = 64
    vertices = [(r * math.cos(math.tau * i / steps), r * math.sin(math.tau * i / steps), z - lip)
                for r, z in profile for i in range(steps)]
    triangles = []
    for level in range(len(profile) - 1):
        for i in range(steps):
            a, b = level * steps + i, level * steps + (i + 1) % steps
            triangles += [(a, b, b + steps), (a, b + steps, a + steps)]
    top = (len(profile) - 1) * steps
    vertices.append((0.0, 0.0, lip + BUTTON_CROWN - lip))
    triangles += [(top + i, top + (i + 1) % steps, len(vertices) - 1) for i in range(steps)]
    node.pop("rotation", None)
    node["translation"] = [x, y, lip]
    model.replace(node, [(vertices, triangles, material)])


def rear_relief(model):
    return Relief(model.shell(), -.62, -.46, .62, .12, -1)


def fit_paddles(model):
    relief = rear_relief(model)
    dark = next(index for index, item in enumerate(model.doc["materials"]) if item["name"] == "Button recess")
    for size, shape in SHAPES.items():
        blade, faces, stations, heights = paddle(relief, shape)
        stem, stem_faces = post(relief, stations, heights)
        for sign, side in ((1, "Right"), (-1, "Left")):
            control, node = model.nodes[size + side], model.nodes[f"{size}{side} paddle"]
            steel = model.doc["meshes"][node["mesh"]]["primitives"][0]["material"]
            scene = [[(sign * x, y, -z) for x, y, z in points] for points in (blade, stem)]
            pivot = [(min(axis) + max(axis)) / 2 for axis in zip(*scene[0])]
            local = [[add(point, pivot, -1) for point in points] for points in scene]
            control["translation"] = pivot
            node.pop("translation", None)
            model.replace(node, [(local[0], outward(local[0], faces), steel),
                                 (local[1], outward(local[1], stem_faces), dark)])


def measure(model):
    """Report the button height and each blade's smallest gap. Raise if a part is out of place."""
    x, y = BUTTON_CENTER
    rim = Relief(model.shell(), x - .12, y - .12, x + .12, y + .12, 1)
    lip = max(rim.at(x + .088 * math.cos(math.tau * i / 48), y + .088 * math.sin(math.tau * i / 48)) for i in range(48))
    node = model.nodes[BUTTON]
    if "rotation" in node:
        raise SystemExit(f"{BUTTON}: not fitted yet. Run this script without --check.")
    height = max(point[2] for face in model.faces(node) for point in face) - lip
    print(f"{BUTTON}: {height:+.4f} above the shell")
    failed = abs(height) > .008
    if "SmallRight" in model.nodes:
        relief = rear_relief(model)
        for name in PADDLES:
            node = model.nodes[f"{name} paddle"]
            shift = model.nodes[name]["translation"]
            blade = model.doc["meshes"][node["mesh"]]["primitives"][0]
            points = [add(point, shift) for point in model.rows(blade["attributes"]["POSITION"])]
            gap = min(-z - relief.at(px, py) for px, py, z in points)
            print(f"{name}: {gap:.4f} gap at rest, {gap - PRESS_TRAVEL:.4f} pressed")
            failed |= gap <= PRESS_TRAVEL
    if failed:
        raise SystemExit("A part protrudes from the shell or cuts into it.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("models", type=Path, nargs="+")
    parser.add_argument("--check", action="store_true", help="measure the parts without writing the file")
    args = parser.parse_args()
    for path in args.models:
        print(path.name)
        model = Glb(path)
        if not args.check:
            fit_button(model)
            if "SmallRight" in model.nodes:
                fit_paddles(model)
            model.write(path)
            model = Glb(path)
        measure(model)


if __name__ == "__main__":
    main()
