"""Source-resolution GIS adapter. UI previews are never inference inputs."""
import math
import json
from pathlib import Path

import numpy as np
import rasterio
from PIL import Image
from rasterio.enums import ColorInterp
from rasterio.windows import Window

# Local RS-OPSD input budget (total pixels, NOT a longest-edge limit).
RS_MAX_PIXELS = 1536 * 1536
# IO strategy only; changing the VQA budget must not change how a file is decoded.
PIL_DIRECT_DECODE_PIXELS = 32 * 1024**2


class ViewRaster:
    """Read-only native pixel window. The dataset handle belongs to the caller."""
    def __init__(self, source, spec):
        self.source = source
        self.x,self.y,self.width,self.height = (spec[k] for k in ('X','Y','Width','Height'))
        if (not all(type(v) is int for v in (self.x,self.y,self.width,self.height))
                or self.x<0 or self.y<0 or self.width<1 or self.height<1
                or self.x+self.width>source.width or self.y+self.height>source.height
                or (source.width,source.height)!=(spec['SourceWidth'],spec['SourceHeight'])
                or source.crs!=rasterio.crs.CRS.from_wkt(spec['Projection'])
                or not np.allclose(source.transform.to_gdal(),spec['Transform'],rtol=0,atol=1e-10)):
            raise ValueError('栅格网格已改变或视图窗口无效，请重新锁定当前视图')
        self.transform=source.window_transform(Window(self.x,self.y,self.width,self.height))
        self.ring = None if spec['Ring'] is None else np.asarray(spec['Ring'],dtype='float64')
        if self.ring is not None and (self.ring.ndim!=2 or self.ring.shape[1]!=2 or len(self.ring)<4 or
                                     not np.isfinite(self.ring).all() or not np.array_equal(self.ring[0],self.ring[-1])):
            raise ValueError('视图边界无效，请重新锁定')

    def __getattr__(self,name): return getattr(self.source,name)

    def read(self,band,*,window=None,out_shape=None,masked=True):
        win=window if window is not None else Window(0,0,self.width,self.height)
        if (win.col_off<0 or win.row_off<0 or win.col_off+win.width>self.width or win.row_off+win.height>self.height):
            raise ValueError('越出锁定视图的读取请求')
        srcwin=Window(self.x+win.col_off,self.y+win.row_off,win.width,win.height)
        a=self.source.read(band,window=srcwin,out_shape=out_shape,masked=True)
        if self.ring is not None:
            # Even-odd polygon fill at sample centers, identical to the WPF preview.
            rows,cols=a.shape
            xs=srcwin.col_off+(np.arange(cols)+.5)*win.width/cols
            outside=np.ones((rows,cols),dtype=bool)
            ax,ay=self.ring[:-1].T; bx,by=self.ring[1:].T
            for j in range(rows):
                y=srcwin.row_off+(j+.5)*win.height/rows
                edges=(ay>y)!=(by>y)
                cuts=np.sort(ax[edges]+(y-ay[edges])*(bx[edges]-ax[edges])/(by[edges]-ay[edges]))
                idx=np.searchsorted(xs,cuts)
                for start,end in zip(idx[::2],idx[1::2]): outside[j,start:end]=False
            a=np.ma.array(a.data,mask=np.ma.getmaskarray(a)|outside)
        return a if masked else a.filled(0)


def scoped_source(source, view_window):
    if view_window is None: return source
    with open(view_window,encoding='utf-8-sig') as f: return ViewRaster(source,json.load(f))


def rs_size(w, h, budget=RS_MAX_PIXELS):
    if w*h <= budget:
        return w, h
    scale = math.sqrt(budget/(w*h))
    return min(budget, max(1, int(w*scale))), min(budget, max(1, int(h*scale)))


def bands_for(ds, bands):
    if bands is None:
        rgb = (ColorInterp.red, ColorInterp.green, ColorInterp.blue)
        if all(x in ds.colorinterp for x in rgb):
            return tuple(ds.colorinterp.index(x)+1 for x in rgb)
        return (3,2,1) if ds.count >= 4 else (1,2,3) if ds.count == 3 else (1,)
    result = tuple(int(x) for x in bands.split(','))
    if len(result) not in (1,3) or not all(1 <= x <= ds.count for x in result):
        raise ValueError('请选择有效的一个灰度波段或三个 RGB 波段')
    return result


def pillow_native(ds, path, bands):
    if isinstance(ds,ViewRaster): return False  # Pillow would decode the original full scene.
    # Preserve upstream PIL decoding for ordinary RGB/gray/palette images.
    if any(ds.dtypes[i-1] != 'uint8' or ds.nodatavals[i-1] is not None for i in bands):
        return False
    if any(any(flag.name=='per_dataset' for flag in ds.mask_flag_enums[i-1]) for i in bands):
        return False
    try:
        with Image.open(path) as im:
            return (im.size == (ds.width,ds.height) and
                    ((bands==(1,2,3) and im.mode in ('RGB','RGBA')) or
                     (bands==(1,) and im.mode in ('L','LA','P'))))
    except (OSError, Image.DecompressionBombError):
        return False


class RasterRGB:
    """Only for GIS formats / user-selected bands that need conversion to RGB."""
    def __init__(self, ds, bands):
        self.ds, self.bands = ds, bands
        self.has_valid = False
        self.limits = []
        self.palette = None
        if len(bands)==1 and ds.colorinterp[bands[0]-1]==ColorInterp.palette:
            cmap = ds.colormap(bands[0])
            self.palette = np.zeros((max(cmap)+1,3),dtype='uint8')
            for k, rgba in cmap.items(): self.palette[k]=rgba[:3]
        for b in bands:
            interval = None
            if self.palette is None and ds.dtypes[b-1] != 'uint8':
                s = min(1., 1024/max(ds.width, ds.height))
                sample = ds.read(b, out_shape=(max(1,round(ds.height*s)),max(1,round(ds.width*s))), masked=True)
                v = sample.compressed()
                v = v[np.isfinite(v)]
                if not len(v): raise ValueError('该波段未采到有效像元，请选择有效区域')
                lo,hi = np.percentile(v,[2,98])
                interval = (lo,hi) if hi>lo else (v.min(),v.max())
            self.limits.append(interval)

    def window(self,x,y,w,h):
        rgb = np.empty((h,w,3),dtype='uint8')
        invalid = np.zeros((h,w),dtype=bool)
        for c,(b,interval) in enumerate(zip(self.bands,self.limits)):
            a = self.ds.read(b,window=Window(x,y,w,h),masked=True)
            invalid |= np.ma.getmaskarray(a) | ~np.isfinite(a.data)
            if self.palette is not None:
                ids=a.filled(0).astype(np.int64)
                invalid |= (ids<0)|(ids>=len(self.palette))
                rgb[:]=self.palette[ids.clip(0,len(self.palette)-1)]
            else:
                v = a.filled(0)
                if interval is not None:
                    lo,hi=map(float,interval)
                    v=np.nan_to_num(((v.astype('float64')-lo)*(255/(hi-lo))).clip(0,255)).astype('uint8') if hi>lo else np.full((h,w),127,'uint8')
                if len(self.bands)==1: rgb[:]=v[:,:,None]
                else: rgb[:,:,c]=v
        rgb[invalid]=0
        if not self.has_valid: self.has_valid=not invalid.all()
        return rgb


def rs_image(path, bands=None, budget=RS_MAX_PIXELS, view_window=None):
    with rasterio.Env(GDAL_CACHEMAX=128*1024**2), rasterio.open(path) as source:
        ds=scoped_source(source,view_window)
        w,h=ds.width,ds.height
        ow,oh=rs_size(w,h,budget)
        indexes=bands_for(ds,bands)
        # For modest files this is exactly the author's RGB + PIL Lanczos path.
        if w*h<=PIL_DIRECT_DECODE_PIXELS and pillow_native(ds,path,indexes):
            with Image.open(path) as im: rgb=im.convert('RGB')
            return rgb if rgb.size==(ow,oh) else rgb.resize((ow,oh), Image.Resampling.LANCZOS)
        # One resampling from native pixels onto the official grid. Include the
        # Lanczos footprint around each tile, with global (not per-tile) phase.
        reader=RasterRGB(ds,indexes)
        out=Image.new('RGB',(ow,oh))
        sx,sy=w/ow,h/oh
        tw,th=max(1,int(1536/sx)),max(1,int(512/sy))
        for y in range(0,oh,th):
            for x in range(0,ow,tw):
                nx,ny=min(x+tw,ow),min(y+th,oh)
                if (ow,oh)==(w,h):
                    tile=Image.fromarray(reader.window(x,y,nx-x,ny-y))
                else:
                    left=max(0,math.floor((x-3)*sx)-1); right=min(w,math.ceil((nx+3)*sx)+1)
                    top=max(0,math.floor((y-3)*sy)-1); bottom=min(h,math.ceil((ny+3)*sy)+1)
                    native=Image.fromarray(reader.window(left,top,right-left,bottom-top))
                    tile=native.resize((nx-x,ny-y),Image.Resampling.LANCZOS,
                                       box=(x*sx-left,y*sy-top,min(nx*sx,right)-left,min(ny*sy,bottom)-top))
                out.paste(tile,(x,y))
        if view_window is not None and not reader.has_valid: raise ValueError('当前视图内没有有效像元，请更新范围')
        return out


def grasp_file(path, bands, stage, gpu_bytes, view_window=None):
    # Upstream creates three float32 masks at SOURCE resolution, even though
    # its encoders run at 840 / 1024. Do not silently substitute a smaller scene.
    with rasterio.Env(GDAL_CACHEMAX=128*1024**2), rasterio.open(path) as source:
        ds=scoped_source(source,view_window)
        pixels=ds.width*ds.height
        if pixels*3*4 >= gpu_bytes:
            raise ValueError(f'GRASP 原版恢复 {ds.width}×{ds.height} 的三个候选掩膜，仅掩膜就需 {pixels*12/2**30:.1f} GiB，已超过本机可用显存。请先裁剪局部。')
        if Image.MAX_IMAGE_PIXELS and pixels>2*Image.MAX_IMAGE_PIXELS:
            raise ValueError('原始尺寸超过 GRASP 所用 Pillow 的安全读取范围，请先裁剪局部。')
        indexes=bands_for(ds,bands)
        if pillow_native(ds,path,indexes): return Path(path)
        reader=RasterRGB(ds,indexes)
        # No spatial resize: the two original GRASP branches both receive the
        # native-size RGB grid. Write in windows instead of allocating the scene.
        with rasterio.open(stage,'w',driver='GTiff',width=ds.width,height=ds.height,count=3,
                           dtype='uint8',photometric='RGB',tiled=True,blockxsize=512,blockysize=512,
                           transform=ds.transform,crs=ds.crs) as dst:
            for _,win in dst.block_windows(1):
                dst.write(np.moveaxis(reader.window(*map(int,(win.col_off,win.row_off,win.width,win.height))),2,0),window=win)
        if view_window is not None and not reader.has_valid: raise ValueError('当前视图内没有有效像元，请更新范围')
        return Path(stage)
