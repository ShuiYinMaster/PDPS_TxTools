from __future__ import annotations

from collections import defaultdict
from dataclasses import dataclass
import json
import math
from pathlib import Path
import re
import struct


class MeshError(ValueError):
    def __init__(self, message: str, audit: dict | None = None):
        super().__init__(message)
        self.audit = audit


@dataclass
class Mesh:
    object_id: str
    vertices: list[tuple[float, float, float]]
    triangles: list[tuple[int, int, int]]
    source_unit: str
    source_triangle_ids: list[int] | None = None
    provenance: dict | None = None


def sub(a, b):
    return tuple(x - y for x, y in zip(a, b))


def cross(a, b):
    return (a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0])


def dot(a, b):
    return sum(x*y for x, y in zip(a, b))


def load(path: Path, stl_unit: str | None = None) -> Mesh:
    if path.suffix.lower() == ".json":
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        if data.get("schema") != "cgr.mesh.v1":
            raise MeshError("JSON schema must be cgr.mesh.v1")
        unit = data.get("unit")
        vertices, triangles = data["vertices"], data["triangles"]
        object_id = data.get("objectId")
        if not isinstance(object_id, str) or not object_id.strip():
            raise MeshError("One explicit objectId is required; convert independent parts separately")
        if data.get("transform") is not None:
            raise MeshError("v1 requires model-local coordinates; transform baking is not implemented")
    elif path.suffix.lower() == ".stl":
        if stl_unit is None:
            raise MeshError("STL has no units; pass --unit mm or --unit in")
        unit, object_id = stl_unit, path.stem
        payload = path.read_bytes()
        vertices, triangles = [], []
        if len(payload) >= 84 and 84 + 50*struct.unpack_from("<I", payload, 80)[0] == len(payload):
            for record in struct.iter_unpack("<12fH", payload[84:]):
                ids = []
                for offset in (3, 6, 9):
                    ids.append(len(vertices))
                    vertices.append(record[offset:offset+3])
                triangles.append(ids)
        else:
            try:
                text = payload.decode("ascii")
                lines = re.findall(r"^\s*vertex\s+(\S+)\s+(\S+)\s+(\S+)\s*$", text, re.MULTILINE)
                if not lines or len(lines) % 3 or len(re.findall(r"\bendfacet\b", text)) != len(lines)//3:
                    raise MeshError("Malformed ASCII STL")
                vertices = [tuple(map(float, p)) for p in lines]
                triangles = [(i, i+1, i+2) for i in range(0, len(vertices), 3)]
            except (UnicodeError, ValueError) as error:
                raise MeshError(f"Unsupported or malformed STL: {error}") from error
    else:
        raise MeshError("Only cgr.mesh.v1 JSON and STL are supported")
    if unit not in ("mm", "in"):
        raise MeshError("Unit must be explicitly mm or in")
    scale = 25.4 if unit == "in" else 1.0
    if not vertices or not triangles:
        raise MeshError("Empty mesh")
    positions = []
    for p in vertices:
        if not isinstance(p, (tuple, list)) or len(p) != 3:
            raise MeshError("Each vertex must contain exactly three coordinates")
        if any(isinstance(x, bool) or not isinstance(x, (int, float)) for x in p):
            raise MeshError("Vertex coordinates must be numbers")
        q = tuple(float(x)*scale for x in p)
        if not all(math.isfinite(x) for x in q):
            raise MeshError("Non-finite coordinate")
        positions.append(q)
    faces = []
    for face in triangles:
        if len(face) != 3 or any(type(i) is not int or i < 0 or i >= len(positions) for i in face):
            raise MeshError("Triangle index is invalid")
        faces.append(tuple(face))
    source_ids = data.get("sourceTriangleIds") if path.suffix.lower() == ".json" else None
    provenance = data.get("sourceProvenance") if path.suffix.lower() == ".json" else None
    if source_ids is not None and (len(source_ids) != len(faces) or any(type(i) is not int or i < 0 for i in source_ids)):
        raise MeshError("sourceTriangleIds must provide one nonnegative source index per triangle")
    return Mesh(object_id, positions, faces, unit, source_ids, provenance)


def prepare(mesh: Mesh, max_serialization_error_mm: float) -> tuple[Mesh, dict]:
    """Exact welding is scoped to one object, never a scene-wide proximity weld."""
    lookup, vertices, remap = {}, [], []
    for p in mesh.vertices:
        if p not in lookup:
            lookup[p] = len(vertices)
            vertices.append(p)
        remap.append(lookup[p])
    triangles = [tuple(remap[i] for i in face) for face in mesh.triangles]
    # Check the exact representation actually sent to the STL engine.
    serialized = []
    try:
        for p in vertices:
            serialized.append(struct.unpack("<3f", struct.pack("<3f", *p)))
    except (OverflowError, struct.error) as error:
        raise MeshError("Coordinate exceeds binary STL Float32 range") from error
    serialization_error = max(math.dist(p, q) for p, q in zip(vertices, serialized))
    if not math.isfinite(serialization_error) or serialization_error > max_serialization_error_mm:
        raise MeshError(f"STL precision loss {serialization_error:g} mm exceeds {max_serialization_error_mm:g} mm")
    if len(set(serialized)) != len(vertices):
        raise MeshError("Distinct vertices collapse in Float32 STL; local rebase is required")
    canonical = Mesh(mesh.object_id, serialized, triangles, mesh.source_unit)
    audit = audit_topology(canonical)
    audit.update({"inputVertices": len(mesh.vertices), "exactWeldedVertices": len(vertices),
                  "serializationMaxErrorMm": serialization_error,
                  "selfIntersectionCheck": "not implemented; BRep kernel validity checked separately"})
    if audit["errors"]:
        raise MeshError("; ".join(audit["errors"]), audit=audit)
    if audit["signedVolumeMm3"] < 0:
        canonical.triangles = [(a, c, b) for a, b, c in triangles]
        audit["flippedToOutward"] = True
    else:
        audit["flippedToOutward"] = False
    return canonical, audit


def audit_topology(mesh: Mesh) -> dict:
    edges, vertex_faces, seen = defaultdict(list), defaultdict(list), set()
    errors, degenerate, duplicate = [], [], []
    origin = mesh.vertices[mesh.triangles[0][0]]
    volume_terms = []
    for fi, (a, b, c) in enumerate(mesh.triangles):
        key = tuple(sorted((a, b, c)))
        if key in seen:
            duplicate.append(fi)
        seen.add(key)
        pa, pb, pc = (mesh.vertices[i] for i in (a, b, c))
        n = cross(sub(pb, pa), sub(pc, pa))
        if len(set((a, b, c))) != 3 or dot(n, n) == 0:
            degenerate.append(fi)
        volume_terms.append(dot(sub(pa, origin), cross(sub(pb, origin), sub(pc, origin)))/6)
        for u, v in ((a, b), (b, c), (c, a)):
            edges[min(u, v), max(u, v)].append((fi, u < v))
        for v in (a, b, c):
            vertex_faces[v].append(fi)
    boundary = sum(len(uses) == 1 for uses in edges.values())
    nonmanifold = sum(len(uses) > 2 for uses in edges.values())
    orientation = sum(len(uses) == 2 and uses[0][1] == uses[1][1] for uses in edges.values())
    neighbors = [set() for _ in mesh.triangles]
    for uses in edges.values():
        for fi, _ in uses:
            neighbors[fi].update(fj for fj, _ in uses if fj != fi)
    remaining, components = set(range(len(mesh.triangles))), 0
    while remaining:
        components += 1
        stack = [remaining.pop()]
        while stack:
            for nxt in neighbors[stack.pop()]:
                if nxt in remaining:
                    remaining.remove(nxt)
                    stack.append(nxt)
    bad_vertices = 0
    if not boundary and not nonmanifold and not degenerate:
        for v, faces in vertex_faces.items():
            link = defaultdict(set)
            for fi in faces:
                other = [i for i in mesh.triangles[fi] if i != v]
                link[other[0]].add(other[1])
                link[other[1]].add(other[0])
            visited, stack = set(), [next(iter(link))]
            while stack:
                node = stack.pop()
                if node not in visited:
                    visited.add(node)
                    stack.extend(link[node] - visited)
            if len(visited) != len(link) or any(len(n) != 2 for n in link.values()):
                bad_vertices += 1
    volume = math.fsum(volume_terms)
    checks = [(degenerate, f"{len(degenerate)} degenerate triangles"),
              (duplicate, f"{len(duplicate)} duplicate triangles"),
              (boundary, f"{boundary} open boundary edges"),
              (nonmanifold, f"{nonmanifold} non-manifold edges"),
              (orientation, f"{orientation} inconsistent shared-edge directions"),
              (bad_vertices, f"{bad_vertices} non-manifold vertices"),
              (components != 1, f"{components} disconnected shells; v1 requires one shell per job"),
              (not math.isfinite(volume) or volume == 0, "Zero or non-finite enclosed volume")]
    errors.extend(message for condition, message in checks if condition)
    return {"triangles": len(mesh.triangles), "edges": len(edges), "components": components,
            "boundaryEdges": boundary, "nonManifoldEdges": nonmanifold,
            "inconsistentEdges": orientation, "nonManifoldVertices": bad_vertices,
            "duplicateTriangles": duplicate[:20], "degenerateTriangles": degenerate[:20],
            "boundaryEdgeExamples": [list(edge) for edge,uses in edges.items() if len(uses) == 1][:20],
            "nonManifoldEdgeExamples": [list(edge) for edge,uses in edges.items() if len(uses) > 2][:20],
            "inconsistentEdgeExamples": [list(edge) for edge,uses in edges.items()
                                          if len(uses) == 2 and uses[0][1] == uses[1][1]][:20],
            "signedVolumeMm3": volume, "errors": errors}


def write_stl(mesh: Mesh, path: Path) -> None:
    with path.open("wb") as output:
        output.write(b"CGR mesh-to-STEP; coordinates in mm".ljust(80, b"\0"))
        output.write(struct.pack("<I", len(mesh.triangles)))
        for face in mesh.triangles:
            p = [mesh.vertices[i] for i in face]
            n = cross(sub(p[1], p[0]), sub(p[2], p[0]))
            length = math.sqrt(dot(n, n))
            n = tuple(x/length for x in n)
            output.write(struct.pack("<12fH", *n, *(x for q in p for x in q), 0))
