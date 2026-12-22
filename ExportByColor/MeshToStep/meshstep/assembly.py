"""Assemble checked bodies without boolean fusion; read back before publishing."""
from pathlib import Path
import json
import math
import os


def combine(request: dict) -> dict:
    from OCP.BRep import BRep_Builder
    from OCP.BRepCheck import BRepCheck_Analyzer
    from OCP.BRepBndLib import BRepBndLib
    from OCP.Bnd import Bnd_Box
    from OCP.BRepGProp import BRepGProp
    from OCP.GProp import GProp_GProps
    from OCP.IFSelect import IFSelect_RetDone
    from OCP.Interface import Interface_Static
    from OCP.STEPControl import STEPControl_Reader, STEPControl_AsIs
    from OCP.STEPCAFControl import STEPCAFControl_Writer
    from OCP.TCollection import TCollection_ExtendedString
    from OCP.TDataStd import TDataStd_Name
    from OCP.TDocStd import TDocStd_Document
    from OCP.TopAbs import TopAbs_SOLID
    from OCP.TopExp import TopExp
    from OCP.TopoDS import TopoDS_Compound
    from OCP.TopLoc import TopLoc_Location
    from OCP.XCAFDoc import XCAFDoc_DocumentTool
    from OCP.collections import IndexedMap_TopoDS_Shape_TopTools_ShapeMapHasher

    destination=Path(request['output']).resolve()
    if destination.exists(): raise FileExistsError(destination)
    candidate=destination.with_name(destination.stem+'.candidate.stp')
    if candidate.exists(): raise FileExistsError(candidate)
    doc=TDocStd_Document(TCollection_ExtendedString('BinXCAF'))
    tool=XCAFDoc_DocumentTool.ShapeTool_s(doc.Main())
    builder=BRep_Builder(); empty=TopoDS_Compound(); builder.MakeCompound(empty)
    root=tool.AddShape(empty,True)
    TDataStd_Name.Set_s(root,TCollection_ExtendedString(request['name']))
    expected_volume=0.; reported_volume=0.; input_masses=[]
    def bounds(s):
        box=Bnd_Box(); BRepBndLib.AddOptimal_s(s,box,False,False)
        return list(box.CornerMin().Coord())+list(box.CornerMax().Coord())
    for item in request['bodies']:
        reader=STEPControl_Reader()
        if reader.ReadFile(item['path'])!=IFSelect_RetDone or not reader.TransferRoots():
            raise ValueError('Cannot read accepted body')
        shape=reader.OneShape()
        if not BRepCheck_Analyzer(shape,True).IsValid(): raise ValueError('Body changed since acceptance')
        label=tool.AddShape(shape,False)
        TDataStd_Name.Set_s(label,TCollection_ExtendedString(item['objectId']))
        component=tool.AddComponent(root,label,TopLoc_Location())
        TDataStd_Name.Set_s(component,TCollection_ExtendedString(item['objectId']))
        props=GProp_GProps()
        estimate=BRepGProp.VolumeProperties_s(shape,props,Eps=1e-8,OnlyClosed=True,SkipShared=False)
        if not math.isfinite(estimate) or estimate<0 or estimate>1e-6 or props.Mass()<=0:
            raise ValueError('Input volume integration did not converge')
        input_masses.append({'objectId':item['objectId'],'volumeMm3':props.Mass(),'integrationErrorEstimate':estimate,
                             'centerMm':list(props.CentreOfMass().Coord()),'boundsMm':bounds(shape)})
        expected_volume+=props.Mass()
        reported_volume+=item['volumeMm3']
    tool.UpdateAssemblies()
    Interface_Static.SetCVal_s('write.step.schema',request.get('schema','AP214'))
    writer=STEPCAFControl_Writer(); writer.SetNameMode(True)
    if not writer.Transfer(doc,STEPControl_AsIs) or writer.Write(str(candidate))!=IFSelect_RetDone:
        raise ValueError('Assembly STEP write failed')
    reader=STEPControl_Reader()
    if reader.ReadFile(str(candidate))!=IFSelect_RetDone or not reader.TransferRoots():
        raise ValueError('Assembly STEP readback failed')
    shape=reader.OneShape()
    analyzer=BRepCheck_Analyzer(shape,True); analyzer.SetExactMethod(True)
    solids=IndexedMap_TopoDS_Shape_TopTools_ShapeMapHasher()
    TopExp.MapShapes_s(shape,TopAbs_SOLID,solids)
    props=GProp_GProps()
    integration_error=BRepGProp.VolumeProperties_s(shape,props,Eps=1e-8,OnlyClosed=True,SkipShared=False)
    relative=abs(props.Mass()/expected_volume-1)
    actual_bodies=[]
    for i in range(1,solids.Extent()+1):
        solid=solids.FindKey(i); local=GProp_GProps()
        error=BRepGProp.VolumeProperties_s(solid,local,Eps=1e-8,OnlyClosed=True,SkipShared=False)
        if not math.isfinite(error) or error<0 or error>1e-6: raise ValueError('Read-back body mass integration failed')
        actual_bodies.append({'centerMm':list(local.CentreOfMass().Coord()),'boundsMm':bounds(solid)})
    unused=set(range(len(actual_bodies))); position_checks=[]
    if len(actual_bodies)==len(input_masses):
        for original in input_masses:
            best=min(unused,key=lambda i:(math.dist(original['centerMm'],actual_bodies[i]['centerMm']),
                                          max(abs(a-b) for a,b in zip(original['boundsMm'],actual_bodies[i]['boundsMm']))))
            unused.remove(best); actual=actual_bodies[best]
            position_checks.append({'objectId':original['objectId'],
                                    'centroidDifferenceMm':math.dist(original['centerMm'],actual['centerMm']),
                                    'boundsMaxDifferenceMm':max(abs(a-b) for a,b in zip(original['boundsMm'],actual['boundsMm']))})
    position_ok=len(position_checks)==len(input_masses) and all(r['centroidDifferenceMm']<=.02 and r['boundsMaxDifferenceMm']<=.02 for r in position_checks)
    accepted=(analyzer.IsValid() and solids.Extent()==len(request['bodies']) and math.isfinite(relative) and relative<1e-6
              and math.isfinite(integration_error) and 0<=integration_error<=1e-6 and position_ok)
    report={'accepted':accepted,'solids':solids.Extent(),'expectedSolids':len(request['bodies']),
            'volumeMm3':props.Mass(),'sumOfBodyVolumesMm3':expected_volume,'volumeRelativeDifference':relative,
            'volumeMethod':'adaptive surface Gauss integration, Eps=1e-8; same method before/after exchange',
            'integrationErrorEstimate':integration_error,'inputAdaptiveMasses':input_masses,
            'sumOfReportedBodyVolumesMm3':reported_volume,
            'positionChecks':position_checks,'positionToleranceMm':.02,
            'structure':'flat assembly of source-identity/component bodies; no fusion; stored positions preserved',
            'appearancePreserved':False,'catiaAcceptance':'not run'}
    if not accepted: raise ValueError('Assembly failed count/volume/BRep checks: '+json.dumps(report))
    if candidate.parent!=destination.parent: raise ValueError('Unexpected publication directory')
    if os.name=='nt': os.rename(candidate,destination)
    else: os.link(candidate,destination)
    return report
