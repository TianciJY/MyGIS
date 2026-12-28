# GeoVision

GeoVision 是一个基于 .NET 8 WPF 的桌面 GIS 应用，用于栅格影像浏览、图层管理、属性查看、波段显示、波段计算、影像配准和影像融合等实验性功能。

项目主体使用 C# 编写，界面层基于 WPF，栅格数据处理依赖 GDAL、Mapsui、SkiaSharp 和 OpenTK。影像配准与融合相关的重计算流程通过本地 Python 运行环境调用脚本完成。

## 工程保存与重开（1.4.35）

- 新版 `.geovision` 工程（格式 v3）保存原始图层路径。通过坐标系不一致提示执行的显示重投影会额外记录目标坐标系，重开时从源数据重建，无需保留显示缓存。普通图层和另行导出的数据仍直接引用对应文件。
- 工程不是原始数据的打包文件。迁移时请保持工程和数据的相对位置，Shapefile 需带齐配套文件。源路径失效时可在打开工程时重新定位，随后重新保存。若跳过部分图层，程序不会自动把不完整的工程存回原路径。
- 旧工程建议先用新版打开并另存，再清理缓存。尚有元数据的旧显示 VRT 会还原为原图引用。对于只有临时 GeoJSON、无法追溯原始路径的旧图层，保存时会保留当前矢量副本到工程旁的 `.geovision.data` 目录，请一并迁移。旧缓存已经丢失时，需要手动指定源文件，并按提示确认坐标系。

## 仓库内容说明

本仓库主要保存项目源码、工程文件和 Git 配置，不包含以下本地运行/生成内容：

- `python_env/`：本地 Python 运行环境
- `fusion_model/`：融合模型代码目录
- `*.pth`、`*.pt`、`*.onnx`：模型权重文件
- `bin/`、`obj/`：编译输出目录
- `.vs/`、`*.user`：本机 IDE 与用户配置

因此，克隆仓库后如果需要运行影像配准或融合功能，需要在本地准备对应的 Python 运行环境、脚本和模型权重。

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

## Python 环境依赖

桌面端可选的两个遥感 AI 环境独立于下列配准和融合环境。RS-OPSD、GRASP 的推理环境均需安装
`rasterio`（本机验证版本 1.4.4）、NumPy 和 Pillow，用于读取所选 GIS 波段。
1024 长边限制只用于侧栏显示。RS-OPSD 使用本机 RTX 4090 的默认总像素预算 2,359,296（1536²）：超出预算时等比缩小，小图不放大；这不是固定边长。
GRASP 从原尺寸输入运行作者的 840×840 定位分支和 SAM2-Large 分割分支，不将显示缩略图用于推理。

两个 AI 侧栏均默认使用整幅影像。选择「分析范围 → 使用当前视图」会锁定中央地图的可见地理范围，并绘制蓝色虚线边界。
平移或缩放地图不会跟随改动；点「更新范围」才重新取景。输入摘要仅显示所选分析范围在原始栅格上的像元宽高。
范围外不参与推理，不读取地图截图、注记或其他叠加图层。无重叠、缺少可靠定位或当前不支持的南向上显示网格会提示原因，不会自动退回整幅。

以下版本来自当前仓库内 `python_env\runtime\python` 的 `pip freeze` 输出：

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
