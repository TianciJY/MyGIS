using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Controls;
using GeoVision.Helpers;
using GeoVision.Models;
using GeoVision.Providers;
using GeoVision.Services;
using Mapsui;
using Mapsui.Layers;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    static int checks;
    static void Check(bool value,string message) { if(!value)throw new Exception(message); checks++;Console.WriteLine("PASS "+message); }
    static MethodInfo Method(string name)=>typeof(GeoVision.MainWindow).GetMethod(name,BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static)!;
    static void Pump(int milliseconds)
    {
        var frame=new DispatcherFrame(); var timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(milliseconds)};
        timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
    }
    static T Await<T>(Task<T> task)
    {
        while(!task.IsCompleted) Pump(20);
        return task.GetAwaiter().GetResult();
    }
    static void Add(GeoVision.MainWindow window,ILayer layer)
    {Method("AddLayerToRenderer").Invoke(window,[layer]);Method("AddLayerItem").Invoke(window,[layer]);}
    static void Clear(GeoVision.MainWindow window) {Method("ClearAllLayers").Invoke(window,null);Pump(30);}
    static LayerItem Item(GeoVision.MainWindow window,ILayer layer)
        =>((IEnumerable<LayerItem>)typeof(GeoVision.MainWindow).GetField("_layerItems",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!).Single(x=>ReferenceEquals(x.Layer,layer));
    static void Aligned(GpuRasterMapControl gpu,Mapsui.UI.Wpf.MapControl map,string label)
    {
        var view=map.Map.Navigator.Viewport;
        Check(Math.Abs(view.CenterX-gpu.CenterX)<1e-8 && Math.Abs(view.CenterY-gpu.CenterY)<1e-8 &&
            Math.Abs(view.Resolution-gpu.Resolution)<1e-10,label);
    }
    static void SaveVisual(FrameworkElement visual,string file)
    {
        var bmp=new RenderTargetBitmap((int)visual.ActualWidth,(int)visual.ActualHeight,96,96,PixelFormats.Pbgra32);
        bmp.Render(visual);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream=File.Create(file);encoder.Save(stream);
    }
    static void CreateRaster(string path)
    {
        using var driver=Gdal.GetDriverByName("GTiff");
        using var ds=driver.Create(path,128,128,3,DataType.GDT_Byte,["TILED=YES","COMPRESS=LZW"]);
        using var sr=new SpatialReference("");sr.ImportFromEPSG(32650);sr.ExportToWkt(out var wkt,[]);
        ds.SetProjection(wkt);ds.SetGeoTransform([500000,1,0,2500128,0,-1]);
        for(int b=1;b<=3;b++)
        {
            using var band=ds.GetRasterBand(b);byte[] pixels=new byte[128*128];
            for(int y=0;y<128;y++)for(int x=0;x<128;x++)pixels[y*128+x]=(byte)(b==1?x+50:b==2?y+50:80+(x+y)/4);
            band.WriteRaster(0,0,128,128,pixels,128,128,0,0);
        }
        ds.BuildOverviews("AVERAGE",[2,4]);
    }

    [STAThread]
    static int Main(string[] args)
    {
        GeoVision.MainWindow? window=null;
        try
        {
            GdalBase.ConfigureAll();Gdal.SetCacheMax(128*1024*1024);
            var app=new GeoVision.App();app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionMixedMap-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string source=Path.Combine(root,"raster.tif");CreateRaster(source);
            string vector=Path.Combine(root,"vector.geojson");
            File.WriteAllText(vector,"""{"type":"FeatureCollection","crs":{"type":"name","properties":{"name":"EPSG:32650"}},"features":[{"type":"Feature","properties":{"name":"overlay"},"geometry":{"type":"Polygon","coordinates":[[[500020,2500020],[500108,2500020],[500108,2500108],[500020,2500108],[500020,2500020]]]}}]}""");
            window=new GeoVision.MainWindow { WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000,
                Width=1100,Height=760,ShowActivated=false,ShowInTaskbar=false,WindowState=WindowState.Normal };
            window.Show();Pump(250);
            var map=(Mapsui.UI.Wpf.MapControl)window.FindName("MapControl");
            var gpu=(GpuRasterMapControl)window.FindName("GpuRasterMap");
            var parent=(Panel)map.Parent;
            Check(parent.Children.IndexOf(map)>parent.Children.IndexOf(gpu),"vector canvas is above the raster canvas");
            foreach(bool vectorFirst in new[]{false,true})
            {
                var raster=Await(DataLoader.LoadAsync(source))!;var shape=Await(DataLoader.LoadAsync(vector))!;
                if(vectorFirst){Add(window,shape);Add(window,raster);}else{Add(window,raster);Add(window,shape);}
                gpu.ZoomToExtent(new MRect(500000,2500000,500128,2500128));Pump(1000);
                Check(gpu.HasVisibleContent && gpu.Visibility==Visibility.Visible,"raster active for load order "+vectorFirst);
                Check(map.Map.BackColor.A==0 && !map.IsHitTestVisible,"vector overlay transparent; raster owns gestures");
                Aligned(gpu,map,"both viewports aligned after loading");
                gpu.CenterOn(new MPoint(500060,2500055));Pump(30);Aligned(gpu,map,"GPU pan synchronizes vector view");
                gpu.SetViewport(500065,2500065,0.25);Pump(30);Aligned(gpu,map,"GPU zoom synchronizes vector view");
                window.Width+=80;window.Height+=40;Pump(350);Aligned(gpu,map,"window resize settles with synchronized viewports");
                window.Width-=80;window.Height-=40;Pump(350);
                Item(window,raster).IsVisible=false;Pump(50);
                Check(!gpu.HasVisibleContent && gpu.Visibility==Visibility.Collapsed,"unchecking last raster cannot resurrect the GPU panel");
                Check(map.IsHitTestVisible && map.Map.BackColor.A==255,"vector-only mode receives gestures with opaque background");
                map.Map.Navigator.SetViewport(map.Map.Navigator.Viewport with {CenterX=500040,CenterY=2500040,Resolution=0.3},0);
                Pump(30);Aligned(gpu,map,"vector-only navigation keeps hidden raster viewport synchronized");
                Item(window,raster).IsVisible=true;Pump(50);Aligned(gpu,map,"rechecking raster does not jump to stale view");
                Item(window,shape).IsVisible=false;Pump(20);Check(!shape.Enabled,"vector visibility honored");
                Item(window,shape).IsVisible=true;
                gpu.ZoomToExtent(new MRect(500000,2500000,500128,2500128));Pump(1200);
                SaveVisual(parent,Path.Combine(root,vectorFirst?"vector-first.png":"raster-first.png"));
                Item(window,raster).IsVisible=false;Pump(300);
                SaveVisual(parent,Path.Combine(root,vectorFirst?"hidden-vector-first.png":"hidden-raster-first.png"));
                Clear(window);
            }

            var swipeLeft=Await(DataLoader.LoadAsync(source))!;
            var swipeRight=Await(DataLoader.LoadAsync(source))!;
            var swipeVector=Await(DataLoader.LoadAsync(vector))!;
            Add(window,swipeLeft);Add(window,swipeRight);Add(window,swipeVector);
            Item(window,swipeLeft).IsVisible=false;Item(window,swipeRight).IsVisible=false;
            gpu.ConfigureSwipe((GdalRasterProvider)((Layer)swipeLeft).DataSource!,
                (GdalRasterProvider)((Layer)swipeRight).DataSource!,0.4);
            gpu.ZoomToExtent(new MRect(500000,2500000,500128,2500128));Pump(300);
            Check(gpu.HasVisibleContent && map.Map.BackColor.A==0,"swipe retains the transparent vector overlay");
            Aligned(gpu,map,"swipe and vector overlay share a viewport");
            gpu.ClearSwipe();Pump(30);
            Check(gpu.Visibility==Visibility.Collapsed && map.IsHitTestVisible,"ending swipe restores vector-only mode when rasters are hidden");
            Clear(window);

            string vrt=Await(VirtualRasterReprojectionService.CreateAsync(source,"EPSG:4326"));
            using(var ds=Gdal.Open(vrt,Access.GA_ReadOnly))
            {
                Check(ds.RasterCount==3 && SpatialReferenceHelper.AreSame(ds.GetProjection(),"EPSG:4326"),"virtual reprojection preserves data band count and target CRS");
                using var band=ds.GetRasterBand(1);using var mask=band.GetMaskBand();
                byte[] validity=new byte[64*64];mask.ReadRaster(0,0,ds.RasterXSize,ds.RasterYSize,validity,64,64,0,0);
                Check(validity.Any(v=>v>0),"VRT validity mask is readable");
            }
            var virtualLayer=Await(DataLoader.LoadAsync(vrt))!;
            Check(!File.Exists(vrt+".ovr"),"virtual display does not build a full-size external pyramid");
            Add(window,virtualLayer);Clear(window);
            string reloadedPath=Path.Combine(root,"project-path.json");File.WriteAllText(reloadedPath,JsonSerializer.Serialize(vrt));
            string reopened=JsonSerializer.Deserialize<string>(File.ReadAllText(reloadedPath))!;
            var restored=Await(DataLoader.LoadAsync(reopened))!;
            Check(((GdalRasterProvider)((Layer)restored).DataSource!).RasterCrs=="EPSG:4326","persistent VRT reference reloads with its source and target CRS");
            Add(window,restored);Clear(window);

            // Raster worker errors must be decoded as UTF8 and shown without a raw traceback.
            string invalid=Path.Combine(root,"no-crs.tif");
            using(var d=Gdal.GetDriverByName("GTiff"))using(var ds=d.Create(invalid,2,2,1,DataType.GDT_Byte,null))
            using(var b=ds.GetRasterBand(1)){b.Fill(1,0);}
            bool friendly=false;
            try {Await(RasterReprojectionService.EstimateAsync(invalid,Path.Combine(root,"output.tif"),"EPSG:4326",null));}
            catch(Exception e){friendly=e.Message.Contains("输入影像没有坐标系")&&!e.Message.Contains("Traceback");}
            Check(friendly,"Chinese worker failure is readable without traceback");

            if(args.Length>0)
            {
                string real=args[0];var before=new FileInfo(real);long length=before.Length;DateTime modified=before.LastWriteTimeUtc;
                var timer=Stopwatch.StartNew();string view=Await(VirtualRasterReprojectionService.CreateAsync(real,"EPSG:4326"));timer.Stop();
                long bytes=Directory.GetFiles(Path.GetDirectoryName(view)!).Sum(p=>new FileInfo(p).Length);
                Check(bytes<1024*1024,"actual 44066x49267 raster creates only small VRT files");
                var loaded=Await(DataLoader.LoadAsync(view))!;
                var provider=(GdalRasterProvider)((Layer)loaded).DataSource!;
                Check(provider.TotalBands==4 && provider.RasterCrs=="EPSG:4326","actual display view loads four bands in WGS84");
                Check(!File.Exists(view+".ovr"),"actual display view avoids full raster pyramid output");
                Add(window,loaded);
                if(args.Length>1)
                {
                    var forest=Await(DataLoader.LoadAsync(args[1]))!;Add(window,forest);
                    gpu.ZoomToExtent(forest.Extent!);Pump(2500);Aligned(gpu,map,"actual raster and KML share the same viewport");
                    SaveVisual(parent,Path.Combine(root,"actual-mixed.png"));
                    Item(window,loaded).IsVisible=false;Pump(500);
                    SaveVisual(parent,Path.Combine(root,"actual-vector-only.png"));
                    Check(gpu.Visibility==Visibility.Collapsed,"actual raster can be hidden without hiding KML");
                }
                Clear(window);
                if(args.Length>1)
                {
                    string utmView=Await(VirtualRasterReprojectionService.CreateAsync(real,"EPSG:32650"));
                    // Exact user sequence: vector first, then choose raster reprojection.
                    var forest=Await(DataLoader.LoadAsync(args[1]))!;
                    map.Map.CRS="EPSG:4326";Add(window,forest);
                    map.Map.Navigator.ZoomToBox(forest.Extent!,MBoxFit.Fit,0);Pump(100);
                    var candidate=Await(DataLoader.LoadAsync(utmView))!;
                    var adjusted=Await((Task<ILayer>)Method("ReprojectLayerToMapAsync").Invoke(window,
                        [candidate,real,"fused-1.tif","EPSG:4326",CancellationToken.None])!);
                    window.HideProgress();Add(window,adjusted);
                    Check(((GdalRasterProvider)((Layer)adjusted).DataSource!).RasterCrs=="EPSG:4326","vector-first quick raster reprojection uses the map CRS");
                    Check(Path.GetExtension(((GdalRasterProvider)((Layer)adjusted).DataSource!).FilePath)==".vrt","vector-first quick action creates no full TIFF");
                    gpu.ZoomToExtent(forest.Extent!);Pump(1500);Aligned(gpu,map,"vector-first actual quick workflow aligned");
                    SaveVisual(parent,Path.Combine(root,"actual-vector-first.png"));
                    Clear(window);
                    // Reverse user sequence: raster first, then vector reprojection.
                    var raster=Await(DataLoader.LoadAsync(utmView))!;map.Map.CRS="EPSG:32650";Add(window,raster);
                    var incoming=Await(DataLoader.LoadAsync(args[1]))!;
                    var projected=Await((Task<ILayer>)Method("ReprojectLayerToMapAsync").Invoke(window,
                        [incoming,args[1],Path.GetFileName(args[1]),"EPSG:32650",CancellationToken.None])!);
                    window.HideProgress();Add(window,projected);
                    var vectors=(VectorFeatureProvider)((Layer)projected).DataSource!;
                    Check(vectors.FeatureCount==5 && vectors.CRS=="EPSG:32650","raster-first actual quick workflow preserves five projected vector features");
                    gpu.ZoomToExtent(projected.Extent!);Pump(1500);Aligned(gpu,map,"raster-first actual quick workflow aligned");
                    SaveVisual(parent,Path.Combine(root,"actual-raster-first.png"));
                    Item(window,raster).IsVisible=false;Pump(300);
                    Check(gpu.Visibility==Visibility.Collapsed && map.IsHitTestVisible,"raster-first hidden image leaves vector visible and interactive");
                    SaveVisual(parent,Path.Combine(root,"actual-raster-first-hidden.png"));
                    Clear(window);
                }
                var after=new FileInfo(real);Check(after.Length==length && after.LastWriteTimeUtc==modified,"actual source raster not rewritten");
                Console.WriteLine(JsonSerializer.Serialize(new{View=view,Bytes=bytes,CreationSeconds=timer.Elapsed.TotalSeconds}));
            }
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally {if(window!=null){Clear(window);window.Close();}}
    }
}
