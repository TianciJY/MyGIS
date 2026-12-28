<p align="center">
  <img src="docs/assets/geovision.svg" width="100%" alt="GeoVision · 桌面 GIS · 遥感影像处理与空间分析">
</p>

<p align="center">
  <img src="docs/assets/platform.svg" width="544" alt="v1.4.35 · Windows x64 · .NET 8 · GPU 加速 · 本地 AI">
</p>

<p align="center">用 GeoVision 对齐多时相影像、对比融合效果，并在地图上选定区域进行本地 AI 解译。</p>

<p align="center">
  <a href="#功能画廊">功能画廊</a> &nbsp;·&nbsp; <a href="#遥感-ai">遥感 AI</a> &nbsp;·&nbsp; <a href="#融合耗时">融合耗时</a> &nbsp;·&nbsp; <a href="#快速开始">快速开始</a>
</p>

<a href="docs/assets/geovision-workspace.png">
  <picture>
    <source media="(prefers-reduced-motion: reduce)" srcset="docs/assets/geovision-workspace.png">
    <img src="docs/assets/swipe.webp" width="100%" alt="GeoVision 卷帘演示：分界线滑过勒拿河三角洲，左侧显示单通道灰度，右侧显示 RGB。左下角为鹰眼地图。">
  </picture>
</a>
<p align="center"><sub>卷帘演示 · 单通道灰度与 RGB 对比　/　<a href="docs/assets/geovision-workspace.png">查看静态大图</a></sub></p>

## 功能画廊

<table>
  <tr>
    <td width="50%" valign="top">
      <a href="docs/assets/registration.jpg"><img src="docs/assets/registration.jpg" width="100%" alt="火山湖夏季与春季影像，双视图用四组红色编号标出同名点"></a>
      <br><strong>多时相配准</strong><br>
      放大双视图，在两期影像上选取同一处湖岸转折点，再检查控制点残差。
    </td>
    <td width="50%" valign="top">
      <a href="docs/assets/polygon-clip.jpg"><img src="docs/assets/polygon-clip.jpg" width="100%" alt="在育空河三角洲上沿河道与海岸绘制十个可调整的多边形顶点"></a>
      <br><strong>不规则区域裁剪</strong><br>
      沿河道绘制多边形，拖动顶点微调。也可直接按矢量边界或参考栅格有效区裁剪。
    </td>
  </tr>
</table>

- **影像融合**　先配准多光谱与全色影像，再打开「工具 → 影像融合」，选择 GF2 或 GF7 对应模型。
- **图层叠加**　添加 GeoTIFF、KML、GeoJSON 或 Shapefile。坐标系不一致时，可将新图层重投影到地图坐标系。
- **波段计算与拼接**　在「分析 → 波段计算器」分块计算指数，或用「工具 → 影像拼接」对相邻影像匀色、消缝。

## 遥感 AI

从工具栏打开右侧面板，选择「整幅影像」或「使用当前视图」。蓝色虚线框会锁定分析范围，平移或缩放后点「更新范围」才会重新取景。模型读的是框内的栅格像元，不是带有标注的地图截图。

以同一幅 **600 × 460 像元**的火山湖影像为例，先问小岛在哪里，再检查分割结果有没有把小岛算进去。

**影像问答 · RS-OPSD 8B**　「请用两句话描述湖泊的形状，以及湖中小岛相对于湖面中心的位置。」

> 湖泊整体呈不规则的椭圆形，边缘起伏自然……湖中小岛位于湖面偏左的位置……
>
> <sub>本地模型回答节选</sub>

**地物分割 · GRASP**　「图像中央的湖泊」

<p align="center">
  <a href="docs/assets/crater-lake-grasp.png"><img src="docs/assets/crater-lake-grasp.png" width="680" alt="GRASP 实际输出：左侧原图，右侧为红色湖泊掩膜，湖中小岛也被覆盖"></a>
</p>

左图能看到靠近西岸的小岛，右图的红色预测范围也覆盖了它。若要统计净水面面积，需要先核查并扣除岛屿。侧栏可查看分割依据，另存的是 PNG 对照图。

## 融合耗时

以 GF2 配准后的影像为例，在 **RTX 4090 · 24 GB** 上，从桌面端点击「开始 P15 融合」到提示结果保存完成，日常使用可按以下时间预留：

<p align="center"><img src="docs/assets/fusion-time.svg" width="100%" alt="GF2 融合参考时间：1K 约 8 秒，4K 约 10 秒，8K 约 15 秒，本次整景 34,484 × 33,658 像元约 3 分 30 秒"></p>

<details>
<summary>查看测试条件与分次计时</summary>

使用 P15-Control GF2，输入来自同一景已配准的四波段 MS 和单波段 PAN。小图按原始像元裁取，不做缩放；整景尺寸仅代表这一景。耗时包括模型加载、影像读取、融合与写盘，不含配准、加载到地图和建金字塔。

| 尺寸 | 首轮测试记录（秒） | 中位数或单次耗时 |
| :--- | :--- | ---: |
| 1,024 × 1,024 | 14.26、6.76、6.03 | 6.76 秒 |
| 4,096 × 4,096 | 7.50、8.23、7.83 | 7.83 秒 |
| 8,192 × 8,192 | 12.52、13.30、12.30 | 12.52 秒 |
| 34,484 × 33,658 | 102.71 | 102.71 秒 |

整景后续复测约为 3 分 30 秒。上方列出的是日常预留时间，与首轮实测值分开呈现。模型启动、系统缓存和读写条件都会影响等待时间。

</details>

## 快速开始

在 Windows x64 上安装 **.NET 8 SDK** 和 Git，打开 PowerShell：

```powershell
git clone https://github.com/TianciJY/MyGIS.git
cd MyGIS
dotnet run --project .\GeoVision\GeoVision.csproj -c Release -p:BundlePythonRuntime=false
```

第一次打开，点 **添加数据** 载入一幅 GeoTIFF，再叠加 KML、GeoJSON 或 Shapefile。若坐标系不同，可按提示选择**立即重投影**。通过 **文件 → 保存项目** 保存当前图层和显示设置。

> 基础浏览、图层叠加和卷帘对比无需 Python。影像配准、融合及本地 AI 等工具需要额外环境，仓库不包含模型权重。详见[运行环境与目录约定](docs/environment.md)。

## 文档

- [保存与迁移工程](docs/projects.md) · v1.4.35 可从原始文件重建显示投影，不再依赖旧缓存。
- [运行环境与依赖](docs/environment.md) · 桌面端依赖、Python 目录与可选 AI 环境。
- [4K 分块融合测试](docs/fusion-4k-performance.md) · 原 GF7 融合方法的独立测试，与上方 GF2 计时区分。
- [桌面端源码](GeoVision/) · [处理脚本](GeoVision/Scripts/) · [回归测试](tools/)

<details>
<summary>示例影像来源与说明</summary>

| 画面 | 公开影像 |
| :--- | :--- |
| 卷帘与鹰眼 | [勒拿河三角洲](https://science.nasa.gov/resource/lena-delta-russia/) · Landsat 7，NASA / USGS。演示同一幅合成影像的不同显示方式，并非融合前后对比。 |
| 双视图与遥感 AI | [火山湖，2000 年夏季](https://science.nasa.gov/earth/earth-observatory/crater-lake-national-park-5183/) · NASA Earth Observatory / Jesse Allen；[火山湖，2023 年春季](https://science.nasa.gov/earth/earth-observatory/a-clear-view-of-crater-lake-151161/) · NASA Earth Observatory / Allison Nussbaum，USGS Landsat。AI 示例使用夏季影像局部。 |
| 多边形裁剪 | [育空河三角洲](https://science.nasa.gov/earth/earth-observatory/yukon-kuskokwim-in-colorful-transition-148464/) · NASA Earth Observatory / Joshua Stevens，USGS Landsat。 |

双视图中的同名点和裁剪边界用于展示桌面操作，不是测绘成果。问答示例在演示环境中分块读取原有权重，模型输出仅代表本次输入。

</details>
