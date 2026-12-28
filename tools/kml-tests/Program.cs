using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using GeoVision.Models;
using GeoVision.Providers;
using GeoVision.Services;
using Mapsui;
using Mapsui.Layers;
using MaxRev.Gdal.Core;
using NetTopologySuite.Geometries;
using OSGeo.OGR;
using Layer = Mapsui.Layers.Layer;
using Point = NetTopologySuite.Geometries.Point;

static class Program
{
    static int checks;
    static void Check(bool ok, string message)
    { if (!ok) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }
    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    static MethodInfo Method(string name) => typeof(GeoVision.MainWindow).GetMethod(name,
        BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)!;

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            GdalBase.ConfigureAll();
            string root = Path.Combine(Path.GetTempPath(), "GeoVisionKmlTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string fixture = Path.Combine(root, "中文示例.KML");
            File.WriteAllText(fixture, """
                <?xml version="1.0" encoding="UTF-8"?>
                <kml xmlns="http://www.opengis.net/kml/2.2"><Document><name>示例</name>
                <Folder><name>点和线</name>
                  <Placemark><name>中文点</name><ExtendedData><Data name="业务编号"><value>林-001</value></Data><Data name="管理单位"><value>林场甲</value></Data><Data name="Name"><value>业务名称</value></Data></ExtendedData><Point><coordinates>102.7,25.1,30</coordinates></Point></Placemark>
                  <Placemark><name>线</name><LineString><coordinates>102.7,25.1,0 102.8,25.2,0</coordinates></LineString></Placemark>
                  <Placemark><name>无几何属性记录</name></Placemark>
                </Folder>
                <Folder><name>面</name>
                  <Placemark><name>带孔洞的面</name><Polygon>
                    <outerBoundaryIs><LinearRing><coordinates>102,25,0 103,25,0 103,26,0 102,26,0 102,25,0</coordinates></LinearRing></outerBoundaryIs>
                    <innerBoundaryIs><LinearRing><coordinates>102.2,25.2,0 102.2,25.4,0 102.4,25.4,0 102.4,25.2,0 102.2,25.2,0</coordinates></LinearRing></innerBoundaryIs>
                  </Polygon></Placemark>
                  <Placemark><name>组合几何</name><MultiGeometry>
                    <Point><coordinates>102.9,25.3,0</coordinates></Point>
                    <Polygon><outerBoundaryIs><LinearRing><coordinates>104,25,0 105,25,0 105,26,0 104,25,0</coordinates></LinearRing></outerBoundaryIs></Polygon>
                  </MultiGeometry></Placemark>
                </Folder></Document></kml>
                """);
            string original = Hash(fixture);
            Check(DataLoader.IsSupported(fixture) && DataLoader.GetFilter().Contains("*.kml"), "KML extension and Add Data filter enabled");
            var layer = (Layer)DataLoader.LoadAsync(fixture).GetAwaiter().GetResult()!;
            var provider = (KmlVectorProvider)layer.DataSource!;
            Check(provider.FeatureCount == 5, "all folders and null-geometry records retained");
            Check(provider.Records.Select(r => r.Folder).Distinct().Count() == 2, "folder origin retained");
            Check(provider.CRS == "EPSG:4326", "KML WGS84 CRS recognized");
            var point = provider.Records.Select(r => r.Feature.Geometry).OfType<Point>().Single();
            Check(Math.Abs(point.X - 102.7) < 1e-9 && Math.Abs(point.Y - 25.1) < 1e-9, "longitude and latitude are not swapped");
            Check(point.Coordinate.Z == 30, "altitude coordinate retained in geometry");
            var polygon = provider.Records.Select(r => r.Feature.Geometry).OfType<Polygon>().Single();
            Check(polygon.NumInteriorRings == 1, "polygon hole retained");
            Check(provider.Records.Any(r => r.Feature.Geometry is GeometryCollection), "MultiGeometry retained");
            var table = provider.CreateAttributeTable();
            Check(table.Rows.Count == 5 && table.Columns.Contains("Name"), "attribute table contains all records and names");
            Check(provider.Records.Any(r => r.Feature.Fields.Contains("业务编号") && Equals(r.Feature["业务编号"], "林-001")), "ExtendedData UTF8 fields retained");
            Check(provider.Records.Any(r => r.Feature.Fields.Contains("管理单位") && Equals(r.Feature["管理单位"], "林场甲")), "same-length Chinese fields do not collide");
            Check(provider.Records.Any(r => r.Feature.Fields.Contains("ExtendedData:Name") && Equals(r.Feature["ExtendedData:Name"], "业务名称")), "custom Name does not overwrite Placemark name");
            Check(provider.GetExtent() is { MinX: <= 102, MaxX: >= 105 }, "extent spans every folder");
            Check(provider.GetFeaturesInView(new MRect(102.69,25.09,102.71,25.11)).Any(), "features queryable for identify");
            var mixed = provider.Records.Single(r => Equals(r.Feature["Name"], "组合几何"));
            Check((double?)Method("GetVectorHitScore").Invoke(null,[mixed.Feature,new Point(102.9,25.3),0.0001]) == 0,
                "identify supports mixed MultiGeometry without topology exceptions");
            var holed = provider.Records.Single(r => Equals(r.Feature["Name"], "带孔洞的面"));
            Check(Method("GetVectorHitScore").Invoke(null,[holed.Feature,new Point(102.3,25.3),0.0001]) == null,
                "identify does not select the interior of a polygon hole");
            Check((string?)Method("GetLayerCrs").Invoke(null, [layer]) == "EPSG:4326", "main window CRS integration");
            Check((string?)Method("GetVectorFilePath").Invoke(null, [layer]) == Path.GetFullPath(fixture), "project retains original KML source path");
            var item = new LayerItem { Name = layer.Name, Layer = layer };
            Check(Method("CreateVectorClipLayerInfo").Invoke(null, [item]) != null, "KML available as clipping boundary");
            var project = new ProjectFile { Version = 2, Layers = [new LayerEntry {
                Name=layer.Name, Type="vector", FilePath=(string)Method("ToProjectLayerPath").Invoke(null,[root,provider.FilePath])! }] };
            string projectFile = Path.Combine(root,"reload.geovision");
            File.WriteAllText(projectFile,JsonSerializer.Serialize(project));
            var saved = JsonSerializer.Deserialize<ProjectFile>(File.ReadAllText(projectFile))!;
            string resolved=(string)Method("ResolveProjectLayerPath").Invoke(null,[root,saved.Layers[0].FilePath])!;
            Check(((KmlVectorProvider)((Layer)DataLoader.LoadAsync(resolved).Result!).DataSource!).FeatureCount==5, "project path round-trip reloads KML");

            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try { KmlReader.Read(fixture,token:cancelled.Token); throw new Exception("Expected cancellation"); }
                catch (OperationCanceledException) { Check(true,"KML loading cancellation honored"); }
            }
            foreach (var (name, xml) in new[] {
                ("network", "<kml xmlns='http://www.opengis.net/kml/2.2'><NetworkLink><Link><href>http://127.0.0.1:9/never-fetch</href></Link></NetworkLink></kml>"),
                ("dtd", "<!DOCTYPE kml [<!ENTITY external SYSTEM 'file:///D:/never-read'>]><kml>&external;</kml>"),
                ("overlay", "<kml><GroundOverlay/></kml>"),
                ("external-schema", "<kml><Placemark><ExtendedData><SchemaData schemaUrl='http://127.0.0.1:9/never-fetch'/></ExtendedData></Placemark></kml>"),
                ("invalid", "<kml><Placemark></kml>") })
            {
                string bad = Path.Combine(root,name+".kml"); File.WriteAllText(bad,xml);
                bool rejected=false; try { KmlReader.Read(bad); } catch { rejected=true; }
                Check(rejected, name + " is rejected without silently loading partial data");
            }
            Check(Hash(fixture)==original,"source KML unchanged");

            var application = new GeoVision.App();
            application.InitializeComponent();
            var window = new GeoVision.MainWindow();
            try
            {
                var checkedLayer = (Task<ILayer?>)Method("ResolveCrsMismatchAsync").Invoke(window,
                    [layer,fixture,layer.Name,CancellationToken.None])!;
                checkedLayer.GetAwaiter().GetResult();
                Method("AddLayerToRenderer").Invoke(window,[layer]);
                Method("AddLayerItem").Invoke(window,[layer]);
                var layers = (System.Collections.ObjectModel.ObservableCollection<LayerItem>)typeof(GeoVision.MainWindow)
                    .GetField("_layerItems",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
                Check(layers.Single().LayerGroup=="矢量图层" && layers.Single().LayerTypeLabel.Contains("5"), "KML listed as vector with feature count");
                string boundary=(string)Method("CreateCutlineJson").Invoke(window,[fixture])!;
                using var document=JsonDocument.Parse(File.ReadAllText(boundary));
                Check(document.RootElement.GetProperty("geometries").GetArrayLength()==2, "cutline includes polygons nested in MultiGeometry");
                Check(document.RootElement.GetProperty("geometries")[0].GetProperty("coordinates").GetArrayLength()==2, "cutline preserves polygon hole");
                Check(document.RootElement.GetProperty("crs").GetString()=="EPSG:4326", "cutline carries WGS84 CRS");
            }
            finally
            {
                Method("ClearAllLayers").Invoke(window,null);
                window.Close();
            }

            if (args.Length > 0)
            {
                string actual = args[0], before = Hash(actual);
                var actualLayer = (Layer)DataLoader.LoadAsync(actual).Result!;
                var actualProvider = (KmlVectorProvider)actualLayer.DataSource!;
                Check(actualProvider.FeatureCount == 5, "user file imports all five features");
                using var native = Ogr.Open(actual,0); using var nativeLayer = native.GetLayerByIndex(0);
                int index=0, parts=0;
                OSGeo.OGR.Feature? feature;
                while ((feature=nativeLayer.GetNextFeature())!=null)
                {
                    using(feature)
                    using(var geometry=feature.GetGeometryRef())
                    {
                        var loaded=actualProvider.Records[index++].Feature.Geometry!;
                        Check(Math.Abs(geometry.Area()-loaded.Area)<1e-10,"user geometry area retained #"+index);
                        parts+=loaded.NumGeometries;
                    }
                }
                Check(actualProvider.CreateAttributeTable().Rows.Count==5,"user attributes available");
                string projected=Path.Combine(root,"user-reprojected.geojson");
                VectorReprojectionService.RunAsync(new(actual,projected,"EPSG:3857")).GetAwaiter().GetResult();
                using(var ds=Ogr.Open(projected,0))
                using(var nativeResult=ds.GetLayerByIndex(0))
                    Check(nativeResult.GetFeatureCount(1)==5,"user KML works with vector reprojection");
                Check(Hash(actual)==before,"user KML SHA256 unchanged");
                var control = new Mapsui.UI.Wpf.MapControl();
                control.Map.CRS = "EPSG:4326";
                control.Map.Widgets.Clear();
                control.Map.Navigator.SetSize(1000,800);
                control.Map.Navigator.ZoomToBox(actualProvider.GetExtent()!, MBoxFit.Fit, 0);
                var renderLayer = new MemoryLayer { Features=actualProvider.Records.Select(r=>(IFeature)r.Feature).ToArray(), Style=actualLayer.Style };
                control.Map.Layers.Add(renderLayer);
                control.Measure(new Size(1000,800)); control.Arrange(new Rect(0,0,1000,800)); control.UpdateLayout();
                var renderer = new Mapsui.Rendering.Skia.MapRenderer();
                using var rendered = renderer.RenderToBitmapStream(control.Map,1f,Mapsui.Rendering.RenderFormat.Png,90);
                byte[] png=rendered.ToArray();
                File.WriteAllBytes(Path.Combine(root,"user-kml-render.png"),png);
                Check(png.Length>1000,"user geometry renders through the Mapsui map renderer");
                Console.WriteLine($"User file: {actualProvider.FeatureCount} features, {parts} geometry parts; extent={actualProvider.GetExtent()}");
            }
            Console.WriteLine($"SUCCESS {checks} checks; fixtures: {root}");
            return 0;
        }
        catch(Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
