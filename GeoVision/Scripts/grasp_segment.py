"""Windows launcher outside the unmodified GRASP checkout."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
from contextlib import nullcontext
from unittest.mock import patch

BASE = Path(sys.prefix).parent
SOURCE = BASE / 'upstream' / 'Seg-Zero'
MODEL = BASE / 'weights' / 'grasp'
SAM = BASE / 'weights' / 'sam2' / 'sam2_hiera_large.pt'
sys.dont_write_bytecode = True
sys.path.insert(0, str(SOURCE))
sys.path.insert(0, str(SOURCE / 'inference_scripts'))
os.environ.update(HF_HUB_OFFLINE='1', TRANSFORMERS_OFFLINE='1', HF_HUB_DISABLE_TELEMETRY='1',
                  MPLBACKEND='Agg', MPLCONFIGDIR=str(BASE/'cache'/'matplotlib'), HF_HOME=str(BASE/'cache'/'hf'))

def main():
    parser = argparse.ArgumentParser(description='GRASP 单影像本地推理，输出为原图与分割叠加对照 PNG（不是地理配准掩膜）。')
    parser.add_argument('--image', type=Path)
    parser.add_argument('--text')
    parser.add_argument('--view-window', type=Path)
    parser.add_argument('--bands', help='Optional 1-based gray or RGB GIS band indexes.')
    parser.add_argument('--output', type=Path)
    parser.add_argument('--basis-json', type=Path, help='另存本次 GRASP 定位说明原文')
    parser.add_argument('--basis-zh', action='store_true', help='同时提供定位原文的本地中文译文')
    parser.add_argument('--check', action='store_true')
    args = parser.parse_args()
    import torch
    import infer
    from sam2.build_sam import build_sam2
    from sam2.sam2_image_predictor import SAM2ImagePredictor
    if not torch.cuda.is_available(): raise RuntimeError('未检测到 CUDA')
    print('CUDA:', torch.cuda.get_device_name(), 'PyTorch:', torch.__version__, flush=True)
    expected=[MODEL / f'model-{i:05d}-of-00004.safetensors' for i in range(1,5)] + [MODEL/'config.json',MODEL/'model.safetensors.index.json',SAM]
    missing = [p.name for p in expected if not p.is_file()]
    if missing: raise RuntimeError('尚缺权重或配置：'+', '.join(missing))
    if args.check:
        print('推理模块、CUDA 和模型文件均已找到。')
        return
    if not args.image or not args.image.is_file() or not (args.text or '').strip() or not args.output:
        parser.error('请指定 --image 本地图片 --text 目标描述 --output 新PNG')
    dest=args.output.resolve()
    if dest.suffix.lower() != '.png' or dest.exists() or dest.is_relative_to(SOURCE.parent.resolve()):
        parser.error('输出必须是源码仓库外尚不存在的 PNG 文件。')
    basis_file=args.basis_json.resolve() if args.basis_json else None
    if args.basis_zh and not basis_file:
        parser.error('--basis-zh 需要 --basis-json')
    if basis_file and (basis_file.suffix.lower()!='.json' or basis_file.exists() or basis_file.is_relative_to(SOURCE.parent.resolve()) or not basis_file.parent.is_dir()):
        parser.error('依据输出必须是源码仓库外的新 JSON 文件，且父目录存在。')
    from PIL import Image
    from ai_native_input import grasp_file
    # Keep the upstream prompt, 840px grounding, point/box parsing, mask
    # ranking and visualization; only substitute two machine-specific loaders.
    model_cls=infer.Qwen2_5_VLForConditionalGeneration
    translator_model=None
    class WindowsReasoner:
        @staticmethod
        def from_pretrained(path, **kwargs):
            nonlocal translator_model
            kwargs.update(attn_implementation='sdpa', local_files_only=True, use_safetensors=True, device_map={'':'cuda:0'})
            model=model_cls.from_pretrained(path,**kwargs)
            if args.basis_zh: translator_model=model
            return model
    class LocalPredictor:
        @staticmethod
        def from_pretrained(_):
            return SAM2ImagePredictor(build_sam2('configs/sam2/sam2_hiera_l.yaml', str(SAM),device='cuda'))
    infer.Qwen2_5_VLForConditionalGeneration=WindowsReasoner
    infer.SAM2ImagePredictor=LocalPredictor
    dest.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(dir=dest.parent,prefix='grasp-') as tmp:
        stage=Path(tmp)/'overlay.png'
        native=grasp_file(args.image.resolve(),args.bands,Path(tmp)/'native-rgb.tif',torch.cuda.mem_get_info()[0],args.view_window)
        sys.argv=['infer.py','--reasoning_model_path',str(MODEL),'--segmentation_model_path',str(SAM),
                  '--image_path',str(native),'--text',args.text,'--output_path',str(stage)]
        from grasp_localization import LocalizationCapture
        capture=LocalizationCapture(infer.extract_bbox_points_think)
        with patch.object(infer,'extract_bbox_points_think',capture) if basis_file else nullcontext():
            infer.main()
        with Image.open(stage) as image: image.verify()
        if basis_file:
            report=capture.report()
            if args.basis_zh:
                from grasp_translation import translated_report, translate_note
                def translate(note):
                    from transformers import AutoTokenizer
                    tokenizer=AutoTokenizer.from_pretrained(MODEL,local_files_only=True,trust_remote_code=False)
                    return translate_note(note,translator_model,tokenizer)
                report=translated_report(report,translate)
            with basis_file.open('x',encoding='utf-8') as f:
                json.dump(report,f,ensure_ascii=False)
        stage.rename(dest)
    print('已保存:',dest,flush=True)

if __name__=='__main__':
    main()
