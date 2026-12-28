using System.IO;
using GeoVision.Services;
using Mapsui;
using OSGeo.GDAL;
using OSGeo.OSR;

internal static class ScopeTests
{
    static void Check(bool passed,string label){if(!passed)throw new Exception(label);Console.WriteLine("PASS "+label);}
    static AiViewScope Rect(string crs,double l,double b,double r,double t)=>new(crs,[new(l,t),new(r,t),new(r,b),new(l,b)]);
    public static void Run(){
        string dir=Directory.CreateTempSubdirectory("GeoVision-scope-").FullName;
        string file=Path.Combine(dir,"范围.tif");
        using var epsg=new SpatialReference("");epsg.ImportFromEPSG(3857);epsg.ExportToWkt(out var wkt,[]);
        using var driver=Gdal.GetDriverByName("GTiff");
        double[] gt=[100000,10,0,200000,0,-10];
        using(var ds=driver.Create(file,80,50,1,DataType.GDT_Byte,[])){
            ds.SetProjection(wkt);ds.SetGeoTransform(gt);
            using var band=ds.GetRasterBand(1);
            byte[] values=Enumerable.Range(0,4000).Select(i=>(byte)(1+i%199)).ToArray();
            band.WriteRaster(0,0,80,50,values,80,50,0,0);
        }
        var scope=Rect("EPSG:3857",100210,199730,100410,199860);
        var p=LocalAiService.Inspect(file,"",default,scope);
        Check(p.Window is {X:21,Y:14,Width:20,Height:13,Ring:null},"pixel-aligned locked bounds map to exact native window");
        var preview=LocalAiService.Prepare(file,"",default,scope);
        var bytes=new byte[p.Width*p.Height*3];preview.Image.CopyPixels(bytes,p.Width*3,0);
        Check(bytes[0]==1+(14*80+21)%199 && bytes[^1]==1+(26*80+40)%199,"preview contains actual source edge pixels");
        static double Lon(double m)=>m/6378137*180/Math.PI;
        static double Lat(double m)=>Math.Atan(Math.Sinh(m/6378137))*180/Math.PI;
        var geo=Rect("EPSG:4326",Lon(100210),Lat(199730),Lon(100410),Lat(199860));
        var gp=LocalAiService.Inspect(file,"",default,geo);
        Check(gp.Window is {X:21,Y:14,Width:20,Height:13},"WGS84 map to projected source uses GIS axis order");
        var partial=LocalAiService.Inspect(file,"",default,Rect("EPSG:3857",99900,199800,100210,200080));
        Check(partial.Window is {X:0,Y:0,Width:21,Height:20},"partial overlap clipped to native raster");
        string vrt=Path.Combine(dir,"display.vrt");
        using(var source=Gdal.Open(file,Access.GA_ReadOnly))using(var vd=Gdal.GetDriverByName("VRT"))
        using(var v=vd.CreateCopy(vrt,source,0,[],null,null)){
            v.SetMetadataItem("GEOVISION_DISPLAY_VRT","YES","");v.SetMetadataItem("GEOVISION_SOURCE_PATH",file,"");
            v.SetGeoTransform([100000,20,0,200000,0,-20]);
        }
        var vp=LocalAiService.Inspect(vrt,"",default,geo);
        Check(vp.SourcePath==file && vp.Window is {X:21,Y:14,Width:20,Height:13},"display VRT mapped back to original raster pixels");
        gt=[100000,10,4,200000,3,-10];
        using(var ds=Gdal.Open(file,Access.GA_Update))ds.SetGeoTransform(gt);
        var rotated=LocalAiService.Prepare(file,"",default,scope);var window=rotated.Plan.Window!;
        bytes=new byte[window.Width*window.Height*3];rotated.Image.CopyPixels(bytes,window.Width*3,0);
        int omitted=0,kept=0;
        for(int y=0;y<window.Height;y++)for(int x=0;x<window.Width;x++){
            double col=window.X+x+.5,row=window.Y+y+.5;
            double wx=gt[0]+gt[1]*col+gt[2]*row,wy=gt[3]+gt[4]*col+gt[5]*row;
            if(wx==100210||wx==100410||wy==199730||wy==199860)continue;
            bool inside=wx>100210 && wx<100410 && wy>199730 && wy<199860;
            int actual=bytes[(y*window.Width+x)*3],expected=inside?1+((window.Y+y)*80+window.X+x)%199:0;
            if(actual!=expected)throw new Exception("rotated world/pixel membership mismatch");
            if(inside)kept++;else omitted++;
        }
        Check(window.Ring!=null && omitted>0 && kept>0,"rotated native pixel grid masks only the exterior");
        using(var ds=Gdal.Open(file,Access.GA_Update))ds.SetProjection("");
        try{LocalAiService.Inspect(file,"",default,scope);throw new Exception("missing CRS accepted");}
        catch(InvalidDataException){Check(true,"missing geolocation rejected in view mode");}
        Check(LocalAiService.Inspect(file,"",default).Window==null,"whole-image inference still available without geolocation");
    }
}
