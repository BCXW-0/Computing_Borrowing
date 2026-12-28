"""Run the verified return through existing ComfyUI nodes entirely on the borrower."""
import hashlib
import json
from pathlib import Path
import sys
import time

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
from verify_field import verify


class JieSuanField:
    """Map remote escape counts to an RGB image tensor. The directory is bound locally."""
    RETURN_TYPES = ("IMAGE",)
    FUNCTION = "color"
    CATEGORY = "JieSuan"

    def __init__(self, field):
        self.field = field

    def color(self):
        import torch
        # Soft ink, teal and copper contours, with a dark interior.
        stops = np.array([0, 5, 9, 15, 25, 40, 68, 106, 156, 225, 330, 450, 610, 768, 900, 960])
        palette = np.array([
            [4, 9, 26], [7, 19, 43], [10, 39, 71], [15, 65, 97],
            [20, 121, 144], [61, 183, 177], [205, 237, 211], [255, 211, 141],
            [230, 102, 53], [121, 41, 71], [52, 24, 78], [18, 30, 73],
            [23, 80, 117], [117, 200, 183], [233, 190, 124], [4, 9, 23]])
        rgb = np.stack([np.interp(self.field, stops, ch) for ch in palette.T], axis=-1)
        return (torch.from_numpy((rgb / 255).astype(np.float32)).unsqueeze(0),)


def finish(root, comfy):
    t0 = time.perf_counter()
    field, report = verify(root)
    return render_nodes(root, comfy, field, report, t0)


def render_nodes(root, comfy, field, report, t0):
    checked = time.perf_counter()
    sys.path.insert(0, str(comfy))
    sys.argv = ["main.py", "--cpu", "--offline", "--disable-all-custom-nodes", "--disable-metadata"]
    import comfy.options as options
    options.enable_args_parsing()
    import nodes
    import folder_paths
    import torch
    torch.set_num_threads(2)
    destination = root / "ComfyUI"
    destination.mkdir(exist_ok=True)
    folder_paths.set_output_directory(str(destination))
    ready = time.perf_counter()
    with torch.inference_mode():
        pixels, = JieSuanField(field).color()
        scaled, = nodes.ImageScale().upscale(pixels, "lanczos", 1280, 896, "disabled")
        saved = nodes.SaveImage().save_images(scaled, filename_prefix="JieSuan-Current")
    path = destination / saved["ui"]["images"][0]["filename"]
    with Image.open(path) as img:
        img.load()
        if img.size != (1280, 896) or img.mode != "RGB" or "prompt" in img.info or "workflow" in img.info:
            raise ValueError("image verification failed")
    report.update(image=path.name, image_sha256=hashlib.sha256(path.read_bytes()).hexdigest(),
                  verify_seconds=round(checked-t0, 3), local_import_seconds=round(ready-checked, 3),
                  local_nodes_seconds=round(time.perf_counter()-ready, 3),
                  graph=["JieSuanField", "ImageScale", "SaveImage"])
    path.with_suffix(".json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps(report))


if __name__ == "__main__":
    finish(Path(sys.argv[1]).resolve(strict=True), Path(sys.argv[2]).resolve(strict=True))
