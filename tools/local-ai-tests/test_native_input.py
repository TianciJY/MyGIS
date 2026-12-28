import sys
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np
from PIL import Image
import rasterio
from rasterio.enums import ColorInterp
from rasterio.transform import from_origin

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/'GeoVision'/'Scripts'))
import ai_native_input as native


class NativeInputTests(unittest.TestCase):
    def setUp(self):
        self.tmp=tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.path=Path(self.tmp.name)/'原始图像.tif'
        self.stage=Path(self.tmp.name)/'rgb.tif'

    def raster(self,w,h,count,dtype='uint8',data=None):
        with rasterio.open(self.path,'w',driver='GTiff',width=w,height=h,count=count,dtype=dtype,
                           transform=from_origin(30000,20000,2,2),crs='EPSG:3857',tiled=True,SPARSE_OK='YES',BIGTIFF='IF_SAFER') as ds:
            if count==3: ds.colorinterp=(ColorInterp.red,ColorInterp.green,ColorInterp.blue)
            if data is not None: ds.write(data)

    def test_rs_4090_area_budget(self):
        for source, target in [
            ((4096,4096),(1536,1536)), ((3840,2160),(2048,1152)),
            ((2160,3840),(1152,2048)), ((44066,49267),(1452,1624)),
            ((3072,768),(3072,768)), ((1600,900),(1600,900)),
            ((1,10_000_000),(1,1536**2)),
        ]:
            with self.subTest(source=source):
                self.assertEqual(native.rs_size(*source),target)

    def test_rgb_without_resampling_or_enhancement(self):
        data=np.random.default_rng(17).integers(0,256,(3,900,1600),dtype='uint8')
        self.raster(1600,900,3,data=data)
        np.testing.assert_array_equal(np.asarray(native.rs_image(self.path)),data.transpose(1,2,0))
        self.assertEqual(native.grasp_file(self.path,None,self.stage,24<<30),self.path)
        self.assertFalse(self.stage.exists())

    def test_gis_rgb_native_grid_and_band_selection(self):
        v=np.arange(1803,dtype='uint16')[None,:].repeat(37,0)
        self.raster(1803,37,4,'uint16',np.stack([v,v[:,::-1],v,v]))
        out=native.grasp_file(self.path,'3,2,1',self.stage,24<<30)
        with Image.open(out) as img:
            self.assertEqual(img.size,(1803,37))
            a=np.asarray(img)
            self.assertEqual(a[10,0].tolist(),[0,255,0])
            np.testing.assert_array_equal(a,np.asarray(native.rs_image(self.path,'3,2,1')))

    def test_streamed_lanczos_matches_whole_image_at_tile_seams(self):
        data=np.random.default_rng(42).integers(0,256,(3,1256,3407),dtype='uint8')
        self.raster(3407,1256,3,data=data)
        size=native.rs_size(3407,1256,1_200_000)
        ref=np.asarray(Image.fromarray(data[::-1].transpose(1,2,0)).resize(size,Image.Resampling.LANCZOS))
        actual=np.asarray(native.rs_image(self.path,'3,2,1',budget=1_200_000))
        self.assertEqual(actual.shape,ref.shape)
        self.assertLessEqual(np.abs(actual.astype('int16')-ref).max(),1)

    def test_grasp_accepts_native_image_over_old_16mp_limit(self):
        self.raster(4200,4000,1)
        self.assertEqual(native.grasp_file(self.path,None,self.stage,24<<30),self.path)

    def test_large_rs_reads_to_4090_budget_without_full_decode(self):
        self.raster(8193,4097,1)
        with patch.object(native.Image,'open',side_effect=AssertionError('no whole-scene PIL decode')):
            rgb=native.rs_image(self.path)
        self.assertEqual(rgb.size,native.rs_size(8193,4097))
        self.assertEqual(rgb.size,(2172,1086))
        self.assertEqual(rgb.getextrema(),((0,0),)*3)

    def test_huge_grasp_reports_original_mask_memory_before_pixel_io(self):
        self.raster(44066,49267,1)
        with patch.object(native,'RasterRGB',side_effect=AssertionError('must not read pixels')):
            with self.assertRaisesRegex(ValueError,'候选掩膜'):
                native.grasp_file(self.path,'1',self.stage,24<<30)
        self.assertFalse(self.stage.exists())

    def view_spec(self,x,y,w,h,ring=None):
        with rasterio.open(self.path) as ds:
            spec=dict(X=x,Y=y,Width=w,Height=h,SourceWidth=ds.width,SourceHeight=ds.height,
                      Projection=ds.crs.to_wkt(),Transform=list(ds.transform.to_gdal()),Ring=ring)
        file=Path(self.tmp.name)/'view.json'
        file.write_text(json.dumps(spec),encoding='utf-8')
        return file

    def test_locked_window_uses_only_original_pixel_values_in_both_models(self):
        data=np.random.default_rng(28).integers(0,256,(3,159,223),dtype='uint8')
        self.raster(223,159,3,data=data)
        spec=self.view_spec(17,43,78,84)
        ref=data[:,43:127,17:95].transpose(1,2,0)
        with patch.object(native.Image,'open',side_effect=AssertionError('no full-file PIL decode')):
            np.testing.assert_array_equal(np.asarray(native.rs_image(self.path,view_window=spec)),ref)
            output=native.grasp_file(self.path,None,self.stage,24<<30,spec)
        with rasterio.open(output) as dst:
            np.testing.assert_array_equal(dst.read().transpose(1,2,0),ref)
            self.assertEqual(dst.transform,from_origin(30034,19914,2,2))

    def test_rotated_footprint_excludes_pixels_in_envelope_but_outside_view(self):
        self.raster(100,100,1,data=np.full((1,100,100),130,'uint8'))
        ring=[[30,20],[50,40],[30,60],[10,40],[30,20]]
        spec=self.view_spec(10,20,40,40,ring)
        image=np.asarray(native.rs_image(self.path,view_window=spec))
        with Image.open(native.grasp_file(self.path,None,self.stage,24<<30,spec)) as sam:
            np.testing.assert_array_equal(image,np.asarray(sam))
        self.assertEqual(int(image[0,0,0]),0)
        self.assertEqual(int(image[20,20,0]),130)
        self.assertEqual(np.count_nonzero(image[:,:,0]),800)

    def test_grasp_size_guard_uses_view_not_source_extent(self):
        self.raster(44066,49267,1)
        spec=self.view_spec(3810,6054,256,128)
        with Image.open(native.grasp_file(self.path,None,self.stage,24<<30,spec)) as sam:
            self.assertEqual(sam.size,(256,128))

    def test_invalid_or_stale_window_never_falls_back(self):
        self.raster(50,50,1)
        spec=self.view_spec(40,40,18,19)
        with self.assertRaisesRegex(ValueError,'窗口无效'):native.rs_image(self.path,view_window=spec)
        spec=self.view_spec(1,1,10,10)
        with rasterio.open(self.path,'r+') as ds:ds.transform=from_origin(30010,20000,2,2)
        with self.assertRaisesRegex(ValueError,'已改变'):native.grasp_file(self.path,None,self.stage,24<<30,spec)


if __name__=='__main__': unittest.main()
