"""Measure a fresh clip-worker process; use only synthetic benchmark imagery."""
import contextlib
import ctypes
from ctypes import wintypes
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import time

import rasterio

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location('clip_benchmark', ROOT / 'GeoVision/Scripts/raster_clip.py')
clip = importlib.util.module_from_spec(spec)
spec.loader.exec_module(clip)


class MemoryCounters(ctypes.Structure):
    _fields_ = [('cb', wintypes.DWORD), ('PageFaultCount', wintypes.DWORD)] + [
        (name, ctypes.c_size_t) for name in ('PeakWorkingSetSize', 'WorkingSetSize',
        'QuotaPeakPagedPoolUsage', 'QuotaPagedPoolUsage', 'QuotaPeakNonPagedPoolUsage',
        'QuotaNonPagedPoolUsage', 'PagefileUsage', 'PeakPagefileUsage')]


def peak_mib():
    current = ctypes.windll.kernel32.GetCurrentProcess
    current.restype = wintypes.HANDLE
    info = MemoryCounters(); info.cb = ctypes.sizeof(info)
    read = ctypes.windll.psapi.GetProcessMemoryInfo
    read.argtypes = [wintypes.HANDLE, ctypes.POINTER(MemoryCounters), wintypes.DWORD]
    if not read(current(), ctypes.byref(info), info.cb):
        raise ctypes.WinError()
    return info.PeakWorkingSetSize / 1024**2


with tempfile.TemporaryDirectory(prefix='GeoVisionClipBenchmark-') as folder:
    source = Path(sys.argv[1])
    output = Path(folder) / 'clip.tif'
    with rasterio.open(source) as src:
        mode = 'polygon' if '--polygon' in sys.argv else 'extent'
        if mode == 'polygon':
            left, bottom, right, top = src.bounds
            polygon = {'type':'Polygon','coordinates':[[[left,top],[right,top],[right,bottom],[left,bottom],[left,top]]]}
            cutline = Path(folder) / 'cutline.json'
            cutline.write_text(json.dumps({'crs':str(src.crs),'geometries':[polygon]}))
        started = time.perf_counter()
        # Keep console output small; processing itself is identical to the app.
        with open(Path(folder) / 'progress.log', 'w', encoding='utf-8') as log, contextlib.redirect_stdout(log):
            if mode == 'polygon':
                clip.clip_by_cutline(src, str(output), str(cutline))
            else:
                clip.clip_by_extent(src, str(output), tuple(src.bounds))
        seconds = time.perf_counter() - started
        with rasterio.open(output) as dst:
            assert (dst.width, dst.height, dst.count) == (src.width, src.height, src.count)
            assert dst.transform == src.transform
        print(json.dumps(dict(Mode=mode, Size=[src.width, src.height], Seconds=seconds,
                              PeakWorkingSetMiB=peak_mib(), CacheBudgetMiB=128)))
