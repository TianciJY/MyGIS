using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Controls;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;

static class Program
{
    static T Ui<T>(LocalAiPane pane,string name) where T: FrameworkElement=>(T)pane.FindName(name);
    static LocalAiPane Active(GeoVision.MainWindow w)=>(LocalAiPane)((ContentControl)w.FindName("AiHost")).Content!;
    static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Check(bool value,string msg){if(!value)throw new Exception(msg);Console.WriteLine("PASS "+msg);}
    static void Until(Func<bool> predicate,int seconds=180){
        var sw=Stopwatch.StartNew();
        while(!predicate()){
            if(sw.Elapsed.TotalSeconds>seconds)throw new TimeoutException("UI operation timed out");
            var frame=new DispatcherFrame(); var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(50)};
            timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
        }
    }
    static IEnumerable<T> Children<T>(DependencyObject root) where T:DependencyObject{
        foreach(var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()){
            if(child is T typed)yield return typed;
            foreach(var nested in Children<T>(child))yield return nested;
        }
    }
    [STAThread]
    static int Main(string[] args){
        try{
            GdalBase.ConfigureAll();
            if(args is ["--scope"]) {ScopeTests.Run();return 0;}
            var app=new GeoVision.App();app.InitializeComponent();app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var temp=Directory.CreateTempSubdirectory("GeoVision-AI-test-").FullName;
            if(args is ["--toolbar"]){
                var w=new GeoVision.MainWindow{WindowStartupLocation=WindowStartupLocation.Manual,Left=-18000,Top=-18000,ShowInTaskbar=false,ShowActivated=false};
                w.Width=w.MinWidth;w.Show();w.UpdateLayout();
                var work=(Grid)w.FindName("MapWorkspace");var dock=(Border)w.FindName("AiDock");
                var initial=work.ActualWidth;
                Check(dock.Visibility==Visibility.Collapsed,"AI dock initially hidden");
                var last=(FrameworkElement)w.FindName("RasterSwipeBtn");
                foreach(var (name,model) in new[]{("AiQuestionBtn","RS-OPSD"),("AiSegmentBtn","GRASP")}){
                    var b=(Button)w.FindName(name);
                    var left=b.TranslatePoint(new Point(),w);
                    var prev=last.TranslatePoint(new Point(),w);
                    Check(b.IsVisible && b.IsEnabled && left.X>=prev.X+last.ActualWidth && Math.Abs(left.Y-prev.Y)<1 &&
                          left.X+b.ActualWidth<=w.ActualWidth,"toolbar button visible and aligned at minimum window width: "+name);
                    Click(b);
                    w.UpdateLayout();
                    var pane=Active(w);
                    if(name=="AiSegmentBtn"){
                        Check(Ui<TextBlock>(pane,"Intro").Text=="描述一个目标，模型会定位目标并生成分割对照叠加图。","concise segmentation intro");
                        Check(Children<TextBlock>(Ui<StackPanel>(pane,"BasisPanel")).Any(t=>t.Text=="分割依据"),"short evidence heading");
                    }else{
                        Check(Ui<TextBlock>(pane,"ModelLabel").Text=="RS-OPSD 8B  ·  本地推理","short VQA model label");
                        Check(Ui<TextBlock>(pane,"Intro").Visibility==Visibility.Collapsed,"VQA intro takes no layout space");
                    }
                    var example=new GeoVision.Services.LocalAiInputPlan(1919,1509,1024,805,[3,2,1],null,"sample.tif");
                    Check(example.InputDimensions=="1919 × 1509","summary shows only the native dimensions");
                    var prompt=Ui<TextBox>(pane,"Prompt");
                    Check(prompt.Text=="","prompt starts blank: "+model);
                    Click(Ui<Button>(pane,"RunButton"));
                    Check(Ui<TextBlock>(pane,"Status").Text.Contains("请先输入"),"empty prompt does not start inference");
                    prompt.Text="草稿";Click(b);
                    Check(prompt.Text=="草稿","clicking already active tool retains current typing");
                    Check(Ui<TextBlock>(pane,"ModelLabel").Text.Contains(model) && app.Windows.Count==1,"toolbar opens correct embedded pane: "+model);
                    Check(dock.IsVisible && dock.ActualWidth>=280 && dock.TranslatePoint(new Point(),w).X>work.TranslatePoint(new Point(),w).X+work.ActualWidth-1 &&
                          work.ColumnDefinitions[2].ActualWidth>=360,"pane docks beside usable map at minimum width");
                    Click(Ui<Button>(pane,"HideButton"));w.UpdateLayout();
                    Check(!dock.IsVisible && Math.Abs(work.ActualWidth-initial)<1,"hiding restores all map workspace width");
                    Click(b);
                    Check(prompt.Text=="","reopening clears the previous prompt: "+model);
                    prompt.Text="另一个草稿";
                    Click((Button)w.FindName(name=="AiQuestionBtn"?"AiSegmentBtn":"AiQuestionBtn"));
                    Click(b);
                    Check(prompt.Text=="","switching away and back clears the prompt: "+model);
                    Click(Ui<Button>(pane,"HideButton"));
                    last=b;
                }
                var group=(FrameworkElement)((FrameworkElement)last.Parent).Parent;
                var strip=(FrameworkElement)group.Parent;
                var bmp=new RenderTargetBitmap((int)Math.Ceiling(strip.ActualWidth),(int)Math.Ceiling(strip.ActualHeight),96,96,PixelFormats.Pbgra32);
                var v=new DrawingVisual(); using(var dc=v.RenderOpen()){
                    var rect=new Rect(0,0,strip.ActualWidth,strip.ActualHeight);
                    dc.DrawRectangle(((Border)strip.Parent).Background,null,rect);dc.DrawRectangle(new VisualBrush(strip),null,rect);
                }
                bmp.Render(v); var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));
                string path=Path.Combine(temp,"toolbar.png");using(var f=File.Create(path))enc.Save(f);
                Console.WriteLine("Toolbar: "+path);w.Close();return 0;
            }
            string image=Path.Combine(temp,"沙丘 样图.tif");
            using(var original=Gdal.Open(args[0],Access.GA_ReadOnly))
            using(var drv=Gdal.GetDriverByName("GTiff"))
            using(var sample=drv.CreateCopy(image,original,0,[],null,null)){
                sample.SetGeoTransform([500000,1,0,2500000,0,-1]);
                using var sr=new OSGeo.OSR.SpatialReference("");sr.ImportFromEPSG(32650);sr.ExportToWkt(out var wkt,[]);sample.SetProjection(wkt);
                sample.BuildOverviews("NEAREST",[2,4]);
            }
            string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image)));
            string tif=Path.Combine(temp,"多波段.tif");
            using(var drv=Gdal.GetDriverByName("GTiff"))using(var ds=drv.Create(tif,3072,512,4,DataType.GDT_UInt16,["TILED=YES"])){
                for(int i=1;i<=4;i++){using var b=ds.GetRasterBand(i);b.Fill(i*100,0);}
            }
            var main=new GeoVision.MainWindow{WindowStartupLocation=WindowStartupLocation.Manual,Left=-18000,Top=-18000,ShowInTaskbar=false,ShowActivated=false};main.Show();
            var menu=Children<MenuItem>(main).Single(i=>Equals(i.Header,"分析"));
            var load=typeof(GeoVision.MainWindow).GetMethod("LoadFilesAsync",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
            load.Invoke(main,new object[]{new[]{image}});
            Until(()=>((ListBox)main.FindName("LayerListBox")).Items.Count>0 && !((FrameworkElement)main.FindName("ProgressPanel")).IsVisible);
            int beforeWindowCount=app.Windows.Count;
            foreach(bool segment in new[]{false,true}){
                var entry=menu.Items.OfType<MenuItem>().Single(i=>i.Header.ToString()!.Contains(segment?"GRASP":"RS-OPSD"));
                entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));main.UpdateLayout();
                var d=Active(main);
                        Check(Window.GetWindow(d)==main && app.Windows.Count==beforeWindowCount,"analysis menu opens dock in main window: "+entry.Header);
                        var path=Ui<ComboBox>(d,"PathBox");var bands=Ui<TextBox>(d,"Bands");var run=Ui<Button>(d,"RunButton");var status=Ui<TextBlock>(d,"Status");
                        Check(path.Items.Contains(image) && path.Text==image,"loaded image offered and preselected");
                        var previewBox=Ui<Border>(d,"PreviewBox");var previewButton=Ui<Button>(d,"PreviewButton");
                        var info=Ui<TextBlock>(d,"Info");
                        Until(()=>info.Text.Contains("256 × 256"));
                        Check(info.Text=="模型输入：256 × 256" && previewBox.Visibility==Visibility.Collapsed &&
                              Ui<Image>(d,"InputImage").Source==null,"accurate metadata-only summary, no idle thumbnail: "+info.Text);
                        if(!segment){
                            path.Text=tif; bands.Text="9,2,1";Click(Ui<Button>(d,"PreviewButton"));Until(()=>run.IsEnabled);
                            Check(status.Text.Contains("本影像有 4 个波段"),"invalid bands reported");
                            bands.Text="3,2,1";Click(Ui<Button>(d,"PreviewButton"));Until(()=>run.IsEnabled);
                            Check(Ui<Image>(d,"InputImage").Source is BitmapSource {PixelWidth:1024},"16-bit raster read into bounded overview");
                            Check(previewBox.IsVisible && info.Text=="模型输入：3072 × 512","summary uses input dimensions, not preview dimensions");
                            Click(previewButton);Check(!previewBox.IsVisible,"input preview collapses");
                            bands.Clear();
                            ((ListBox)main.FindName("LayerListBox")).SelectedIndex=0;
                            Click(Ui<Button>(d,"UseSelectedButton"));Check(path.Text==image,"use selected map layer restores its path");
                        }
                        path.Text=image;Ui<TextBox>(d,"Prompt").Text=segment?"the sandy desert area":"请用一句中文描述图中的主要地物。";
                        var aiScopeMode=Ui<ComboBox>(d,"ScopeMode");var aiGpu=(GpuRasterMapControl)main.FindName("GpuRasterMap");
                        var scopeCanvas=(Canvas)main.FindName("AiScopeCanvas");
                        var outline=(System.Windows.Shapes.Polygon)main.FindName("AiScopeOutline");
                        double res=128/Math.Max(scopeCanvas.ActualWidth,scopeCanvas.ActualHeight);
                        aiGpu.SetViewport(500128,2499872,res);
                        bool HasScopeSummary()=>System.Text.RegularExpressions.Regex.IsMatch(info.Text,@"^模型输入：\d+ × \d+$") && info.Text!="模型输入：256 × 256";
                        aiScopeMode.SelectedIndex=1;
                        Until(HasScopeSummary);
                        Click(previewButton);Until(()=>run.IsEnabled);
                        var scopedImage=(BitmapSource)Ui<Image>(d,"InputImage").Source;
                        Check(scopedImage.PixelWidth<=130 && scopedImage.PixelHeight<=130 && outline.IsVisible,"preview reads a native subwindow with a visible boundary");
                        Click(previewButton);
                        string lockedInfo=info.Text;double outlineX=outline.Points[0].X;
                        var lockedWindow=GeoVision.Services.LocalAiService.Inspect(image,bands.Text,default,d.LockedScope).Window!;
                        aiGpu.SetViewport(510128,2499872,res);
                        Check(info.Text==lockedInfo && Math.Abs(outline.Points[0].X-outlineX)>1,"pan moves screen outline but not the analysis window");
                        Click(Ui<Button>(d,"RefreshScopeButton"));Until(()=>info.Text.Contains("没有重叠"));
                        Click(run);Until(()=>run.IsEnabled);
                        Check(status.Text.Contains("没有重叠"),"non-overlap rejected without whole-image fallback");
                        aiGpu.SetViewport(500144,2499860,res);
                        Click(Ui<Button>(d,"RefreshScopeButton"));Until(HasScopeSummary);
                        var updatedWindow=GeoVision.Services.LocalAiService.Inspect(image,bands.Text,default,d.LockedScope).Window!;
                        Check(updatedWindow.X!=lockedWindow.X && updatedWindow.Y!=lockedWindow.Y,"explicit update changes native offsets even when compact text is identical");
                        aiScopeMode.SelectedIndex=0;Until(()=>info.Text=="模型输入：256 × 256");
                        Check(!outline.IsVisible,"whole-scene mode clears the outline");
                        aiScopeMode.SelectedIndex=1;Until(HasScopeSummary);
                        if(!segment){
                            Click(run);Until(()=>status.Text.Contains("正在加载本地模型") || run.IsEnabled);
                            var gpu=(GpuRasterMapControl)main.FindName("GpuRasterMap");double x=gpu.CenterX;
                            gpu.SetViewport(x+5,gpu.CenterY,gpu.Resolution*.9);
                            Check(main.IsEnabled && gpu.IsEnabled && Math.Abs(gpu.CenterX-x-5)<1e-6,"map stays navigable during inference");
                            Click((Button)main.FindName("AiSegmentBtn"));Click(Ui<Button>(Active(main),"RunButton"));
                            Check(Ui<TextBlock>(Active(main),"Status").Text.Contains("取消任务"),"second task cannot start while original is running");
                            Click(Ui<Button>(Active(main),"HideButton"));Click((Button)main.FindName("AiQuestionBtn"));
                            Check(Active(main)==d && !run.IsEnabled && Ui<Button>(d,"CancelButton").IsEnabled,"running pane restored after switch and hide");
                            Check(Ui<TextBox>(d,"Prompt").Text=="","reopening a running tool clears only its editor");
                            Click(Ui<Button>(d,"CancelButton"));Until(()=>run.IsEnabled);
                            Check(status.Text.Contains("已取消"),"cancel stops worker and restores controls");
                            Ui<TextBox>(d,"Prompt").Text="请用一句中文描述图中的主要地物。";
                        }
                        Click(run);Until(()=>run.IsEnabled,360);
                        Check(status.Text.StartsWith("推理完成"),"model finished via dialog: "+status.Text);
                        Check(!previewBox.IsVisible,"running model does not expand input preview");
                        var originalResult=segment ? (object)Ui<Image>(d,"Overlay").Source : Ui<TextBox>(d,"Answer").Text;
                        Click(previewButton);Until(()=>run.IsEnabled);main.UpdateLayout();
                        Check(previewBox.IsVisible && ((BitmapSource)Ui<Image>(d,"InputImage").Source).PixelWidth==scopedImage.PixelWidth,"reopened preview uses the inference window");
                        Click(previewButton);
                        Check(!previewBox.IsVisible && Equals(originalResult, segment?(object)Ui<Image>(d,"Overlay").Source:Ui<TextBox>(d,"Answer").Text),
                              "reviewing model input does not clear or regenerate its output");
                        if(segment){
                            var picture=(BitmapSource)Ui<Image>(d,"Overlay").Source;
                            Check(picture.PixelWidth>0 && Ui<Button>(d,"SaveButton").IsEnabled,"overlay displayed and save available");
                            var basis=Ui<TextBox>(d,"BasisText").Text;
                            Check(Ui<StackPanel>(d,"BasisPanel").Visibility==Visibility.Visible && basis.Length>0 &&
                                basis!="本次 GRASP 未返回定位说明。" && !basis.Contains("未能翻译") && !basis.Contains("RGB 中位数") &&
                                basis.Any(c=>c>='\u4e00' && c<='\u9fff'),"fixture displays the Chinese localization note, not fallback statistics");
                            File.WriteAllText(Path.Combine(temp,"GUI-GRASP-basis.txt"),basis);
                            Console.WriteLine("Localization note length: "+basis.Length);
                            var zoom=Ui<Button>(d,"ZoomResultButton");var scroll=Ui<ScrollViewer>(d,"OverlayScroll");
                            Click(zoom);main.UpdateLayout();Check(scroll.ScrollableWidth>0 && Ui<Image>(d,"Overlay").Width==picture.PixelWidth,"segmentation result zooms and scrolls in pane");
                            Click(zoom);main.UpdateLayout();Check(double.IsNaN(Ui<Image>(d,"Overlay").Width) && scroll.HorizontalScrollBarVisibility==ScrollBarVisibility.Disabled,"segmentation result returns to fit width");
                            var enc=new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(picture));using var f=File.Create(Path.Combine(temp,"GUI-GRASP.png"));enc.Save(f);
                        }else{
                            Check(Ui<StackPanel>(d,"BasisPanel").Visibility==Visibility.Collapsed,"no segmentation evidence panel in VQA");
                            var answer=Ui<TextBox>(d,"Answer").Text;Check(answer.Length>0,"answer displayed: "+answer);
                            File.WriteAllText(Path.Combine(temp,"GUI-RS-OPSD.txt"),answer);
                        }
                        Click(Ui<Button>(d,"HideButton"));Click((Button)main.FindName(segment?"AiSegmentBtn":"AiQuestionBtn"));main.UpdateLayout();
                        Check(Active(main)==d && (segment ? Ui<Image>(d,"Overlay").Source!=null : Ui<TextBox>(d,"Answer").Text.Length>0),"result survives hiding and reopening");
                        Check(Ui<TextBox>(d,"Prompt").Text=="","finished result preserved with blank prompt");
                        if(segment) Check(Ui<TextBox>(d,"BasisText").Text==File.ReadAllText(Path.Combine(temp,"GUI-GRASP-basis.txt")),
                            "matching evidence survives hiding and reopening");
                        var board=(Grid)main.FindName("WorkspaceDock");
                        var bitmap=new RenderTargetBitmap((int)board.ActualWidth,(int)board.ActualHeight,96,96,PixelFormats.Pbgra32);
                        var visual=new DrawingVisual();using(var dc=visual.RenderOpen())dc.DrawRectangle(new VisualBrush(board),null,new Rect(0,0,board.ActualWidth,board.ActualHeight));
                        bitmap.Render(visual);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using(var f=File.Create(Path.Combine(temp,segment?"dock-segment.png":"dock-answer.png")))png.Save(f);
                        if(segment){
                            aiScopeMode.SelectedIndex=0;
                            Check(Ui<StackPanel>(d,"BasisPanel").Visibility==Visibility.Collapsed && Ui<TextBox>(d,"BasisText").Text.Length==0,
                                "changing analysis scope clears old evidence");
                        }
            }
            Check(hash==Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image))),"source image unchanged");
            typeof(GeoVision.MainWindow).GetMethod("ClearAllLayers",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(main,null);
            Click((Button)main.FindName("AiQuestionBtn"));var shutdownPane=Active(main);Ui<ComboBox>(shutdownPane,"PathBox").Text=image;
            Ui<TextBox>(shutdownPane,"Prompt").Text="描述影像";
            Click(Ui<Button>(shutdownPane,"RunButton"));Until(()=>Ui<TextBlock>(shutdownPane,"Status").Text.Contains("正在加载本地模型"));
            main.Close();Until(()=>!main.IsVisible);
            Check(!main.IsVisible && Ui<TextBlock>(shutdownPane,"Status").Text=="已取消。","main window closes only after worker cancellation");
            Console.WriteLine("Fixtures: "+temp);return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
