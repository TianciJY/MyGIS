using System.Windows;
using System.Windows.Media;
using GeoVision.Controls;
using GeoVision.Models;
using GeoVision.Services;

namespace GeoVision;

public partial class MainWindow
{
    private readonly Dictionary<bool,LocalAiPane> _aiPanes = new();
    private double _aiWidth = 344;
    private bool _waitingForAiExit, _aiExitReady;

    private bool HasActiveAiTask => _aiPanes.Values.Any(p=>p.IsBusy);
    private void OnAiQuestion(object sender, RoutedEventArgs e) => OpenLocalAi(false);
    private void OnAiSegment(object sender, RoutedEventArgs e) => OpenLocalAi(true);

    private void OpenLocalAi(bool segment)
    {
        if (!_aiPanes.TryGetValue(segment,out var pane)){
            pane=new LocalAiPane(segment,()=>GetOperationBlockReason() ??
                (_clipSelectionActive || _clipAdjustmentActive ? "请先完成或取消地图上的矩形框选。" : null),SelectedRasterPath,CaptureAiView);
            pane.HideRequested+=HideAiDock;
            pane.ScopeChanged+=RenderAiScope;
            _aiPanes.Add(segment,pane);
        }
        if (!ReferenceEquals(AiHost.Content,pane)) pane.ClearPromptOnOpen();
        AiHost.Content=pane;
        RefreshAiInputs();
        if(AiDock.Visibility!=Visibility.Visible){
            AiGripColumn.Width=new GridLength(6);
            AiDockColumn.MinWidth=280;
            AiDockColumn.Width=new GridLength(Math.Clamp(_aiWidth,280,AiDockColumn.MaxWidth));
            AiDockGrip.Visibility=AiDock.Visibility=Visibility.Visible;
        }
        RenderAiScope();
    }

    private void RefreshAiInputs(){
        if(AiHost.Content is not LocalAiPane pane) return;
        pane.RefreshLayers(GetLoadedRasterLayerInfos(),SelectedRasterPath());
    }
    private string? SelectedRasterPath()=>GetRasterProvider((LayerListBox.SelectedItem as LayerItem)?.Layer)?.FilePath;

    private void HideAiDock(){
        if(AiDock.Visibility==Visibility.Visible && AiDockColumn.ActualWidth>=280) _aiWidth=AiDockColumn.ActualWidth;
        AiHost.Content=null;
        RenderAiScope();
        AiDockGrip.Visibility=AiDock.Visibility=Visibility.Collapsed;
        AiDockColumn.MinWidth=0;
        AiDockColumn.Width=AiGripColumn.Width=new GridLength(0);
    }

    private void OnWorkspaceDockResized(object sender, SizeChangedEventArgs e){
        AiDockColumn.MaxWidth=Math.Clamp(e.NewSize.Width-607-6,280,560);
    }

    private void OnMapWorkspaceResized(object sender, SizeChangedEventArgs e){
        // A previously widened layer list must still leave room for the map.
        LayerColumn.MaxWidth=Math.Max(240,e.NewSize.Width-7-360);
    }

    private void ResetAiDock(){
        HideAiDock();
        _aiPanes.Clear();
    }

    private AiViewScope CaptureAiView(){
        string? crs=_mapCrs ?? GetFirstKnownLayerCrs();
        double w=AiScopeCanvas.ActualWidth,h=AiScopeCanvas.ActualHeight;
        if(_layerItems.Count==0 || string.IsNullOrWhiteSpace(crs) || crs=="未知" || w<1 || h<1 ||
           MapControl.Map?.Navigator.Viewport.Resolution is not >0)
            throw new InvalidOperationException("请先加载有地图定位的图层，再锁定当前视图。");
        Point[] corners=[new(0,0),new(w,0),new(w,h),new(0,h)];
        var world=corners.Select(PolygonScreenToWorld).ToArray();
        if(world.Any(p=>!double.IsFinite(p.X)||!double.IsFinite(p.Y)))throw new InvalidOperationException("当前地图视图不可用。");
        return new(crs,world);
    }
    private void OnAiScopeCanvasSizeChanged(object sender,SizeChangedEventArgs e)=>RenderAiScope();
    private void RenderAiScope(){
        if(AiScopeOutline==null)return;
        if(AiHost?.Content is LocalAiPane { LockedScope: {} scope } && MapControl.Map!=null &&
            scope.MapCrs==(_mapCrs ?? GetFirstKnownLayerCrs())){
            AiScopeOutline.Points=new PointCollection(scope.Corners.Select(PolygonWorldToScreen));
            AiScopeOutline.Visibility=Visibility.Visible;
        }else AiScopeOutline.Visibility=Visibility.Collapsed;
    }
}
