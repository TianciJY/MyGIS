using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Dialogs;
using GeoVision.Helpers;
using GeoVision.Services;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    sealed class ProgressSink(Action<int> action) : IProgress<int> { public void Report(int value)=>action(value); }
    static int checks;
    static void Check(bool condition, string message)
    { if (!condition) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
    static void Pump(int ms=25)
    { var frame=new DispatcherFrame();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(ms)};timer.Tick+=(_,_)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame); }
    static void Await(Task task) { while(!task.IsCompleted)Pump();task.GetAwaiter().GetResult(); }
    static void Create(string path, bool reference)
    {
        int size=reference?96:128;
        using var driver=Gdal.GetDriverByName("GTiff");using var ds=driver.Create(path,size,size,1,DataType.GDT_Byte,[]);
        using var sr=new SpatialReference("");sr.ImportFromEPSG(32650);sr.ExportToWkt(out var wkt,[]);
        ds.SetProjection(wkt);ds.SetGeoTransform(reference?[500032,2,0,2499968,0,-2]:[500000,2,0,2500000,0,-2]);
        byte[] pixels=new byte[size*size];
        for(int y=0;y<size;y++)for(int x=0;x<size;x++)pixels[y*size+x]=reference?(byte)(y>=32&&y<48&&x>=40&&x<70?0:100):(byte)((x+y)%240);
        using var band=ds.GetRasterBand(1);band.WriteRaster(0,0,size,size,pixels,size,size,0,0);
        if(reference)band.SetNoDataValue(0);
    }
    static void Save(FrameworkElement visual,string path)
    {
        var drawing=new DrawingVisual();using(var context=drawing.RenderOpen())
        {var rect=new Rect(0,0,visual.ActualWidth,visual.ActualHeight);context.DrawRectangle(Brushes.White,null,rect);context.DrawRectangle(new VisualBrush(visual),null,rect);}
        var bitmap=new RenderTargetBitmap((int)visual.ActualWidth,(int)visual.ActualHeight,96,96,PixelFormats.Pbgra32);
        bitmap.Render(drawing);var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bitmap));using var stream=File.Create(path);png.Save(stream);
    }
    [STAThread]
    static int Main()
    {
        try
        {
            GdalBase.ConfigureAll();
            var app=new GeoVision.App();app.InitializeComponent();app.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionReferenceUi-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string source=Path.Combine(root,"待裁剪.tif"),reference=Path.Combine(root,"参考图.tif"),output=Path.Combine(root,"输出.tif");
            Create(source,false);Create(reference,true);
            byte[] before=File.ReadAllBytes(reference),sourceBefore=File.ReadAllBytes(source);
            var dialog=new RasterClipDialog([new("待裁剪",source,1),new("参考图",reference,1)],[])
            {WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000,ShowActivated=false,ShowInTaskbar=false};
            var mode=(ComboBox)dialog.FindName("ModeCombo");var refCombo=(ComboBox)dialog.FindName("ReferenceRasterCombo");
            var row=(FrameworkElement)dialog.FindName("ReferenceRow");var valid=(CheckBox)dialog.FindName("ReferenceValidOnlyBox");
            var button=(Button)dialog.FindName("RunClipButton");
            dialog.Loaded+=(_,_)=>dialog.Dispatcher.BeginInvoke(new Action(()=>
            {
                try
                {
                    Check(row.Visibility==Visibility.Collapsed,"reference settings hidden in existing modes");
                    mode.SelectedIndex=4;
                    Check(((ComboBoxItem)mode.SelectedItem).Tag.ToString()=="RasterBoundary","reference raster mode exposed");
                    Check(row.Visibility==Visibility.Visible,"reference settings visible in new mode");
                    Check(valid.IsChecked==false,"outer footprint is the default");
                    Check(refCombo.IsEditable&&refCombo.Items.Count==2,"can select loaded raster or type an external path");
                    Check(refCombo.Text==reference,"default reference is the second loaded raster");
                    mode.SelectedIndex=2;
                    Check(row.Visibility==Visibility.Collapsed&&button.Content.ToString()=="开始绘制","free polygon entry remains unchanged");
                    mode.SelectedIndex=3;
                    Check(((FrameworkElement)dialog.FindName("VectorRow")).Visibility==Visibility.Visible,"vector boundary entry remains unchanged");
                    mode.SelectedIndex=4;valid.IsChecked=true;
                    refCombo.SelectedIndex=-1;refCombo.Text='"'+reference+'"';
                    var getPath=typeof(RasterClipDialog).GetMethod("GetReferenceRasterPath",BindingFlags.Instance|BindingFlags.NonPublic)!;
                    Check((string)getPath.Invoke(dialog,null)! == reference,"quoted Chinese path is normalized");
                    ((TextBox)dialog.FindName("OutputBox")).Text=output;dialog.UpdateLayout();Pump(40);
                    Save((FrameworkElement)dialog.Content,Path.Combine(root,"reference-clip-dialog.png"));
                    Check(button.TranslatePoint(new Point(0,button.ActualHeight),(UIElement)dialog.Content).Y<=((FrameworkElement)dialog.Content).ActualHeight,"action buttons fit within dialog");
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch { dialog.Close(); throw; }
            }));
            Check(dialog.ShowDialog()==true,"start button returns a validated request");
            var request=dialog.Request!;
            Check(request.Mode==RasterClipMode.RasterBoundary&&request.ReferenceRasterPath==reference&&request.ReferenceValidOnly,"request carries reference path and mask option");
            var progress=new List<int>();
            Await(RasterClipService.RunRasterBoundaryAsync(request.RasterPath,request.OutputPath,request.ReferenceRasterPath!,request.ReferenceValidOnly,new ProgressSink(p=>{lock(progress)progress.Add(p);})));
            Check(progress.Contains(0)&&progress.Contains(100),"new worker mode reports start and completion");
            Check(progress.SequenceEqual(progress.Order()),"mask scan and output progress never go backwards");
            using(var ds=Gdal.Open(output,Access.GA_ReadOnly))using(var band=ds.GetRasterBand(1))using(var mask=band.GetMaskBand())
            {
                Check(ds.RasterXSize==96&&ds.RasterYSize==96,"result matches reference footprint on source grid");
                byte[] pixels=new byte[96*96],validity=new byte[96*96];band.ReadRaster(0,0,96,96,pixels,96,96,0,0);mask.ReadRaster(0,0,96,96,validity,96,96,0,0);
                for(int y=0;y<96;y++)for(int x=0;x<96;x++)
                {bool inside=!(y>=32&&y<48&&x>=40&&x<70);if((validity[y*96+x]>0)!=inside)throw new Exception("Reference mask differs");if(inside&&pixels[y*96+x]!=(x+y+32)%240)throw new Exception("Source pixel changed");}
                Check(true,"validity cutout accurate and all retained pixels unchanged");
                Check(SpatialReferenceHelper.AreSame(ds.GetProjection(),"EPSG:32650"),"output CRS retained");
            }
            string outer=Path.Combine(root,"外边界.tif");Await(RasterClipService.RunRasterBoundaryAsync(source,outer,reference));
            using(var ds=Gdal.Open(outer,Access.GA_ReadOnly))using(var band=ds.GetRasterBand(1))using(var mask=band.GetMaskBand())
            {byte[] validity=new byte[96*96];mask.ReadRaster(0,0,96,96,validity,96,96,0,0);Check(validity.All(p=>p>0),"outer-boundary mode keeps source pixels over reference NoData");}
            bool rejected=false;try{Await(RasterClipService.RunRasterBoundaryAsync(source,reference,reference));}catch(InvalidOperationException){rejected=true;}
            Check(rejected&&before.SequenceEqual(File.ReadAllBytes(reference)),"service protects reference file from overwrite");
            using var cancellation=new CancellationTokenSource();cancellation.Cancel();
            string cancelled=Path.Combine(root,"cancelled.tif");rejected=false;
            try{Await(RasterClipService.RunRasterBoundaryAsync(source,cancelled,reference,cancellationToken:cancellation.Token));}catch(OperationCanceledException){rejected=true;}
            Check(rejected&&!File.Exists(cancelled),"pre-cancelled task creates no output");
            Check(sourceBefore.SequenceEqual(File.ReadAllBytes(source)),"source image remains unchanged");
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}
