using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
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
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
    static void Pump(int ms=25)
    {
        var frame=new DispatcherFrame();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(ms)};
        timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
    }
    static MethodInfo Method(string name)=>typeof(MultiTemporalRegistrationDialog).GetMethod(name,BindingFlags.Instance|BindingFlags.Static|BindingFlags.NonPublic)!;
    static T Control<T>(MultiTemporalRegistrationDialog dialog,string name)=>(T)dialog.FindName(name);
    static void Call(MultiTemporalRegistrationDialog dialog,string name,params object[] args)=>Method(name).Invoke(dialog,args);
    static T Field<T>(MultiTemporalRegistrationDialog dialog,string name)=>(T)typeof(MultiTemporalRegistrationDialog).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(dialog)!;
    static void Until(Func<bool> done){var timer=Stopwatch.StartNew();while(!done()&&timer.Elapsed.TotalSeconds<40)Pump();if(!done())throw new TimeoutException();}
    static void Create(string path)
    {
        using var driver=Gdal.GetDriverByName("GTiff");using var ds=driver.Create(path,2200,2100,1,DataType.GDT_Byte,["TILED=YES"]);
        using var sr=new SpatialReference("");sr.ImportFromEPSG(32650);sr.ExportToWkt(out string wkt,[]);
        ds.SetProjection(wkt);ds.SetGeoTransform([300000,1,0,2500000,0,-1]);
        using var b=ds.GetRasterBand(1);b.Fill(123,0);ds.BuildOverviews("NEAREST",[2,4]);
    }
    static Point ImagePoint(ScrollViewer scroll,ScaleTransform scale,Point p)
        =>new((scroll.HorizontalOffset+p.X)/scale.ScaleX,(scroll.VerticalOffset+p.Y)/scale.ScaleY);
    static void Begin(MultiTemporalRegistrationDialog d,ScrollViewer s,ScaleTransform scale,MouseButton button,Point p)
        =>Call(d,"BeginViewportGesture",s,button,p,ImagePoint(s,scale,p),false);
    static void Click(MultiTemporalRegistrationDialog d,ScrollViewer s,ScaleTransform scale,Point p)
    {Begin(d,s,scale,MouseButton.Left,p);Call(d,"EndViewportGesture",p);Pump();}
    static void RunDialog(string left,string right)
    {
        var dialog=new MultiTemporalRegistrationDialog([]){WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000,
            Width=1400,Height=900,ShowActivated=false,ShowInTaskbar=false};
        try
        {
            dialog.Show();Pump(100);
            Control<ComboBox>(dialog,"MovingPathBox").Text=left;Control<ComboBox>(dialog,"ReferencePathBox").Text=right;
            Call(dialog,"OnLoadImages",dialog,new RoutedEventArgs());Until(()=>Control<Button>(dialog,"LoadButton").IsEnabled);
            Check(Control<Button>(dialog,"AddPointButton").IsEnabled,"test images loaded");
            var ms=Control<ScrollViewer>(dialog,"MovingScroll");var rs=Control<ScrollViewer>(dialog,"ReferenceScroll");
            var mscale=Control<ScaleTransform>(dialog,"MovingScale");var rscale=Control<ScaleTransform>(dialog,"ReferenceScale");
            Control<Slider>(dialog,"MovingZoomSlider").Value=0;Control<Slider>(dialog,"ReferenceZoomSlider").Value=0;Pump(50);
            ms.ScrollToHorizontalOffset(650);ms.ScrollToVerticalOffset(650);rs.ScrollToHorizontalOffset(650);rs.ScrollToVerticalOffset(650);Pump(80);
            Click(dialog,ms,mscale,new Point(160,130));Check(dialog.ControlPoints.Count==0&&Field<object?>(dialog,"_pendingMovingPoint")==null,"ordinary navigation click does not capture points");
            foreach(var (scroll,scale,label) in new[]{(ms,mscale,"left"),(rs,rscale,"right")})
            {
                double x=scroll.HorizontalOffset,y=scroll.VerticalOffset;
                Begin(dialog,scroll,scale,MouseButton.Left,new Point(160,130));
                Call(dialog,"UpdateViewportGesture",new Point(180,150));
                Call(dialog,"UpdateViewportGesture",new Point(210,165)); // no layout pump between rapid events
                Call(dialog,"EndViewportGesture",new Point(210,165));Pump(50);
                Check(Math.Abs(scroll.HorizontalOffset-(x-50))<1&&Math.Abs(scroll.VerticalOffset-(y-35))<1,label+" left-button drag pans in image direction without losing rapid moves");
                var anchor=new Point(240,160);var before=ImagePoint(scroll,scale,anchor);
                Call(dialog,"ZoomViewport",scroll,120,anchor);Pump(80);
                var after=ImagePoint(scroll,scale,anchor);
                Check(Math.Abs(before.X-after.X)<1&&Math.Abs(before.Y-after.Y)<1,label+" wheel zoom preserves the pixel under mouse");
                double big=scale.ScaleX;Call(dialog,"ZoomViewport",scroll,-120,anchor);Pump(80);
                Check(scale.ScaleX<big,label+" reverse wheel zooms out");
                double start=Control<Slider>(dialog,label=="left"?"MovingZoomSlider":"ReferenceZoomSlider").Value;
                Call(dialog,"ZoomViewport",scroll,30,anchor);Pump(50);
                Check(Math.Abs(Control<Slider>(dialog,label=="left"?"MovingZoomSlider":"ReferenceZoomSlider").Value-start-.1)<1e-8,label+" high-resolution wheel delta is proportional");
            }
            Call(dialog,"OnTogglePointCapture",dialog,new RoutedEventArgs());
            Check(ms.Cursor==Cursors.Cross&&rs.Cursor==Cursors.Cross,"capture mode uses cross cursor");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(140,120));
            Check(Field<object?>(dialog,"_pendingMovingPoint")==null,"mouse-down alone does not add a point");
            Call(dialog,"UpdateViewportGesture",new Point(142,121));Call(dialog,"EndViewportGesture",new Point(142,121));
            Check(Field<object?>(dialog,"_pendingMovingPoint")!=null,"small click jitter still captures one pending left point on release");
            var pending=Field<object>(dialog,"_pendingMovingPoint");
            Begin(dialog,rs,rscale,MouseButton.Left,new Point(150,120));Call(dialog,"UpdateViewportGesture",new Point(190,150));Call(dialog,"EndViewportGesture",new Point(190,150));Pump(40);
            Check(dialog.ControlPoints.Count==0&&ReferenceEquals(pending,Field<object>(dialog,"_pendingMovingPoint")),"right drag does not add a pair or lose pending left point");
            Click(dialog,rs,rscale,new Point(170,140));Check(dialog.ControlPoints.Count==1,"left click then right click creates exactly one pair");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));Call(dialog,"UpdateViewportGesture",new Point(210,170));Call(dialog,"UpdateViewportGesture",new Point(160,130));Call(dialog,"EndViewportGesture",new Point(160,130));Pump(40);
            Check(Field<object?>(dialog,"_pendingMovingPoint")==null,"dragging back to starting position is not mistaken for a click");
            Begin(dialog,ms,mscale,MouseButton.Middle,new Point(160,130));Call(dialog,"EndViewportGesture",new Point(160,130));
            Check(Field<object?>(dialog,"_pendingMovingPoint")==null,"middle click never adds a control point");
            Begin(dialog,ms,mscale,MouseButton.Middle,new Point(160,130));Call(dialog,"UpdateViewportGesture",new Point(220,180));Call(dialog,"EndViewportGesture",new Point(220,180));Pump(30);
            Check(dialog.ControlPoints.Count==1,"middle drag remains navigation in capture mode");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));Call(dialog,"ResetViewportGesture");Call(dialog,"EndViewportGesture",new Point(160,130));
            Check(Field<object?>(dialog,"_pendingMovingPoint")==null,"lost capture or escape reset cannot produce a late control point");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));
            Call(dialog,"OnViewportLostMouseCapture",ms,new MouseEventArgs(Mouse.PrimaryDevice,Environment.TickCount));
            Check(Field<object?>(dialog,"_panning")==null,"lost mouse capture handler releases gesture state");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));
            var escape=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(dialog)!,Environment.TickCount,Key.Escape)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent};dialog.RaiseEvent(escape);
            Check(Field<object?>(dialog,"_panning")==null&&escape.Handled,"Escape routed event stops dragging");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));Call(dialog,"ZoomViewport",ms,120,new Point(160,130));Call(dialog,"EndViewportGesture",new Point(160,130));Pump(40);
            Check(Field<object?>(dialog,"_pendingMovingPoint")==null,"wheel during click cancels pending gesture instead of selecting shifted coordinates");
            Check((bool)Method("IsScrollBarSource").Invoke(null,[new ScrollBar()])!,"scrollbars excluded from image dragging");
            Check(!(bool)Method("IsScrollBarSource").Invoke(null,[new Canvas()])!,"image canvas remains draggable");
            Check(dialog.ControlPoints[0].MovingPixelX>0&&dialog.ControlPoints[0].ReferencePixelX>0,"captured coordinates remain valid source pixel positions");
            var md=Field<RasterViewportDetailController>(dialog,"_movingDetails");var rd=Field<RasterViewportDetailController>(dialog,"_referenceDetails");
            Pump(150);Until(()=>!md.IsBusy&&!rd.IsBusy);Check(md.LastFrame!=null&&rd.LastFrame!=null,"mouse navigation still triggers native detail rendering");
            Begin(dialog,ms,mscale,MouseButton.Left,new Point(160,130));dialog.Close();Pump(50);
            Check(Field<object?>(dialog,"_panning")==null,"close resets active drag");
        }
        finally {dialog.Close();}
    }
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            var g=new ViewportDragGesture(new Point(10,10),100,200,4,4);
            Check(g.Move(new Point(12,11))==(100,200)&&!g.HasDragged,"gesture threshold suppresses accidental pan");
            Check(g.Move(new Point(20,30))==(90,180)&&g.HasDragged,"gesture offsets measured from mouse-down");
            g.Move(new Point(10,10));Check(g.HasDragged,"drag classification is sticky");
            GdalBase.ConfigureAll();var app=new GeoVision.App();app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionMouseTests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string a=Path.Combine(root,"a.tif"),b=Path.Combine(root,"b.tif");Create(a);Create(b);
            RunDialog(a,b);
            if(args.Length==2)RunDialog(args[0],args[1]);
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
