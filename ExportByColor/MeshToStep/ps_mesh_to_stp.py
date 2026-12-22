"""PS triangle snapshots -> checked solid bodies -> one STP assembly.

The mesh snapshots are produced by the plugin in millimetres.  This adapter keeps
the existing meshstep checks, per-body validation and STP publication rules.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import time

os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))
for stream in (sys.stdout, sys.stderr):
    if hasattr(stream, "reconfigure"):
        stream.reconfigure(encoding="utf-8", errors="replace")

from meshstep.mesh import MeshError, load
from meshstep.partition import ambiguous_component_pairs, components
from meshstep.pipeline import convert, json_write, run_process


def emit(event: str, **fields) -> None:
    # Progress stdout is parsed by the .NET worker reader. ASCII JSON escapes keep
    # resource names intact regardless of the host's redirected-console code page.
    print("MESHSTEP_PROGRESS " + json.dumps({"event": event, **fields}), flush=True)


def first_error(report: dict) -> str:
    errors = report.get("errors") or []
    if not errors:
        return "未提供错误详情"
    error = errors[0]
    return str(error.get("message") or error.get("type") or "未知错误")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("request", type=Path)
    args = parser.parse_args()
    request_path = args.request.resolve()
    request = json.loads(request_path.read_text(encoding="utf-8-sig"))
    if request.get("schema") != "txtools.meshstep.ps.v1":
        raise ValueError("Unsupported PS mesh-to-STEP request schema")
    output = Path(request["workDirectory"]).resolve()
    if output != request_path.parent or not output.is_dir():
        raise ValueError("workDirectory must be the request's existing job directory")
    objects = request["objects"]
    if not isinstance(objects, list) or not objects:
        raise ValueError("No PS mesh resources were provided")
    mode = request.get("mode", "trueform")
    fallback = bool(request.get("facetedFallback", False))
    tolerance = float(request.get("toleranceMm", 0.02))
    samples = int(request.get("samples", 4096))
    timeout = float(request.get("timeoutSeconds", 180))
    no_assembly = bool(request.get("noAssembly", False))
    if mode not in ("trueform", "verbatim"):
        raise ValueError("mode must be trueform or verbatim")
    if samples < 2 or tolerance <= 0 or timeout <= 0:
        raise ValueError("Invalid validation parameters")

    started = time.monotonic()
    summary = {
        "schema": "txtools.meshstep.ps.result.v1",
        "accepted": False,
        "completeForSelection": False,
        "errors": [],
        "resources": [],
        "bodies": [],
        "samples": samples,
        "toleranceMm": tolerance,
        "mode": mode,
        "facetedFallback": fallback,
        "assemblyRequested": not no_assembly,
        "appearancePreserved": False,
        "catiaAcceptance": "not run",
        "selectedTriangles": 0,
        "acceptedTriangles": 0,
    }
    accepted_bodies = []
    try:
        emit("start", total=len(objects))
        for resource_index, source in enumerate(objects):
            name = str(source["name"])
            resource_id = str(source["id"])
            emit("resource-start", index=resource_index + 1, completed=resource_index,
                 total=len(objects), name=name)
            row = {
                "resourceId": resource_id,
                "resourceName": name,
                "accepted": False,
                "components": 0,
                "sourceTriangles": 0,
                "bodies": [],
                "errors": [],
            }
            try:
                mesh = load(Path(source["file"]).resolve())
                parts = components(mesh)
                if not parts:
                    raise MeshError("输入网格没有连通分件")
                ambiguous = ambiguous_component_pairs(parts)
                blocked = {index for pair in ambiguous for index in pair}
                row["components"] = len(parts)
                row["sourceTriangles"] = len(mesh.triangles)
                summary["selectedTriangles"] += len(mesh.triangles)
                for component_index, part in enumerate(parts):
                    display_name = name if len(parts) == 1 else f"{name}#{component_index + 1:03d}"
                    body = {
                        "objectId": display_name,
                        "resourceId": resource_id,
                        "resourceName": name,
                        "componentIndex": component_index,
                        "triangles": len(part.triangles),
                        "accepted": False,
                        "attempts": [],
                    }
                    row["bodies"].append(body)
                    summary["bodies"].append(body)
                    if component_index in blocked:
                        body["error"] = "Overlapping/nested component boxes in one source identity require cavity/intersection classification"
                        emit("body-rejected", completed=resource_index, total=len(objects),
                             name=display_name, reason=body["error"])
                        continue
                    input_path = output / f"resource_{resource_index:04d}_body_{component_index:04d}.mesh.json"
                    json_write(input_path, {
                        "schema": "cgr.mesh.v1",
                        "objectId": display_name,
                        "unit": "mm",
                        "vertices": part.vertices,
                        "triangles": part.triangles,
                        "sourceTriangleIds": part.source_triangle_ids,
                        "sourceProvenance": {
                            **(part.provenance or {}),
                            "coordinateSpace": "PS export frame; millimetres",
                        },
                    })
                    modes = [mode] + (["verbatim"] if fallback and mode == "trueform" else [])
                    for attempt, attempt_mode in enumerate(modes):
                        destination = output / f"resource_{resource_index:04d}_body_{component_index:04d}.{attempt_mode}.stp"
                        emit("attempt", completed=resource_index, total=len(objects), index=resource_index + 1,
                             component=component_index + 1, name=display_name, mode=attempt_mode)
                        report = convert(input_path, destination, mode=attempt_mode,
                                         tolerance_mm=tolerance, timeout=timeout, sample_limit=samples)
                        body["attempts"].append({
                            "mode": attempt_mode,
                            "accepted": report["accepted"],
                            "status": report["status"],
                            "errors": report["errors"],
                            "quality": str(destination.with_suffix(".quality.json")),
                        })
                        if report["accepted"]:
                            body.update({
                                "accepted": True,
                                "mode": attempt_mode,
                                "fallbackUsed": attempt > 0,
                                "step": str(destination),
                                "faces": report["validation"]["faces"],
                                "surfaceTypes": report["validation"]["surfaceTypes"],
                                "representation": report["representation"],
                                "volumeMm3": report["validation"]["volumeMm3"],
                                "deviation": report["validation"]["deviation"],
                                "validation": report["validation"],
                                "stepSha256": report["stepSha256"],
                                "warnings": report["engineResult"].get("warnings", []),
                            })
                            accepted_bodies.append({
                                "path": str(destination),
                                "objectId": display_name,
                                "volumeMm3": report["validation"]["volumeMm3"],
                            })
                            emit("body-accepted", completed=resource_index, total=len(objects),
                                 name=display_name, mode=attempt_mode, faces=body["faces"],
                                 fallbackUsed=attempt > 0)
                            break
                        errors = report.get("errors") or []
                        stage = errors[0].get("stage") if errors else None
                        emit("body-attempt-failed", completed=resource_index, total=len(objects),
                             name=display_name, mode=attempt_mode, reason=first_error(report))
                        if stage not in ("engine", "independent-validation"):
                            break
                    if not body["accepted"]:
                        last = body["attempts"][-1] if body["attempts"] else {}
                        body["error"] = first_error(last)
                row["accepted"] = bool(row["bodies"]) and all(body["accepted"] for body in row["bodies"])
                if not row["accepted"]:
                    row["errors"].append({"type": "MeshError",
                                          "message": "该资源存在未通过检查的分件；未发布其 STP"})
            except (MeshError, ValueError, OSError, KeyError, subprocess.TimeoutExpired) as error:
                row["errors"].append({"type": type(error).__name__, "message": str(error)})
                emit("resource-rejected", completed=resource_index + 1, total=len(objects),
                     name=name, reason=str(error))
            summary["resources"].append(row)
            emit("resource-done", index=resource_index + 1, completed=resource_index + 1,
                 total=len(objects), name=name, accepted=row["accepted"])
            json_write(output / "summary.json", summary)

        summary["acceptedBodies"] = sum(1 for body in summary["bodies"] if body["accepted"])
        summary["acceptedResources"] = sum(1 for row in summary["resources"] if row["accepted"])
        summary["acceptedTriangles"] = sum(body["triangles"] for body in summary["bodies"] if body["accepted"])
        summary["completeForSelection"] = (
            len(summary["resources"]) == len(objects)
            and len(summary["bodies"]) > 0
            and all(row["accepted"] for row in summary["resources"])
        )
        if summary["completeForSelection"] and not no_assembly:
            emit("assembly-start", completed=len(objects), total=len(objects), name="STP 装配")
            assembly_report = output / "assembly.quality.json"
            assembly_request = output / "assembly.request.json"
            json_write(assembly_request, {
                "name": request.get("assemblyName") or "PS Export",
                "bodies": accepted_bodies,
                "output": str(output / "result.stp"),
                "report": str(assembly_report),
                "schema": "AP214",
            })
            code, _ = run_process([sys.executable, str(ROOT / "tools" / "assemble_step.py"),
                                   str(assembly_request)], output, "assembly", timeout)
            if code or not assembly_report.exists():
                raise MeshError("STP 装配回读失败；详见 assembly.stderr.log")
            summary["assembly"] = json.loads(assembly_report.read_text(encoding="utf-8"))
            summary["result"] = str(output / "result.stp")
            emit("assembly-done", completed=len(objects), total=len(objects),
                 accepted=bool(summary["assembly"].get("accepted")), name="STP 装配")
        summary["accepted"] = (
            summary["completeForSelection"]
            and (no_assembly or bool(summary.get("assembly", {}).get("accepted", False)))
        )
    except (MeshError, ValueError, OSError, KeyError, subprocess.TimeoutExpired) as error:
        summary["errors"].append({"type": type(error).__name__, "message": str(error)})
    finally:
        summary["elapsedSeconds"] = time.monotonic() - started
        json_write(output / "summary.json", summary)
    emit("done", accepted=bool(summary["accepted"]), error=(summary["errors"][0]["message"] if summary["errors"] else None))
    print("MESHSTEP_RESULT " + json.dumps({
        "accepted": summary["accepted"],
        "summary": str(output / "summary.json"),
        "result": summary.get("result"),
        "errors": summary["errors"],
    }), flush=True)
    return 0 if summary["accepted"] else 2


if __name__ == "__main__":
    raise SystemExit(main())
