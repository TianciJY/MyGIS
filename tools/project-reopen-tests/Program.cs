using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using GeoVision;
using GeoVision.Models;
using GeoVision.Providers;
using GeoVision.Services;
using Mapsui.Layers;
using MaxRev.Gdal.Core;
using OSGeo.GDAL;
using OSGeo.OSR;

static class Program
{
    const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static MainWindow window = null!;
    static object? Call(string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, Flags)!.Invoke(window, args);
    static IEnumerable<LayerItem> Items => (IEnumerable<LayerItem>)typeof(MainWindow)
        .GetField("_layerItems", Flags)!.GetValue(window)!;
    static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }
    static T Wait<T>(Task<T> task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        return task.GetAwaiter().GetResult();
    }
    static ILayer Project(string source)
    {
        var layer = Wait(DataLoader.LoadAsync(source))!;
        var result = Wait((Task<ILayer>)Call("ReprojectLayerToMapAsync", layer, source,
            layer.Name, "EPSG:32650", CancellationToken.None)!);
        window.HideProgress();
        Call("AddLayerToRenderer", result);
        Call("AddLayerItem", result);
        return result;
    }
    static ProjectFile Save(string file)
    {
        var model = (ProjectFile)Call("BuildProject", file)!;
        // Same serializer/atomic writer as desktop, without touching recent projects.
        typeof(ProjectFile).Assembly.GetType("GeoVision.Services.ProjectStorage")!
            .GetMethod("Write", Flags)!.Invoke(null, [file, model]);
        return JsonSerializer.Deserialize<ProjectFile>(File.ReadAllText(file))!;
    }
    static ProjectFile Read(string file) => (ProjectFile)Call("ReadProjectFile", file)!;
    static void Restore(string file) => Check(Wait((Task<bool>)Call("RestoreProjectAsync", Read(file))!),
        "restored all layers from " + Path.GetFileName(file));
    static GdalRasterProvider Raster(ILayer layer) => (GdalRasterProvider)Call("GetRasterProvider", layer)!;
    static VectorFeatureProvider Vector(ILayer layer) => (VectorFeatureProvider)Call("GetVectorProvider", layer)!;
    static void CreateImage(string file)
    {
        using var driver = Gdal.GetDriverByName("GTiff");
        using var ds = driver.Create(file, 96, 96, 3, DataType.GDT_Byte, []);
        using var srs = new SpatialReference("");
        srs.ImportFromEPSG(4326);
        srs.ExportToWkt(out var wkt, []);
        ds.SetProjection(wkt);
        ds.SetGeoTransform([116.995, .0001, 0, 22.005, 0, -.0001]);
        for (int i = 1; i <= 3; i++)
        {
            using var band = ds.GetRasterBand(i);
            byte[] values = Enumerable.Range(0, 96*96).Select(k => (byte)(i * 10 + k % 96)).ToArray();
            band.WriteRaster(0, 0, 96, 96, values, 96, 96, 0, 0);
        }
        ds.BuildOverviews("AVERAGE", [2,4]);
    }
    static void CreateShape(string file)
    {
        using var driver = OSGeo.OGR.Ogr.GetDriverByName("ESRI Shapefile");
        using var srs = new SpatialReference("");
        srs.ImportFromEPSG(4326);
        using var ds = driver.CreateDataSource(file,null);
        using var layer = ds.CreateLayer("sample",srs,OSGeo.OGR.wkbGeometryType.wkbPoint,null);
        using var feature = new OSGeo.OGR.Feature(layer.GetLayerDefn());
        using var geometry = new OSGeo.OGR.Geometry(OSGeo.OGR.wkbGeometryType.wkbPoint);
        geometry.AddPoint_2D(117,22);
        feature.SetGeometry(geometry);
        layer.CreateFeature(feature);
    }
    static void Clear() => Call("ClearAllLayers");
    static void RemoveTestViews(string raster, params string[] vectors)
    {
        Clear();
        VirtualRasterReprojectionService.DeleteCache(raster);
        foreach (string file in vectors)
        {
            if (Path.GetDirectoryName(file) != Path.Combine(Path.GetTempPath(),"GeoVision","reprojected")
                || !Path.GetFileName(file).Contains("_to_EPSG_32650_"))
                throw new InvalidOperationException("Not a test display snapshot: " + file);
            File.Delete(file);
        }
        Check(!File.Exists(raster) && !vectors.Any(File.Exists), "only the test views were removed");
    }
    [STAThread]
    static int Main()
    {
        try
        {
            GdalBase.ConfigureAll();
            var app = new App();
            app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            window = new MainWindow { Left=-20000, Top=-20000, Width=1040, Height=740,
                ShowInTaskbar=false, ShowActivated=false, WindowStartupLocation=WindowStartupLocation.Manual };
            window.Show();
            string root = Directory.CreateTempSubdirectory("GeoVision-reopen-").FullName;
            string folder = Directory.CreateDirectory(Path.Combine(root,"含 空格")).FullName;
            string tif = Path.Combine(folder,"原图.tif"), kml = Path.Combine(folder,"林区.kml");
            string geo = Path.Combine(folder,"样点.geojson"), file = Path.Combine(folder,"实验.geovision");
            CreateImage(tif);
            File.WriteAllText(kml, """<kml xmlns="http://www.opengis.net/kml/2.2"><Document><Placemark><name>林区</name><Point><coordinates>117,22</coordinates></Point></Placemark></Document></kml>""");
            File.WriteAllText(geo, """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"control"},"geometry":{"type":"Point","coordinates":[117,22]}}]}""");
            string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            string[] original = [tif,kml,geo];
            var hashes = original.Select(Hash).ToArray();
            typeof(MainWindow).GetField("_mapCrs", Flags)!.SetValue(window, "EPSG:32650");
            var ras = Raster(Project(tif));
            ras.ChangeBands([2,1,3]);
            ras.ChangeOpacity(.42);
            var k = Project(kml);
            k.Enabled=false;
            var j = Project(geo);
            string vrt=ras.FilePath, tmpK=Vector(k).FilePath, tmpJ=Vector(j).FilePath;
            var saved = Save(file);
            Check(saved.Version==3 && saved.MapCrs=="EPSG:32650" && saved.Layers.Count==3 &&
                saved.Layers.All(e=>e.DisplayCrs=="EPSG:32650") &&
                saved.Layers.Select(e=>e.FilePath).SequenceEqual(original.Select(Path.GetFileName)),
                "project has only original relative paths and target CRSs");
            Check(!saved.Layers[1].IsVisible, "invisible layer saved");
            string legacyFile=Path.Combine(folder,"旧版.geovision");
            File.WriteAllText(legacyFile, JsonSerializer.Serialize(new ProjectFile {Version=2, Layers=[
                new LayerEntry {Name="旧栅格", FilePath=vrt,Type="raster"},
                new LayerEntry {Name="旧矢量", FilePath=tmpK,Type="vector"}]}));
            Clear();
            var legacy=Read(legacyFile);
            Check(legacy.Layers[0].FilePath==tif && legacy.Layers[0].DisplayCrs=="EPSG:32650",
                "v2 managed VRT metadata identifies original raster");
            Restore(legacyFile);
            string migrated=Path.Combine(folder,"已迁移.geovision");
            var upgrade=Save(migrated);
            Check(upgrade.Layers[1].FilePath.StartsWith("已迁移.geovision.data") &&
                  File.Exists(Read(migrated).Layers[1].FilePath),"untraceable v2 vector is preserved beside project");
            string legacyVrt=Raster(Items.Last().Layer!).FilePath;
            RemoveTestViews(legacyVrt);
            RemoveTestViews(vrt,tmpK,tmpJ);
            Restore(migrated);
            Check(Vector(Items.First().Layer!).FeatureCount==1, "migrated vector survives deleted old cache");
            RemoveTestViews(Raster(Items.Last().Layer!).FilePath);
            string moved=Directory.CreateDirectory(Path.Combine(root,"新位置")).FullName;
            foreach (string src in original.Append(file)) File.Copy(src, Path.Combine(moved,Path.GetFileName(src)));
            file=Path.Combine(moved,Path.GetFileName(file));
            Restore(file);
            var layers=Items.Select(it=>it.Layer!).ToArray();
            Check(layers.Select(l=>l.Name).SequenceEqual(original.Reverse().Select(Path.GetFileName)) &&
                !layers[1].Enabled && layers[2].Enabled, "draw order, names and visibility restored");
            var rr=Raster(layers[2]);
            Check(rr.FilePath!=vrt && rr.RasterCrs=="EPSG:32650" &&
                rr.SourceBandIndexes.SequenceEqual(new[]{2,1,3}) && Math.Abs(rr.Opacity-.42)<1e-6,
                "rebuilt raster view, RGB order and opacity");
            foreach (var layer in layers.Take(2))
            {
                var v=Vector(layer);
                Check(v.CRS=="EPSG:32650" && v.FeatureCount==1 &&
                    Math.Abs(v.Records[0].Feature.Geometry!.Coordinate.X-500000)<.01,
                    "rebuilt projected geometry at correct UTM easting: "+layer.Name);
            }
            var resaved=Save(file);
            Check(resaved.Layers.Select(l=>l.FilePath).SequenceEqual(saved.Layers.Select(l=>l.FilePath)) &&
                  resaved.Layers.All(l=>l.DisplayCrs=="EPSG:32650"),"resave retains source, not the new cache");
            RemoveTestViews(rr.FilePath,Vector(layers[0]).FilePath,Vector(layers[1]).FilePath);
            var onlyKml=Read(file);
            onlyKml.Layers=[onlyKml.Layers[1]];
            Check(Wait((Task<bool>)Call("RestoreProjectAsync",onlyKml)!) &&
                Vector(Items.Single().Layer!).CRS=="EPSG:32650","projection works without a base layer");
            string lastVector=Vector(Items.Single().Layer!).FilePath;
            Clear();
            Check(!File.Exists(lastVector),"closing the restored layer releases its new temporary copy");
            string shape=Path.Combine(folder,"sample.shp");
            CreateShape(shape);
            var shapeLayer=Project(shape);
            string cachedShape=Vector(shapeLayer).FilePath;
            string shapeProject=Path.Combine(folder,"shape.geovision");
            Check(Save(shapeProject).Layers.Single().FilePath=="sample.shp","Shapefile project stores the .shp source");
            Clear();
            Check(Path.GetDirectoryName(cachedShape)==Path.Combine(Path.GetTempPath(),"GeoVision","reprojected") &&
                Path.GetExtension(cachedShape)==".geojson","Shapefile display path is a disposable GeoJSON");
            File.Delete(cachedShape);
            Restore(shapeProject);
            Check(Vector(Items.Single().Layer!).CRS=="EPSG:32650" &&
                Math.Abs(Vector(Items.Single().Layer!).Records[0].Feature.Geometry!.Coordinate.X-500000)<.01,
                "Shapefile restored in projected coordinates");
            var incomplete=Read(file);
            incomplete.Layers[0].FilePath=Path.Combine(moved,"missing.tif");
            string before=Hash(file);
            Check(!Wait((Task<bool>)Call("RestoreProjectAsync",incomplete)!) && Items.Count()==2 &&
                typeof(MainWindow).GetField("_currentProjectPath",Flags)!.GetValue(window)==null && Hash(file)==before,
                "skipping a missing layer does not silently retarget save to the original project");
            Clear();
            var normal=Wait(DataLoader.LoadAsync(geo))!;
            Call("AddLayerToRenderer",normal);
            Call("AddLayerItem",normal);
            var plain=Save(Path.Combine(folder,"普通.geovision")).Layers.Single();
            Check(plain.DisplayCrs==null && plain.FilePath=="样点.geojson","ordinary GeoJSON stays a direct reference");
            Check(original.Select(Hash).SequenceEqual(hashes),"all original inputs unchanged");
            Console.WriteLine("SUCCESS: "+root);
            return 0;
        }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { if(window!=null){Clear(); window.Close();} }
    }
}
