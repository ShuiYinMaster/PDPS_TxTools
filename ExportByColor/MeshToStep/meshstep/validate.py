"""Read STEP independently of the engine's RESULT and inspect its boundary geometry."""
from __future__ import annotations

from collections import Counter
import math
from pathlib import Path

from .mesh import Mesh
from .sampling import evenly,source_samples as sample_source


def inspect(step_path: Path, mesh: Mesh, sample_limit: int = 512,
            tessellation_mm: float = 0.005) -> dict:
    from OCP.BRep import BRep_Tool
    from OCP.BRepAdaptor import BRepAdaptor_Surface
    from OCP.BRepBuilderAPI import BRepBuilderAPI_MakeVertex
    from OCP.BRepCheck import BRepCheck_Analyzer
    from OCP.BRepClass3d import BRepClass3d_SolidClassifier
    from OCP.BRepExtrema import BRepExtrema_DistShapeShape
    from OCP.BRepGProp import BRepGProp
    from OCP.BRepMesh import BRepMesh_IncrementalMesh
    from OCP.GProp import GProp_GProps
    from OCP.IFSelect import IFSelect_RetDone
    from OCP.STEPControl import STEPControl_Reader
    from OCP.TopAbs import TopAbs_SOLID, TopAbs_FACE, TopAbs_EDGE, TopAbs_OUT
    from OCP.TopExp import TopExp
    from OCP.TopLoc import TopLoc_Location
    from OCP.collections import (
        IndexedDataMap_TopoDS_Shape_List_TopoDS_Shape_TopTools_ShapeMapHasher as TopTools_IndexedDataMapOfShapeListOfShape,
        IndexedMap_TopoDS_Shape_TopTools_ShapeMapHasher as TopTools_IndexedMapOfShape,
    )
    from OCP.TopoDS import TopoDS, TopoDS_Compound
    from OCP.BRep import BRep_Builder
    from OCP.gp import gp_Pnt
    from vtkmodules.vtkCommonCore import vtkPoints, reference
    from vtkmodules.vtkCommonDataModel import vtkCellArray, vtkPolyData, vtkStaticCellLocator

    reader = STEPControl_Reader()
    if reader.ReadFile(str(step_path)) != IFSelect_RetDone:
        raise ValueError("OCCT could not read STEP")
    roots = reader.TransferRoots()
    shape = reader.OneShape()
    if not roots or shape.IsNull():
        raise ValueError("STEP has no transferable shape")
    analyzer = BRepCheck_Analyzer(shape, True)
    analyzer.SetExactMethod(True)
    valid = analyzer.IsValid()

    def unique(root, kind):
        result = TopTools_IndexedMapOfShape()
        TopExp.MapShapes_s(root, kind, result)
        return [result.FindKey(i) for i in range(1, result.Extent()+1)]

    solids = unique(shape, TopAbs_SOLID)
    faces = [TopoDS.Face(face) for face in unique(shape, TopAbs_FACE)]
    in_solids = TopTools_IndexedMapOfShape()
    outside = []
    for solid in solids:
        TopExp.MapShapes_s(solid, TopAbs_FACE, in_solids)
        classifier = BRepClass3d_SolidClassifier(TopoDS.Solid(solid))
        classifier.PerformInfinitePoint(1e-7)
        outside.append(classifier.State() == TopAbs_OUT)
    loose_faces = sum(not in_solids.Contains(face) for face in faces)
    adjacency = TopTools_IndexedDataMapOfShapeListOfShape()
    TopExp.MapShapesAndAncestors_s(shape, TopAbs_EDGE, TopAbs_FACE, adjacency)
    free_edges, nonmanifold = 0, 0
    for i in range(1, adjacency.Extent()+1):
        edge = TopoDS.Edge(adjacency.FindKey(i))
        if BRep_Tool.Degenerated_s(edge):
            continue
        uses = adjacency.FindFromIndex(i)
        if uses.Extent() == 1:
            face = TopoDS.Face(uses.First())
            if not BRep_Tool.IsClosed_s(edge, face):
                free_edges += 1
        elif uses.Extent() != 2:
            nonmanifold += 1

    surface_types, cylinders = Counter(), []
    for face in faces:
        surface = BRepAdaptor_Surface(face)
        name = str(surface.GetType()).split(".")[-1].replace("GeomAbs_", "")
        surface_types[name] += 1
        if name == "Cylinder":
            cylinder = surface.Cylinder()
            axis = cylinder.Axis()
            cylinders.append({"radiusMm": cylinder.Radius(),
                              "axisPointMm": list(axis.Location().Coord()),
                              "axisDirection": list(axis.Direction().Coord())})
    volume, area = GProp_GProps(), GProp_GProps()
    volume_error=BRepGProp.VolumeProperties_s(shape,volume,Eps=1e-8,OnlyClosed=True,SkipShared=False)
    if not math.isfinite(volume_error) or volume_error<0 or volume_error>1e-6:
        raise ValueError('Adaptive volume integration did not converge')
    BRepGProp.SurfaceProperties_s(shape, area)

    # Distances go to the boundary faces, not the solid interior (which can return zero).
    builder, boundary = BRep_Builder(), TopoDS_Compound()
    builder.MakeCompound(boundary)
    for face in faces:
        builder.Add(boundary, face)

    baseline=min(512,sample_limit)
    source_samples=sample_source(mesh,sample_limit)

    points, cells = vtkPoints(), vtkCellArray()
    points.SetDataTypeToDouble()
    for p in mesh.vertices:
        points.InsertNextPoint(*p)
    for tri in mesh.triangles:
        cells.InsertNextCell(3)
        for i in tri:
            cells.InsertCellPoint(i)
    poly = vtkPolyData()
    poly.SetPoints(points)
    poly.SetPolys(cells)
    locator = vtkStaticCellLocator()
    locator.SetDataSet(poly)
    locator.BuildLocator()

    mesher = BRepMesh_IncrementalMesh(shape, tessellation_mm, False, 0.25, True)
    mesher.Perform()
    if not mesher.IsDone():
        raise ValueError("STEP boundary tessellation failed")
    target_samples, target_vertices, target_triangles, target_face_ids = [], [], [], []
    for face_id,face in enumerate(faces):
        location = TopLoc_Location()
        triangulation = BRep_Tool.Triangulation_s(face, location)
        if triangulation is None:
            raise ValueError("STEP face has no triangulation")
        transform = location.Transformation()
        nodes = [triangulation.Node(i).Transformed(transform).Coord()
                 for i in range(1, triangulation.NbNodes()+1)]
        base=len(target_vertices)
        target_vertices.extend(nodes)
        target_samples.extend(nodes)
        for i in range(1, triangulation.NbTriangles()+1):
            indices = triangulation.Triangle(i).Get()
            target_triangles.append(tuple(base+j-1 for j in indices))
            target_face_ids.append(face_id)
            target_samples.append(tuple(sum(nodes[j-1][k] for j in indices)/3 for k in range(3)))
    target_samples = list(evenly(target_samples,baseline)) + (list(evenly(target_samples,sample_limit-baseline)) if sample_limit>baseline else [])

    target_points,target_cells=vtkPoints(),vtkCellArray()
    target_points.SetDataTypeToDouble()
    for p in target_vertices: target_points.InsertNextPoint(*p)
    for tri in target_triangles:
        target_cells.InsertNextCell(3)
        for i in tri: target_cells.InsertCellPoint(i)
    target_poly=vtkPolyData(); target_poly.SetPoints(target_points); target_poly.SetPolys(target_cells)
    target_locator=vtkStaticCellLocator(); target_locator.SetDataSet(target_poly); target_locator.BuildLocator()
    forward=[]
    for p in source_samples:
        nearest_shape=boundary
        if len(faces)>64:
            closest,cell_id,sub_id,dist2=[0.,0.,0.],reference(0),reference(0),reference(0.)
            target_locator.FindClosestPoint(p,closest,cell_id,sub_id,dist2)
            if int(cell_id)<0: raise ValueError("No nearest STEP face")
            nearest_shape=faces[target_face_ids[int(cell_id)]]
        vertex=BRepBuilderAPI_MakeVertex(gp_Pnt(*p)).Vertex()
        distance=BRepExtrema_DistShapeShape(vertex,nearest_shape)
        distance.Perform()
        if not distance.IsDone(): raise ValueError("Boundary distance calculation failed")
        forward.append(distance.Value())
    reverse = []
    for p in target_samples:
        closest, cell_id, sub_id, dist2 = [0., 0., 0.], reference(0), reference(0), reference(0.)
        locator.FindClosestPoint(p, closest, cell_id, sub_id, dist2)
        reverse.append(math.sqrt(max(0., float(dist2))))

    def stats(values):
        return {"samples": len(values), "sampledMaxMm": max(values),
                "rmsMm": math.sqrt(sum(v*v for v in values)/len(values))}

    if not forward or not reverse:
        raise ValueError("No deviation samples")
    volume_value, area_value = volume.Mass(), area.Mass()
    forward_stats,reverse_stats=stats(forward),stats(reverse)
    forward_stats['worstPointMm']=source_samples[max(range(len(forward)),key=forward.__getitem__)]
    reverse_stats['worstPointMm']=target_samples[max(range(len(reverse)),key=reverse.__getitem__)]
    return {"reader": "cadquery-ocp 8.0.1.1.0; separate process from engine",
            "brepValid": valid, "solids": len(solids), "faces": len(faces),
            "looseFaces": loose_faces, "freeEdges": free_edges, "nonManifoldEdges": nonmanifold,
            "outsideClassifiers": outside, "surfaceTypes": dict(surface_types), "cylinders": cylinders,
            "volumeMm3": volume_value, "areaMm2": area_value,
            "volumeIntegration":{"method":"adaptive surface Gauss","requestedRelativeEps":1e-8,"errorEstimate":volume_error},
            "finitePositiveMass": math.isfinite(volume_value) and math.isfinite(area_value)
                                  and volume_value > 0 and area_value > 0,
            "deviation": {"method": "deterministic sampled distances, not a Hausdorff bound",
                          "sourceSampling":"legacy 512-point subset plus vertices, physical-area strata and edge midpoints",
                          "forwardSearch":"whole boundary" if len(faces)<=64 else "exact distance to tessellation-selected face; conservative upper estimate",
                          "meshToStepBoundary": forward_stats,
                          "stepBoundaryToMesh": reverse_stats,
                          "stepTessellationDeflectionMm": tessellation_mm},
            "limitations": ["Global self-intersection certification is not implemented",
                            "CATIA import and interactive boolean acceptance are separate"]}
