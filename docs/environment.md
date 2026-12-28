# GeoVision 运行环境

[返回项目首页](../README.md) · [工程迁移](projects.md) · [融合性能记录](fusion-4k-performance.md)

## 按需配置

只需要浏览影像、叠加矢量、卷帘对比或保存工程时，先按[快速开始](../README.md#快速开始)运行桌面端。下列环境仅在使用对应工具时需要。

| 要使用的工具 | 额外准备 |
| :--- | :--- |
| 影像裁剪、拼接、栅格重投影 | 配置 Python 解释器及脚本依赖。对应脚本位于 [GeoVision/Scripts](../GeoVision/Scripts)。 |
| MS / PAN 影像配准 | 在本机提供 `python_env/runtime/register.py` 和匹配的运行环境。 |
| 影像融合 | 本地融合推理代码、对应卫星的模型权重，以及兼容的 PyTorch 环境。 |
| 影像问答、地物分割 | 为 RS-OPSD 和 GRASP 分别准备独立的推理环境、模型文件和可用的 CUDA 显卡。 |

### 本地目录约定

下图展示桌面程序查找资源时使用的目录结构，**不是**克隆后自动下载的文件。应用从可执行文件目录向上查找对应环境。开发时可将这些目录放在仓库根目录。

```text
MyGIS/
├── GeoVision/                        桌面端源码
├── python_env/runtime/
│   ├── python/python.exe             影像处理环境
│   ├── register.py                   MS / PAN 配准
│   └── fusion_model/
│       ├── test.py                   原 GF7 方法
│       ├── bestGF7-gate.pth
│       ├── p15_infer.py              P15 推理入口
│       └── p15_control/
│           ├── P15-Control-e010.pth
│           └── P15-Control-GF2-e300.pth
└── optional/
    ├── rs-opsd/
    │   ├── venv/Scripts/python.exe
    │   ├── model/
    │   └── model-manifest.json
    └── grasp/
        ├── venv/Scripts/python.exe
        ├── upstream/Seg-Zero/
        └── weights/
            ├── grasp/
            └── sam2/sam2_hiera_large.pt
```

仓库不分发 `python_env/`、`optional/`、融合模型目录、模型权重、编译输出或个人 IDE 配置。构建参数 `-p:BundlePythonRuntime=false` 只阻止复制本机运行环境，不会安装模型或关闭已配置的工具。

## 影像输入与输出

**配准和融合。** 先确认 MS 和 PAN 覆盖同一区域。带 RPC/RPB 的原始影像可按 PAN 分辨率正射到同一地图网格；未提供 DEM 时，地形起伏可能造成残余错位。进入融合前，检查四波段 MS 和单波段 PAN 的尺寸、坐标系与仿射变换是否一致，再选择相应卫星的模型。网格一致不代表地物已经精确对齐。

**本地 AI。** 两个推理环境都要安装 Rasterio（本机验证版本 1.4.4）、NumPy 和 Pillow。它们与配准、融合的 Python 环境相互独立。侧栏预览的长边上限为 1024 像素，模型不使用这张预览图。

- [RS-OPSD](../GeoVision/Scripts/rs_opsd_ask.py)：默认预算是 2,359,296 像素（1536²），按总像素数限制，不是固定边长。超过预算时等比例缩小，小图不放大。
- [GRASP](../GeoVision/Scripts/grasp_segment.py)：从选定范围的原始尺寸输入，调用 840 × 840 定位分支和 SAM2-Large 分割分支。若原始范围超出显存或安全读取限制，请先缩小范围。导出文件是 PNG 对照图，不能当作带坐标的掩膜使用。

默认分析整幅影像。选择「使用当前视图」会锁定蓝色虚线框；平移或缩放后需要点击「更新范围」才能重新取景。没有重叠、缺少可靠定位或遇到不支持的南向上网格时，程序会提示原因，不会自动切回整幅。

## .NET 项目依赖

项目目标框架为 `net8.0-windows10.0.19041`，主要 NuGet 包包括：

| Package | Version |
| --- | --- |
| Mapsui.Extensions | 5.0.2 |
| Mapsui.Wpf | 5.0.2 |
| MaxRev.Gdal.Core | 3.13.1.534 |
| MaxRev.Gdal.WindowsRuntime.Minimal | 3.13.1.534 |
| OpenTK | 4.9.4 |
| OpenTK.GLWpfControl | 4.3.6 |
| SkiaSharp.Views.WPF | 3.119.1 |

## Python 环境快照

<details>
<summary>展开查看配准与融合环境的完整版本清单</summary>

以下是开发机 `python_env/runtime/python` 的 `pip freeze` 记录，仅供复现时对照，不是两个可选 AI 环境的安装清单。

```text
affine==2.4.0
annotated-doc==0.0.4
anyio==4.13.0
attrs==26.1.0
certifi==2026.5.20
click==8.4.1
click-plugins==1.1.1.2
cligj==0.7.2
colorama==0.4.6
contourpy==1.3.3
cycler==0.12.1
einops==0.8.2
filelock==3.29.0
fonttools==4.63.0
fsspec==2026.4.0
h11==0.16.0
h5py==3.16.0
hf-xet==1.5.0
httpcore==1.0.9
httpx==0.28.1
huggingface_hub==1.16.4
idna==3.16
Jinja2==3.1.6
kiwisolver==1.5.0
markdown-it-py==4.2.0
MarkupSafe==3.0.3
matplotlib==3.10.9
mdurl==0.1.2
mpmath==1.3.0
networkx==3.6.1
numpy==2.4.6
packaging==26.2
pillow==12.2.0
Pygments==2.20.0
pyparsing==3.3.2
python-dateutil==2.9.0.post0
PyYAML==6.0.3
rasterio==1.4.4
rich==15.0.0
safetensors==0.7.0
scipy==1.17.1
shellingham==1.5.4
six==1.17.0
sympy==1.14.0
timm==1.0.27
torch==2.11.0+cu128
torchvision==0.26.0+cu128
tqdm==4.67.3
typer==0.25.1
typing_extensions==4.15.0
```

</details>
