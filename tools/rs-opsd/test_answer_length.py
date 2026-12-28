import importlib.util
import unittest
from pathlib import Path

script = Path(__file__).resolve().parents[2] / 'GeoVision/Scripts/rs_opsd_ask.py'
spec = importlib.util.spec_from_file_location('rs_opsd_ask', script)
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


class AnswerLengthTests(unittest.TestCase):
    def test_default_uses_whole_remaining_multimodal_sequence_budget(self):
        self.assertEqual(worker.answer_budget(262144, 350), (261794, 261794))

    def test_cli_override_cannot_exceed_context(self):
        self.assertEqual(worker.answer_budget(128, 125, 512), (3, 3))
        self.assertEqual(worker.answer_budget(128, 20, 2), (108, 2))

    def test_insufficient_context(self):
        for length in (100, 101):
            with self.subTest(length=length), self.assertRaises(ValueError):
                worker.answer_budget(100, length)

    def test_invalid_limits(self):
        for context, limit in ((None, None), (0, None), (100, 0), (100, -1)):
            with self.subTest(context=context, limit=limit), self.assertRaises(ValueError):
                worker.answer_budget(context, 1, limit)

    def test_natural_stop_including_eos_on_final_slot(self):
        for eos in (151645, 151643):
            for length in (2, 10):
                self.assertEqual(worker.finish_reason(eos, [151645, 151643], length, 10, 10), 'eos')

    def test_only_context_exhaustion_gets_context_warning(self):
        self.assertEqual(worker.finish_reason(18, [5], 10, 10, 10), 'context_limit')
        self.assertEqual(worker.finish_reason(18, [5], 5, 10, 5), 'requested_limit')
        self.assertEqual(worker.finish_reason(18, [5], 4, 10, 5), 'stopped')


if __name__ == '__main__':
    unittest.main()
