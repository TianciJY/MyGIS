import contextlib
import hashlib
import importlib.util
import io
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import numpy as np
import rasterio
from affine import Affine
from rasterio.enums import ColorInterp, Resampling
from rasterio.mask import mask
from rasterio.transform import from_origin, from_bounds
from rasterio.warp import reproject, transform_bounds, transform_geom

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('clip', ROOT / 'GeoVision/Scripts/raster_clip.py')
app = importlib.util.module_from_spec(spec)
spec.loader.exec_module(app)


class Bounded:
    def __init__(self, reader, size=512): self.reader, self.size = reader, size
    def __getattr__(self, name): return getattr(self.reader, name)
    def read(self, *args, **kwargs):
        self.check(kwargs); return self.reader.read(*args, **kwargs)
    def dataset_mask(self, *args, **kwargs):
        self.check(kwargs); return self.reader.dataset_mask(*args, **kwargs)
    def check(self, kwargs):
        window = kwargs.get('window')
        assert window is not None and 0 < window.width <= self.size and 0 < window.height <= self.size


class ReferenceClipTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='GeoVisionRasterReference-')
        self.root = Path(self.temp.name)
        self.source, self.reference, self.output = [self.root / p for p in ('输入.tif', '参考影像.tif', '裁剪结果.tif')]
        self.transform = from_origin(500000, 2500000, 2, 2)
        y, x = np.indices((1031, 1025))
        self.data = np.stack([(x + y + b * 100) % 60000 for b in range(4)]).astype('uint16')
        with rasterio.open(self.source, 'w', driver='GTiff', width=1025, height=1031, count=4,
                           dtype='uint16', crs='EPSG:32650', transform=self.transform) as dst:
            dst.write(self.data); dst.descriptions = ('B', 'G', 'R', 'NIR')
        self.make_reference()
        self.source_hash = self.digest(self.source)
        self.messages = io.StringIO()
        self.silence = contextlib.redirect_stdout(self.messages); self.silence.__enter__()

    def tearDown(self):
        self.silence.__exit__(None, None, None)
        self.temp.cleanup()

    @staticmethod
    def digest(path): return hashlib.sha256(path.read_bytes()).hexdigest()

    def make_reference(self, transform=None, crs='EPSG:32650', data=None, nodata=None, valid=None, alpha=False):
        if data is None: data = np.ones((1, 700, 710), dtype='uint8') * 100
        if data.ndim == 2: data = data[np.newaxis]
        with rasterio.open(self.reference, 'w', driver='GTiff', width=data.shape[2], height=data.shape[1],
                           count=data.shape[0], dtype=data.dtype, crs=crs,
                           transform=transform or from_origin(500200, 2499800, 2, 2), nodata=nodata) as dst:
            dst.write(data)
            if valid is not None: dst.write_mask(valid)
            if alpha: dst.colorinterp = (ColorInterp.gray, ColorInterp.alpha)

    def run_clip(self, valid_only=False, block_size=512):
        before = self.digest(self.reference)
        original_mask = app.create_reference_mask
        def bounded_mask(reference, path, size, cancel):
            return original_mask(Bounded(reference, size), path, size, cancel)
        with rasterio.open(self.source) as src, patch.object(app, 'create_reference_mask', side_effect=bounded_mask):
            app.clip_by_raster(Bounded(src, block_size), str(self.output), str(self.reference),
                               valid_only=valid_only, block_size=block_size)
        self.assertEqual(before, self.digest(self.reference))
        self.assertEqual(self.source_hash, self.digest(self.source))
        self.assertFalse(list(self.root.glob('.geovision-reference-*')))

    def compare(self, valid_only=False):
        with rasterio.open(self.source) as src, rasterio.open(self.reference) as ref, rasterio.open(self.output) as dst:
            corners = [ref.transform * p for p in [(0, 0), (ref.width, 0), (ref.width, ref.height), (0, ref.height), (0, 0)]]
            shape = {'type': 'Polygon', 'coordinates': [corners]}
            if ref.crs != src.crs:
                # Independently densify before the projection, as edge curvature
                # must not be replaced by a transformed bounding rectangle.
                dense = []
                for start, end in zip(corners[:-1], corners[1:]):
                    dense.extend([(start[0]+(end[0]-start[0])*t/128, start[1]+(end[1]-start[1])*t/128) for t in range(128)])
                dense.append(dense[0]); shape = transform_geom(ref.crs, src.crs, {'type': 'Polygon', 'coordinates': [dense]})
            expected, transform = mask(src, [shape], crop=True, filled=False)
            expected_mask = np.ma.getmaskarray(expected).copy()
            if valid_only:
                coverage = np.zeros((dst.height, dst.width), dtype='uint8')
                reproject(ref.dataset_mask(), coverage, src_transform=ref.transform, src_crs=ref.crs,
                          dst_transform=dst.transform, dst_crs=dst.crs, src_nodata=0, dst_nodata=0,
                          resampling=Resampling.nearest)
                expected_mask |= coverage[np.newaxis] == 0
            actual = dst.read(masked=True)
            np.testing.assert_array_equal(np.ma.getmaskarray(actual), expected_mask)
            np.testing.assert_array_equal(actual.data[~expected_mask], expected.data[~expected_mask])
            self.assertEqual(dst.transform, transform)
            self.assertEqual(dst.crs, src.crs)
            self.assertEqual(dst.dtypes, src.dtypes)
            self.assertEqual(dst.descriptions, src.descriptions)

    def test_axis_aligned_preserves_source_grid_and_pixels(self):
        self.run_clip(); self.compare()

    def test_rotated_reference_uses_polygon_not_bbox(self):
        self.make_reference(transform=from_origin(500900, 2499800, 2, 2) * Affine.rotation(27))
        self.run_clip(); self.compare()
        with rasterio.open(self.output) as ds: self.assertTrue(np.any(ds.dataset_mask() == 0))

    def test_rotated_input_grid_and_rotated_reference(self):
        with rasterio.open(self.source, 'r+') as src: src.transform = self.transform * Affine.rotation(-8)
        self.source_hash = self.digest(self.source)
        valid = np.ones((700, 710), dtype='uint8') * 255; valid[200:400, 200:400] = 0
        self.make_reference(transform=from_origin(500600, 2499800, 2, 2) * Affine.rotation(15), valid=valid)
        self.run_clip(True); self.compare(True)

    def test_different_crs_and_resolution(self):
        extent = transform_bounds('EPSG:32650', 'EPSG:4326', 500200, 2498400, 501620, 2499800)
        self.make_reference(transform=from_bounds(*extent, 710, 700), crs='EPSG:4326')
        self.run_clip(); self.compare()

    def test_different_crs_validity_mask(self):
        extent = transform_bounds('EPSG:32650', 'EPSG:4326', 500200, 2498400, 501620, 2499800)
        valid = np.ones((700, 710), dtype='uint8') * 255; valid[200:500, 250:450] = 0
        self.make_reference(transform=from_bounds(*extent, 710, 700), crs='EPSG:4326', valid=valid)
        self.run_clip(True); self.compare(True)

    def test_partial_overlap(self):
        self.make_reference(transform=from_origin(499800, 2500200, 2, 2))
        self.run_clip(); self.compare()

    def test_nodata_cutout(self):
        data = np.ones((700, 710), dtype='uint8') * 100; data[200:600, 300:500] = 0
        self.make_reference(data=data, nodata=0)
        self.run_clip(True); self.compare(True)

    def test_source_per_band_nodata_survives_reference_mask(self):
        with rasterio.open(self.source, 'r+') as src:
            src.nodata = 65535
            data = src.read(1); data[200:400, 200:400] = 65535; src.write(data, 1)
        self.source_hash = self.digest(self.source)
        valid = np.ones((700, 710), dtype='uint8') * 255; valid[400:500, 400:500] = 0
        self.make_reference(valid=valid)
        self.run_clip(True); self.compare(True)

    def test_multiband_reference_nodata_uses_dataset_validity(self):
        data = np.ones((2, 700, 710), dtype='uint8') * 100
        data[0, 200:400, 200:400] = 0; data[:, 400:500, 400:500] = 0
        self.make_reference(data=data, nodata=0)
        self.run_clip(True); self.compare(True)

    def test_reference_can_be_input_without_changing_it(self):
        with rasterio.open(self.source) as src:
            app.clip_by_raster(src, str(self.output), str(self.source))
        self.assertEqual(self.source_hash, self.digest(self.source))
        with rasterio.open(self.output) as dst: np.testing.assert_array_equal(dst.read(), self.data)

    def test_explicit_mask_cutout(self):
        valid = np.ones((700, 710), dtype='uint8') * 255; valid[200:400, 250:500] = 0
        self.make_reference(valid=valid); self.run_clip(True); self.compare(True)

    def test_alpha_transparency_cutout(self):
        data = np.ones((2, 700, 710), dtype='uint8') * 255; data[1, 200:400, 300:500] = 0
        self.make_reference(data=data, alpha=True); self.run_clip(True); self.compare(True)

    def test_zero_is_valid_without_nodata(self):
        self.make_reference(data=np.zeros((700, 710), dtype='uint8'))
        with patch.object(app, 'create_reference_mask', side_effect=AssertionError('all-valid reference must not scan')):
            with rasterio.open(self.source) as src: app.clip_by_raster(src, str(self.output), str(self.reference), valid_only=True)
        self.compare(True)

    def test_outer_boundary_does_not_read_reference_pixels(self):
        self.make_reference(data=np.zeros((700, 710), dtype='uint8'), nodata=0)
        with patch.object(app, 'create_reference_mask', side_effect=AssertionError('extent must not scan')):
            with rasterio.open(self.source) as src: app.clip_by_raster(src, str(self.output), str(self.reference))
        self.compare()

    def test_block_size_independence(self):
        self.make_reference(transform=from_origin(500800, 2499800, 2, 2) * Affine.rotation(22))
        self.run_clip(True, block_size=127); self.compare(True)

    def test_missing_crs_rejected(self):
        self.make_reference(crs=None)
        with rasterio.open(self.source) as src, self.assertRaisesRegex(ValueError, '参考栅格缺少'):
            app.clip_by_raster(src, str(self.output), str(self.reference))
        self.assertFalse(self.output.exists())

    def test_unlocated_pixel_grid_rejected(self):
        self.make_reference(transform=Affine.identity())
        with rasterio.open(self.source) as src, self.assertRaisesRegex(ValueError, '未定位'):
            app.clip_by_raster(src, str(self.output), str(self.reference))

    def test_no_overlap_preserves_previous_output(self):
        self.output.write_bytes(b'previous')
        self.make_reference(transform=from_origin(700000, 2700000, 2, 2))
        with rasterio.open(self.source) as src, self.assertRaisesRegex(ValueError, '没有重叠'):
            app.clip_by_raster(src, str(self.output), str(self.reference))
        self.assertEqual(self.output.read_bytes(), b'previous')

    def test_all_invalid_reference_preserves_previous_output(self):
        self.make_reference(data=np.zeros((700, 710), dtype='uint8'), nodata=0)
        self.output.write_bytes(b'previous')
        with rasterio.open(self.source) as src, self.assertRaisesRegex(ValueError, '有效像元'):
            app.clip_by_raster(src, str(self.output), str(self.reference), valid_only=True)
        self.assertEqual(self.output.read_bytes(), b'previous')
        self.assertFalse(list(self.root.glob('.*.clip.tmp.tif*')))
        self.assertFalse(list(self.root.glob('.geovision-reference-*')))

    def test_output_cannot_overwrite_reference_or_source_or_hardlink(self):
        link = self.root / 'reference-link.tif'; os.link(self.reference, link)
        for output in (self.reference, self.source, link):
            before = self.digest(output)
            with rasterio.open(self.source) as src, self.assertRaisesRegex(ValueError, '不能覆盖'):
                app.clip_by_raster(src, str(output), str(self.reference))
            self.assertEqual(before, self.digest(output))

    def test_cancel_reference_scan_cleans_temp_and_preserves_output(self):
        self.make_reference(nodata=0); self.output.write_bytes(b'previous')
        marker = self.root / 'cancel'; iterator = app.iter_blocks
        def cancel(*args):
            for block in iterator(*args):
                yield block; marker.touch()
        with rasterio.open(self.source) as src, patch.object(app, 'iter_blocks', side_effect=cancel), self.assertRaises(InterruptedError):
            app.clip_by_raster(src, str(self.output), str(self.reference), valid_only=True, cancel_file=str(marker))
        self.assertEqual(self.output.read_bytes(), b'previous')
        self.assertFalse(list(self.root.glob('.geovision-reference-*')))


if __name__ == '__main__': unittest.main(verbosity=2)
