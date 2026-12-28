using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Controls;
using GeoVision.Dialogs;
using GeoVision.Services;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    static int checks;
    static void Check(bool condition,string message){if(!condition)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
    static void Pump(int milliseconds=25)
    {
        var frame=new DispatcherFrame();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(milliseconds)};
        timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
    }
    static void Until(Func<bool> complete,int seconds=45)
    {var timer=Stopwatch.StartNew();while(!complete()&&timer.Elapsed.TotalSeconds<seconds)Pump();if(!complete())throw new TimeoutException("UI operation did not settle");}
    static MethodInfo Method(string name)=>typeof(MultiTemporalRegistrationDialog).GetMethod(name,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic)!;
    static T Field<T>(MultiTemporalRegistrationDialog dialog,string name)=>(T)typeof(MultiTemporalRegistrationDialog)
        .GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(dialog)!;
    static T Control<T>(MultiTemporalRegistrationDialog dialog,string name)=>(T)dialog.FindName(name);
    static byte[] Pixels(BitmapSource bitmap)
    {var data=new byte[bitmap.PixelWidth*bitmap.PixelHeight*4];bitmap.CopyPixels(data,bitmap.PixelWidth*4,0);return data;}
    static void Save(FrameworkElement visual,string path)
    {
        var bitmap=new RenderTargetBitmap((int)visual.ActualWidth,(int)visual.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(visual);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using var file=File.Create(path);png.Save(file);
    }
    static void Create(string path,int width=4097,int height=3079)
    {
        using var driver=Gdal.GetDriverByName("GTiff");
        using var ds=driver.Create(path,width,height,3,DataType.GDT_Byte,["TILED=YES","COMPRESS=LZW"]);
        using var sr=new SpatialReference("");sr.ImportFromEPSG(32650);sr.ExportToWkt(out string wkt,[]);ds.SetProjection(wkt);
        ds.SetGeoTransform([300000,.8,0,2520000,0,-.8]);
        for(int b=1;b<=3;b++)
        {
            using var band=ds.GetRasterBand(b);var values=new byte[width*32];
            for(int y=0;y<height;y+=32)
            {
                int h=Math.Min(32,height-y);
                for(int yy=0;yy<h;yy++)for(int x=0;x<width;x++)
                    values[yy*width+x]=(byte)(40+(x/16+(y+yy)/16+b*20)%80+((x+y+yy+b)%2==0?0:100));
                band.WriteRaster(0,y,width,h,values,width,h,0,0);
            }
        }
        ds.BuildOverviews("AVERAGE",[2,4,8]);
    }
    static void SourceChecks(string path)
    {
        var source=RasterViewportSource.Open(path);
        double scale=source.RasterWidth/(double)source.PreviewWidth;
        var plan=source.Plan(100,200,600,400,scale)!;
        Check(plan.IsNative,"1:1 plans original-resolution RasterIO");
        Check(plan.Width<source.RasterWidth&&plan.Height<source.RasterHeight,"native read is a viewport-sized window, not whole image");
        var frame=source.Read(plan);
        Check(Pixels(frame.Bitmap).Where((_,i)=>i%4!=3).Distinct().Count()>20,"native test image contains resolvable intensity detail, not a constant display");
        using(var ds=Gdal.Open(path,Access.GA_ReadOnly))
        {
            byte[] expected=RasterRenderer.RenderToRgba(ds,source.Bands,source.Stretch,source.Renderer,
                plan.X,plan.Y,plan.Width,plan.Height,plan.Width,plan.Height);
            for(int i=0;i<expected.Length;i+=4)(expected[i],expected[i+2])=(expected[i+2],expected[i]);
            Check(Pixels(frame.Bitmap).SequenceEqual(expected),"detail pixels exactly match direct native RasterIO rendering");
        }
        Check(frame.Bitmap.IsFrozen,"worker bitmap safe for WPF UI thread");
        var overview=source.Plan(0,0,700,500,0.5)!;
        Check(!overview.IsNative && overview.OutputWidth<=2048&&overview.OutputHeight<=2048,"overview reads have bounded output buffers");
        var edge=source.Plan(source.RasterWidth-10,source.RasterHeight-10,700,500,scale)!;
        Check(edge.X>=0&&edge.Y>=0&&edge.X+edge.Width<=source.RasterWidth&&edge.Y+edge.Height<=source.RasterHeight,"last partial windows clamp to source bounds");
        source.Read(edge);
        Check(source.Plan(0,0,9000,6000,scale)!.OutputWidth<=2048,"oversized displays cannot allocate unbounded buffers");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        try{source.Read(plan,cancel.Token);throw new Exception("Expected cancellation");}catch(OperationCanceledException){Check(true,"cancelled read does not start native work");}
    }
    static void DialogChecks(string moving,string reference,string root,string label)
    {
        var beforeMoving=new FileInfo(moving);var beforeReference=new FileInfo(reference);
        long movingLength=beforeMoving.Length,referenceLength=beforeReference.Length;
        DateTime movingTime=beforeMoving.LastWriteTimeUtc,referenceTime=beforeReference.LastWriteTimeUtc;
        var dialog=new MultiTemporalRegistrationDialog([]){WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000,
            Width=1440,Height=920,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            dialog.Show();Pump(100);
            Control<ComboBox>(dialog,"MovingPathBox").Text=moving;Control<ComboBox>(dialog,"ReferencePathBox").Text=reference;
            Method("OnLoadImages").Invoke(dialog,[dialog,new RoutedEventArgs()]);
            Until(()=>Control<Button>(dialog,"LoadButton").IsEnabled);
            Check(Control<Button>(dialog,"AddPointButton").IsEnabled,"dual image load completed "+label);
            var m=Field<RasterViewportSource>(dialog,"_moving");var r=Field<RasterViewportSource>(dialog,"_reference");
            var md=Field<RasterViewportDetailController>(dialog,"_movingDetails");var rd=Field<RasterViewportDetailController>(dialog,"_referenceDetails");
            var movingScroll=Control<ScrollViewer>(dialog,"MovingScroll");var referenceScroll=Control<ScrollViewer>(dialog,"ReferenceScroll");
            var movingScale=Control<ScaleTransform>(dialog,"MovingScale");var referenceScale=Control<ScaleTransform>(dialog,"ReferenceScale");
            Check(Control<Slider>(dialog,"MovingZoomSlider").Value<0,"initial view fits scene instead of reading whole native image");
            Control<Slider>(dialog,"MovingZoomSlider").Value=0;Control<Slider>(dialog,"ReferenceZoomSlider").Value=0;
            Pump(50);
            movingScroll.ScrollToHorizontalOffset(m.RasterWidth/2-movingScroll.ViewportWidth/2);
            movingScroll.ScrollToVerticalOffset(m.RasterHeight/2-movingScroll.ViewportHeight/2);
            referenceScroll.ScrollToHorizontalOffset(r.RasterWidth/2-referenceScroll.ViewportWidth/2);
            referenceScroll.ScrollToVerticalOffset(r.RasterHeight/2-referenceScroll.ViewportHeight/2);
            Pump(200);Until(()=>!md.IsBusy&&!rd.IsBusy);
            Check(md.LastFrame?.Window.IsNative==true&&rd.LastFrame?.Window.IsNative==true,"both panes read true original samples at 1:1 "+label);
            var logical=new Point(1000.25*m.PreviewWidth/m.RasterWidth,900.75*m.PreviewHeight/m.RasterHeight);
            object pending=Method("CreatePendingPoint").Invoke(null,[logical,m])!;
            double px=(double)pending.GetType().GetProperty("PixelX")!.GetValue(pending)!;
            double py=(double)pending.GetType().GetProperty("PixelY")!.GetValue(pending)!;
            Check(Math.Abs(px-1000.25)<1e-10&&Math.Abs(py-900.75)<1e-10,"control point maps to fractional source pixel, independent of preview sampling");
            double cx=movingScroll.HorizontalOffset+movingScroll.ViewportWidth/2;
            double cy=movingScroll.VerticalOffset+movingScroll.ViewportHeight/2;
            var gt=m.GeoTransform;double mapX=gt[0]+cx*gt[1]+cy*gt[2],mapY=gt[3]+cx*gt[4]+cy*gt[5];
            dialog.ControlPoints.Add(new RegistrationControlPoint(1,cx,cy,mapX,mapY,cx,cy,mapX,mapY));
            Method("RedrawMarkers").Invoke(dialog,null);
            var overlay=Control<Canvas>(dialog,"MovingOverlay");
            var marker=(System.Windows.Shapes.Ellipse)overlay.Children[0];
            double oldScreenWidth=marker.Width*movingScale.ScaleX;
            double centerBefore=(movingScroll.HorizontalOffset+movingScroll.ViewportWidth/2)/movingScale.ScaleX;
            Control<Slider>(dialog,"MovingZoomSlider").Value=1;Pump(200);Until(()=>!md.IsBusy);
            double centerAfter=(movingScroll.HorizontalOffset+movingScroll.ViewportWidth/2)/movingScale.ScaleX;
            Check(Math.Abs(centerAfter-centerBefore)<1,"zoom preserves viewport center");
            marker=(System.Windows.Shapes.Ellipse)overlay.Children[0];
            Check(Math.Abs(marker.Width*movingScale.ScaleX-oldScreenWidth)<1e-8,"control point marker keeps screen size at high zoom");
            Check(dialog.ControlPoints[0].MovingPixelX==cx&&dialog.ControlPoints[0].MovingPixelY==cy,"zoom does not mutate captured point coordinates");
            for(int i=0;i<12;i++){movingScroll.ScrollToHorizontalOffset(200+i*73);movingScroll.ScrollToVerticalOffset(300+i*51);Pump(10);}
            Pump(200);Until(()=>!md.IsBusy);
            var dpi=VisualTreeHelper.GetDpi(movingScroll);
            var expected=m.Plan(movingScroll.HorizontalOffset,movingScroll.VerticalOffset,movingScroll.ViewportWidth,movingScroll.ViewportHeight,
                movingScale.ScaleX,dpi.DpiScaleX,dpi.DpiScaleY);
            Check(md.LastFrame?.Window==expected,"rapid pan finishes on newest requested window");
            var detail=Control<Image>(dialog,"MovingDetailImage");
            Check(Math.Abs(Canvas.GetLeft(detail)-expected!.X*(double)m.PreviewWidth/m.RasterWidth)<1e-9,"native patch is positioned in unchanged source-coordinate space");
            dialog.Width-=170;Pump(250);Until(()=>!md.IsBusy&&!rd.IsBusy);Check(md.LastFrame!=null,"resize loads a fresh bounded view");
            if(label=="actual")
            {
                // Same map location in each native grid for visual QA, not an automatic registration.
                const double x=301000,y=2522000;
                Control<Slider>(dialog,"MovingZoomSlider").Value=0;Control<Slider>(dialog,"ReferenceZoomSlider").Value=0;
                Pump(60);
                movingScroll.ScrollToHorizontalOffset((x-m.GeoTransform[0])/m.GeoTransform[1]-movingScroll.ViewportWidth/2);
                movingScroll.ScrollToVerticalOffset((y-m.GeoTransform[3])/m.GeoTransform[5]-movingScroll.ViewportHeight/2);
                referenceScroll.ScrollToHorizontalOffset((x-r.GeoTransform[0])/r.GeoTransform[1]-referenceScroll.ViewportWidth/2);
                referenceScroll.ScrollToVerticalOffset((y-r.GeoTransform[3])/r.GeoTransform[5]-referenceScroll.ViewportHeight/2);
                Pump(200);Until(()=>!md.IsBusy&&!rd.IsBusy);
                Console.WriteLine($"Actual native windows: GF2={md.LastFrame!.Window}; GF7={rd.LastFrame!.Window}");
            }
            if(dialog.Content is Panel panel)panel.Background=dialog.Background;
            Save(dialog,Path.Combine(root,label+"-dual-view.png"));
            Method("OnMovingFit").Invoke(dialog,[dialog,new RoutedEventArgs()]);Pump(150);Until(()=>!md.IsBusy);
            Check(md.LastFrame==null,"fit-to-scene restores overview without keeping stale detail patches");
            Control<Slider>(dialog,"MovingZoomSlider").Value=0;Pump(90);dialog.Close();Pump(150);
            Check(md.LastFrame==null&&rd.LastFrame==null,"closing dialog discards in-flight detail results");
        }
        finally{dialog.Close();}
        var afterMoving=new FileInfo(moving);var afterReference=new FileInfo(reference);
        Check(afterMoving.Length==movingLength&&afterMoving.LastWriteTimeUtc==movingTime&&
            afterReference.Length==referenceLength&&afterReference.LastWriteTimeUtc==referenceTime,"input imagery unchanged "+label);
    }
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            GdalBase.ConfigureAll();Gdal.SetCacheMax(128*1024*1024);
            var app=new GeoVision.App();app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionNativeView-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string a=Path.Combine(root,"checker-a.tif"),b=Path.Combine(root,"checker-b.tif");Create(a);Create(b,5099,4003);
            SourceChecks(a);DialogChecks(a,b,root,"synthetic");
            if(args.Length==2)DialogChecks(args[0],args[1],root,"actual");
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
