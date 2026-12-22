from __future__ import annotations

from collections import defaultdict
from .mesh import Mesh


def components(mesh: Mesh) -> list[Mesh]:
    """Split by shared geometric edges inside one source identity; remove no faces."""
    lookup, vertices, vertex_map = {}, [], []
    for point in mesh.vertices:
        if point not in lookup:
            lookup[point]=len(vertices); vertices.append(point)
        vertex_map.append(lookup[point])
    triangles=[tuple(vertex_map[i] for i in tri) for tri in mesh.triangles]
    parent=list(range(len(triangles)))
    def find(i):
        while parent[i]!=i:
            parent[i]=parent[parent[i]]; i=parent[i]
        return i
    edges={}
    for fi,tri in enumerate(triangles):
        for a,b in ((tri[0],tri[1]),(tri[1],tri[2]),(tri[2],tri[0])):
            edge=(min(a,b),max(a,b))
            if edge in edges: parent[find(fi)]=find(edges[edge])
            else: edges[edge]=fi
    groups=defaultdict(list)
    for fi in range(len(triangles)): groups[find(fi)].append(fi)
    result=[]
    source_ids=mesh.source_triangle_ids or list(range(len(triangles)))
    for ci,face_ids in enumerate(sorted(groups.values(),key=lambda ids:(-len(ids),ids[0]))):
        used=sorted({v for fi in face_ids for v in triangles[fi]})
        remap={old:new for new,old in enumerate(used)}
        provenance=dict(mesh.provenance or {})
        provenance.update({"sourceObjectId":mesh.object_id,"componentIndex":ci,
                           "partition":"shared exact-coordinate edges within source identity; no faces deleted"})
        result.append(Mesh(f"{mesh.object_id}:component:{ci}",[vertices[i] for i in used],
                           [tuple(remap[v] for v in triangles[fi]) for fi in face_ids],mesh.source_unit,
                           [source_ids[fi] for fi in face_ids],provenance))
    return result


def ambiguous_component_pairs(parts: list[Mesh]) -> list[tuple[int,int]]:
    """Do not turn nested cavity shells into extra material solids."""
    boxes=[([min(p[k] for p in m.vertices) for k in range(3)],
            [max(p[k] for p in m.vertices) for k in range(3)]) for m in parts]
    ambiguous=[]
    for i,(lo,hi) in enumerate(boxes):
        for j in range(i):
            other_lo,other_hi=boxes[j]
            if all(min(hi[k],other_hi[k])-max(lo[k],other_lo[k])>1e-9 for k in range(3)):
                ambiguous.append((j,i))
    return ambiguous
