"""CPU-only integration tests; synthetic rasters are confined to a tempdir."""
import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import numpy as np
import rasterio
from rasterio.transform import from_origin
import torch

ROOT = Path(__file__).resolve().parents[2]
FUSION = ROOT / 'python_env/runtime/fusion_model'
sys.path.insert(0, str(FUSION))
import p15_infer as app
from p15_control.layout import plan_blocks, padded_size

class LayoutTests(unittest.TestCase):
    def test_core_coverage_and_grid(self):
        for w,h in [(1,1),(17,257),(4096,4096),(4097,4097),(4353,65),(7169,10001),(30000,20000)]:
            blocks=plan_blocks(w,h)
            self.assertEqual(sum(b.core_w*b.core_h for b in blocks), w*h)
            for b in blocks:
                self.assertEqual(b.read_x%256,0);self.assertEqual(b.read_y%256,0)
                self.assertLessEqual(max(padded_size(b.read_h,b.read_w)),4096)
                self.assertGreaterEqual(b.core_x,b.read_x);self.assertGreaterEqual(b.core_y,b.read_y)
                self.assertLessEqual(b.core_x+b.core_w,b.read_x+b.read_w)
                self.assertLessEqual(b.core_y+b.core_h,b.read_y+b.read_h)
                self.assertLessEqual(b.read_x+b.read_w,w);self.assertLessEqual(b.read_y+b.read_h,h)
            for y in sorted({b.core_y for b in blocks}):
                row=[b for b in blocks if b.core_y==y]
                self.assertEqual(row[0].core_x,0)
                for a,b in zip(row,row[1:]):self.assertEqual(a.core_x+a.core_w,b.core_x)
                self.assertEqual(row[-1].core_x+row[-1].core_w,w)
    def test_single_4k_not_external256(self):
        self.assertEqual(len(plan_blocks(4096,4096)),1)
    def test_outer_alignment(self):
        a,b=plan_blocks(9000,4096)[:2]
        self.assertEqual(a.core_w,3584)
        self.assertEqual(b.read_x,3328)
        self.assertEqual(b.read_w,4096)
        self.assertEqual(a.read_x+a.read_w-b.read_x,512)
    def test_reject_bad_layout(self):
        for size in [0,256,512,1000,4352]:
            with self.assertRaises(ValueError):plan_blocks(5000,5000,size)
        with self.assertRaises(ValueError):plan_blocks(0,1)

class InputTests(unittest.TestCase):
    def test_registered_no_halfpixel(self):
        class Identity(torch.nn.Module):
            def forward(self,x,p,**kw):
                self.last_shape=x.shape
                return x
        model=Identity()
        x=np.arange(4*17*19,dtype=np.float32).reshape(4,17,19)
        y=app.make_predictor(model,torch.device('cpu'))(x,np.ones((1,17,19),np.float32))
        np.testing.assert_array_equal(y,x)
        self.assertEqual(model.last_shape,(1,4,256,256))
    def test_interp23_explicit_only(self):
        class Identity(torch.nn.Module):
            def forward(self,x,p,**kw):return x
        x=np.arange(4*256*256,dtype=np.float32).reshape(4,256,256)
        y=app.make_predictor(Identity(),torch.device('cpu'),'interp23_native')(x,np.ones((1,256,256),np.float32))
        expected=app.correct_lms_sampling(torch.from_numpy(x)[None],'native_center',4)[0].numpy()
        np.testing.assert_array_equal(y,expected)
        self.assertFalse(np.array_equal(x,y))
    def test_invalid_sampling(self):
        with self.assertRaises(ValueError):app.make_predictor(None,'cpu','guessed')
    def test_nodata_and_nonfinite(self):
        x=np.ones((4,3,3),np.float32)*2047;p=np.ones((1,3,3),np.float32)*2047
        x[:,0,0]=0;x[0,0,1]=np.nan;p[0,0,2]=0
        a,b,v=app.normalized_inputs(x,p,2047,0,0)
        self.assertTrue(np.isfinite(a).all());self.assertTrue(np.isfinite(b).all())
        self.assertFalse(v[0].any());self.assertTrue(v[1:].all())
    def test_cli_defaults(self):
        a=app.make_parser().parse_args(['--ms_path','a','--pan_path','b','--save_path','c.tif'])
        self.assertEqual(a.overlap,0);self.assertEqual(a.lms_sampling,'registered')
        self.assertFalse(a.fp16);self.assertEqual(a.memory_budget_gib,8)

class RasterTests(unittest.TestCase):
    def setUp(self):
        parent=ROOT/'.codex_work/p15_integration_20261111'
        parent.mkdir(parents=True,exist_ok=True)
        self.temp=tempfile.TemporaryDirectory(prefix='unit_',dir=parent)
        self.root=Path(self.temp.name)
        self.profile=dict(driver='GTiff',width=4353,height=65,dtype='float32',crs='EPSG:4326',transform=from_origin(116.,40.,.00001,.00001),nodata=0)
        x=np.broadcast_to(np.arange(4353,dtype=np.float32)[None,None,:]%512+1,(4,65,4353)).copy()
        x[:,0,0]=0;self.x=x
        self.ms=self.root/'ms.tif';self.pan=self.root/'pan.tif';self.out=self.root/'out.tif'
        with rasterio.open(self.ms,'w',count=4,**self.profile) as f:f.write(x)
        with rasterio.open(self.pan,'w',count=1,**self.profile) as f:f.write(np.ones((1,65,4353),np.float32)*200)
    def tearDown(self):self.temp.cleanup()
    def invoke(self,predict,**kw):
        return app.infer_pair(predict,str(self.ms),str(self.pan),str(self.out),log=lambda *a,**k:None,**kw)
    def test_identity_streaming_coordinates_and_output(self):
        seen=[]
        def predict(x,p):seen.append(x.shape);return x.copy()
        result=self.invoke(predict,scale=1)
        self.assertEqual(len(seen),2);self.assertEqual(result['blocks'],2)
        with rasterio.open(self.out) as f:
            np.testing.assert_array_equal(f.read(),self.x)
            self.assertEqual(f.transform,self.profile['transform']);self.assertEqual(f.count,4)
            self.assertEqual(f.tags()['input_sampling'],'registered')
        self.assertFalse(list(self.root.glob('*.partial.tif')))
    def test_preserve_destination_on_failure(self):
        self.out.write_bytes(b'prior-result-do-not-replace')
        n=0
        def fail_later(x,p):
            nonlocal n
            n+=1
            if n==2:raise RuntimeError('test failure')
            return x.copy()
        with self.assertRaises(RuntimeError):self.invoke(fail_later,scale=1)
        self.assertEqual(self.out.read_bytes(),b'prior-result-do-not-replace')
        self.assertEqual(len(list(self.root.glob('*.partial.tif'))),1)
    def test_no_input_overwrite(self):
        self.out=self.ms
        with self.assertRaises(ValueError):self.invoke(lambda x,p:x,scale=1)
    def test_grid_rejection(self):
        with rasterio.open(self.pan,'r+') as f:f.transform=from_origin(117.,40.,.00001,.00001)
        with self.assertRaises(ValueError):self.invoke(lambda x,p:x)
        self.assertFalse(self.out.exists())
    def test_auto_scale_reuses_original_estimator(self):
        with patch.object(app.io,'estimate_float_scale_from_rasters',return_value=1.) as estimator:
            result=self.invoke(lambda x,p:x,auto_scale=True)
            estimator.assert_called_once();self.assertEqual(result['scale'],1.)
    def test_invalid_output_shape(self):
        with self.assertRaises(RuntimeError):self.invoke(lambda x,p:p)
    def test_invalid_scale(self):
        for value in (0,-1,float('nan')):
            with self.assertRaises(ValueError):self.invoke(lambda x,p:x,scale=value)

if __name__=='__main__':
    torch.set_num_threads(2)
    unittest.main(verbosity=2)
