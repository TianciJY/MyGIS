<p align="center">
  <img src="docs/assets/geovision.svg" width="100%" alt="GeoVision · 桌面 GIS · 遥感影像处理与空间分析">
</p>

<p align="center">
  <strong>v1.4.35</strong> &nbsp;·&nbsp; Windows x64 &nbsp;·&nbsp; .NET 8
</p>

<p align="center">
  <a href="#快速开始">快速开始</a> &nbsp;·&nbsp; <a href="#常用工具">常用工具</a> &nbsp;·&nbsp; <a href="#遥感-ai">遥感 AI</a> &nbsp;·&nbsp; <a href="#项目文档">项目文档</a>
</p>

<p align="center">用 GeoVision 叠加影像与地块边界，对比融合效果，或选定区域进行本地 AI 解译。</p>

[![GeoVision 实机界面：用卷帘对比勒拿河三角洲影像的单通道与 RGB 显示，左下角鹰眼标出当前视区](docs/assets/geovision-workspace.png)](docs/assets/geovision-workspace.png)

<p align="center"><sub>卷帘对比：同一幅影像的单通道灰度（左）与 RGB 显示（右） · <a href="https://science.nasa.gov/resource/lena-delta-russia/">NASA / USGS · Landsat 7，勒拿河三角洲</a></sub></p>

## 快速开始

在 Windows x64 上安装 **.NET 8 SDK** 和 Git，打开 PowerShell：

```powershell
git clone https://github.com/TianciJY/MyGIS.git
cd MyGIS
dotnet run --project .\GeoVision\GeoVision.csproj -c Release -p:BundlePythonRuntime=false
```

第一次打开，点 **添加数据** 载入一幅 GeoTIFF，再叠加 KML、GeoJSON 或 Shapefile。若坐标系不同，可按提示选择**立即重投影**。通过 **文件 → 保存项目** 保存当前图层和显示设置。

> 基础浏览、图层叠加和卷帘对比无需 Python。影像配准、融合及本地 AI 等工具需要额外环境，仓库不包含模型权重。详见[运行环境与目录约定](docs/environment.md)。

## 常用工具

| 任务 | 入口 | 操作 |
| :--- | :--- | :--- |
| 浏览对比 | 工具栏 → 鹰眼、卷帘 | 在全景中定位当前视区，拖动分界线对比两幅影像。 |
| 多时相配准 | 工具 → 多时相影像配准 | 放大双视图选取同名点，检查各点残差与整体误差。 |
| 全色融合 | 工具 → 影像配准、影像融合 | 先对齐多光谱与全色影像，再选择 GF2 或 GF7 模型。 |
| 提取研究区 | 分析 → 影像裁剪 | 自绘多边形，或按矢量边界、参考栅格有效区裁剪。 |
| 指数计算 | 分析 → 波段计算器 | 输入波段表达式，分块计算大幅影像。 |
| 多景拼接 | 工具 → 影像拼接 | 对相邻影像进行匀色和消缝。 |

## 遥感 AI

从工具栏打开右侧面板。默认分析整幅影像；想看局部时，放大地图，选择 **分析范围 → 使用当前视图**。

- **影像问答 · RS-OPSD 8B**　试问「河流在哪些位置分叉？两岸的地物有什么区别？」模型会用文字描述所选范围内的地物和空间关系。
- **地物分割 · GRASP**　输入「标出河道中间被水面包围的沙洲」，查看原图与分割叠加图、阅读分割依据，或另存 PNG 对照图。

蓝色虚线框标出本次分析范围。模型读取原始栅格中的对应区域，不会把地图标注、边界线或其他图层一起送入模型。平移或缩放后，点 **更新范围** 才会重新取景。

## 项目文档

- [工程保存与迁移](docs/projects.md) — 如何移动工程、重新定位缺失图层，以及从旧版显示缓存迁移。
- [运行环境与依赖](docs/environment.md) — 桌面端依赖、Python 目录结构、模型输入与输出说明。
- [4K 分块融合测试](docs/fusion-4k-performance.md) — 原 GF7 融合方法的分块策略、性能记录与测试条件。
- [源码](GeoVision/) · [处理脚本](GeoVision/Scripts/) · [回归测试](tools/)
