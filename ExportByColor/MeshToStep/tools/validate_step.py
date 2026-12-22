from pathlib import Path
import json
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from meshstep.mesh import load
from meshstep.validate import inspect


def main():
    request = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    mesh = load(Path(request["mesh"]))
    report = inspect(Path(request["step"]), mesh,
                     sample_limit=request.get("sampleLimit", 512),
                     tessellation_mm=request.get("tessellationMm", 0.005))
    Path(request["report"]).write_text(json.dumps(report, indent=2, allow_nan=False)+"\n", encoding="utf-8")


if __name__ == "__main__":
    main()
