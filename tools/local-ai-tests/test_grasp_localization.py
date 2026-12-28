"""Run with optional/grasp/venv; exercises the installed upstream parser without loading weights."""
import json
from pathlib import Path
import sys
import unittest

root=Path(__file__).resolve().parents[2]
sys.path.insert(0,str(root/'GeoVision'/'Scripts'))
import grasp_segment  # Configure the same upstream import paths as desktop inference.
from infer import extract_bbox_points_think
from grasp_localization import LocalizationCapture
from grasp_translation import translated_report
from unittest.mock import Mock


class LocalizationTests(unittest.TestCase):
    def setUp(self):
        self.capture=LocalizationCapture(extract_bbox_points_think)
        self.answer='<answer>{"bbox":[1,2,10,20],"points_1":[3,4],"points_2":[5,6]}</answer>'

    def test_full_note_same_language_whitespace_and_coordinates(self):
        note='\nFirst feature: light-coloured exposed ground.\n第二段：边缘处纹理发生变化。\n'*100
        model_output='<think>'+note+'</think>'+self.answer
        expected=extract_bbox_points_think(model_output,1.7,2.5)
        self.assertEqual(self.capture(model_output,1.7,2.5),expected)
        self.assertEqual(json.loads(json.dumps(self.capture.report())),{'source':'grasp_localization','basis':note})

    def test_absent_note_keeps_valid_geometry(self):
        box,points,_=self.capture(self.answer,2,3)
        self.assertEqual((box,points),([2,6,20,60],[[6,12],[10,18]]))
        self.assertIsNone(self.capture.report()['basis'])

    def test_empty_note_does_not_reuse_prior_text(self):
        self.capture('<think>Previous target</think>'+self.answer,1,1)
        self.capture('<think>   </think>'+self.answer,1,1)
        self.assertIsNone(self.capture.report()['basis'])

    def test_literal_less_than_in_note_is_not_dropped(self):
        note='Gap < 10 pixels.\nNext line.'
        self.capture('<think>'+note+'</think>'+self.answer,1,1)
        self.assertEqual(self.capture.note,note)

    def test_invalid_geometry_is_not_converted_to_success(self):
        self.capture('<think>Previous target</think>'+self.answer,1,1)
        with self.assertRaises((ValueError,UnboundLocalError)):
            self.capture('<think>New target</think><answer>{}</answer>',1,1)
        self.assertIsNone(self.capture.report()['basis'])

class TranslationTests(unittest.TestCase):
    def report(self, note):
        return {'source':'grasp_localization','basis':note}

    def test_english_or_mixed_note_translated_using_only_exact_source_text(self):
        for source in ('The steep slope is on the left.','左侧. The steep slope is on the left.'):
            translate=Mock(return_value='陡坡位于左侧。')
            d=translated_report(self.report(source),translate)
            translate.assert_called_once_with(source)
            self.assertEqual((d['basis'],d['basis_zh'],d['translation_status']),
                             (source,'陡坡位于左侧。','translated'))

    def test_chinese_and_missing_notes_skip_generation(self):
        for note,status in (('RGB 图中该区域可能是裸地。','original_zh'),(None,'missing'),('  ','missing')):
            translate=Mock()
            d=translated_report(self.report(note),translate)
            translate.assert_not_called()
            self.assertEqual(d['translation_status'],status)
            self.assertEqual(d['basis_zh'],note if status=='original_zh' else None)

    def test_translation_failure_does_not_display_english_or_discard_source(self):
        for translate in (Mock(side_effect=RuntimeError('OOM')), lambda s:s, lambda s:'译文：'+s,
                          lambda s:'<think>test</think>'):
            source='The region is close to the road and has a pale surface.'
            d=translated_report(self.report(source),translate)
            self.assertEqual(d['translation_status'],'failed')
            self.assertIsNone(d['basis_zh'])
            self.assertEqual(d['basis'],source)

if __name__=='__main__': unittest.main()
