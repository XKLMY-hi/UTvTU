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
    public static void Menu(Control view, USinger singer, TappedEventArgs e,
            Action<USinger>? choose = null, bool addTrack = false) {
        if(singer.SingerType!=USingerType.Classic || !singer.Found) return;
        e.Handled=true;
        var owner=TopLevel.GetTopLevel(view) as Window ??
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if(owner==null) return;
        var convert=new MenuItem {Header=T("convert")};
        var menu=new ContextMenu {Items={convert}};
        menu[!BackgroundProperty]=new DynamicResourceExtension("Next.StudioPanel");
        convert[!ForegroundProperty]=new DynamicResourceExtension("Next.StudioText");
        convert.Click+=async (_,_)=>{
            menu.Close();
            await ShowConversion(owner, singer, choose, addTrack);
        };
        menu.Open(view);
    }

    internal static async Task ShowConversion(Window owner, USinger singer, Action<USinger>? choose = null, bool addTrack = false) {
        if (singer.SingerType != USingerType.Classic || !singer.Found) return;
        try {
            var project = DocManager.Inst.Project;
            var dialog = new UTVConvertDialog(singer, choose == null ? null : T(addTrack ? "addtrack" : "use"));
            await dialog.ShowDialog(owner);
            if (owner.IsVisible && dialog.ChosenSinger is { } selected && ReferenceEquals(project, DocManager.Inst.Project))
                choose?.Invoke(selected);
        } catch (Exception ex) {
            DocManager.Inst.ExecuteCmd(new ErrorMessageNotification(ex));
        }
    }

    readonly USinger singer;
    readonly StackPanel form=new(){Spacing=10};
    readonly StackPanel voices=new(){Spacing=6};
    readonly TextBox name=new(){MaxLength=128};
    readonly TextBox bio=new(){AcceptsReturn=true,Height=62,MaxLength=3000,TextWrapping=TextWrapping.Wrap};
    readonly CheckBox protect=new(){Content=T("encrypt")};
    readonly Button start=new(){Name="StartConversion",Content=T("start"),IsEnabled=false};
    readonly Button add = new() { Name="AddVoice", Content=T("add"), IsEnabled=false };
    readonly Button check = new() { Name="RecheckRuntime", Content=T("runtime.recheck") };
    readonly TextBlock runtime = Label("");
    readonly TextBlock runtimeProblem = Hint("");
    readonly TextBlock status = Hint(T("scan"));
    readonly TextBlock validation = Hint("");
    readonly TextBlock summary = Hint("");
    readonly Func<string, UTVEngineStatus> inspect;
    readonly string? action;
    UTVEngineCapabilities engine = UTVEngines.Default;
    bool canConvert;
    UTVSinger? installed;
    CancellationTokenSource? scanning;
    readonly Button cancel=new(){Content=T("cancel")};
    readonly TextBox log=new(){IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
        FontFamily=new FontFamily("Consolas"),FontSize=13,Height=240};
    readonly StackPanel console=new(){IsVisible=false,Spacing=10};
    readonly ProgressBar progress=new(){IsIndeterminate=true,Height=4};
    readonly List<Func<VoiceGroup>> read=new();
    readonly Dictionary<Image, Bitmap> images=new();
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
    internal UTVSinger? ChosenSinger { get; private set; }
    internal UTVConvertDialog(USinger source, string? action = null, Func<string, UTVEngineStatus>? inspect = null) {
        singer = source;
        this.inspect = inspect ?? UTVEngines.Inspect;
        this.action = action;
        Title=T("convert")+" · "+source.LocalizedName;
        Width=700;
        Classes.Add("refinedTool");
        start.Classes.Add("dialogAction");
        start.Classes.Add("primary");
        cancel.Classes.Add("dialogAction");
        Closed+=(_,_)=>{
            if (!writing) busy?.Cancel();
            scanning?.Cancel();
            foreach (var image in images.Values) image.Dispose();
            images.Clear();
        };
        name.Text=source.LocalizedName;
        bio.Text=source.OtherInfo??"";
        add.Classes.Add("nextAction");
        add.Click += (_, _) => AddVoice();
        check.Classes.Add("nextAction");
        check.Click += (_, _) => CheckRuntime();
        name.TextChanged += (_, _) => ValidateForm();
        runtime.Name = "RuntimeStatus";
        runtimeProblem.Name = "RuntimeProblem";
        validation.Name = "MappingError";
        status.Name = "FolderStatus";
        summary.Text = UTVSinger.Target("", source.Name);
        form.Children.Add(Section(
            Row("*,Auto", runtime, check), runtimeProblem,
            Row("*,175", Column(T("name"), name), Column(T("version"), VersionControl())),
            Row("*,*", Picture(avatar, "avatar"), Picture(portrait, "portrait")),
            Column(T("desc"), bio)));
        form.Children.Add(Section(
            Row("*,Auto", Label(T("voices"), true), add),
            Hint(T("tip")), status,
            Row("1.2*,2*,*,*,34", Label(T("voice")), Label(T("folder")), Label(T("prefix")), Label(T("suffix"))),
            voices, validation));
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
        var actions=Row("*,Auto,Auto",summary,cancel,start);
        Grid.SetRow(actions,1);layout.Children.Add(actions);
        Content=layout;
        cancel.Click+=(_,_)=>RequestClose();
        start.Click += async (_, _) => {
            if (done) {
                ChosenSinger = action == null ? null : installed;
                Close();
            } else if (busy == null && start.IsEnabled) {
                await ConvertBank();
            }
        };
        CheckRuntime();
        Opened += async (_, _) => {
            using var scan = new CancellationTokenSource();
            scanning = scan;
            try {
                paths = await Task.Run(() => ScanFolders(source.Location, scan.Token), scan.Token);
                if (IsClosed) return;
                if (paths.Length == 0) {
                    status.Text = T("mapping.none");
                    return;
                }
                TryLoad(avatar, source.Avatar);
                TryLoad(portrait, source.Portrait);
                AddVoice();
                status.IsVisible = false;
            } catch (OperationCanceledException) when (scan.IsCancellationRequested) {
                // The workspace closed while enumerating folders.
            } catch (Exception ex) {
                if (!IsClosed) status.Text = ex.Message;
            } finally {
                scanning = null;
            }
        };
    }

    static string[] ScanFolders(string source, CancellationToken token) {
        var paths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(source, "oto.ini", new EnumerationOptions {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
        })) {
            token.ThrowIfCancellationRequested();
            paths.Add(Path.GetRelativePath(source, Path.GetDirectoryName(file)!));
        }
        if (paths.Count == 0) return [];
        paths.Remove(".");
        return [".", .. paths];
    }

    Control VersionControl() {
        if (UTVEngines.Available.Count == 1)
            return Label(engine.DisplayName, true);
        var selector = new ComboBox {
            ItemsSource = UTVEngines.Available.Select(item => item.DisplayName).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        selector.SelectionChanged += (_, _) => {
            if (selector.SelectedIndex < 0) return;
            engine = UTVEngines.Available[selector.SelectedIndex];
            CheckRuntime();
        };
        return selector;
    }

    void CheckRuntime() {
        var details = inspect(engine.Version);
        canConvert = details.CanConvert;
        var location = T(details.IsBundled ? "runtime.bundled" : "runtime.local");
        string device = details.Device == "auto" ? T("runtime.auto") : details.Device.ToUpperInvariant();
        runtime.Text = !canConvert ? T("runtime.convert")
            : !details.CanRender ? T("runtime.render") : $"{location} · {device}";
        runtimeProblem.IsVisible = check.IsVisible = details.Problem != null;
        if (details.Problem != null) {
            runtimeProblem.Text = string.Format(T("runtime.missing"), engine.DisplayName)
                + Environment.NewLine + (details.ConversionProblem ?? details.RenderProblem);
        }
        ValidateForm();
    }

    void ValidateForm() {
        if (done || busy != null) return;
        bool scanned = read.Count > 0;
        add.IsEnabled = scanned && read.Count < engine.MaxVoices;
        ToolTip.SetTip(add, read.Count >= engine.MaxVoices ? string.Format(T("mapping.maximum"), engine.MaxVoices) : null);
        string? error = null;
        if (string.IsNullOrWhiteSpace(name.Text)) error = T("mapping.name");
        else if (scanned && UTVImport.CheckGroups(read.Select(item => item()).ToArray(), engine) is { } issue) {
            error = issue.Error switch {
                VoiceGroupError.Name => string.Format(T("mapping.required"), issue.Row),
                VoiceGroupError.Duplicate => string.Format(T("mapping.duplicate"), issue.Row),
                _ => string.Format(T("mapping.maximum"), engine.MaxVoices),
            };
        }
        validation.Text = error;
        validation.IsVisible = error != null;
        start.IsEnabled = scanned && canConvert && error == null;
        if (scanned) summary.Text = UTVSinger.Target("", singer.Name) + " · " + string.Format(T("mapping.preview"), read.Count);
    }

    internal override void RequestClose() {
        if (busy == null) Close();
        else if (!writing) busy.Cancel();
    }
    static TextBlock Hint(string text) {
        var hint=Label(text);
        hint.Classes.Add("nextHint");
        return hint;
    }
    static Border Section(params Control[] controls) {
        var stack=new StackPanel {Spacing=8};
        foreach(var item in controls) stack.Children.Add(item);
        var card = new Border { Child = stack, Padding = new Thickness(0, 0, 0, 12), BorderThickness = new Thickness(0, 0, 0, 1) };
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("Next.Line");
        return card;
    }
    void AddVoice() {
        if (read.Count >= engine.MaxVoices) return;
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
        foreach (var field in new[] { label, prefix, suffix }) field.TextChanged += (_, _) => ValidateForm();
        folder.SelectionChanged += (_, _) => ValidateForm();
        remove.Click += (_, _) => { read.Remove(Value); voices.Children.Remove(row); ValidateForm(); };
        ValidateForm();
    }
    void Load(Image target,string path) {
        using var stream=File.OpenRead(path);
        using var input=new Bitmap(stream);
        double scale=Math.Min(1d,(target==avatar?512d:2048d)/Math.Max(input.PixelSize.Width,input.PixelSize.Height));
        var bmp=input.CreateScaledBitmap(new PixelSize(Math.Max(1,(int)(input.PixelSize.Width*scale)),
            Math.Max(1,(int)(input.PixelSize.Height*scale))),BitmapInterpolationMode.HighQuality);
        target.Source = bmp;
        if (images.Remove(target, out var previous)) previous.Dispose();
        images[target] = bmp;
    }
    void TryLoad(Image target,string? path) {
        if(!File.Exists(path))return;
        try {Load(target,path);} catch(Exception ex){Serilog.Log.Warning(ex,"UTVocal image");}
    }
    Grid Picture(Image image,string key) {
        var choose=new Button {Content=T("pick")};
        choose.Classes.Add("nextAction");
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
    void Append(string message) {
        if (IsClosed) return;
        const int maxChars = 32768;
        var updated = log.Text + message + Environment.NewLine;
        log.Text = updated.Length > maxChars ? updated[^maxChars..] : updated;
        log.CaretIndex = log.Text.Length;
    }

    async Task ConvertBank() {
        CheckRuntime();
        if (!start.IsEnabled) {
            scroll.ScrollToHome();
            return;
        }
        var groups = read.Select(item => item()).ToArray();
        bool encrypted = protect.IsChecked == true;
        string title = name.Text!.Trim(), info = bio.Text ?? "";
        using var cts = new CancellationTokenSource();
        busy = cts;
        log.Text = "";
        start.IsEnabled = form.IsEnabled = form.IsVisible = false;
        progress.IsVisible = console.IsVisible = true;
        scroll.ScrollToHome();
        try {
            byte[] a = Png(avatar), p = Png(portrait);
            var directory = PathManager.Inst.SingersInstallPath;
            var root = singer.Location;
            string original = singer.Name;
            UTVBankInstaller.CheckRoots(PathManager.Inst.SingersPaths, UTVSinger.Target(directory, original));
            Append(T("convert") + " · " + title);
            var data = await Task.Run(() => UTVImport.ExtractAsync(engine.Version, root, groups,
                msg => Dispatcher.UIThread.Post(() => {
                    if (ReferenceEquals(busy, cts) && !writing) Append(msg);
                }), cts.Token));
            cts.Token.ThrowIfCancellationRequested();
            writing = true;
            cancel.IsEnabled = false;
            Append(T("save"));
            string file = await Task.Run(() => UTVSinger.Save(directory, original, title, info, a, p, data, encrypted, engine.Version));
            Append(file);
            UTVSinger? refreshed = null;
            try {
                await Task.Run(() => SingerManager.Inst.SearchAllSingers());
                DocManager.Inst.ExecuteCmd(new SingersRefreshedNotification());
                refreshed = SingerManager.Inst.Singers.Values.OfType<UTVSinger>()
                    .FirstOrDefault(bank => string.Equals(bank.Package, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase));
            } catch (Exception ex) {
                // The file is already published. Do not invite a retry that would overwrite the saved bank.
                Serilog.Log.Warning(ex, "UTVocal bank saved but catalog refresh failed");
            }
            PresentSaved(title, refreshed);
        } catch (OperationCanceledException) when (cts.IsCancellationRequested) {
            Append(T("stop"));
        } catch (Exception ex) {
            Append(T("error") + " · " + ex.Message);
        } finally {
            busy = null;
            writing = false;
            if (!IsClosed) {
                progress.IsVisible = false;
                form.IsVisible = !done;
                form.IsEnabled = cancel.IsEnabled = start.IsEnabled = true;
                if (!done) {
                    CheckRuntime();
                    Dispatcher.UIThread.Post(() => { if (!IsClosed) scroll.ScrollToEnd(); });
                }
            }
        }
    }

    internal void PresentSaved(string title, UTVSinger? bank) {
        done = true;
        installed = bank;
        form.IsVisible = progress.IsVisible = false;
        console.IsVisible = true;
        Append(installed == null ? T("saved.refresh") : T("done"));
        summary.Text = title;
        cancel.IsVisible = action != null && installed != null;
        cancel.Content = T("close");
        start.Content = cancel.IsVisible ? action : T("close");
        start.IsEnabled = true;
    }
}
