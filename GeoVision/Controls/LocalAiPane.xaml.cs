using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using GeoVision.Dialogs;
using GeoVision.Services;
using Microsoft.Win32;

namespace GeoVision.Controls;

public partial class LocalAiPane : UserControl
{
    private readonly bool _segment;
    private CancellationTokenSource? _job;
    private byte[]? _overlay;
    private readonly Func<string?> _blockReason;
    private readonly Func<string?> _selectedRaster;
    private readonly Func<AiViewScope> _captureView;
    internal AiViewScope? LockedScope {get;private set;}
    internal event Action? ScopeChanged;
    private AiViewScope? GetScope()=>ScopeMode.SelectedIndex==0 ? null :
        LockedScope ?? throw new InvalidOperationException("没有可用的锁定范围，请点击“更新范围”或选择整幅影像。");
    private TaskCompletionSource? _completion;
    private bool _refreshing;
    private CancellationTokenSource? _inspection;
    private (string Path,string Bands) _inputKey=("", "");
    private bool _summaryReady;
    private bool _resultZoomed;
    internal bool IsBusy => _job!=null;
    internal event Action? HideRequested;

    internal LocalAiPane(bool segment, Func<string?> blockReason, Func<string?> selectedRaster,Func<AiViewScope> captureView)
    {
        InitializeComponent();
        _segment=segment;
        _blockReason=blockReason;
        _selectedRaster=selectedRaster;
        _captureView=captureView;
        ScopeMode.SelectionChanged+=(_,_)=>ChangeScope();
        PaneTitle.Text=segment ? "地物分割" : "影像问答";
        ModelLabel.Text=segment ? "GRASP  ·  本地推理" : "RS-OPSD 8B  ·  本地推理";
        Intro.Visibility=segment ? Visibility.Visible : Visibility.Collapsed;
        if(segment) Intro.Text="描述一个目标，模型会定位目标并生成分割对照叠加图。";
        PromptLabel.Text=segment ? "目标描述" : "问题";
        ResultTitle.Text=segment ? "分割结果 · 原图与叠加对照" : "模型回答";
        RunButton.Content=segment ? "开始分割" : "开始问答";
        SaveButton.Visibility=segment ? Visibility.Visible : Visibility.Collapsed;
        Answer.Visibility=segment ? Visibility.Collapsed : Visibility.Visible;
        OverlayScroll.Visibility=segment ? Visibility.Visible : Visibility.Collapsed;
        Status.Text="本地 GPU 推理，不上传影像。";
        Loaded+=(_,_)=>{SyncInput(); ScheduleSummary(); RevealResult();};
        Unloaded+=(_,_)=>CancelInspection();
        Inputs.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent,
            new System.Windows.Controls.TextChangedEventHandler((_,_)=>{
                if(_job!=null || _refreshing) return;
                // A revised question invalidates the answer, not the image already prepared.
                SyncInput(); ClearResult(); Status.Text="输入已更改，可直接运行。";
            }));
    }
    internal void ClearPromptOnOpen()
    {
        // A fresh prompt is not an edit to the last result. A running job
        // already captured its own prompt before starting the worker.
        if(Prompt.Text.Length==0) return;
        _refreshing=true;
        try{Prompt.Clear();}finally{_refreshing=false;}
    }

    private void SyncInput()
    {
        var current=(Path:PathBox.Text.Trim().Trim('"'),Bands:Bands.Text.Trim());
        if(_inputKey==current)return;
        _inputKey=current; CancelInspection(); _summaryReady=false;
        InputImage.Source=null; SetPreviewVisible(false); ClearResult();
        Info.Text=current.Path.Length==0 ? "模型输入：未选择影像" : "模型输入：读取范围中…";
        ScheduleSummary();
    }
    private void OnRefreshScope(object sender,RoutedEventArgs e)=>ChangeScope();
    private void ChangeScope(){
        bool view=ScopeMode.SelectedIndex==1;
        RefreshScopeButton.Visibility=ScopeHint.Visibility=view ? Visibility.Visible : Visibility.Collapsed;
        CancelInspection(); _summaryReady=false; LockedScope=null; ClearResult();
        InputImage.Source=null; SetPreviewVisible(false);
        if(view){
            try{
                LockedScope=_captureView();
                ScopeHint.Text="已锁定蓝色边界。平移、缩放不会改变本次范围。";
            }catch(Exception ex){ScopeHint.Text=ex.Message;}
        }
        ScopeChanged?.Invoke();
        Info.Text=view ? "模型输入：当前视图区" : "模型输入：整幅影像";
        Status.Text=view && LockedScope==null ? "范围未锁定；不会回退到整幅推理。" : "范围已更改，可预览或运行。";
        ScheduleSummary();
    }
    private void CancelInspection(){_inspection?.Cancel();_inspection=null;}
    // Only the metadata is needed for the collapsed row. Debounce editable paths and
    // ignore superseded reads; no preview pixels or GPU process are created here.
    private async void ScheduleSummary()
    {
        if(!IsLoaded || IsBusy || _summaryReady || _inspection!=null || _inputKey.Path.Length==0)return;
        using var request=new CancellationTokenSource();
        _inspection=request;
        var (path,bands)=_inputKey;
        try{
            await Task.Delay(220,request.Token);
            var scope=GetScope();
            var plan=await Task.Run(()=>LocalAiService.Inspect(path,bands,request.Token,scope),request.Token);
            request.Token.ThrowIfCancellationRequested();
            Info.Text="模型输入："+plan.InputDimensions; _summaryReady=true;
        }catch(OperationCanceledException){}
        catch(Exception ex){if(!request.IsCancellationRequested)Info.Text="模型输入："+ex.Message;}
        finally{if(_inspection==request)_inspection=null;}
    }
    internal void RefreshLayers(IReadOnlyList<RasterLayerInfo> layers, string? preferred)
    {
        if(IsBusy) return;
        var paths=layers.Select(x=>x.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string chosen=PathBox.Text;
        if(string.IsNullOrWhiteSpace(chosen)) chosen=preferred ?? paths.FirstOrDefault() ?? "";
        _refreshing=true;
        try{
            if(!PathBox.Items.Cast<string>().SequenceEqual(paths,StringComparer.OrdinalIgnoreCase)){
                PathBox.ItemsSource=paths;
                PathBox.SelectedIndex=Array.FindIndex(paths,p=>string.Equals(p,chosen,StringComparison.OrdinalIgnoreCase));
            }
            if(PathBox.Text!=chosen)PathBox.Text=chosen;
        }finally{_refreshing=false;}
        SyncInput();
    }
    private void OnHide(object sender,RoutedEventArgs e)=>HideRequested?.Invoke();
    private void OnUseSelected(object sender,RoutedEventArgs e){
        if(_selectedRaster() is not string path){Status.Text="请先在左侧图层列表中选中一个栅格。";return;}
        PathBox.Text=path;
    }
    private void ClearResult(){
        _overlay=null; SaveButton.IsEnabled=false; Answer.Clear(); Overlay.Source=null; ResultHint.Visibility=Visibility.Visible;
        BasisText.Clear(); BasisPanel.Visibility=Visibility.Collapsed;
        ZoomResultButton.Visibility=Visibility.Collapsed; SetResultZoom(false);
    }
    private void SetResultZoom(bool zoom){
        _resultZoomed=zoom;
        OverlayScroll.HorizontalScrollBarVisibility=zoom ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        Overlay.Width=zoom && Overlay.Source is BitmapSource bitmap ? bitmap.PixelWidth : double.NaN;
        ZoomResultButton.Content=zoom ? "适应宽度" : "放大结果";
        if(!zoom)OverlayScroll.ScrollToLeftEnd();
    }
    private void OnZoomResult(object sender,RoutedEventArgs e){if(_overlay!=null)SetResultZoom(!_resultZoomed);}
    private void RevealResult(){
        if(IsVisible && ResultHint.Visibility==Visibility.Collapsed)
            _ = Dispatcher.InvokeAsync(()=>{
                if(!IsVisible || ResultHint.Visibility!=Visibility.Collapsed)return;
                if(_segment && BasisPanel.IsVisible)BasisPanel.BringIntoView();
                else ResultCard.BringIntoView();
            },
                System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void Browse(object sender,RoutedEventArgs e){
        var dlg=new OpenFileDialog{Title="选择本地影像",Filter="影像|*.tif;*.tiff;*.vrt;*.img;*.jp2;*.jpg;*.jpeg;*.png;*.bmp|所有文件|*.*"};
        if(dlg.ShowDialog(Window.GetWindow(this))==true){PathBox.SelectedIndex=-1; PathBox.Text=dlg.FileName;}
    }
    private void SetPreviewVisible(bool visible){
        PreviewBox.Visibility=visible ? Visibility.Visible : Visibility.Collapsed;
        PreviewButton.Content=visible ? "收起预览" : "查看预览";
    }
    private async void OnPreview(object sender,RoutedEventArgs e){
        if(!IsBusy)SyncInput();
        if(InputImage.Source!=null){SetPreviewVisible(PreviewBox.Visibility!=Visibility.Visible);return;}
        await ExecuteAsync(false);
    }
    private async void OnRun(object sender,RoutedEventArgs e)=>await ExecuteAsync(true);
    private async Task ExecuteAsync(bool run)
    {
        if(_job!=null) return;
        if(_blockReason() is string blocked){Status.Text=blocked;return;}
        SyncInput();
        string path=_inputKey.Path, bands=_inputKey.Bands, prompt=Prompt.Text.Trim();
        if(run && prompt.Length==0){Status.Text="请先输入问题或目标描述。";return;}
        using var job=new CancellationTokenSource();
        _job=job; _completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancelInspection();
        if(run)ClearResult();
        Inputs.IsEnabled=PreviewButton.IsEnabled=RunButton.IsEnabled=false;
        CancelButton.IsEnabled=true; BusyBar.Visibility=Visibility.Visible; BusyBar.IsIndeterminate=true;
        try{
            var scope=GetScope();
            if(!run){
                Status.Text="正在读取显示预览…";
                var preview=await Task.Run(()=>LocalAiService.Prepare(path,bands,job.Token,scope),job.Token);
                job.Token.ThrowIfCancellationRequested();
                InputImage.Source=preview.Image; Info.Text="模型输入："+preview.Plan.InputDimensions; _summaryReady=true;
                SetPreviewVisible(true); Status.Text="显示预览就绪；推理仍从原文件读取。";return;
            }
            Status.Text="正在检查原始栅格…";
            var plan=await Task.Run(()=>LocalAiService.Inspect(path,bands,job.Token,scope),job.Token);
            job.Token.ThrowIfCancellationRequested();
            Info.Text="模型输入："+plan.InputDimensions; _summaryReady=true;
            PreviewButton.IsEnabled=InputImage.Source!=null;
            Status.Text=_segment ? "正在分割目标并准备中文定位说明，请稍候…" : "正在加载本地模型并推理，请稍候…";
            var result=await Task.Run(()=>LocalAiService.RunAsync(_segment,plan,prompt,job.Token),job.Token);
            job.Token.ThrowIfCancellationRequested();
            if(result.Overlay!=null){
                var bitmap=new BitmapImage();
                using var stream=new MemoryStream(result.Overlay);
                bitmap.BeginInit(); bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.StreamSource=stream;bitmap.EndInit();bitmap.Freeze();
                _overlay=result.Overlay; Overlay.Source=bitmap; SaveButton.IsEnabled=true;
                BasisText.Text=result.Basis; BasisPanel.Visibility=Visibility.Visible;
                ZoomResultButton.Visibility=Visibility.Visible;
            } else Answer.Text=result.Answer;
            ResultHint.Visibility=Visibility.Collapsed;
            RevealResult();
            Status.Text=result.ContextLimitReached ? "已达到模型上下文上限，回答可能未完。" : "推理完成，模型进程已退出。";
        }catch(OperationCanceledException){Status.Text="已取消。";}
        catch(Exception ex){Status.Text=$"任务失败：{ex.Message}";}
        finally{
            _job=null; Inputs.IsEnabled=PreviewButton.IsEnabled=RunButton.IsEnabled=true;
            CancelButton.IsEnabled=false; BusyBar.IsIndeterminate=false; BusyBar.Visibility=Visibility.Hidden;
            _completion!.TrySetResult(); _completion=null;
        }
    }
    private void OnCancel(object sender,RoutedEventArgs e){CancelButton.IsEnabled=false;Status.Text="正在取消…";_job?.Cancel();}
    internal Task StopAsync(){
        var done=_completion?.Task ?? Task.CompletedTask;
        _job?.Cancel();
        return done;
    }
    private void OnSave(object sender,RoutedEventArgs e){
        if(_overlay==null)return;
        var dlg=new SaveFileDialog{Title="另存为新的分割展示图",Filter="PNG 图片|*.png",DefaultExt=".png",FileName="GRASP-分割.png"};
        if(dlg.ShowDialog(Window.GetWindow(this))!=true)return;
        try{using var f=new FileStream(dlg.FileName,FileMode.CreateNew);f.Write(_overlay); Status.Text="已另存为 "+dlg.FileName;}
        catch(Exception ex){MessageBox.Show(Window.GetWindow(this),"请另选一个新文件名。"+ex.Message,"保存结果");}
    }
}
