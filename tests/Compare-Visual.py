"""Compare fixed-camera captures from VisualComparisonProbe (NumPy and Pillow).

Usage: python Compare-Visual.py native-dir before-dir after-dir output-dir
Only matching, jointly visible surfaces drawn by TerraVista are scored. Sky,
void, native-distance boundary, and pixels at mismatched silhouettes are omitted.
The metrics describe this static scene; they are not a frame-rate benchmark.
"""

import argparse
import json
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter


def capture(directory):
    metadata = json.loads((directory / "comparison.json").read_text(encoding="utf-8-sig"))
    width, height = metadata["Width"], metadata["Height"]

    def array(name, channels=1):
        return np.fromfile(directory / f"{name}.f32", dtype=np.float32).reshape(height, width, channels)

    return {
        "metadata": metadata,
        "positions": array("positions", 4)[..., :3],
        "colors": array("opaque-colors", 4)[..., :3],
        "depth": array("depth-after")[..., 0],
        "changed": array("depth-before")[..., 0] != array("depth-after")[..., 0],
        "screenshot": Image.open(directory / "comparison.png").convert("RGB"),
    }


def lighting_difference(reference, sample, mask):
    weights = np.array([0.2126, 0.7152, 0.0722])
    a, b = reference[mask].astype(np.float64), sample[mask].astype(np.float64)
    if len(a) == 0:
        return {"Pixels": 0}
    la, lb = a @ weights, b @ weights
    error = np.abs(b - a)
    return {
        "Pixels": int(len(a)),
        "ReferenceMeanLuma": float(la.mean()),
        "SampleMeanLuma": float(lb.mean()),
        "MeanLumaRatio": float(lb.mean() / max(la.mean(), 1e-9)),
        "MeanAbsoluteRgbDifference": float(error.mean()),
        "AbsoluteLumaDifferenceP50P95": np.quantile(np.abs(lb - la), [0.5, 0.95]).tolist(),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("native", "before", "after", "output"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    captures = [capture(getattr(args, key)) for key in ("native", "before", "after")]
    native, before, after = captures
    metadata = [item["metadata"] for item in captures]
    consistent = ["Width", "Height", "Camera", "Pitch", "Yaw", "World", "MapHeight", "Fov", "Hour",
                  "Daylight", "Ambient", "Shadows", "Ssao", "SmoothShadows", "Clouds"]
    for key in consistent:
        if any(item[key] != metadata[0][key] for item in metadata[1:]):
            raise ValueError(f"Comparison setup differs: {key}")
    for key in ("View", "Projection"):
        if any(not np.allclose(item[key], metadata[0][key], atol=1e-6) for item in metadata[1:]):
            raise ValueError(f"Camera transform differs: {key}")
    if metadata[0]["TerraVista"] or metadata[0]["NativeDistance"] < 512:
        raise ValueError("Reference must use native high view distance without TerraVista")
    if any(not item["TerraVista"] or item["NativeDistance"] != 32 for item in metadata[1:]):
        raise ValueError("Both low-distance captures must use TerraVista at distance 32")

    eye = native["positions"]
    view = np.array(metadata[0]["View"]).reshape(4, 4, order="F")
    inverse = np.linalg.inv(view)
    relative = eye @ inverse[:3, :3].T + inverse[:3, 3]
    distance = np.hypot(relative[..., 0], relative[..., 2])
    valid = (eye[..., 2] < -0.1) & np.isfinite(eye).all(axis=2) & (native["depth"] < 1)
    # Stay inside the reference draw-distance boundary, and outside native32.
    valid &= (distance >= 64) & (distance < 448)
    raw_count = int(valid.sum())
    errors = []
    for item in (before, after):
        difference = np.linalg.norm(eye - item["positions"], axis=2)
        errors.append(difference)
        valid &= (item["positions"][..., 2] < -0.1) & (item["depth"] < 1)
        valid &= item["changed"] & np.isfinite(difference) & (difference < 1)
    # Exclude single-pixel silhouette edges where animations and sampling differ.
    mask_image = Image.fromarray(valid.astype(np.uint8) * 255).filter(ImageFilter.MinFilter(3))
    mask = np.asarray(mask_image) != 0
    if int(mask.sum()) < 10000:
        raise ValueError("Insufficient common visible LOD surface for a useful comparison")

    screenshot_colors = [np.asarray(item["screenshot"], dtype=np.float32)[::-1] / 255 for item in captures]
    results = {}
    for name, item, screenshot in zip(("Before", "After"), (before, after), screenshot_colors[1:]):
        results[name] = {
            "OpaqueAttachmentRgb": lighting_difference(native["colors"], item["colors"], mask),
            "FinalScreenshotSrgb": lighting_difference(screenshot_colors[0], screenshot, mask),
            "ByHorizontalDistance": {
                f"{low}-{high}": lighting_difference(native["colors"], item["colors"], mask & (distance >= low) & (distance < high))
                for low, high in ((64, 128), (128, 256), (256, 448))
            },
        }
    report = {
        "Reference": str(args.native), "Before": str(args.before), "After": str(args.after),
        "MatchingSettings": {key: metadata[0][key] for key in consistent},
        "NativeDistances": [item["NativeDistance"] for item in metadata],
        "FogDensity": [item["FogDensity"] for item in metadata],
        "ShadowIntensity": [item["NativeShadowIntensity"] for item in metadata],
        "NativeCandidatePixels": raw_count, "CommonSurfacePixels": int(mask.sum()),
        "Notes": [
            "Masks use the same pixel and an eye-space surface-position difference below one block in all three captures.",
            "Only opaque surfaces visible in native512 and drawn by TerraVista32 are scored; a one-pixel mask erosion omits boundaries.",
            "Opaque attachment values and final screenshot sRGB values are reported separately; ratios are not physical light measurements.",
            "Native game fog depends on view distance; the captured densities are included rather than hidden by a custom fog override.",
            "Material sampling and animation can differ. This single fixed-camera comparison cannot establish all-weather correctness or frame-rate targets.",
        ],
        "Results": results,
    }
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "visual-comparison.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    Image.fromarray(mask.astype(np.uint8)[::-1] * 255).save(args.output / "common-surface-mask.png")

    width, height = 960, 540
    combined = Image.new("RGB", (width * 3, height + 32), "#151515")
    draw = ImageDraw.Draw(combined)
    for index, (label, item) in enumerate(zip(("Native 512", "TerraVista 32 before", "TerraVista 32 after"), captures)):
        combined.paste(item["screenshot"].resize((width, height), Image.Resampling.LANCZOS), (index * width, 32))
        draw.text((index * width + 12, 9), label, fill="white")
    combined.save(args.output / "visual-comparison.png")
    print(json.dumps({"CommonSurfacePixels": report["CommonSurfacePixels"], "Results": results}, indent=2))


if __name__ == "__main__":
    main()
