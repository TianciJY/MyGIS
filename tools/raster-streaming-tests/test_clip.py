import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import numpy as np
import rasterio
from rasterio.enums import ColorInterp
from rasterio.mask import mask as reference_mask
from rasterio.transform import from_origin
from rasterio.windows import Window, from_bounds
from rasterio.warp import transform_geom
from affine import Affine

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('clip_streaming', ROOT / 'GeoVision/Scripts/raster_clip.py')
app = importlib.util.module_from_spec(spec)
spec.loader.exec_module(app)


class BoundedReader:
    def __init__(self, reader, maximum=512):
        self.reader = reader
        self.maximum = maximum
        self.windows = []
    def __getattr__(self, key):
        return getattr(self.reader, key)
    def check(self, kw):
        window = kw.get('window')
        assert window is not None, 'Unwindowed raster read'
        assert 0 < window.width <= self.maximum and 0 < window.height <= self.maximum, 'Oversized raster read'
        self.windows.append(window)
    def read(self, *args, **kw):
        self.check(kw); return self.reader.read(*args, **kw)
    def dataset_mask(self, *args, **kw):
        self.check(kw); return self.reader.dataset_mask(*args, **kw)


class ClipTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='GeoVisionClipStreaming-')
        self.root = Path(self.temp.name)
        self.source = self.root / 'input.tif'
        self.output = self.root / 'output.tif'
        self.transform = from_origin(10000, 20000, 2, 2)
        y, x = np.indices((1031, 1537))
        self.data = np.stack([(x + y * 3 + b * 100) % 60000 for b in range(4)]).astype('uint16')
        with rasterio.open(self.source, 'w', driver='GTiff', width=1537, height=1031, count=4,
                           dtype='uint16', crs='EPSG:3857', transform=self.transform,
                           tiled=True, blockxsize=256, blockysize=256) as ds:
            ds.write(self.data)
            ds.descriptions = ('blue', 'green', 'red', 'nir')
            ds.scales = (0.001,) * 4

    def tearDown(self):
        self.temp.cleanup()

    def cutline(self, polygon):
        path = self.root / 'boundary.json'
        path.write_text(json.dumps({'crs': 'EPSG:3857', 'geometries': [polygon]}))
        return path

    def test_extent_exact_pixel_and_tail(self):
        bounds = (10003.3, 17940.7, 13073.8, 19995.6)
        with rasterio.open(self.source) as src:
            window = from_bounds(*bounds, src.transform).round_offsets().round_lengths().intersection(Window(0, 0, src.width, src.height))
            reference = src.read(window=window)
            guarded = BoundedReader(src)
            app.clip_by_extent(guarded, str(self.output), bounds)
            self.assertGreater(len(guarded.windows), 4)
            with rasterio.open(self.output) as dst:
                np.testing.assert_array_equal(dst.read(), reference)
                self.assertEqual(dst.transform, src.window_transform(window))
                self.assertEqual(dst.crs, src.crs)
                self.assertEqual(dst.descriptions, src.descriptions)
                self.assertEqual(dst.scales, src.scales)

    def test_drawn_polygon_in_different_map_crs(self):
        polygon = {'type': 'Polygon', 'coordinates': [[
            [10100, 19800], [12800, 19800], [12800, 18800],
            [11200, 19200], [10100, 18100], [10100, 19800]]]}
        geographic = transform_geom('EPSG:3857', 'EPSG:4326', polygon)
        path = self.root / 'drawn-geographic.json'
        path.write_text(json.dumps({'crs': 'EPSG:4326', 'geometries': [geographic]}))
        back = transform_geom('EPSG:4326', 'EPSG:3857', geographic)
        with rasterio.open(self.source) as src:
            expected, expected_transform = reference_mask(src, [back], crop=True, filled=False)
            app.clip_by_cutline(BoundedReader(src), str(self.output), str(path))
        with rasterio.open(self.output) as dst:
            actual = dst.read(masked=True)
            np.testing.assert_array_equal(np.ma.getmaskarray(actual), np.ma.getmaskarray(expected))
            np.testing.assert_array_equal(actual.compressed(), expected.compressed())
            self.assertEqual(dst.transform, expected_transform)
            self.assertEqual(dst.crs, rasterio.crs.CRS.from_epsg(3857))

    def test_polygon_hole_and_seams_match_full_reference(self):
        polygon = {'type': 'Polygon', 'coordinates': [
            [[10020, 19980], [13050, 19980], [12970, 18100], [10020, 17960], [10020, 19980]],
            [[10980, 19020], [12080, 19020], [12080, 18200], [10980, 18200], [10980, 19020]]
        ]}
        path = self.cutline(polygon)
        with rasterio.open(self.source) as src:
            reference, transform = reference_mask(src, [polygon], crop=True, filled=False)
            app.clip_by_cutline(BoundedReader(src), str(self.output), str(path))
        with rasterio.open(self.output) as dst:
            np.testing.assert_array_equal(dst.read(), reference.filled(0))
            np.testing.assert_array_equal(dst.dataset_mask() > 0, ~np.ma.getmaskarray(reference)[0])
            self.assertEqual(dst.transform, transform)

    def test_polygon_block_size_independence(self):
        polygon = {'type': 'Polygon', 'coordinates': [[[10030.25,19970.75],[13000.25,19900.5],[10970.75,17950.25],[10030.25,19970.75]]]}
        path = self.cutline(polygon)
        with rasterio.open(self.source) as src:
            reference, transform = reference_mask(src, [polygon], crop=True)
            app.clip_by_cutline(BoundedReader(src, 127), str(self.output), str(path), block_size=127)
        with rasterio.open(self.output) as dst:
            np.testing.assert_array_equal(dst.read(), reference)
            self.assertEqual(dst.transform, transform)

    def test_source_mask_and_zero_values(self):
        with rasterio.open(self.source, 'r+') as src:
            valid = np.full((src.height, src.width), 255, dtype='uint8')
            valid[500:520,500:530] = 0
            src.write_mask(valid)
        with rasterio.open(self.source) as src:
            app.clip_by_extent(BoundedReader(src), str(self.output), tuple(src.bounds))
        with rasterio.open(self.output) as dst:
            np.testing.assert_array_equal(dst.dataset_mask(), valid)
            self.assertEqual(dst.read(1)[0,0], 0)
            self.assertEqual(dst.dataset_mask()[0,0], 255)

    def test_cancel_preserves_previous_output(self):
        self.output.write_bytes(b'previous result')
        marker = self.root / 'cancel'
        iterator = app.iter_blocks
        def stop_after_first(*args):
            for window in iterator(*args):
                yield window
                marker.touch()
        with rasterio.open(self.source) as src, patch.object(app, 'iter_blocks', side_effect=stop_after_first):
            with self.assertRaises(InterruptedError):
                app.clip_by_extent(src, str(self.output), tuple(src.bounds), cancel_file=str(marker))
        self.assertEqual(self.output.read_bytes(), b'previous result')
        self.assertFalse(list(self.root.glob('.*.clip.tmp.tif')))

    def test_failure_preserves_previous_output(self):
        self.output.write_bytes(b'previous result')
        with rasterio.open(self.source) as src, patch.object(app, 'commit_output', side_effect=OSError('simulated failure')):
            with self.assertRaises(OSError): app.clip_by_extent(src, str(self.output), tuple(src.bounds))
        self.assertEqual(self.output.read_bytes(), b'previous result')
        self.assertFalse(list(self.root.glob('.*.clip.tmp.tif')))

    def test_no_overlap(self):
        with rasterio.open(self.source) as src:
            with self.assertRaises(Exception): app.clip_by_extent(src, str(self.output), (0, 0, 10, 10))
        self.assertFalse(self.output.exists())

    def test_per_band_nodata_masks_remain_independent(self):
        with rasterio.open(self.source, 'r+') as src:
            src.nodata = 65535
            data = src.read(1); data[510:515,510:515] = 65535; src.write(data, 1)
        with rasterio.open(self.source) as src:
            expected = src.read(masked=True)
            app.clip_by_extent(BoundedReader(src), str(self.output), tuple(src.bounds))
        with rasterio.open(self.output) as dst:
            actual = dst.read(masked=True)
            np.testing.assert_array_equal(np.ma.getmaskarray(actual), np.ma.getmaskarray(expected))
            np.testing.assert_array_equal(actual.compressed(), expected.compressed())

    def test_rotated_grid_polygon(self):
        transform = self.transform * Affine.rotation(17)
        with rasterio.open(self.source, 'r+') as src: src.transform = transform
        corners = [transform * xy for xy in [(10,10),(1400,20),(1200,990),(10,10)]]
        polygon = {'type':'Polygon','coordinates':[corners]}
        path = self.cutline(polygon)
        with rasterio.open(self.source) as src:
            expected, expected_transform = reference_mask(src,[polygon],crop=True,filled=False)
            app.clip_by_cutline(BoundedReader(src),str(self.output),str(path))
        with rasterio.open(self.output) as dst:
            np.testing.assert_array_equal(dst.read(), expected.filled(0))
            self.assertEqual(dst.transform,expected_transform)


if __name__ == '__main__':
    unittest.main(verbosity=2)
