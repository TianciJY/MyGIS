using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GeoVision.Helpers;
using GeoVision.Services;
using GeoVision.Dialogs;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    static int checks;
    static void Check(bool value,string message){if(!value)throw new Exception(message);checks++;Console.WriteLine("PASS "+message);}
    static void ExpectInvalid(Action action,string message)
    {bool invalid=false;try{action();}catch(InvalidDataException){invalid=true;}Check(invalid,message);}
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            GdalBase.ConfigureAll();
            string root=Path.Combine(Path.GetTempPath(),"GeoVisionRpcUi-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            string sample=Path.Combine(root,"pixel.tif");
            using(var driver=Gdal.GetDriverByName("GTiff"))
            using(var ds=driver.Create(sample,16,16,1,DataType.GDT_UInt16,null))
            {
                ds.SetGeoTransform([0,1,0,1e-7,0,-1]);
                ExpectInvalid(()=>RasterGeoreferenceGuard.ValidateDefinition(ds),"pixel-only image blocked before assigning CRS");
                using var crs=new SpatialReference("");crs.ImportFromEPSG(32650);crs.ExportToWkt(out var wkt,[]);ds.SetProjection(wkt);
                ExpectInvalid(()=>RasterGeoreferenceGuard.ValidateRegistration(ds),"mislabeled pixel grid blocked before registration");
                ds.SetGeoTransform([300000,1,0,2500000,0,-1]);
                RasterGeoreferenceGuard.ValidateDefinition(ds);RasterGeoreferenceGuard.ValidateRegistration(ds);
                Check(true,"proper map grid remains accepted");
            }
            var dialog=new RegistrationDialog();
            Check(((ComboBox)dialog.FindName("ModeBox")).Items.Count==3,"registration exposes three explicit modes");
            Check(((TextBlock)dialog.FindName("ModeHint")).Text.Contains("无 DEM"),"height limitation visible");
            var app=new GeoVision.App();app.InitializeComponent();
            string? rpcSource=null;
            if(args.Length>0)
            {
                string folder=args[0],prefix=Path.GetFileName(folder);
                string ms=Path.Combine(folder,prefix+"-MSS2.tiff"),pan=Path.Combine(folder,prefix+"-PAN2.tiff");rpcSource=pan;
                var validator=typeof(RegistrationDialog).GetMethod("ValidateRegistrationInputs",BindingFlags.Static|BindingFlags.NonPublic)!;
                Check((bool)validator.Invoke(null,[ms,pan,false,"rpc_ortho"])!,"user original TIFF/RPB accepted for RPC orthorectification");
                string badMs=Path.Combine(folder,prefix+"-MSS2_defined_EPSG_32650.tif"),badPan=Path.Combine(folder,prefix+"-PAN2_defined_EPSG_32650.tif");
                Check(!(bool)validator.Invoke(null,[badMs,badPan,false,"auto"])!,"user mislabeled copies refused");
                using(var raw=Gdal.Open(ms,Access.GA_ReadOnly))ExpectInvalid(()=>RasterGeoreferenceGuard.ValidateDefinition(raw),"actual L1A cannot be falsely labeled UTM");
                using(var crs=new SpatialReference(""))
                {
                    crs.ImportFromEPSG(32650);crs.ExportToWkt(out var wkt,[]);
                    string target=Path.Combine(root,"must-not-create.tif");
                    ExpectInvalid(()=>RasterDefineProjectionService.RunAsync(new(ms,target,"EPSG:32650",wkt,false,false)).GetAwaiter().GetResult(),"define service rejects before copying a large raw file");
                    Check(!File.Exists(target),"blocked definition creates no result");
                }
                ((ComboBox)dialog.FindName("MsBox")).Text=ms;((ComboBox)dialog.FindName("PanBox")).Text=pan;
                ((ComboBox)dialog.FindName("ModeBox")).SelectedIndex=1;
                Check(((TextBlock)dialog.FindName("ValCrsCheck")).Text.Contains("RPC"),"original product UI reports RPC readiness");
                ((TextBox)dialog.FindName("RpcTargetBox")).Text="EPSG:32650";
            }
            if(rpcSource!=null)
            {
                string synthetic=Path.Combine(root,"with-rpb.tif");File.Copy(sample,synthetic);
                File.Copy(Path.ChangeExtension(rpcSource,".rpb"),Path.ChangeExtension(synthetic,".rpb"));
                using var crs=new SpatialReference("");crs.ImportFromEPSG(32650);crs.ExportToWkt(out var wkt,[]);
                string output=Path.Combine(root,"defined.tif");
                using(var src=Gdal.Open(synthetic,Access.GA_ReadOnly))Check(src.GetMetadata("RPC").Length>0,"external RPB fixture recognized");
                RasterDefineProjectionService.RunAsync(new(synthetic,output,"EPSG:32650",wkt,false,false)).GetAwaiter().GetResult();
                using(var dst=Gdal.Open(output,Access.GA_ReadOnly))Check(dst.GetMetadata("RPC").Length>0,"legitimate definition preserves external RPB as embedded RPC");
            }
            var grid=(FrameworkElement)dialog.Content;if(grid is Control c)c.Background=dialog.Background;
            grid.Measure(new Size(760,780));grid.Arrange(new Rect(0,0,760,780));grid.UpdateLayout();
            var image=new RenderTargetBitmap(760,780,96,96,PixelFormats.Pbgra32);image.Render(grid);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using(var f=File.Create(Path.Combine(root,"registration-dialog.png")))encoder.Save(f);
            dialog.Close();Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
