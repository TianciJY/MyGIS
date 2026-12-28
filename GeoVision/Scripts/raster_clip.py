import argparse
import json
import os
import math
import sys
import tempfile
import uuid
from pathlib import Path
from contextlib import ExitStack

import numpy as np
import rasterio
from rasterio.enums import MaskFlags, Resampling
from rasterio.features import geometry_window, rasterize
from rasterio.windows import Window, from_bounds
from rasterio.warp import transform_geom
from rasterio.vrt import WarpedVRT
from rasterio.errors import WindowError

# Windows embeddable Python does not always add the script directory.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from raster_reproject import commit_output, copy_metadata

BLOCK_SIZE = 512


def iter_blocks(width, height, block_size=BLOCK_SIZE):
    if not 1 <= block_size <= 4096:
        raise ValueError('处理块大小必须在 1 到 4096 之间')
    for row in range(0, height, block_size):
        for col in range(0, width, block_size):
            yield Window(col, row, min(block_size, width - col), min(block_size, height - row))


def write_windowed(src, output_path, source_window, geometries=None,
                   block_size=BLOCK_SIZE, cancel_file=None, reference_mask_path=None,
                   require_inside=False, progress_start=0):
    def check_cancel():
        if cancel_file and os.path.exists(cancel_file):
            raise InterruptedError('用户取消裁剪，未完成结果已清理')

    check_cancel()
    output_path = os.path.abspath(output_path)
    if os.path.normcase(os.path.realpath(src.name)) == os.path.normcase(os.path.realpath(output_path)):
        raise ValueError('输出文件不能覆盖输入影像')
    if os.path.splitext(output_path)[1].lower() not in ('.tif', '.tiff'):
        raise ValueError('输出文件必须是 GeoTIFF（.tif/.tiff）')
    width, height = int(source_window.width), int(source_window.height)
    if width <= 0 or height <= 0:
        raise ValueError('裁剪范围没有有效像元')
    output_dir = os.path.dirname(output_path)
    os.makedirs(output_dir, exist_ok=True)
    staged = os.path.join(output_dir, f'.{os.path.basename(output_path)}.{uuid.uuid4().hex}.clip.tmp.tif')
    boundary_path = staged + '.boundary.tif'
    transform = src.window_transform(source_window)
    profile = src.profile.copy()
    profile.update(driver='GTiff', width=width, height=height, transform=transform,
                   tiled=True, blockxsize=512, blockysize=512, compress='deflate', BIGTIFF='IF_SAFER')
    total_pixels = width * height
    completed, last_percent, any_inside = 0, -1, False
    fill_value = src.nodata if src.nodata is not None else 0
    # If per-band NoData already describes validity, retain those independent
    # masks. A shared dataset mask would override them and turn a missing value
    # in one band into a valid pixel merely because another band is valid.
    write_dataset_mask = src.nodata is None or any(
        MaskFlags.per_dataset in flags for flags in src.mask_flag_enums)
    print(f'Clip: {progress_start}% 分块裁剪', flush=True)
    try:
        # Cache and work buffers are bounded independently of total image size.
        with rasterio.Env(GDAL_CACHEMAX=128 * 1024**2, GDAL_NUM_THREADS='2', GDAL_TIFF_INTERNAL_MASK=True), ExitStack() as stack:
            boundary = None
            reference_mask = None
            if reference_mask_path is not None:
                mask_source = stack.enter_context(rasterio.open(reference_mask_path))
                reference_mask = stack.enter_context(WarpedVRT(
                    mask_source, crs=src.crs, transform=transform, width=width, height=height,
                    src_nodata=0, nodata=0, resampling=Resampling.nearest, warp_mem_limit=64,
                    tolerance=1e-8))
            if geometries is not None:
                # Rasterio's dataset-output API lets GDAL rasterize directly to
                # disk, using its bounded cache. One global transform avoids
                # floating-point / Bresenham edge differences between tiles.
                # No output-sized NumPy mask is created.
                print(f'Clip: {progress_start}% 正在生成磁盘边界掩膜...', flush=True)
                rasterize(geometries, default_value=1, dtype='uint8', transform=transform,
                          all_touched=False, dst_path=boundary_path,
                          dst_kwds=dict(driver='GTiff', width=width, height=height, count=1,
                                        transform=transform, crs=src.crs, tiled=True,
                                        blockxsize=512, blockysize=512, compress='deflate', BIGTIFF='IF_SAFER'))
                check_cancel()
                boundary = stack.enter_context(rasterio.open(boundary_path))
            with rasterio.open(staged, 'w', **profile) as dst:
                copy_metadata(src, dst, Resampling.nearest)
                for block in iter_blocks(width, height, block_size):
                    check_cancel()
                    read_window = Window(source_window.col_off + block.col_off,
                                         source_window.row_off + block.row_off, block.width, block.height)
                    shape = (int(block.height), int(block.width))
                    inside = (boundary.read(1, window=block) > 0
                              if boundary is not None else np.ones(shape, dtype=bool))
                    if reference_mask is not None:
                        inside &= reference_mask.read(1, window=block) > 0
                    any_inside = any_inside or bool(inside.any())
                    valid = ((src.dataset_mask(window=read_window) > 0) & inside
                             if write_dataset_mask else None)
                    # One band at a time also bounds memory for hyperspectral data.
                    for band in src.indexes:
                        check_cancel()
                        data = src.read(band, window=read_window, masked=True)
                        pixels = data.data
                        invalid = np.ma.getmaskarray(data) | ~inside
                        pixels[invalid] = fill_value
                        dst.write(pixels, band, window=block)
                    if valid is not None:
                        dst.write_mask(valid.astype('uint8') * 255, window=block)
                    completed += int(block.width) * int(block.height)
                    percent = min(99, progress_start + completed * (99 - progress_start) // total_pixels)
                    if percent > last_percent:
                        print(f'Clip: {percent}% 分块裁剪', flush=True)
                        last_percent = percent
        check_cancel()
        if require_inside and not any_inside:
            raise ValueError('参考栅格边界内没有与输入影像重叠的有效像元（按输入像元中心判断），未生成结果')
        commit_output(staged, output_path)
        print('Clip: 100% 裁剪完成', flush=True)
    finally:
        for suffix in ('', '.msk', '.aux.xml', '.boundary.tif', '.boundary.tif.aux.xml'):
            path = staged + suffix
            if os.path.exists(path):
                try:
                    os.remove(path)
                except OSError:
                    pass


def clip_by_extent(src, output_path, bounds, *, block_size=BLOCK_SIZE, cancel_file=None):
    window = from_bounds(*bounds, transform=src.transform)
    window = window.round_offsets().round_lengths()
    full = Window(0, 0, src.width, src.height)
    window = window.intersection(full)
    if window.width <= 0 or window.height <= 0:
        raise ValueError("裁剪范围与影像没有重叠区域")

    write_windowed(src, output_path, window, block_size=block_size, cancel_file=cancel_file)


def clip_by_cutline(src, output_path, cutline_path, *, block_size=BLOCK_SIZE, cancel_file=None):
    with open(cutline_path, "r", encoding="utf-8") as stream:
        payload = json.load(stream)

    geometries = payload.get("geometries") or []
    if not geometries:
        raise ValueError("矢量图层中没有可用于裁剪的面要素")

    vector_crs = payload.get("crs")
    if vector_crs and src.crs and str(src.crs) != vector_crs:
        geometries = [
            transform_geom(vector_crs, src.crs, geometry)
            for geometry in geometries
        ]

    # Same default crop envelope / center-pixel rasterization as mask(crop=True),
    # but never allocate an image-sized raster or geometry mask.
    window = geometry_window(src, geometries)
    write_windowed(src, output_path, window, geometries,
                   block_size=block_size, cancel_file=cancel_file)


def check_cancelled(cancel_file):
    if cancel_file and os.path.exists(cancel_file):
        raise InterruptedError('用户取消裁剪，未完成结果已清理')


def validate_map_grid(dataset, label):
    if dataset.crs is None or not (dataset.crs.is_geographic or dataset.crs.is_projected):
        raise ValueError(f'{label}缺少明确的地图坐标系；仅有 RPC / GCP 的影像请先完成正射或地理定位')
    t = dataset.transform
    if not all(math.isfinite(v) for v in t) or not math.isfinite(t.determinant) or t.determinant == 0:
        raise ValueError(f'{label}的地理变换无效')
    if (abs(t.c) < 1e-6 and abs(t.f) < 1e-6 and abs(t.a - 1) < 1e-9
            and abs(abs(t.e) - 1) < 1e-9 and abs(t.b) < 1e-12 and abs(t.d) < 1e-12):
        raise ValueError(f'{label}仍是未定位的像素网格，不能仅凭坐标系标签裁剪；请先完成 RPC 正射或地理定位')


def reference_footprint(reference, target_crs):
    # Densify all four actual pixel edges BEFORE CRS transformation. Using
    # reference.bounds would include unwanted triangles for rotated rasters.
    corners = [(0, 0), (reference.width, 0), (reference.width, reference.height), (0, reference.height)]
    ring = []
    for i, start in enumerate(corners):
        end = corners[(i + 1) % 4]
        for step in range(128):
            fraction = step / 128
            ring.append(reference.transform * (start[0] + (end[0] - start[0]) * fraction,
                                                start[1] + (end[1] - start[1]) * fraction))
    ring.append(ring[0])
    geometry = {'type': 'Polygon', 'coordinates': [ring]}
    if reference.crs != target_crs:
        geometry = transform_geom(reference.crs, target_crs, geometry)
    if geometry['type'] != 'Polygon' or not all(
            math.isfinite(v) for ring in geometry['coordinates'] for xy in ring for v in xy):
        raise ValueError('参考栅格边界无法可靠转换到输入影像坐标系，请先重投影到共同的局部地图坐标系')
    return geometry


def create_reference_mask(reference, path, block_size, cancel_file):
    # A one-band, disk-backed mask preserves NoData / alpha / explicit masks
    # without polygonizing a large scene or reading its full resolution at once.
    with rasterio.Env(GDAL_CACHEMAX=64 * 1024**2):
        with rasterio.open(path, 'w', driver='GTiff', width=reference.width, height=reference.height,
                           count=1, dtype='uint8', crs=reference.crs, transform=reference.transform,
                           nodata=0, tiled=True, blockxsize=512, blockysize=512,
                           compress='deflate', BIGTIFF='IF_SAFER') as mask:
            completed, last_percent = 0, -1
            for block in iter_blocks(reference.width, reference.height, block_size):
                check_cancelled(cancel_file)
                mask.write(reference.dataset_mask(window=block), 1, window=block)
                completed += int(block.width * block.height)
                percent = completed * 25 // (reference.width * reference.height)
                if percent != last_percent:
                    print(f'Clip: {percent}% 正在读取参考栅格有效区域...', flush=True)
                    last_percent = percent


def clip_by_raster(src, output_path, reference_path, *, valid_only=False,
                   block_size=BLOCK_SIZE, cancel_file=None):
    check_cancelled(cancel_file)
    output_path = os.path.abspath(output_path)
    for protected in (src.name, reference_path):
        if (os.path.normcase(os.path.realpath(protected)) == os.path.normcase(os.path.realpath(output_path))
                or (os.path.exists(output_path) and os.path.samefile(protected, output_path))):
            raise ValueError('输出文件不能覆盖输入影像或参考栅格')
    validate_map_grid(src, '输入影像')
    with rasterio.open(reference_path) as reference:
        validate_map_grid(reference, '参考栅格')
        geometry = reference_footprint(reference, src.crs)
        try:
            window = geometry_window(src, [geometry])
        except WindowError as exc:
            raise ValueError('参考栅格与输入影像没有重叠区域') from exc
        check_cancelled(cancel_file)
        # All-valid reference rasters need no scan: zero-valued pixels are not
        # implicitly NoData. The footprint alone supplies their coverage.
        needs_mask = valid_only and not all(MaskFlags.all_valid in flags for flags in reference.mask_flag_enums)
        output_dir = os.path.dirname(output_path)
        os.makedirs(output_dir, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix='.geovision-reference-', dir=output_dir) as temporary:
            mask_path = os.path.join(temporary, 'validity.tif') if needs_mask else None
            if needs_mask:
                print('Clip: 0% 正在读取参考栅格有效区域...', flush=True)
                create_reference_mask(reference, mask_path, block_size, cancel_file)
            write_windowed(src, output_path, window, [geometry], block_size=block_size,
                           cancel_file=cancel_file, reference_mask_path=mask_path,
                           require_inside=True, progress_start=25 if needs_mask else 0)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--mode", choices=("extent", "cutline", "raster"), required=True)
    parser.add_argument("--bounds", nargs=4, type=float)
    parser.add_argument("--cutline-json")
    parser.add_argument('--block-size', type=int, default=BLOCK_SIZE)
    parser.add_argument('--cancel-file')
    parser.add_argument('--reference-raster')
    parser.add_argument('--reference-valid-only', action='store_true')
    args = parser.parse_args()

    input_path = os.path.abspath(args.input)
    output_path = os.path.abspath(args.output)
    if input_path.lower() == output_path.lower():
        raise ValueError("输出文件不能覆盖输入影像")

    with rasterio.open(input_path) as src:
        if args.mode == "extent":
            if not args.bounds:
                raise ValueError("范围裁剪缺少 bounds 参数")
            clip_by_extent(src, output_path, args.bounds, block_size=args.block_size, cancel_file=args.cancel_file)
        elif args.mode == 'raster':
            if not args.reference_raster:
                raise ValueError('缺少参考栅格文件')
            clip_by_raster(src, output_path, args.reference_raster, valid_only=args.reference_valid_only,
                           block_size=args.block_size, cancel_file=args.cancel_file)
        else:
            if not args.cutline_json:
                raise ValueError("矢量裁剪缺少 cutline-json 参数")
            clip_by_cutline(src, output_path, args.cutline_json, block_size=args.block_size, cancel_file=args.cancel_file)

    print(f"Saved to: {args.output}")


if __name__ == "__main__":
    main()
