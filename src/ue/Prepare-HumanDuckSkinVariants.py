import json
import os
from pathlib import Path
import runpy

import unreal

role = os.environ["HUMANDUCK_EMBEDDED_SKIN_ROLE"]
result = Path(os.environ["HUMANDUCK_EMBEDDED_SKIN_REPORT"])
error, packages = unreal.HumanDuckOfflineAssemblyLibrary.prepare_embedded_skin_variants(role)
if error:
    raise RuntimeError(error)
result.write_text(json.dumps({"packages": list(packages)}, indent=2), encoding="utf-8")
if script := os.environ.get("HUMANDUCK_EYELASH_SCRIPT"):
    runpy.run_path(script, run_name="__main__")
