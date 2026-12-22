from __future__ import annotations

import hashlib
import json
import math
import os
from pathlib import Path
import subprocess
import sys
import time
import uuid

from .mesh import MeshError, load, prepare, write_stl

ROOT = Path(__file__).resolve().parents[1]


def json_write(path: Path, data: dict) -> None:
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2, allow_nan=False)+"\n", encoding="utf-8")


def backend() -> tuple[Path, dict]:
    lock = json.loads((ROOT / "backend.lock.json").read_text(encoding="utf-8"))
    engine = (ROOT / lock["engine"]).resolve()
    if not engine.is_relative_to((ROOT / ".runtime").resolve()):
        raise MeshError("Engine must be inside the locked local runtime")
    if hashlib.sha256(engine.read_bytes()).hexdigest() != lock["engineSha256"]:
        raise MeshError("Engine checksum mismatch")
    for name, digest in lock["runtimeFiles"].items():
        path = engine.parent / name
        if not path.resolve().is_relative_to(engine.parent.resolve()):
            raise MeshError("Invalid runtime manifest path")
        if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            raise MeshError(f"Runtime checksum mismatch: {name}")
    return engine, lock


def run_process(command: list[str], work: Path, prefix: str, timeout: float):
    # Children are native CLI/validator jobs; no shell, GUI, or global environment edits.
    with (work / f"{prefix}.stdout.log").open("wb") as out, (work / f"{prefix}.stderr.log").open("wb") as err:
        result = subprocess.run(command, stdout=out, stderr=err, timeout=timeout,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    return result.returncode, (work / f"{prefix}.stdout.log").read_text(encoding="utf-8", errors="replace")


def check_validation(validation: dict, serialization_error_mm: float, tolerance_mm: float) -> None:
    if (not validation["brepValid"] or validation["solids"] != 1 or validation["looseFaces"]
            or validation["freeEdges"] or validation["nonManifoldEdges"]
            or not validation["finitePositiveMass"] or not all(validation["outsideClassifiers"])):
        raise MeshError("STEP failed independent solid validity gates")
    deviation=validation["deviation"]
    sampled_max=max(deviation[key]["sampledMaxMm"] for key in ("meshToStepBoundary","stepBoundaryToMesh"))
    if not math.isfinite(sampled_max) or sampled_max+serialization_error_mm>tolerance_mm:
        raise MeshError(f"Sampled deviation budget exceeded: {sampled_max:g} mm")


def convert(input_path: Path, output: Path, *, unit: str | None = None,
            mode: str = "trueform", schema: str = "AP214", tolerance_mm: float = 0.02,
            serialization_mm: float = 0.001, timeout: float = 120., threads: int = 2,
            max_triangles: int = 200_000, sample_limit: int = 512) -> dict:
    input_path, output = input_path.resolve(), output.resolve()
    if mode not in ("trueform", "verbatim") or schema not in ("AP214", "AP242"):
        raise ValueError("Invalid mode or schema")
    if not all(math.isfinite(v) and v > 0 for v in (tolerance_mm, serialization_mm, timeout)):
        raise ValueError("Tolerances and timeout must be finite and positive")
    if threads < 1 or max_triangles < 1 or sample_limit < 2:
        raise ValueError("Thread and triangle limits must be positive")
    if output.suffix.lower() not in (".stp", ".step"):
        raise ValueError("Output must use .stp or .step")
    quality_path = output.with_suffix(".quality.json")
    if output == input_path or output.exists() or quality_path.exists():
        raise FileExistsError("Output or quality report already exists; choose a new path")
    output.parent.mkdir(parents=True, exist_ok=True)
    work = output.parent / (".meshstep-" + uuid.uuid4().hex)
    work.mkdir()
    start = time.monotonic()
    report = {"schema": "cgr.meshstep.quality.v1", "accepted": False, "status": "running",
              "input": str(input_path), "output": str(output), "workDirectory": str(work),
              "requested": {"mode": mode, "stepSchema": schema, "unit": unit,
                            "sampledDeviationLimitMm": tolerance_mm,
                            "stlSerializationLimitMm": serialization_mm,
                            "validationSamples":sample_limit,
                            "timeoutSecondsPerProcess": timeout, "threads": threads},
              "appearancePreserved": False, "catiaAcceptance": "not run",
              "errors": []}
    stage = "input"
    try:
        report["inputSha256"] = hashlib.sha256(input_path.read_bytes()).hexdigest()
        original = load(input_path, stl_unit=unit)
        if len(original.triangles) > max_triangles:
            raise MeshError(f"Triangle budget exceeded: {len(original.triangles)} > {max_triangles}")
        report["objectId"] = original.object_id
        report["sourceUnit"] = original.source_unit
        report["outputUnit"] = "mm"
        report["coordinateFrame"] = "model-local; no assembly transform applied"
        if original.provenance:
            report["sourceProvenance"] = original.provenance
            report["coordinateFrame"] = original.provenance.get("coordinateSpace", report["coordinateFrame"])
        if original.source_triangle_ids is not None:
            report["sourceTriangleIds"] = original.source_triangle_ids
        mesh, audit = prepare(original, min(serialization_mm, tolerance_mm/4))
        report["inputAudit"] = audit
        mesh_path, stl_path = work / "input.mesh.json", work / "input.stl"
        json_write(mesh_path, {"schema": "cgr.mesh.v1", "objectId": mesh.object_id,
                              "unit": "mm", "vertices": mesh.vertices, "triangles": mesh.triangles})
        write_stl(mesh, stl_path)
        stage = "engine"
        executable, lock = backend()
        report["backend"] = {k: lock[k] for k in ("project", "tag", "sourceCommit", "buildOrigin", "engineSha256")}
        candidate = work / "candidate.stp"
        command = [str(executable), str(stl_path), "-o", str(candidate), "--engine", mode,
                   "--schema", schema, "--units", "mm", "--threads", str(threads), "--quiet"]
        if mode == "trueform":
            command += ["--smooth-tol", str(tolerance_mm/2)]
        report["engineCommand"] = command
        code, stdout = run_process(command, work, "engine", timeout)
        lines = [line[7:] for line in stdout.splitlines() if line.startswith("RESULT ")]
        if len(lines) != 1:
            raise MeshError("Engine did not emit exactly one RESULT contract")
        result = json.loads(lines[0])
        report["engineResult"], report["engineExitCode"] = result, code
        if code not in (0, 2) or not result.get("ok") or not candidate.is_file():
            raise MeshError("Engine failed to produce a STEP candidate")
        if result.get("solids") != 1 or result.get("openShells") != 0 or not result.get("watertight"):
            raise MeshError("Engine result is not one closed solid")
        stage = "independent-validation"
        validation_path, request_path = work / "validation.json", work / "validation-request.json"
        json_write(request_path, {"step": str(candidate), "mesh": str(mesh_path),
                                  "report": str(validation_path), "sampleLimit": sample_limit,
                                  "tessellationMm": min(0.005, tolerance_mm/8)})
        code, _ = run_process([sys.executable, str(ROOT / "tools/validate_step.py"), str(request_path)],
                              work, "validation", timeout)
        if code or not validation_path.exists():
            raise MeshError("Independent STEP validation failed; see validation.stderr.log")
        validation = json.loads(validation_path.read_text(encoding="utf-8"))
        report["validation"] = validation
        check_validation(validation,audit["serializationMaxErrorMm"],tolerance_mm)
        report["meshVsStepVolumeRelativeDifference"] = abs(validation["volumeMm3"] / abs(audit["signedVolumeMm3"]) - 1)
        analytic = sum(count for name, count in validation["surfaceTypes"].items() if name != "Plane")
        report["representation"] = ("hybrid-or-analytic-solid" if analytic else "planar-or-faceted-solid")
        report["stepSha256"] = hashlib.sha256(candidate.read_bytes()).hexdigest()
        report["stepBytes"] = candidate.stat().st_size
        stage = "publish"
        # Candidate is a single file inside this output directory, not a recursive move.
        if candidate.resolve().parent != work.resolve() or output.parent != work.parent:
            raise MeshError("Unexpected publication path")
        # Windows rename is atomic and refuses an existing destination. Hard links are
        # disallowed in the desktop sandbox; do not replace them with an overwrite move.
        if os.name == "nt":
            os.rename(candidate, output)
        else:
            os.link(candidate, output)
        report["accepted"] = True
        report["status"] = "accepted-with-engine-warnings" if result.get("warnings") else "accepted"
    except (MeshError, ValueError, OSError, KeyError, TypeError, subprocess.TimeoutExpired) as error:
        report["status"] = "rejected"
        if isinstance(error, MeshError) and error.audit is not None:
            report["inputAudit"] = error.audit
        report["errors"].append({"stage": stage, "type": type(error).__name__, "message": str(error)})
    finally:
        report["elapsedSeconds"] = time.monotonic() - start
        json_write(quality_path, report)
    return report
