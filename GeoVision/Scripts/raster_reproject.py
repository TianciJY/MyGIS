import argparse
import math
import os
import uuid
import json
import shutil

import numpy as np
import rasterio
from rasterio.crs import CRS
from rasterio.enums import ColorInterp, Resampling
from rasterio.vrt import WarpedVRT
from rasterio.warp import calculate_default_transform
from rasterio.windows import Window


RESAMPLING_METHODS = {
    "nearest": Resampling.nearest,
    "bilinear": Resampling.bilinear,
    "cubic": Resampling.cubic,
    "lanczos": Resampling.lanczos,
}

WINDOW_SIZE = 1024


def parse_crs(value):
    text = value.strip()
    if text.isdigit():
        text = f"EPSG:{text}"
    try:
        return CRS.from_user_input(text)
    except Exception as exc:
        raise ValueError(f"无法识别目标坐标系：{value}") from exc


def iter_windows(width, height):
    for row_off in range(0, height, WINDOW_SIZE):
        window_height = min(WINDOW_SIZE, height - row_off)
        for col_off in range(0, width, WINDOW_SIZE):
            window_width = min(WINDOW_SIZE, width - col_off)
            yield Window(col_off, row_off, window_width, window_height)


def copy_metadata(src, dst, resampling):
    # Statistics and histograms describe the old pixel grid, not this output.
    def relevant(tags):
        return {key: value for key, value in tags.items()
                if not key.upper().startswith(('STATISTICS_', 'HISTOGRAM_'))}
    default_tags = relevant(src.tags())
    if default_tags:
        dst.update_tags(**default_tags)

    for band_index in range(1, src.count + 1):
        band_tags = relevant(src.tags(band_index))
        if band_tags:
            dst.update_tags(band_index, **band_tags)

    try:
        dst.descriptions = src.descriptions
    except Exception:
        pass
    try:
        dst.units = src.units
    except Exception:
        pass
    try:
        dst.scales = src.scales
        dst.offsets = src.offsets
    except Exception:
        pass
    try:
        dst.colorinterp = src.colorinterp
    except Exception:
        pass

    if src.count == 1 and resampling == Resampling.nearest:
        try:
            color_map = src.colormap(1)
            if color_map:
                dst.write_colormap(1, color_map)
        except Exception:
            pass


def plan_grid(src, target_crs, resolution):
    if src.crs is None:
        raise ValueError('输入影像没有坐标系；仅有 RPC 的影像需要正射处理，不能随意定义投影')
    if not (target_crs.is_geographic or target_crs.is_projected):
        raise ValueError('目标必须是地理或投影坐标系')
    if resolution is not None and (not math.isfinite(resolution) or resolution <= 0):
        raise ValueError('目标像元大小必须是大于 0 的有限数字')
    transform, width, height = calculate_default_transform(
        src.crs, target_crs, src.width, src.height, *src.bounds,
        **({'resolution': resolution} if resolution is not None else {}))
    width, height = int(width), int(height)
    if width <= 0 or height <= 0:
        raise ValueError(f'目标网格尺寸无效：{width}×{height}')
    estimated = width * height * src.count * np.dtype(src.dtypes[0]).itemsize
    if estimated > 2 * 1024**4:
        raise ValueError('目标分辨率会生成超过 2 TiB 的影像，请增大目标像元大小')
    return transform, width, height, estimated


def preview(input_path, output_path, target_crs, resolution):
    with rasterio.open(input_path) as src:
        transform, width, height, estimated = plan_grid(src, target_crs, resolution)
    directory = os.path.dirname(os.path.abspath(output_path))
    while not os.path.isdir(directory):
        parent = os.path.dirname(directory)
        if parent == directory:
            raise ValueError('无法确定输出磁盘')
        directory = parent
    free = shutil.disk_usage(directory).free
    return dict(Width=width, Height=height, PixelX=abs(transform.a), PixelY=abs(transform.e),
                EstimatedBytes=estimated, FreeBytes=free,
                RecommendedBytes=int(estimated * 1.1 + width * height + 64 * 1024**2))


def commit_output(temp_path, output_path):
    token = uuid.uuid4().hex
    backups, installed = [], []
    try:
        for suffix in ('.msk', '.ovr', '.aux.xml', '.msk.ovr'):
            path = output_path + suffix
            if os.path.exists(path):
                backup = path + '.' + token + '.backup'
                os.replace(path, backup)
                backups.append((path, backup))
        if os.path.exists(temp_path + '.msk'):
            os.replace(temp_path + '.msk', output_path + '.msk')
            installed.append(output_path + '.msk')
        # Replace atomically, never unlink the previous raster first.
        os.replace(temp_path, output_path)
    except BaseException:
        for path in installed:
            os.remove(path)
        for path, backup in reversed(backups):
            os.replace(backup, path)
        raise
    for _, backup in backups:
        try:
            os.remove(backup)
        except OSError:
            pass  # A recoverable backup is preferable to failing after commit.


def reproject_raster(input_path, output_path, target_crs, resampling, resolution, cancel_file=None):
    def check_cancel():
        if cancel_file and os.path.exists(cancel_file):
            raise InterruptedError('用户取消重投影；未提交的临时结果将被清理')
    check_cancel()
    output_path = os.path.abspath(output_path)
    if os.path.normcase(os.path.realpath(input_path)) == os.path.normcase(os.path.realpath(output_path)):
        raise ValueError('输出文件不能覆盖输入影像')
    if os.path.splitext(output_path)[1].lower() not in ('.tif', '.tiff'):
        raise ValueError('输出必须是 GeoTIFF（.tif/.tiff）')
    output_dir = os.path.dirname(output_path)
    os.makedirs(output_dir, exist_ok=True)

    token = uuid.uuid4().hex
    temp_path = os.path.join(
        output_dir,
        f".{os.path.basename(output_path)}.{token}.tmp.tif",
    )
    temp_mask_path = temp_path + ".msk"

    try:
        with rasterio.open(input_path) as src:
            transform, width, height, estimated_bytes = plan_grid(src, target_crs, resolution)
            check_cancel()
            available = shutil.disk_usage(output_dir).free
            required = estimated_bytes * 1.1 + width * height + 64 * 1024**2
            if available < required:
                raise ValueError(f'输出磁盘空间不足：建议预留 {required / 1024**3:.2f} GiB，'
                                 f'当前可用 {available / 1024**3:.2f} GiB。请另选输出盘或增大像元大小。')

            profile = src.profile.copy()
            profile.update(
                driver="GTiff",
                crs=target_crs,
                transform=transform,
                width=width,
                height=height,
                tiled=True,
                blockxsize=512,
                blockysize=512,
                compress="deflate",
                predictor=3 if np.issubdtype(np.dtype(src.dtypes[0]), np.floating) else 2,
                BIGTIFF="IF_SAFER",
            )

            vrt_options = {
                "crs": target_crs,
                "transform": transform,
                "width": width,
                "height": height,
                "resampling": resampling,
                "warp_mem_limit": 512,
            }
            if src.nodata is not None:
                vrt_options["src_nodata"] = src.nodata
                vrt_options["nodata"] = src.nodata

            # An alpha band describes the actual warped source footprint even
            # when every source pixel is valid and no NoData was declared.
            # It is used only for the mask; output band count stays unchanged.
            if ColorInterp.alpha not in src.colorinterp:
                vrt_options['add_alpha'] = True

            print(f"Source CRS: {src.crs}", flush=True)
            print(f"Target CRS: {target_crs}", flush=True)
            print(f"Target grid: {width}x{height}", flush=True)

            total_pixels = width * height
            completed_pixels = 0
            last_percent = -1

            with rasterio.Env(GDAL_TIFF_INTERNAL_MASK=True), WarpedVRT(src, **vrt_options) as vrt:
                with rasterio.open(temp_path, "w", **profile) as dst:
                    copy_metadata(src, dst, resampling)
                    for window in iter_windows(width, height):
                        check_cancel()
                        data = vrt.read(indexes=src.indexes, window=window)
                        dst.write(data, window=window)
                        dst.write_mask(vrt.dataset_mask(window=window), window=window)

                        completed_pixels += int(window.width * window.height)
                        percent = min(99, int(completed_pixels * 99 / total_pixels))
                        if percent > last_percent:
                            print(f"Reproject: {percent}%", flush=True)
                            last_percent = percent

        check_cancel()
        # Do not interrupt the small commit transaction after this point.
        commit_output(temp_path, output_path)
        print("Reproject: 100%", flush=True)
    except Exception:
        for path in (temp_path, temp_mask_path):
            try:
                if os.path.exists(path):
                    os.remove(path)
            except OSError:
                pass
        raise


def main():
    parser = argparse.ArgumentParser(description="GeoVision raster reprojection")
    parser.add_argument("--input", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--target-crs", required=True)
    parser.add_argument('--inspect', action='store_true', help='Print output grid/space estimate without writing data')
    parser.add_argument('--cancel-file', help='Cooperative cancellation marker checked between raster windows')
    parser.add_argument(
        "--resampling",
        choices=tuple(RESAMPLING_METHODS),
        default="bilinear",
    )
    parser.add_argument(
        "--resolution",
        type=float,
        help="Optional square target pixel size in target CRS units",
    )
    args = parser.parse_args()

    input_path = os.path.abspath(args.input)
    output_path = os.path.abspath(args.output)
    if input_path.lower() == output_path.lower():
        raise ValueError("输出文件不能覆盖输入影像")

    if args.resolution is not None and (
        not math.isfinite(args.resolution) or args.resolution <= 0
    ):
        raise ValueError("目标像元大小必须是大于 0 的有限数字")

    target_crs = parse_crs(args.target_crs)
    if args.inspect:
        print(json.dumps(preview(input_path, output_path, target_crs, args.resolution)), flush=True)
        return
    resampling = RESAMPLING_METHODS[args.resampling]
    reproject_raster(
        input_path,
        output_path,
        target_crs,
        resampling,
        args.resolution,
        args.cancel_file,
    )
    print(f"Saved to: {os.path.abspath(args.output)}", flush=True)


if __name__ == "__main__":
    main()
