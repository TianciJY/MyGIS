using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OSGeo.GDAL;

namespace GeoVision.Services;

internal sealed record LocalAiPreview(BitmapSource Image, LocalAiInputPlan Plan);
internal sealed record LocalAiInputPlan(int Width,int Height,int PreviewWidth,int PreviewHeight,int[] Bands,AiPixelWindow? Window,string SourcePath)
{
    public string InputDimensions => $"{Width} × {Height}";
}
internal sealed record LocalAiResult(string Answer, byte[]? Overlay, bool ContextLimitReached=false, string? Basis=null);

internal static class LocalAiService
{
    // Only the optional UI preview has a long-side cap. Inference gets the source path.
    private static Dataset OpenRaster(string path,AiViewScope? scope)
    {
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(true){
            if (!File.Exists(path)) throw new FileNotFoundException("找不到所选栅格或它引用的原始影像。", path);
            path=Path.GetFullPath(path);
            if(!seen.Add(path))throw new IOException("栅格显示副本循环引用。");
            var ds=Gdal.Open(path,Access.GA_ReadOnly) ?? throw new IOException("无法打开所选影像。");
            try{
                if(scope==null || !path.EndsWith(".vrt",StringComparison.OrdinalIgnoreCase) ||
                   ds.GetMetadataItem("GEOVISION_DISPLAY_VRT","")!="YES")return ds;
                path=ds.GetMetadataItem("GEOVISION_SOURCE_PATH","") ?? throw new IOException("显示副本缺少原图路径。");
            }catch{ds.Dispose();throw;}
            ds.Dispose();
        }
    }

    internal static LocalAiInputPlan Inspect(string path,string bandText,CancellationToken token,AiViewScope? scope=null)
    {
        token.ThrowIfCancellationRequested();
        using var ds=OpenRaster(path,scope);
        return Plan(ds,bandText,token,scope);
    }

    private static LocalAiInputPlan Plan(Dataset ds, string bandText, CancellationToken token,AiViewScope? scope)
    {
        int w = ds.RasterXSize, h = ds.RasterYSize, count = ds.RasterCount;
        if (w < 1 || h < 1 || count < 1) throw new InvalidDataException("栅格尺寸或波段数无效。");
        int[] indexes;
        if (string.IsNullOrWhiteSpace(bandText))
        {
            var colors = new Dictionary<ColorInterp, int>();
            for (var i = 1; i <= count; i++)
            {
                token.ThrowIfCancellationRequested();
                using var b = ds.GetRasterBand(i);
                colors.TryAdd(b.GetRasterColorInterpretation(), i);
            }
            indexes = colors.TryGetValue(ColorInterp.GCI_RedBand, out int r) &&
                colors.TryGetValue(ColorInterp.GCI_GreenBand, out int g) && colors.TryGetValue(ColorInterp.GCI_BlueBand, out int bIndex)
                ? [r, g, bIndex] : count >= 4 ? [3,2,1] : count == 3 ? [1,2,3] : [1];
        }
        else
        {
            var parts = bandText.Split([',','，',' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            indexes = parts.Select(s => int.TryParse(s, out int i) ? i : 0).ToArray();
            if (indexes.Length is not (1 or 3) || indexes.Any(i => i < 1 || i > count))
                throw new ArgumentException($"本影像有 {count} 个波段：请填一个灰度波段或三个 RGB 波段，例如 3,2,1。");
        }
        var window=scope?.Intersect(ds,token);
        if(window!=null){w=window.Width;h=window.Height;}
        double scale = Math.Min(1, 1024.0 / Math.Max(w, h));
        int pw = Math.Max(1, (int)Math.Round(w * scale)), ph = Math.Max(1, (int)Math.Round(h * scale));
        return new(w,h,pw,ph,indexes,window,ds.GetDescription());
    }

    internal static LocalAiPreview Prepare(string path, string bandText, CancellationToken token,AiViewScope? scope=null)
    {
        token.ThrowIfCancellationRequested();
        using var ds=OpenRaster(path,scope);
        var plan=Plan(ds,bandText,token,scope);
        var (w,h,pw,ph,indexes,window,_)=plan;
        int x0=window?.X??0,y0=window?.Y??0;
        int size = pw * ph;
        var rgb = new byte[size * 3];
        var invalid = new bool[size];
        window?.MaskOutside(invalid,pw,ph);
        for (int c = 0; c < indexes.Length; c++)
        {
            token.ThrowIfCancellationRequested();
            using var b = ds.GetRasterBand(indexes[c]);
            var values = new float[size];
            if (b.ReadRaster(x0, y0, w, h, values, pw, ph, 0, 0) != CPLErr.CE_None) throw new IOException("读取预览像元失败。");
            if (b.GetMaskFlags() != 1)
            {
                using var mask = b.GetMaskBand();
                var keep = new byte[size];
                if (mask.ReadRaster(x0,y0,w,h,keep,pw,ph,0,0) != CPLErr.CE_None) throw new IOException("无法读取有效像元掩膜。");
                for (int n=0; n<size; n++) invalid[n] |= keep[n] == 0;
            }
            using var palette = b.GetRasterColorTable();
            if (indexes.Length == 1 && palette != null && palette.GetCount() > 0)
            {
                var table = Enumerable.Range(0,palette.GetCount()).Select(i => {
                    using var entry = palette.GetColorEntry(i);
                    return ((byte)entry.c1,(byte)entry.c2,(byte)entry.c3);
                }).ToArray();
                for(int n=0;n<size;n++){
                    var key=(int)values[n];
                    if(key<0 || key>=table.Length){invalid[n]=true; continue;}
                    (rgb[3*n],rgb[3*n+1],rgb[3*n+2])=table[key];
                }
                continue;
            }
            float lo=0, hi=255;
            if (b.DataType != DataType.GDT_Byte)
            {
                var sample = values.Where((v,n) => !invalid[n] && float.IsFinite(v)).Order().ToArray();
                if (sample.Length == 0) throw new InvalidDataException("该显示波段未采到有效像元。");
                lo=sample[(int)((sample.Length-1)*.02)]; hi=sample[(int)((sample.Length-1)*.98)];
                if (hi<=lo){lo=sample[0];hi=sample[^1];}
            }
            for(int n=0;n<size;n++){
                float v=values[n]; invalid[n] |= !float.IsFinite(v);
                byte display=hi>lo ? (byte)Math.Clamp((v-lo)*255.0/(hi-lo),0,255) : (byte)127;
                if(indexes.Length==1) rgb[3*n]=rgb[3*n+1]=rgb[3*n+2]=display;
                else rgb[3*n+c]=display;
            }
        }
        if(invalid.All(x=>x)) throw new InvalidDataException("此概览没有有效像元，请先裁剪到有效区域。");
        for(int n=0;n<size;n++) if(invalid[n]) rgb[3*n]=rgb[3*n+1]=rgb[3*n+2]=0;
        token.ThrowIfCancellationRequested();
        var bitmap=BitmapSource.Create(pw,ph,96,96,PixelFormats.Rgb24,null,rgb,pw*3);
        bitmap.Freeze();
        return new(bitmap,plan);
    }

    private static string FindRuntime(bool segment)
    {
        string model=segment ? "grasp" : "rs-opsd";
        for(var d=new DirectoryInfo(AppContext.BaseDirectory);d!=null;d=d.Parent){
            var path=Path.Combine(d.FullName,"optional",model);
            if(File.Exists(Path.Combine(path,"venv","Scripts","python.exe"))) return path;
        }
        throw new DirectoryNotFoundException($"没有找到 optional\\{model} 本地推理环境；请先完成模型安装。");
    }

    internal static async Task<LocalAiResult> RunAsync(bool segment, LocalAiInputPlan plan, string prompt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(string.IsNullOrWhiteSpace(prompt) || prompt.Length>2000) throw new ArgumentException("请输入 1–2000 字的描述。");
        string root=FindRuntime(segment);
        string script=Path.Combine(AppContext.BaseDirectory,"Scripts",segment?"grasp_segment.py":"rs_opsd_ask.py");
        if(!File.Exists(script)) throw new FileNotFoundException("模型启动脚本不存在。",script);
        var temp=Directory.CreateTempSubdirectory("GeoVision-AI-");
        string output=Path.Combine(temp.FullName,segment?"result.png":"answer.json");
        try {
            var start=new ProcessStartInfo(Path.Combine(root,"venv","Scripts","python.exe")){
                WorkingDirectory=temp.FullName,UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,
                StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8
            };
            start.Environment["HF_HUB_OFFLINE"]="1";
            start.Environment["HF_HOME"]=Path.Combine(root,"cache");
            foreach(var arg in new[]{"-B","-u","-X","utf8",script,"--image",plan.SourcePath,"--bands",string.Join(",",plan.Bands)}) start.ArgumentList.Add(arg);
            if(plan.Window!=null){
                string spec=Path.Combine(temp.FullName,"view-window.json");
                await File.WriteAllTextAsync(spec,JsonSerializer.Serialize(plan.Window),token).ConfigureAwait(false);
                start.ArgumentList.Add("--view-window");start.ArgumentList.Add(spec);
            }
            string basisFile=Path.Combine(temp.FullName,"basis.json");
            foreach(var arg in segment ? new[]{"--text",prompt,"--output",output,"--basis-json",basisFile,"--basis-zh"}
                : new[]{"--model",Path.Combine(root,"model"),"--question",prompt,"--result-json",output}) start.ArgumentList.Add(arg);
            using var p=new Process{StartInfo=start};
            var stderr=new ProcessOutputBuffer();
            p.ErrorDataReceived+=(_,e)=>stderr.AppendLine(e.Data);
            token.ThrowIfCancellationRequested();
            if(!p.Start()) throw new IOException("无法启动本地模型。");
            using var reg=token.Register(()=>{try{if(!p.HasExited)p.Kill(true);}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}});
            p.BeginOutputReadLine();p.BeginErrorReadLine();
            await p.WaitForExitAsync().ConfigureAwait(false); p.WaitForExit();
            token.ThrowIfCancellationRequested();
            if(p.ExitCode!=0){
                var error=stderr.ToString().Trim();
                if(error.Contains("CUDA out of memory",StringComparison.OrdinalIgnoreCase)) throw new IOException("推理时显存不足。请先裁剪目标区域，或关闭其他 GPU 任务再试。");
                var last=error.Split('\n',StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
                throw new IOException($"本地模型退出（0x{p.ExitCode:X8}）。{last}");
            }
            if(segment){
                using var report=JsonDocument.Parse(await File.ReadAllTextAsync(basisFile,token).ConfigureAwait(false));
                if(report.RootElement.GetProperty("source").GetString()!="grasp_localization")
                    throw new InvalidDataException("定位说明来源不匹配。");
                string? zh=report.RootElement.GetProperty("basis_zh").GetString();
                var basis=report.RootElement.GetProperty("translation_status").GetString() switch {
                    "missing" => "本次 GRASP 未返回定位说明。",
                    "translated" or "original_zh" when !string.IsNullOrWhiteSpace(zh) => zh,
                    _ => "分割图已生成，但本次定位说明未能翻译为中文。"
                };
                return new("",await File.ReadAllBytesAsync(output,token).ConfigureAwait(false),Basis:basis);
            }
            // Answers are data, not diagnostic logs: do not truncate them to the log buffer size.
            await using var file=File.OpenRead(output);
            using var json=await JsonDocument.ParseAsync(file,cancellationToken:token).ConfigureAwait(false);
            var answer=json.RootElement.GetProperty("answer").GetString();
            if(string.IsNullOrWhiteSpace(answer))throw new InvalidDataException("没有收到模型答案。");
            return new(answer,null,json.RootElement.GetProperty("finish_reason").GetString()=="context_limit");
        } finally {
            // Cancellation can leave the GRASP worker's private staging folder behind.
            // This directory is freshly allocated above; never clean a user-selected path.
            string parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if(string.Equals(temp.Parent?.FullName,parent,StringComparison.OrdinalIgnoreCase) &&
               temp.Name.StartsWith("GeoVision-AI-",StringComparison.Ordinal)) {
                try { temp.Delete(true); } catch(IOException){} catch(UnauthorizedAccessException){}
            }
        }
    }
}
