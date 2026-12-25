using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.UTVocal;

namespace OpenUtau.App.Controls;

internal sealed class UTVConvertDialog : WorkspaceToolView {
    static string T(string key)=>ThemeManager.GetString("utvocal."+key);
    public static void Menu(Control view,USinger singer,TappedEventArgs e) {
        if(singer.SingerType!=USingerType.Classic || !singer.Found) return;
        e.Handled=true;
        var owner=TopLevel.GetTopLevel(view) as Window ??
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if(owner==null) return;
        var convert=new MenuItem {Header=T("convert")};
        var menu=new ContextMenu {Items={convert}};
        menu[!BackgroundProperty]=new DynamicResourceExtension("md3.surface-container");
        convert[!ForegroundProperty]=new DynamicResourceExtension("md3.on-surface");
        convert.Click+=async (_,_)=>{
            menu.Close();
            try { await new UTVConvertDialog(singer).ShowDialog(owner); }
            catch(Exception ex){DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));}
        };
        menu.Open(view);
    }

    readonly USinger singer;
    readonly StackPanel form=new(){Spacing=10};
    readonly StackPanel voices=new(){Spacing=6};
    readonly TextBox name=new(){MaxLength=128};
    readonly TextBox bio=new(){AcceptsReturn=true,Height=62,MaxLength=3000,TextWrapping=TextWrapping.Wrap};
    readonly CheckBox protect=new(){Content=T("encrypt")};
    readonly Button start=new(){Content=T("start"),IsEnabled=false};
    readonly Button cancel=new(){Content=T("cancel")};
    readonly TextBox log=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
        FontFamily=new FontFamily("Consolas"),FontSize=13,Height=240};
    readonly StackPanel console=new(){IsVisible=false,Spacing=10};
    readonly ProgressBar progress=new(){IsIndeterminate=true,Height=4};
    readonly List<Func<VoiceGroup>> read=new();
    readonly List<Bitmap> images=new();
    readonly Image avatar=new(){Width=72,Height=72,Stretch=Stretch.UniformToFill};
    readonly Image portrait=new(){Width=72,Height=96,Stretch=Stretch.Uniform};
    readonly ScrollViewer scroll=new();
    string[] paths=["."];
    CancellationTokenSource? busy;
    bool writing;
    bool done;
    static TextBlock Label(string text,bool bold=false)=>new(){
        Text=text,FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal,
        TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
    static StackPanel Column(string caption,Control c)=>new(){Spacing=4,Children={Label(caption),c}};
    static Grid Row(string widths,params Control[] items) {
        var grid=new Grid {ColumnDefinitions=new ColumnDefinitions(widths),ColumnSpacing=8};
        for(int i=0;i<items.Length;i++){Grid.SetColumn(items[i],i);grid.Children.Add(items[i]);}
        return grid;
    }
    internal UTVConvertDialog(USinger source) {
        singer=source;
        Title=T("convert")+" · "+source.LocalizedName;
        Width=700;
        Classes.Add("refinedTool");
        start.Classes.Add("dialogAction");
        start.Classes.Add("primary");
        cancel.Classes.Add("dialogAction");
        Closed+=(_,_)=>{
            if (!writing) busy?.Cancel();
            images.ForEach(x=>x.Dispose());
        };
        name.Text=source.LocalizedName;
        bio.Text=source.OtherInfo??"";
        var version=new ComboBox {ItemsSource=new[]{"UTVocal 2.1"},SelectedIndex=0,IsEnabled=false,
            HorizontalAlignment=HorizontalAlignment.Stretch};
        var add=new Button {Content=T("add")};
        add.Click+=(_,_)=>AddVoice();
        var status=Label(T("scan"));
        add.Classes.Add("toolAction");
        form.Children.Add(Section(
            Row("*,175",Column(T("name"),name),Column(T("version"),version)),
            Row("*,*",Picture(avatar,"avatar"),Picture(portrait,"portrait")),
            Column(T("desc"),bio)));
        form.Children.Add(Section(
            Row("*,Auto",Label(T("voices"),true),add),
            Hint(T("tip")),status,
            Row("1.2*,2*,*,*,34",Label(T("voice")),Label(T("folder")),Label(T("prefix")),Label(T("suffix"))),
            voices));
        var warning=Hint(T("protection"));
        warning.IsVisible=false;
        protect.IsCheckedChanged+=(_,_)=>warning.IsVisible=protect.IsChecked==true;
        form.Children.Add(Section(protect,warning));
        log.VerticalContentAlignment=VerticalAlignment.Top;
        console.Children.Add(Label(T("logs"),true));
        console.Children.Add(progress);
        console.Children.Add(log);
        var layout=new Grid {RowDefinitions=new RowDefinitions("*,Auto"),RowSpacing=14};
        scroll.Content=new StackPanel {Spacing=12,Children={form,console}};
        layout.Children.Add(scroll);
        var actions=Row("*,Auto,Auto",Hint(UTVSinger.Target("",source.Name)),cancel,start);
        Grid.SetRow(actions,1);layout.Children.Add(actions);
        Content=layout;
        cancel.Click+=(_,_)=>RequestClose();
        start.Click+=async (_,_)=>{if(done) Close(); else await ConvertBank();};
        add.IsEnabled=false;
        Opened+=async (_,_)=>{
            try {
                paths=await Task.Run(()=>new[]{"."}.Concat(Directory.EnumerateFiles(source.Location,"oto.ini",
                    new EnumerationOptions{RecurseSubdirectories=true,AttributesToSkip=FileAttributes.ReparsePoint})
                    .Select(x=>Path.GetRelativePath(source.Location,Path.GetDirectoryName(x)!)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
                if(IsClosed) return;
                TryLoad(avatar,source.Avatar);
                TryLoad(portrait,source.Portrait);
                AddVoice();
                add.IsEnabled=start.IsEnabled=true;
                status.IsVisible=false;
            } catch(Exception ex){status.Text=ex.Message;}
        };
    }
    internal override void RequestClose() {
        if (busy == null) Close();
        else if (!writing) busy.Cancel();
    }
    static TextBlock Hint(string text) {
        var hint=Label(text);
        hint.Classes.Add("toolHint");
        return hint;
    }
    static Border Section(params Control[] controls) {
        var stack=new StackPanel {Spacing=8};
        foreach(var item in controls) stack.Children.Add(item);
        var card=new Border {Child=stack,Padding=new Thickness(14,12),CornerRadius=new CornerRadius(10)};
        card[!Border.BackgroundProperty]=new DynamicResourceExtension("md3.surface");
        return card;
    }
    void AddVoice() {
        if(read.Count>=32)return;
        var label=new TextBox {Text=read.Count==0?T("default"):"",PlaceholderText=T("voice"),MaxLength=80};
        var folder=new ComboBox {ItemsSource=paths,SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch,MinWidth=0};
        var prefix=new TextBox {PlaceholderText=T("prefix")};
        var suffix=new TextBox {PlaceholderText=T("suffix")};
        var remove=new Button {Content="−",Width=34,MinWidth=0,Padding=new Thickness(0),IsEnabled=read.Count>0};
        ToolTip.SetTip(remove,T("remove"));
        ToolTip.SetTip(folder,T("folder"));
        var row=Row("1.2*,2*,*,*,Auto",label,folder,prefix,suffix,remove);
        folder.SelectionChanged+=(_,_)=>{
            if(folder.SelectedItem is string dir && dir!="." &&
                (string.IsNullOrWhiteSpace(label.Text) || label.Text==T("default")))
                label.Text=Path.GetFileName(dir);
        };
        VoiceGroup Value()=>new(label.Text?.Trim()??"",folder.SelectedItem as string??".",prefix.Text??"",suffix.Text??"");
        read.Add(Value);
        voices.Children.Add(row);
        remove.Click+=(_,_)=>{read.Remove(Value);voices.Children.Remove(row);};
    }
    void Load(Image target,string path) {
        using var stream=File.OpenRead(path);
        using var input=new Bitmap(stream);
        double scale=Math.Min(1d,(target==avatar?512d:2048d)/Math.Max(input.PixelSize.Width,input.PixelSize.Height));
        var bmp=input.CreateScaledBitmap(new PixelSize(Math.Max(1,(int)(input.PixelSize.Width*scale)),
            Math.Max(1,(int)(input.PixelSize.Height*scale))),BitmapInterpolationMode.HighQuality);
        images.Add(bmp);
        target.Source=bmp;
    }
    void TryLoad(Image target,string? path) {
        if(!File.Exists(path))return;
        try {Load(target,path);} catch(Exception ex){Serilog.Log.Warning(ex,"UTVocal image");}
    }
    Grid Picture(Image image,string key) {
        var choose=new Button {Content=T("pick")};
        choose.Classes.Add("toolAction");
        choose.Click+=async (_,_)=>{
            try {
                var items=await WindowHost.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                    Title=T(key),AllowMultiple=false,FileTypeFilter=[FilePickerFileTypes.ImageAll]});
                if(!IsClosed && items.FirstOrDefault()?.TryGetLocalPath() is string path) Load(image,path);
            } catch(Exception ex){DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));}
        };
        return Row("Auto,*",image,Column(T(key),choose));
    }
    static byte[] Png(Image image) {
        using var stream=new MemoryStream();
        if(image.Source is Bitmap b) b.Save(stream,new PngBitmapEncoderOptions());
        else {
            using var blank=new RenderTargetBitmap(new PixelSize(32,32));
            using(var ctx=blank.CreateDrawingContext())ctx.FillRectangle(Brushes.Transparent,new Rect(0,0,32,32));
            blank.Save(stream,new PngBitmapEncoderOptions());
        }
        return stream.ToArray();
    }
    void Append(string s) {
        log.Text+=s+Environment.NewLine;
        log.CaretIndex=log.Text.Length;
    }
    async Task ConvertBank() {
        var groups=read.Select(x=>x()).ToArray();
        bool encrypted=protect.IsChecked==true;
        string title=name.Text?.Trim()??"", info=bio.Text??"";
        using var cts=new CancellationTokenSource();
        busy=cts;
        log.Text="";
        start.IsEnabled=form.IsEnabled=false;
        form.IsVisible=false;
        progress.IsVisible=console.IsVisible=true;
        scroll.ScrollToHome();
        try {
            if(title.Length==0 || groups.Any(g=>g.Name.Length==0) ||
                groups.DistinctBy(g=>g.Name,StringComparer.OrdinalIgnoreCase).Count()!=groups.Length ||
                groups.DistinctBy(g=>(g.Directory,g.Prefix,g.Suffix)).Count()!=groups.Length)
                throw new ArgumentException(T("invalid"));
            byte[] a=Png(avatar),p=Png(portrait);
            var directory=PathManager.Inst.SingersPath;
            var root=singer.Location;
            string original=singer.Name;
            UTVSinger.CheckAvailable(UTVSinger.Target(directory,original));
            Append(T("convert")+" · "+title);
            var data=await Task.Run(()=>UTVImport.ExtractAsync(root,groups,
                msg=>Dispatcher.UIThread.Post(()=>Append(msg)),cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            writing=true;
            cancel.IsEnabled=false;
            Append(T("save"));
            string file=await Task.Run(()=>UTVSinger.Save(directory,original,title,info,a,p,data,encrypted));
            Append(file);
            await Task.Run(()=>SingerManager.Inst.SearchAllSingers());
            DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification());
            Append(T("done"));
            done=true;
            cancel.IsVisible=false;
            start.Content=T("close");
        } catch(OperationCanceledException){Append(T("stop"));}
          catch(Exception ex){Append(T("error")+" · "+ex.Message);}
        finally {
            busy=null; writing=false;
            progress.IsVisible=false;
            form.IsVisible=!done;
            form.IsEnabled=cancel.IsEnabled=start.IsEnabled=true;
            if(!done && !IsClosed)Dispatcher.UIThread.Post(()=>scroll.ScrollToEnd());
        }
    }
}
