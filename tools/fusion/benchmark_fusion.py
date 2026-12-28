"""Bounded, opt-in throughput probe; never writes user images or changes weights.

Runs the installed model on repeated local test pixels, isolating GPU throughput
from raster IO. Results are not a guarantee of end-to-end speed on other images.
"""
import argparse
import gc
import importlib.util
import json
from pathlib import Path
import statistics
import time
from concurrent.futures import ThreadPoolExecutor
from threading import Barrier

import numpy as np
import rasterio
import torch


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--fusion-root", type=Path, required=True)
    parser.add_argument("--ms", type=Path, required=True)
    parser.add_argument("--pan", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--size", type=int, default=4096)
    parser.add_argument("--repeats", type=int, default=2)
    args = parser.parse_args()
    spec = importlib.util.spec_from_file_location("fusion_runtime", args.fusion_root / "test.py")
    runtime = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(runtime)
    device = torch.device("cuda")
    model = runtime.build_model(argparse.Namespace(overlap=32), device)
    runtime._load_weights(model, str(args.fusion_root / "bestGF7-gate.pth"), device)
    model.eval()
    fp16 = runtime._configure_precision(model, device, True, "tiling")
    dtype = torch.float16 if fp16 else torch.float32
    def pixels(path):
        with rasterio.open(path) as src:
            data = src.read(window=rasterio.windows.Window(0, 0, min(src.width, 320), min(src.height, 320)))
        if not np.isfinite(data).all():
            raise ValueError("Benchmark sample contains non-finite pixels")
        data = data.astype(np.float32) / 2047.0
        value = torch.from_numpy(data).to(device=device, dtype=dtype).unsqueeze(0)
        return value.repeat(1, 1, (args.size + value.shape[-2] - 1) // value.shape[-2],
                            (args.size + value.shape[-1] - 1) // value.shape[-1])[:, :, :args.size, :args.size].contiguous()
    ms, pan = pixels(args.ms), pixels(args.pan)
    results = []
    reference = None

    def save(row):
        results.append(row)
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps({"gpu": torch.cuda.get_device_name(), "torch": torch.__version__,
            "size": args.size, "fp16": fp16, "results": results}, indent=2), encoding="utf-8")
        print(json.dumps(row), flush=True)

    @torch.inference_mode()
    def invoke(stream, barrier):
        with torch.cuda.stream(stream):
            barrier.wait()
            return runtime.run_model(model, ms, pan)

    # Same 4K input and identical weights for every comparison. Models are
    # read-only during evaluation; streams own separate output accumulators.
    for batch_size, workers in [(16, 1), (16, 2), (16, 4), (32, 1), (64, 1), (96, 1), (128, 1), (16, 1)]:
        torch.cuda.synchronize()
        gc.collect()
        torch.cuda.empty_cache()
        free, total = torch.cuda.mem_get_info()
        # Conservative extrapolation using measured baseline; do not drive
        # the desktop GPU into its last 4 GiB of memory.
        baseline = next((r for r in results if r.get("batch") == 16 and r.get("workers") == 1 and "peak_reserved_gib" in r), None)
        estimated = (baseline["peak_reserved_gib"] * (batch_size / 16) * workers) if baseline else 0
        if estimated > free / 2**30 - 4:
            save({"batch": batch_size, "workers": workers, "skipped": "4 GiB reserve", "estimated_gib": estimated})
            continue
        model.batch_size = batch_size
        model.decoder.batch_size = batch_size
        streams = [torch.cuda.Stream() for _ in range(workers)]
        for stream in streams:
            stream.wait_stream(torch.cuda.current_stream())
        times, peak, reserved = [], 0, 0
        max_delta, finite, equal = 0.0, True, True
        print(f"START batch={batch_size} workers={workers}", flush=True)
        try:
            with ThreadPoolExecutor(max_workers=workers) as executor:
                for repeat in range(args.repeats + 1):
                    barrier = Barrier(workers)
                    torch.cuda.reset_peak_memory_stats()
                    started = time.perf_counter()
                    futures = [executor.submit(invoke, stream, barrier) for stream in streams]
                    outputs = [future.result() for future in futures]
                    torch.cuda.synchronize()
                    elapsed = time.perf_counter() - started
                    if repeat > 0:
                        times.append(elapsed / workers)
                    peak = max(peak, torch.cuda.max_memory_allocated() / 2**30)
                    reserved = max(reserved, torch.cuda.max_memory_reserved() / 2**30)
                    if reference is None:
                        reference = outputs[0].detach().cpu()
                    for output in outputs:
                        candidate = output.detach().cpu()
                        finite &= bool(torch.isfinite(candidate).all())
                        equal &= bool(torch.equal(candidate, reference))
                        max_delta = max(max_delta, (candidate.float() - reference.float()).abs().max().item())
                        del candidate
                    del outputs, futures
            median = statistics.median(times)
            save({"batch": batch_size, "workers": workers, "seconds_per_4k": median,
                  "samples_seconds_per_4k": times, "mpixels_s": args.size**2 / 1e6 / median,
                  "peak_allocated_gib": peak, "peak_reserved_gib": reserved,
                  "finite": finite, "bitwise_equal_to_baseline": equal, "max_abs_normalized_delta": max_delta})
        except torch.OutOfMemoryError:
            save({"batch": batch_size, "workers": workers, "error": "CUDA out of memory; probe stopped"})
            break


if __name__ == "__main__":
    main()
