"""Small, isolated regression cases; never read or modify user imagery."""
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from types import SimpleNamespace

import numpy as np
import rasterio
from affine import Affine
from rasterio.enums import ColorInterp, Resampling
from rasterio.vrt import WarpedVRT

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('reproject_app', ROOT / 'GeoVision/Scripts/raster_reproject.py')
app = importlib.util.module_from_spec(spec)
spec.loader.exec_module(app)


class RasterTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='GeoVisionRasterRegression-')
        self.root = Path(self.temp.name)
        self.source = self.root / 'source.tif'
        self.output = self.root / 'output.tif'

    def tearDown(self):
        self.temp.cleanup()

    def create(self, nodata=None, count=1, alpha=False, mask=False, value=100):
        transform = Affine.translation(10000, 10000) * Affine.rotation(25) * Affine.scale(10, -10)
        data = np.full((count, 32, 32), value, dtype='uint8')
        if alpha:
            data[-1] = 255
            data[-1, 12:20, 12:20] = 0
        with rasterio.open(self.source, 'w', driver='GTiff', width=32, height=32,
                           count=count, dtype='uint8', crs='EPSG:3857', transform=transform, nodata=nodata) as ds:
            ds.write(data)
            ds.update_tags(1, STATISTICS_MINIMUM='999', description='keep me')
            if alpha:
                ds.colorinterp = (ColorInterp.red, ColorInterp.green, ColorInterp.blue, ColorInterp.alpha)
            if mask:
                valid = np.full((32, 32), 255, dtype='uint8'); valid[12:20, 12:20] = 0
                ds.write_mask(valid)

    def run_projection(self):
        app.reproject_raster(str(self.source), str(self.output), app.parse_crs('EPSG:3857'), Resampling.nearest, None)

    def test_footprint_without_nodata(self):
        self.create(); self.run_projection()
        with rasterio.open(self.source) as src, rasterio.open(self.output) as out:
            with WarpedVRT(src, crs=out.crs, transform=out.transform, width=out.width,
                           height=out.height, add_alpha=True, resampling=Resampling.nearest) as expected:
                invalid = expected.read(expected.count) == 0
                self.assertGreater(invalid.sum(), 0)
                self.assertTrue(np.all(out.dataset_mask()[invalid] == 0))
                self.assertIsNone(out.nodata)
                self.assertEqual(out.count, 1)

    def test_valid_zero_pixels_remain_valid(self):
        self.create(value=0); self.run_projection()
        with rasterio.open(self.output) as out:
            self.assertGreater((out.dataset_mask() == 255).sum(), 0)
            self.assertTrue(np.all(out.read(1) == 0))

    def test_source_nodata(self):
        self.create(nodata=255); self.run_projection()
        with rasterio.open(self.output) as out:
            self.assertEqual(out.nodata, 255)
            self.assertGreater((out.dataset_mask() == 0).sum(), 0)

    def test_external_mask_is_preserved(self):
        self.create(mask=True); self.run_projection()
        with rasterio.open(self.output) as out:
            self.assertGreater((out.dataset_mask() == 0).sum(), 444)

    def test_existing_alpha_does_not_add_output_band(self):
        self.create(count=4, alpha=True); self.run_projection()
        with rasterio.open(self.output) as out:
            self.assertEqual(out.count, 4)
            self.assertEqual(out.colorinterp[-1], ColorInterp.alpha)
            self.assertGreater((out.dataset_mask() == 0).sum(), 444)

    def test_statistics_are_not_copied(self):
        self.create(); self.run_projection()
        with rasterio.open(self.output) as out:
            self.assertNotIn('STATISTICS_MINIMUM', out.tags(1))
            self.assertEqual(out.tags(1)['description'], 'keep me')

    def test_stale_companions_removed_on_success(self):
        self.create(); self.run_projection()
        # These are synthetic obsolete companions, never actual user files.
        for suffix in ('.ovr', '.aux.xml', '.msk', '.msk.ovr'):
            Path(str(self.output) + suffix).write_bytes(b'old companion')
        self.run_projection()
        for suffix in ('.ovr', '.aux.xml', '.msk', '.msk.ovr'):
            self.assertFalse(Path(str(self.output) + suffix).exists())

    def test_failed_commit_restores_companions_and_main(self):
        self.create(); self.run_projection()
        original = self.output.read_bytes()
        companion = Path(str(self.output) + '.ovr'); companion.write_bytes(b'old overview')
        replace = app.os.replace
        def denied(source, destination):
            if str(destination) == str(self.output):
                raise PermissionError('simulated locked output')
            return replace(source, destination)
        with patch.object(app.os, 'replace', side_effect=denied):
            with self.assertRaises(PermissionError): self.run_projection()
        self.assertEqual(self.output.read_bytes(), original)
        self.assertEqual(companion.read_bytes(), b'old overview')
        self.assertFalse(list(self.root.glob('*.backup')))
        self.assertFalse(list(self.root.glob('.*.tmp.tif')))

    def test_disk_preflight_preserves_old_output(self):
        self.create(); self.run_projection(); original = self.output.read_bytes()
        with patch.object(app.shutil, 'disk_usage', return_value=SimpleNamespace(free=0)):
            with self.assertRaisesRegex(ValueError, '磁盘'): self.run_projection()
        self.assertEqual(self.output.read_bytes(), original)

    def test_preview_does_not_create_output(self):
        self.create()
        result = app.preview(str(self.source), str(self.output), app.parse_crs('EPSG:3857'), 10)
        self.assertGreater(result['Width'], 0)
        self.assertEqual(result['PixelX'], 10)
        self.assertGreater(result['RecommendedBytes'], result['EstimatedBytes'])
        self.assertFalse(self.output.exists())

    def test_same_path_rejected(self):
        self.create(); original = self.source.read_bytes()
        with self.assertRaises(ValueError):
            app.reproject_raster(str(self.source), str(self.source), app.parse_crs('EPSG:3857'), Resampling.nearest, None)
        self.assertEqual(self.source.read_bytes(), original)

    def test_cancel_before_commit_preserves_output(self):
        self.create(); self.run_projection(); original = self.output.read_bytes()
        marker = self.root / 'cancel.marker'
        windows = app.iter_windows
        def cancel_after_first(*args):
            for window in windows(*args):
                yield window
                marker.touch()
        with patch.object(app, 'iter_windows', side_effect=cancel_after_first):
            with self.assertRaises(InterruptedError):
                app.reproject_raster(str(self.source), str(self.output), app.parse_crs('EPSG:3857'),
                                     Resampling.nearest, None, str(marker))
        self.assertEqual(self.output.read_bytes(), original)
        self.assertFalse(list(self.root.glob('.*.tmp.tif')))


if __name__ == '__main__':
    unittest.main(verbosity=2)
