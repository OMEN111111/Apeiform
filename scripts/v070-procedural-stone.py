import argparse
import json
import os

import numpy as np
from PIL import Image


def periodic_fbm(seed, size, beta=1.6, highpass=1):
    rng = np.random.default_rng(seed)
    white = rng.normal(0.0, 1.0, (size, size))
    spectrum = np.fft.fft2(white)
    fy = np.fft.fftfreq(size)[:, None] * size
    fx = np.fft.fftfreq(size)[None, :] * size
    radius = np.sqrt(fx * fx + fy * fy)
    weighting = np.power(np.maximum(radius, 1.0), -beta)
    weighting[radius < highpass] = 0.0
    field = np.fft.ifft2(spectrum * weighting).real
    field -= field.min()
    if field.max() > 0:
        field /= field.max()
    return field.astype(np.float32)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("output_dir")
    parser.add_argument("--size", type=int, default=512)
    args = parser.parse_args()
    size = max(256, min(2048, args.size))
    os.makedirs(args.output_dir, exist_ok=True)

    broad = periodic_fbm(701, size, beta=2.4, highpass=1)
    medium = periodic_fbm(702, size, beta=1.65, highpass=3)
    fine = periodic_fbm(703, size, beta=0.85, highpass=8)
    vein_field = periodic_fbm(704, size, beta=1.15, highpass=2)
    pore_field = periodic_fbm(705, size, beta=0.55, highpass=18)

    height = 0.64 * broad + 0.28 * medium + 0.08 * fine
    vein = np.exp(-np.square((vein_field - 0.51) / 0.018))
    vein += 0.45 * np.exp(-np.square((vein_field - 0.44) / 0.012))
    pores = np.clip((0.19 - pore_field) / 0.10, 0.0, 1.0)
    height += 0.055 * vein - 0.11 * pores
    height = (height - height.min()) / max(1e-6, height.max() - height.min())

    warm_gray = np.array([0.63, 0.61, 0.56], dtype=np.float32)
    cool_gray = np.array([0.48, 0.49, 0.48], dtype=np.float32)
    color = cool_gray[None, None, :] + (warm_gray - cool_gray)[None, None, :] * height[..., None]
    color += 0.05 * (vein[..., None] - 0.15)
    color += 0.022 * (fine[..., None] - 0.5)
    color -= 0.07 * pores[..., None]
    base_color = Image.fromarray(np.clip(color * 255.0, 0, 255).astype(np.uint8), "RGB")

    rough = 0.54 + 0.28 * height + 0.13 * pores - 0.08 * vein
    roughness = Image.fromarray(np.clip(rough * 255.0, 90, 238).astype(np.uint8), "L")

    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 6.5
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 6.5
    nx = -dx
    ny = dy
    nz = np.sqrt(np.clip(1.0 - nx * nx - ny * ny, 0.08, 1.0))
    length = np.sqrt(nx * nx + ny * ny + nz * nz)
    normal_rgb = np.stack([nx / length * 0.5 + 0.5, ny / length * 0.5 + 0.5, nz / length * 0.5 + 0.5], axis=-1)
    normal = Image.fromarray(np.clip(normal_rgb * 255.0, 0, 255).astype(np.uint8), "RGB")

    paths = {
        "baseColor": os.path.join(args.output_dir, "StoneBaseColor.png"),
        "normal": os.path.join(args.output_dir, "StoneNormal.png"),
        "roughness": os.path.join(args.output_dir, "StoneRoughness.png"),
    }
    base_color.save(paths["baseColor"], optimize=True)
    normal.save(paths["normal"], optimize=True)
    roughness.save(paths["roughness"], optimize=True)
    print(json.dumps({"size": size, "textures": paths}, ensure_ascii=False))


if __name__ == "__main__":
    main()
