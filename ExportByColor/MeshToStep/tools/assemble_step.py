from pathlib import Path
import json
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from meshstep.assembly import combine

if __name__=='__main__':
    request=json.loads(Path(sys.argv[1]).read_text(encoding='utf-8'))
    report=combine(request)
    Path(request['report']).write_text(json.dumps(report,indent=2)+'\n',encoding='utf-8')
