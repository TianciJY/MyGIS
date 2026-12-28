"""GF2 routing/normalization safeguards, in addition to test_p15_adapter.py."""
import sys
from pathlib import Path
import unittest
from unittest.mock import patch
import numpy as np
import torch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(ROOT/'python_env/runtime/fusion_model'))
import p15_infer as app
from p15_control import model
from test_p15_adapter import RasterTests

class SelectionTests(unittest.TestCase):
    def args(self, *extra):
        return app.make_parser().parse_args(['--ms_path','a','--pan_path','b','--save_path','c.tif',*extra])
    def test_gf7_backward_compatible_defaults(self):
        a=app.resolve_model_options(self.args())
        self.assertEqual(a.sensor,'GF7'); self.assertEqual(a.float_scale,2047)
        self.assertTrue(a.model_path.endswith('P15-Control-e010.pth'))
    def test_gf2_default_model_and_scale(self):
        a=app.resolve_model_options(self.args('--sensor','GF2'))
        self.assertEqual(a.float_scale,1023)
        self.assertTrue(a.model_path.endswith('P15-Control-GF2-e300.pth'))
    def test_gf2_custom_scale(self):
        a=app.resolve_model_options(self.args('--sensor','GF2','--float_scale','999'))
        self.assertEqual(a.float_scale,999)
    def test_gf2_refuses_gf7_auto_estimator(self):
        with self.assertRaises(ValueError):
            app.resolve_model_options(self.args('--sensor','GF2','--auto_float_scale'))
    def test_no_input_saturation(self):
        x=np.full((4,3,3),1500,np.float32);p=np.full((1,3,3),1600,np.float32)
        x,p,v=app.normalized_inputs(x,p,1023)
        self.assertGreater(x.min(),1);self.assertGreater(p.min(),1);self.assertTrue(v.all())
    def test_mismatched_sensor_checkpoint_rejected_before_loading(self):
        path=ROOT/'python_env/runtime/fusion_model/p15_control/P15-Control-GF2-e300.pth'
        with patch.object(model.torch,'load') as read:
            with self.assertRaisesRegex(ValueError,'SHA256 mismatch'):
                model.load_model(path,'cpu','GF7')
            read.assert_not_called()
    def test_gf2_bare_core_strict_loading(self):
        state={'weight':torch.tensor([1.])}
        with patch.object(model,'file_sha256',return_value=model.get_profile('GF2')['sha256']), \
             patch.object(model.torch,'load',return_value=state), \
             patch.object(model,'build_core') as build:
            model.load_model('stub','cpu','GF2')
            build.return_value.load_state_dict.assert_called_once_with(state,strict=True)
    def test_gf7_prefix_handling_unchanged(self):
        w=torch.tensor([1.]);state={'core.weight':w,'reassembly.unused':w}
        with patch.object(model,'file_sha256',return_value=model.get_profile('GF7')['sha256']), \
             patch.object(model.torch,'load',return_value=state), \
             patch.object(model,'build_core') as build:
            model.load_model('stub','cpu','GF7')
            build.return_value.load_state_dict.assert_called_once_with({'weight':w},strict=True)
    def test_invalid_sensor(self):
        with self.assertRaises(ValueError):model.get_profile('guess')

class GF2RasterTests(RasterTests):
    def test_gf2_output_tags(self):
        self.invoke(lambda x,p:x,scale=1023,sensor='GF2')
        with app.rasterio.open(self.out) as f:
            tags=f.tags()
            self.assertEqual(tags['sensor'],'GF2')
            self.assertEqual(tags['weight_sha256'],model.get_profile('GF2')['sha256'])
            self.assertEqual(tags['float_scale'],'1023')
            self.assertEqual(tags['fusion_model'],'P15-Control-GF2-e300')
            np.testing.assert_allclose(f.read(),self.x,atol=.0001,rtol=0)
    def test_gf2_io_refuses_auto(self):
        with patch.object(app.io,'estimate_float_scale_from_rasters') as estimator:
            with self.assertRaises(ValueError):self.invoke(lambda x,p:x,sensor='GF2',auto_scale=True)
            estimator.assert_not_called()

if __name__=='__main__':
    torch.set_num_threads(2)
    unittest.main(verbosity=2)
