"""Safe, small RPC registration regressions; optional real inputs are read only."""
import importlib.util
import json
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
import subprocess
import sys
from unittest.mock import patch

import numpy as np
import rasterio
from affine import Affine
from rasterio.enums import Resampling
from rasterio.rpc import RPC
from rasterio.windows import Window

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('registration', ROOT / 'python_env/runtime/register.py')
reg = importlib.util.module_from_spec(spec); spec.loader.exec_module(reg)


def coefficients(index, value=1):
    result = [0.] * 20; result[index] = value; return result


def make_rpc(size):
    return RPC(height_off=0,height_scale=100,lat_off=22.8,lat_scale=.002,
               long_off=115.1,long_scale=.002,line_off=size/2,line_scale=size/2,
               samp_off=size/2,samp_scale=size/2,
               line_num_coeff=coefficients(2,-1),line_den_coeff=coefficients(0),
               samp_num_coeff=coefficients(1),samp_den_coeff=coefficients(0))


class RegistrationTests(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory(prefix='GeoVisionRpcRegression-')
        self.root = Path(self.folder.name)
        self.ms = self.root/'ms.tif'; self.pan = self.root/'pan.tif'
        for path,size,bands in [(self.ms,32,4),(self.pan,128,1)]:
            data=np.full((bands,size,size),500,dtype='uint16')
            with rasterio.open(path,'w',driver='GTiff',width=size,height=size,count=bands,
                               dtype='uint16',transform=Affine(1,0,0,0,-1,1e-7)) as ds:
                ds.write(data); ds.update_tags(ns='RPC',**make_rpc(size).to_gdal())
        self.args=SimpleNamespace(target_crs=None,rpc_dem=None,cache_mb=64,block_size=64,
                                  tile_size=32,compress='deflate',keep_black_border=True,
                                  out_ms=str(self.root/'out_ms.tif'),out_pan=str(self.root/'out_pan.tif'))

    def tearDown(self): self.folder.cleanup()

    def test_raw_rpc_auto_selects_map_grid_not_pixel_only(self):
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            self.assertEqual(reg.select_registration_mode(ms,pan),'rpc_ortho')
            self.assertEqual(reg.select_registration_mode(ms,pan,'pixel_grid'),'pixel_grid')
            crs,height,grid,width,rows,res=reg.rpc_registration_grid(ms,pan,self.args)
            self.assertEqual(str(crs),'EPSG:32650')
            self.assertGreater(grid.c,200000);self.assertGreater(grid.f,2500000)
            self.assertGreater(width,100);self.assertGreater(rows,100)

    def test_mislabeled_pixel_grid_rejected(self):
        with rasterio.open(self.ms,'r+') as ds: ds.crs='EPSG:32650'
        with rasterio.open(self.pan,'r+') as ds: ds.crs='EPSG:32650'
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            for mode in ('auto','rpc_ortho','pixel_grid'):
                with self.assertRaisesRegex(ValueError,'像素网格'):reg.select_registration_mode(ms,pan,mode)
        self.assertFalse(Path(self.args.out_ms).exists())

    def test_map_georeference_stays_map_mode(self):
        for path in (self.ms,self.pan):
            with rasterio.open(path,'r+') as ds:ds.crs='EPSG:32650';ds.transform=Affine(1,0,300000,0,-1,2500000)
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            self.assertEqual(reg.select_registration_mode(ms,pan),'map_grid')

    def test_rpc_outputs_same_map_grid_and_valid_location(self):
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            reg.run_rpc_pair_safely(ms,pan,self.args,Resampling.bilinear)
        with rasterio.open(self.args.out_ms) as ms,rasterio.open(self.args.out_pan) as pan:
            self.assertEqual(ms.crs,pan.crs);self.assertEqual(ms.crs.to_epsg(),32650)
            self.assertEqual(ms.transform,pan.transform);self.assertEqual(ms.shape,pan.shape)
            self.assertGreater(ms.width,100);self.assertGreater(ms.height,100)
            valid=np.all(ms.read()>0,axis=0)&(pan.read(1)>0)
            self.assertGreater(valid.mean(),.85)
            self.assertTrue(np.all(ms.read()[:,valid]==500))
            self.assertTrue(np.all(pan.read(1)[valid]==500))

    def test_target_override(self):
        self.args.target_crs='EPSG:4326'
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            crs,h,t,w,rows,res=reg.rpc_registration_grid(ms,pan,self.args)
            self.assertEqual(str(crs),'EPSG:4326');self.assertLess(abs(t.c-115.1),.01)

    def test_dem_reaches_grid_and_pixel_reader(self):
        dem=self.root/'dem.tif'
        with rasterio.open(dem,'w',driver='GTiff',width=100,height=100,count=1,dtype='float32',
                           crs='EPSG:4326',transform=Affine(.001,0,115.05,0,-.001,22.85)) as ds:
            ds.write(np.zeros((1,100,100),dtype='float32'))
        self.args.rpc_dem=str(dem)
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            crs,h,t,w,rows,res=reg.rpc_registration_grid(ms,pan,self.args)
            reader=reg.RpcWarpedReader(ms,crs,t,w,rows,Resampling.bilinear,self.args,h)
            pixels=reader.read(window=Window(w//2,rows//2,8,8))
            self.assertTrue(np.all(pixels>0))
        self.assertNotIn('RPC_HEIGHT',reg.rpc_options(None,rpc_dem=str(dem)))

    def test_output_protection(self):
        old=Path(self.args.out_ms);old.write_bytes(b'old result')
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan:
            with self.assertRaisesRegex(ValueError,'已经存在'):reg.run_rpc_pair_safely(ms,pan,self.args,Resampling.bilinear)
        self.assertEqual(old.read_bytes(),b'old result')

    def test_pair_failure_does_not_commit_first_output(self):
        def broken(ms,pan,args,*rest):
            Path(args.out_ms).write_bytes(b'incomplete');raise RuntimeError('test failure')
        with rasterio.open(self.ms) as ms,rasterio.open(self.pan) as pan,patch.object(reg,'run_rpc_orthorectified_registration',side_effect=broken):
            with self.assertRaises(RuntimeError):reg.run_rpc_pair_safely(ms,pan,self.args,Resampling.bilinear)
        self.assertFalse(Path(self.args.out_ms).exists());self.assertFalse(list(self.root.glob('*.partial.tif')))

    def test_cli_auto_ortho_and_original_pixel_mode(self):
        common=[sys.executable,'-X','utf8',str(ROOT/'python_env/runtime/register.py'),
                '--ms_path',str(self.ms),'--pan_path',str(self.pan),'--out_ms',self.args.out_ms,
                '--out_pan',self.args.out_pan,'--keep_black_border','--cache_mb','64','--block_size','64']
        result=subprocess.run(common+['--target_crs','EPSG:32650'],capture_output=True,text=True,encoding='utf-8')
        self.assertEqual(result.returncode,0,result.stderr)
        with rasterio.open(self.args.out_pan) as ds:self.assertEqual(ds.crs.to_epsg(),32650)
        # The old sensor-grid workflow remains available explicitly.
        old=list(common);old[old.index('--out_ms')+1]=str(self.root/'pixel_ms.tif');old[old.index('--out_pan')+1]=str(self.root/'pixel_pan.tif')
        result=subprocess.run(old+['--registration_mode','pixel_grid'],capture_output=True,text=True,encoding='utf-8')
        self.assertEqual(result.returncode,0,result.stderr)
        with rasterio.open(self.root/'pixel_ms.tif') as ms,rasterio.open(self.root/'pixel_pan.tif') as pan:
            self.assertIsNone(ms.crs);self.assertEqual(ms.shape,pan.shape);self.assertEqual(pan.width,128)


if __name__=='__main__':unittest.main(verbosity=2)
