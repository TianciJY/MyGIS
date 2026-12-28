using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GeoVision.Helpers;
using GeoVision.Providers;
using GeoVision.Services;
using MaxRev.Gdal.Core;
using Mapsui.Layers;

static class Program
{
    static int checks;
    static void Check(bool value, string label)
    { if (!value) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
    static string Hash(string path) => System.Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    static MethodInfo Method(string name) => typeof(GeoVision.MainWindow).GetMethod(name,
        BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!;
    static T Await<T>(Task<T> task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            var dispatcher = Dispatcher.CurrentDispatcher;
            task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            Dispatcher.PushFrame(frame);
        }
        return task.GetAwaiter().GetResult();
    }
    static VectorFeatureProvider Provider(ILayer layer) => (VectorFeatureProvider)((Layer)layer).DataSource!;
    static ILayer Convert(GeoVision.MainWindow window, ILayer layer, string path, string crs)
    {
        Check((bool)Method("CanReprojectLayer").Invoke(null,[layer,path,crs])!, "quick entry enabled for " + Path.GetExtension(path));
        var task = (Task<ILayer>)Method("ReprojectLayerToMapAsync").Invoke(window,
            [layer,path,Path.GetFileName(path),crs,CancellationToken.None])!;
        var result = Await(task);
        window.HideProgress();
        Check(SpatialReferenceHelper.AreSame((string)Method("GetLayerCrs").Invoke(null,[result])!,crs), "reloaded result reports target CRS");
        return result;
    }

    [STAThread]
    static int Main(string[] args)
    {
        GeoVision.MainWindow? window = null;
        try
        {
            GdalBase.ConfigureAll();
            var app = new GeoVision.App(); app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            window = new GeoVision.MainWindow();
            string root = Path.Combine(Path.GetTempPath(),"GeoVisionVectorQuick-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string kml = Path.Combine(root,"多个文件夹.kml");
            File.WriteAllText(kml,"""
                <kml xmlns="http://www.opengis.net/kml/2.2"><Document>
                <Folder><name>甲</name><Placemark><name>中央经线点</name><ExtendedData><Data name="管理单位"><value>测试林场</value></Data></ExtendedData><Point><coordinates>117,0,42</coordinates></Point></Placemark></Folder>
                <Folder><name>乙</name><Placemark><name>带孔洞面</name><Polygon><outerBoundaryIs><LinearRing><coordinates>116.9,22,0 117.1,22,0 117.1,22.2,0 116.9,22.2,0 116.9,22,0</coordinates></LinearRing></outerBoundaryIs><innerBoundaryIs><LinearRing><coordinates>116.95,22.05,0 116.95,22.1,0 117,22.1,0 117,22.05,0 116.95,22.05,0</coordinates></LinearRing></innerBoundaryIs></Polygon></Placemark><Placemark><name>仅属性</name></Placemark></Folder>
                </Document></kml>
                """);
            string original = Hash(kml);
            var source = Await(DataLoader.LoadAsync(kml))!;
            source.Enabled = false;
            var result = Convert(window,source,kml,"EPSG:32650");
            var provider = Provider(result);
            Check(provider.FeatureCount==3,"all KML folders and null geometries preserved");
            var point=provider.Records.Select(r=>r.Feature.Geometry).OfType<NetTopologySuite.Geometries.Point>().Single();
            Check(Math.Abs(point.X-500000)<1e-6 && Math.Abs(point.Y)<1e-6,"117E 0N maps to UTM50N easting 500000 northing 0");
            Check(point.SRID==32650,"geometry SRID matches provider target CRS");
            Check(Math.Abs(point.Coordinate.Z-42)<1e-6,"height coordinate retained");
            Check(provider.Records.Select(r=>r.Feature.Geometry).OfType<NetTopologySuite.Geometries.Polygon>().Single().NumInteriorRings==1,"projected polygon retains hole");
            Check(provider.Records.Any(r=>Equals(r.Feature["管理单位"],"测试林场")),"Chinese attribute name and value retained");
            Check(provider.Records.Select(r=>r.Folder).Distinct().Count()==2,"folder provenance retained");
            Check(result.Name==source.Name && !result.Enabled,"layer name and visibility retained");
            Check(Provider(source).CRS=="EPSG:4326" && Provider(source).Records[0].Feature.Geometry!.Coordinate.X==117,"source snapshot not mutated");
            Check(Hash(kml)==original,"source KML bytes unchanged");
            Check(provider.CreateAttributeTable().Rows.Count==3,"converted vector attribute table available");
            Check(Method("CreateVectorClipLayerInfo").Invoke(null,[new GeoVision.Models.LayerItem{Layer=result,Name=result.Name}]) is GeoVision.Dialogs.VectorClipLayerInfo info && info.Crs=="EPSG:32650","clipping uses projected coordinates and CRS");
            var reload=Await(DataLoader.LoadAsync(provider.FilePath))!;
            typeof(GeoVision.MainWindow).GetField("_mapCrs",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(window,"EPSG:32650");
            var resolved=Await((Task<ILayer?>)Method("ResolveCrsMismatchAsync").Invoke(window,[reload,provider.FilePath,reload.Name,CancellationToken.None])!);
            Check(ReferenceEquals(resolved,reload),"saved projected copy reloads without another mismatch prompt");

            string json=Path.Combine(root,"typed.geojson");
            File.WriteAllText(json,"""{"type":"FeatureCollection","features":[{"type":"Feature","id":"plot-001","properties":{"nullable":null,"large":9007199254740993,"array":[1,2,3],"bool":true},"geometry":{"type":"Point","coordinates":[117,0]}}]}""");
            var jsonResult=Convert(window,Await(DataLoader.LoadAsync(json))!,json,"EPSG:32650");
            using(var doc=JsonDocument.Parse(File.ReadAllText(Provider(jsonResult).FilePath)))
            {
                var properties=doc.RootElement.GetProperty("features")[0].GetProperty("properties");
                Check(doc.RootElement.GetProperty("features")[0].GetProperty("id").GetString()=="plot-001","GeoJSON string feature ID retained");
                Check(properties.GetProperty("nullable").ValueKind==JsonValueKind.Null,"GeoJSON NULL retained");
                Check(properties.GetProperty("large").GetInt64()==9007199254740993,"GeoJSON integer precision retained");
                Check(properties.GetProperty("array").GetArrayLength()==3 && properties.GetProperty("bool").GetBoolean(),"GeoJSON arrays and booleans retained");
            }
            string alias=Path.Combine(root,"crs84.geojson");
            File.WriteAllText(alias,"""{"type":"FeatureCollection","crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:OGC:1.3:CRS84"}},"features":[]} """);
            Check(VectorJsonReader.Read(alias).CRS=="EPSG:4326","CRS84 alias normalized for comparisons");
            string oldOutput=Path.Combine(root,"cancel.geojson");File.WriteAllText(oldOutput,"old result");
            using(var cancel=new CancellationTokenSource())
            {
                var task=VectorSnapshotReprojection.RunAsync(Provider(source),oldOutput,"EPSG:32650",
                    new ImmediateProgress<(int percent,string label)>(_=>cancel.Cancel()),cancel.Token);
                try { Await(task.ContinueWith(t=>{t.GetAwaiter().GetResult();return true;}));throw new Exception("Expected cancellation"); }
                catch(OperationCanceledException){ }
            }
            Check(File.ReadAllText(oldOutput)=="old result","cancelled snapshot conversion preserves existing destination");
            string invalid=Path.Combine(root,"invalid.geojson");
            File.WriteAllText(invalid,"""{"type":"Point","coordinates":[117,95]}""");
            bool failed=false;
            try { Await(VectorSnapshotReprojection.RunAsync(VectorJsonReader.Read(invalid),oldOutput,"EPSG:3857")
                .ContinueWith(t=>{t.GetAwaiter().GetResult();return true;})); }
            catch {failed=true;}
            Check(failed && File.ReadAllText(oldOutput)=="old result","failed coordinate transform preserves existing destination");
            Check(!Directory.GetFiles(root,"*.tmp").Any(),"failed/cancelled vector staging files cleaned");

            using(var driver=OSGeo.OGR.Ogr.GetDriverByName("ESRI Shapefile"))
            using(var srs=new OSGeo.OSR.SpatialReference(""))
            {
                srs.ImportFromEPSG(4326);
                string shape=Path.Combine(root,"source.shp");
                using(var ds=driver.CreateDataSource(shape,null))
                using(var layer=ds.CreateLayer("source",srs,OSGeo.OGR.wkbGeometryType.wkbPoint,null))
                using(var feature=new OSGeo.OGR.Feature(layer.GetLayerDefn()))
                using(var geometry=new OSGeo.OGR.Geometry(OSGeo.OGR.wkbGeometryType.wkbPoint))
                {geometry.AddPoint_2D(117,0);feature.SetGeometry(geometry);layer.CreateFeature(feature);}
                var converted=Convert(window,Await(DataLoader.LoadAsync(shape))!,shape,"EPSG:32650");
                Check(Math.Abs(Provider(converted).Records[0].Feature.Geometry!.Coordinate.X-500000)<1e-6,"Shapefile quick reprojection aligns correctly");
            }

            if(args.Length>0)
            {
                string before=Hash(args[0]);
                var input=Await(DataLoader.LoadAsync(args[0]))!;
                var converted=Convert(window,input,args[0],"EPSG:32650");
                var actual=Provider(converted);
                Check(actual.FeatureCount==5 && actual.Records.Sum(r=>r.Feature.Geometry!.NumGeometries)==279,"user file retains 5 features and 279 parts");
                var extent=actual.GetExtent()!;
                Check(extent.MinX>200000 && extent.MaxX<400000 && extent.MinY>2500000 && extent.MaxY<2600000,"user file now has plausible UTM50N metre coordinates");
                Check(Hash(args[0])==before,"user original unchanged after complete quick workflow");
                Console.WriteLine("User converted copy: "+actual.FilePath);
            }
            var dialog=new GeoVision.Dialogs.CrsMismatchDialog("示例区域.kml","WGS 84 / UTM zone 50N","WGS 84",true,false);
            Check(((Button)dialog.FindName("ReprojectButton")).IsEnabled,"vector dialog action enabled");
            string hint=((TextBlock)dialog.FindName("ReprojectionHint")).Text;
            Check(hint.Contains("GeoJSON") && !hint.Contains("GeoTIFF"),"vector dialog no longer claims GeoTIFF output");
            var grid=(Grid)dialog.Content;grid.Background=dialog.Background;
            grid.Measure(new Size(520,270));grid.Arrange(new Rect(0,0,520,270));grid.UpdateLayout();
            var image=new RenderTargetBitmap(520,270,96,96,PixelFormats.Pbgra32);image.Render(grid);
            var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(image));
            using(var file=File.Create(Path.Combine(root,"vector-dialog.png")))png.Save(file);
            dialog.Close();
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
        finally {if(window!=null){Method("ClearAllLayers").Invoke(window,null);window.Close();}}
    }
    sealed class ImmediateProgress<T>(Action<T> action):IProgress<T>{public void Report(T value)=>action(value);}
}
