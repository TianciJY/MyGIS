using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Controls;
using GeoVision.Dialogs;
using GeoVision.Helpers;
using GeoVision.Models;
using GeoVision.Services;
using Mapsui;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    static int checks;
    static void Check(bool value,string label){if(!value)throw new Exception(label);checks++;Console.WriteLine("PASS "+label);}
    static MethodInfo Method(string name)=>typeof(GeoVision.MainWindow).GetMethod(name,BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static)!;
    static object? Call(GeoVision.MainWindow window,string name,params object?[] args)=>Method(name).Invoke(window,args);
    static T Field<T>(GeoVision.MainWindow window,string name)=>(T)typeof(GeoVision.MainWindow).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
    static void Pump(int milliseconds=25)
    {var frame=new DispatcherFrame();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(milliseconds)};timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);}
    static T Await<T>(Task<T> task){while(!task.IsCompleted)Pump();return task.GetAwaiter().GetResult();}
    static void Await(Task task){while(!task.IsCompleted)Pump();task.GetAwaiter().GetResult();}
    static string Hash(string p)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
    static void CreateRaster(string path)
    {
        using var d=Gdal.GetDriverByName("GTiff");using var ds=d.Create(path,1025,1031,1,DataType.GDT_UInt16,["TILED=YES","COMPRESS=LZW"]);
        using var sr=new SpatialReference("");sr.ImportFromEPSG(3857);sr.ExportToWkt(out var wkt,[]);ds.SetProjection(wkt);ds.SetGeoTransform([10000,1,0,20000,0,-1]);
        using var band=ds.GetRasterBand(1);short[] data=new short[1025*1031];
        for(int y=0;y<1031;y++)for(int x=0;x<1025;x++)data[y*1025+x]=(short)(100+(x+y)%1000);
        band.WriteRaster(0,0,1025,1031,data,1025,1031,0,0);ds.BuildOverviews("NEAREST",[2,4,8]);
    }
    static void Save(FrameworkElement visual,string path)
    {
        var drawing=new DrawingVisual();using(var dc=drawing.RenderOpen())dc.DrawRectangle(new VisualBrush(visual),null,new Rect(0,0,visual.ActualWidth,visual.ActualHeight));
        var bitmap=new RenderTargetBitmap((int)visual.ActualWidth,(int)visual.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(drawing);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(path);encoder.Save(file);
    }
    [STAThread]
    static int Main()
    {
        GeoVision.MainWindow? window=null;
        try
        {
            var draft=new PolygonClipDraft();
            Check(!draft.TryBuild(out _,out _),"empty polygon rejected");
            draft.Add(new MPoint(0,0));draft.Add(new MPoint(4,0));draft.Add(new MPoint(4,4));draft.Add(new MPoint(2,2));draft.Add(new MPoint(0,4));
            Check(draft.TryBuild(out var concave,out _)&&Math.Abs(concave!.Area-12)<1e-9,"concave arbitrary polygon accepted");
            using(var payload=JsonDocument.Parse(draft.BuildCutline("EPSG:3857")))
            {var ring=payload.RootElement.GetProperty("geometries")[0].GetProperty("coordinates")[0];Check(ring.GetArrayLength()==6&&ring[0].GetRawText()==ring[5].GetRawText(),"cutline ring closes exactly once");}
            draft.Clear();foreach(var p in new[]{new MPoint(0,0),new MPoint(4,4),new MPoint(0,4),new MPoint(4,0)})draft.Add(p);
            Check(!draft.TryBuild(out _,out _),"self-intersection rejected");
            draft.Clear();foreach(int x in new[]{0,1,2})draft.Add(new MPoint(x,0));Check(!draft.TryBuild(out _,out _),"collinear vertices rejected");
            Check(!draft.Add(new MPoint(double.NaN,2)),"nonfinite vertex rejected");draft.Undo();Check(draft.Vertices.Count==2,"undo removes only the last vertex");
            GdalBase.ConfigureAll();Gdal.SetCacheMax(64*1024*1024);
            var app=new GeoVision.App();app.InitializeComponent();app.ShutdownMode=ShutdownMode.OnExplicitShutdown;SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionPolygonClip-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string source=Path.Combine(root,"input.tif"),output=Path.Combine(root,"polygon.tif");CreateRaster(source);string before=Hash(source);
            var picker=new RasterClipDialog([new RasterLayerInfo("input",source,1)],[]);
            var mode=(ComboBox)picker.FindName("ModeCombo");mode.SelectedIndex=2;
            Check(((ComboBoxItem)mode.SelectedItem).Tag.ToString()=="Polygon","new polygon option appears alongside rectangle");
            Check(((Button)picker.FindName("RunClipButton")).Content.ToString()=="开始绘制","polygon mode explains drawing before processing");
            picker.Close();
            window=new GeoVision.MainWindow{WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000,Width=1250,Height=830,ShowActivated=false,ShowInTaskbar=false,WindowState=WindowState.Normal};window.Show();Pump(200);
            var layer=Await(DataLoader.LoadAsync(source))!;Call(window,"AddLayerToRenderer",layer);Call(window,"AddLayerItem",layer);
            typeof(GeoVision.MainWindow).GetField("_mapCrs",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,"EPSG:3857");
            var map=(Mapsui.UI.Wpf.MapControl)window.FindName("MapControl");map.Map.CRS="EPSG:3857";
            var gpu=(GpuRasterMapControl)window.FindName("GpuRasterMap");gpu.ZoomToExtent(layer.Extent!);Pump(500);
            var request=new RasterClipRequest(source,output,RasterClipMode.Polygon,null,false);
            var canvas=(Canvas)window.FindName("PolygonClipCanvas");var confirm=(Button)window.FindName("PolygonConfirmButton");
            MPoint[] vertices=[new(10050,19900),new(10900,19900),new(10900,19500),new(10400,19700),new(10050,19100)];
            Call(window,"BeginPolygonClip",request);
            Check(canvas.Visibility==Visibility.Visible&&!confirm.IsEnabled,"drawing starts without creating output");
            Check((bool)Call(window,"IsPolygonUi",window.FindName("PolygonClipStatus"))!,"floating instructions do not create accidental vertices");
            Call(window,"FinishPolygonClip");Check(!confirm.IsEnabled,"incomplete boundary cannot be confirmed");
            foreach(var p in vertices)Call(window,"AddPolygonVertex",Call(window,"PolygonWorldToScreen",p));
            var state=Field<PolygonClipDraft>(window,"_polygonDraft");
            Check(state.Vertices.Count==5,"click locations become five map-coordinate vertices");
            Check(!File.Exists(output),"drawing alone never writes an image");
            var saved=state.Vertices.Select(p=>(p.X,p.Y)).ToArray();
            gpu.SetViewport(gpu.CenterX+20,gpu.CenterY-30,gpu.Resolution*.8);Pump(80);
            Check(saved.SequenceEqual(state.Vertices.Select(p=>(p.X,p.Y))),"pan/zoom does not move stored geometry");
            var display=(System.Windows.Shapes.Polygon)window.FindName("PolygonClipShape");
            var first=(Point)Call(window,"PolygonWorldToScreen",state.Vertices[0])!;
            Check((display.Points[0]-first).Length<1e-8,"preview follows current viewport");
            Call(window,"FinishPolygonClip");Check(confirm.IsEnabled,"closed valid polygon enables confirmation");
            var handles=(Canvas)window.FindName("PolygonClipVertices");var thumb=(Thumb)handles.Children[0];
            Call(window,"OnPolygonVertexDragged",thumb,new DragDeltaEventArgs(5,3));
            Check(ReferenceEquals(thumb,handles.Children[0])&&state.Vertices[0].X!=saved[0].X,"vertex adjustment retains drag handle and updates map position");
            state.Move(0,vertices[2]);Call(window,"RenderPolygonClip");
            Check(!confirm.IsEnabled,"invalid vertex edit disables confirmation");
            state.Move(0,vertices[0]);Call(window,"RenderPolygonClip");
            gpu.ZoomToExtent(layer.Extent!);Pump(100);
            var hit=VisualTreeHelper.HitTest(canvas,(Point)Call(window,"PolygonWorldToScreen",state.Vertices[1])!);
            Check(hit!=null&&(bool)Call(window,"IsPolygonUi",hit.VisualHit)!,"visible vertex handles receive mouse input instead of adding points");
            Save((FrameworkElement)canvas.Parent,Path.Combine(root,"polygon-editor.png"));
            Call(window,"OnPolygonUndo",window,new RoutedEventArgs());Check(state.Vertices.Count==4&&!confirm.IsEnabled,"undo reopens the boundary for editing");
            Call(window,"CancelPolygonClip");Check(canvas.Visibility==Visibility.Collapsed&&!File.Exists(output),"cancel clears overlay without producing output");
            var item=Field<System.Collections.ObjectModel.ObservableCollection<LayerItem>>(window,"_layerItems").Single(i=>ReferenceEquals(i.Layer,layer));
            item.IsVisible=false;Pump(40);Call(window,"BeginPolygonClip",request);
            Check(!gpu.HasVisibleContent,"hidden raster uses Mapsui navigation during drawing");
            foreach(var p in vertices)Call(window,"AddPolygonVertex",Call(window,"PolygonWorldToScreen",p));
            Check(state.Vertices.Count==5&&Math.Abs(state.Vertices[0].X-vertices[0].X)<1e-7,"vector-only view stores correct map coordinates");
            var wheel=new MouseWheelEventArgs(Mouse.PrimaryDevice,Environment.TickCount,120){RoutedEvent=Mouse.PreviewMouseWheelEvent};
            double beforeResolution=map.Map.Navigator.Viewport.Resolution;canvas.RaiseEvent(wheel);Pump(40);
            Check(wheel.Handled&&map.Map.Navigator.Viewport.Resolution<beforeResolution,"wheel zoom reaches vector-only map through drawing overlay");
            var back=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,Environment.TickCount,Key.Back){RoutedEvent=Keyboard.PreviewKeyDownEvent};window.RaiseEvent(back);
            Check(back.Handled&&state.Vertices.Count==4,"Backspace undoes through routed key event");
            Call(window,"CancelPolygonClip");item.IsVisible=true;Pump(40);gpu.ZoomToExtent(layer.Extent!);Pump(40);
            Call(window,"BeginPolygonClip",request);foreach(var p in vertices)Call(window,"AddPolygonVertex",Call(window,"PolygonWorldToScreen",p));Call(window,"FinishPolygonClip");
            var rasterWheel=new MouseWheelEventArgs(Mouse.PrimaryDevice,Environment.TickCount,120){RoutedEvent=Mouse.PreviewMouseWheelEvent};
            beforeResolution=gpu.Resolution;canvas.RaiseEvent(rasterWheel);Pump(40);
            Check(rasterWheel.Handled&&gpu.Resolution<beforeResolution,"wheel zoom reaches visible GPU raster through drawing overlay");
            var prepared=((RasterClipRequest Request,string Payload))Call(window,"PreparePolygonClip")!;
            Check(canvas.Visibility==Visibility.Collapsed,"confirmation preparation exits drawing mode");
            string cutline=Path.Combine(root,"drawn.json");File.WriteAllText(cutline,prepared.Payload);
            Await(RasterClipService.RunCutlineAsync(source,output,cutline));
            using(var ds=Gdal.Open(output,Access.GA_ReadOnly))using(var band=ds.GetRasterBand(1))using(var mask=band.GetMaskBand())
            {
                int w=ds.RasterXSize,h=ds.RasterYSize;var values=new short[w*h];var validity=new byte[w*h];
                band.ReadRaster(0,0,w,h,values,w,h,0,0);mask.ReadRaster(0,0,w,h,validity,w,h,0,0);
                double[] gt=new double[6];ds.GetGeoTransform(gt);
                var geometry=new PolygonClipDraft();foreach(var p in vertices)geometry.Add(p);geometry.TryBuild(out var polygon,out _);
                int excluded=0,kept=0;
                for(int y=0;y<h;y++)for(int x=0;x<w;x++)
                {
                    double wx=gt[0]+(x+.5)*gt[1]+(y+.5)*gt[2],wy=gt[3]+(x+.5)*gt[4]+(y+.5)*gt[5];
                    var point=new NetTopologySuite.Geometries.Point(wx,wy);bool inside=polygon!.Covers(point);
                    int index=y*w+x;
                    if(polygon.Boundary.Distance(point)>1e-7 && (validity[index]>0)!=inside)throw new Exception("Mask mismatch away from polygon edge");
                    if(validity[index]>0){kept++;int sx=(int)Math.Floor(wx-10000),sy=(int)Math.Floor(20000-wy);if(values[index]!=100+(sx+sy)%1000)throw new Exception("Pixel changed inside polygon");}
                    else excluded++;
                }
                Check(kept>0&&excluded>0,"concave polygon preserves inside pixels and marks outside invalid");
                Check(w<1025&&h<1031,"output cropped to polygon envelope, not full scene");
                Check(SpatialReferenceHelper.AreSame(ds.GetProjection(),"EPSG:3857"),"output retains source CRS");
            }
            Check(Hash(source)==before,"source raster unchanged");
            Call(window,"BeginPolygonClip",request);var key=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(window)!,Environment.TickCount,Key.Escape){RoutedEvent=Keyboard.PreviewKeyDownEvent};window.RaiseEvent(key);
            Check(canvas.Visibility==Visibility.Collapsed&&key.Handled,"Escape cancels drawing through window event");
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally{if(window!=null){Call(window,"ClearAllLayers");window.Close();}}
    }
}
