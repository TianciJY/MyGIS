"""GeoVision local VQA worker. Requires the optional RS-OPSD environment."""
import argparse
import json
import os
import sys
from functools import partial
from pathlib import Path
from unittest.mock import patch


def answer_budget(context_size, prompt_tokens, requested=None):
    if not isinstance(context_size, int) or context_size <= 0:
        raise ValueError('模型没有提供有效的上下文容量')
    remaining = context_size - prompt_tokens
    if remaining <= 0:
        raise ValueError('影像和问题已占满模型上下文，请缩短问题或裁剪影像')
    if requested is not None and requested <= 0:
        raise ValueError('--max-tokens 必须大于 0；不指定时采用自动长度')
    return remaining, remaining if requested is None else min(remaining, requested)


def finish_reason(last_token, eos_ids, count, remaining, budget):
    # The last available token may itself be EOS: that is a complete answer.
    if last_token in eos_ids:
        return 'eos'
    if count >= remaining:
        return 'context_limit'
    return 'requested_limit' if count >= budget else 'stopped'


def ask(model_path, image_path, question, limit=None, bands=None, view_window=None):
    os.environ.update(HF_HUB_OFFLINE='1', HF_HUB_DISABLE_TELEMETRY='1',
                      HF_HUB_DISABLE_PROGRESS_BARS='1', HF_DEACTIVATE_ASYNC_LOAD='1')
    import torch
    from ai_native_input import rs_image
    from safetensors import safe_open
    from transformers import AutoModelForImageTextToText, AutoProcessor, modeling_utils

    if not (model_path.parent / 'model-manifest.json').is_file():
        raise ValueError('RS-OPSD 权重未完成校验')
    if not question.strip():
        raise ValueError('问题不能为空')
    if not torch.cuda.is_available():
        raise RuntimeError('RS-OPSD 需要可用的 CUDA 显卡')
    rgb = rs_image(image_path, bands, view_window=view_window)
    processor = AutoProcessor.from_pretrained(model_path, local_files_only=True, trust_remote_code=False)
    # Scope this workaround to this private process and to model loading only.
    # The default torch-backed mmap storage slice crashes on this Windows host.
    with patch.object(modeling_utils, 'safe_open', partial(safe_open, backend='pread')):
        model = AutoModelForImageTextToText.from_pretrained(
            model_path, dtype=torch.bfloat16, device_map={'': 'cuda:0'},
            local_files_only=True, trust_remote_code=False, use_safetensors=True).eval()
    messages = [{'role': 'user', 'content': [{'type': 'image', 'image': rgb}, {'type': 'text', 'text': question}]}]
    prompt = processor.apply_chat_template(messages, tokenize=False, add_generation_prompt=True, enable_thinking=False)
    batch = processor(text=[prompt], images=[rgb], return_tensors='pt').to(model.device)
    # The processed sequence already includes all image slots and chat-template tokens.
    prompt_tokens = batch.input_ids.shape[1]
    remaining, budget = answer_budget(model.config.get_text_config().max_position_embeddings, prompt_tokens, limit)
    eos = model.generation_config.eos_token_id
    if eos is None:
        eos = processor.tokenizer.eos_token_id
    eos_ids = [eos] if isinstance(eos, int) else list(eos or [])
    if not eos_ids:
        raise ValueError('无法识别模型结束标记，未启动生成')
    with torch.inference_mode():
        ids = model.generate(**batch, do_sample=False, max_new_tokens=budget,
                             eos_token_id=eos_ids, cache_implementation='dynamic')
    generated = ids[:, prompt_tokens:]
    count = generated.shape[1]
    reason = finish_reason(generated[0, -1].item() if count else None, eos_ids, count, remaining, budget)
    answer = processor.batch_decode(generated, skip_special_tokens=True)[0].strip()
    answer = answer.rsplit('</think>', 1)[-1].strip()
    if '<answer>' in answer and '</answer>' in answer:
        answer = answer.rsplit('<answer>', 1)[1].split('</answer>', 1)[0].strip()
    if not answer: raise RuntimeError('模型没有返回答案')
    return {'answer': answer, 'finish_reason': reason, 'generated_tokens': count}


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--model', type=Path, required=True)
    parser.add_argument('--image', type=Path, required=True)
    parser.add_argument('--question', required=True)
    parser.add_argument('--view-window', type=Path)
    parser.add_argument('--bands', help='Optional 1-based gray or RGB GIS band indexes.')
    parser.add_argument('--max-tokens', type=int, help='Optional manual limit; default: stop at EOS or the actual context boundary.')
    parser.add_argument('--result-json', type=Path, help='Write the complete desktop result to a new UTF-8 JSON file.')
    args = parser.parse_args()
    if args.max_tokens is not None and args.max_tokens < 1:
        parser.error('--max-tokens must be positive')
    result = ask(args.model, args.image, args.question, args.max_tokens, args.bands, args.view_window)
    if args.result_json is not None:
        with args.result_json.open('x', encoding='utf-8') as stream:
            json.dump(result, stream, ensure_ascii=False)
    else:
        print(result['answer'], flush=True)
        if result['finish_reason'] in ('context_limit', 'requested_limit'):
            label = '模型上下文' if result['finish_reason'] == 'context_limit' else '指定的输出'
            print(f'已达到{label}上限，回答可能未完。', file=sys.stderr)
