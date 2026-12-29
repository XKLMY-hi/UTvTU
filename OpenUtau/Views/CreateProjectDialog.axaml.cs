using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using OpenUtau.App.Controls;
using OpenUtau.Core.Ustx;
using SkiaSharp;
using UTvTU.Next;

namespace OpenUtau.App.Views;

public partial class CreateProjectDialog : WorkspaceToolView {
    internal (string Name, ProjectAlbum Album)? Result { get; private set; }
    int template;
    string artwork = "";
    bool previewUnavailable;
    Bitmap? preview;
    int request;

    public CreateProjectDialog() {
        InitializeComponent();
        for (int i = 0; i < 4; i++) {
            int index = i;
            var button = new Button { Width = 49, Height = 49, CornerRadius = new(7),
                Background = AlbumColors.Paper(i), Foreground = AlbumColors.Ink(i), Content = "U" };
            button.Click += (_, _) => SelectTemplate(index);
            Templates.Children.Add(button);
        }
        ProjectName.TextChanged += (_, _) => UpdateTitle();
        Fields.SizeChanged += (_, _) => {
            bool narrow = Fields.Bounds.Width < 490;
            Fields.ColumnDefinitions[0].Width = new GridLength(narrow ? 0 : 248);
            Grid.SetColumn(Art, narrow ? 1 : 0);
            Grid.SetRow(Details, narrow ? 1 : 0);
            Fields.RowSpacing = narrow ? 20 : 0;
        };
        Opened += (_, _) => ProjectName.Focus();
        Sleeve.AddHandler(DragDrop.DragOverEvent, (_, e) => {
            e.DragEffects = e.DataTransfer.TryGetFiles()?.Any() == true ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        Sleeve.AddHandler(DragDrop.DropEvent, OnDrop);
        UpdateTitle();
        SelectTemplate(0);
    }

    internal CreateProjectDialog(UProject project) : this() {
        Title = ThemeManager.GetString("project.details");
        TitleHint.IsVisible = true;
        Confirm.Content = ThemeManager.GetString("button.apply");
        ProjectName.Text = project.name;
        if (project.album is not { } album) return;
        Author.Text = album.author;
        Composer.Text = album.composer;
        Lyricist.Text = album.lyricist;
        Arranger.Text = album.arranger;
        Tuning.Text = album.tuning;
        Mixing.Text = album.mixing;
        Vocals.Text = album.vocals;
        ByRole.IsChecked = new[] { Composer, Lyricist, Arranger, Tuning, Mixing, Vocals }
            .Any(box => !string.IsNullOrEmpty(box.Text));
        SelectTemplate(album.template);
        if (string.IsNullOrEmpty(album.coverJpeg)) return;
        artwork = album.coverJpeg;
        try {
            if (artwork.Length > 524288) throw new InvalidDataException();
            var bytes = Convert.FromBase64String(artwork);
            using var input = new MemoryStream(bytes);
            using var codec = SKCodec.Create(input) ?? throw new InvalidDataException();
            if (codec.Info.Width is <= 0 or > 1024 || codec.Info.Height is <= 0 or > 1024)
                throw new InvalidDataException();
            using var image = new MemoryStream(bytes);
            preview = new Bitmap(image);
        } catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                FormatException or InvalidOperationException or NotSupportedException) {
            // Preserve the original bytes even if the local decoder cannot preview them.
            previewUnavailable = true;
        }
        ShowUpload(true);
    }

    void UpdateTitle() {
        string title = ProjectName.Text?.Trim() ?? "";
        Confirm.IsEnabled = Details.IsEnabled && title.Length > 0;
        Initial.Text = title.Length == 0 ? "U" : StringInfo.GetNextTextElement(title).ToUpperInvariant();
        foreach (Button button in Templates.Children) button.Content = Initial.Text;
    }

    void SelectTemplate(int index) {
        template = index;
        Sleeve.Background = AlbumColors.Paper(index);
        Initial.Foreground = AlbumColors.Ink(index);
        for (int i = 0; i < Templates.Children.Count; i++) {
            Templates.Children[i].Opacity = i == index ? 1 : .65;
        }
        ShowUpload(false);
    }

    void ShowUpload(bool upload) {
        ++request;
        Details.IsEnabled = true;
        Confirm.IsEnabled = !string.IsNullOrWhiteSpace(ProjectName.Text);
        ErrorHint.IsVisible = upload && previewUnavailable;
        ErrorHint.Text = ThemeManager.GetString(previewUnavailable ? "project.details.invalid" : "create.invalid");
        Templates.IsVisible = !upload;
        Pick.IsVisible = upload;
        Photo.Source = upload ? preview : null;
        BuiltIn.Opacity = upload ? .6 : 1;
        Upload.Opacity = upload ? 1 : .6;
    }

    void OnBuiltIn(object? sender, RoutedEventArgs e) => ShowUpload(false);

    async void OnUpload(object? sender, RoutedEventArgs e) {
        int version = request;
        try {
            var files = await WindowHost.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                FileTypeFilter = new[] { new FilePickerFileType("JPG / PNG / WebP") {
                    Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp" } } }
            });
            if (!IsClosed && version == request && files.FirstOrDefault()?.TryGetLocalPath() is string path)
                await LoadCover(path);
        } catch (Exception ex) {
            Serilog.Log.Warning(ex, "Cannot open project cover picker");
            if (!IsClosed && version == request) ErrorHint.IsVisible = true;
        }
    }

    async void OnDrop(object? sender, DragEventArgs e) {
        e.Handled = true;
        if (e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath() is string file)
            await LoadCover(file);
    }

    async Task LoadCover(string path) {
        int version = ++request;
        Details.IsEnabled = Confirm.IsEnabled = false;
        try {
            byte[] bytes = await Task.Run(() => MakeCover(path));
            if (IsClosed || version != request) return;
            using var input = new MemoryStream(bytes);
            var next = new Bitmap(input);
            Photo.Source = next;
            preview?.Dispose();
            preview = next;
            previewUnavailable = false;
            artwork = Convert.ToBase64String(bytes);
            ShowUpload(true);
        } catch (Exception ex) {
            Serilog.Log.Warning(ex, "Cannot load project cover");
            if (version == request) {
                ErrorHint.Text = ThemeManager.GetString("create.invalid");
                ErrorHint.IsVisible = true;
            }
        } finally {
            if (version == request) {
                Details.IsEnabled = true;
                UpdateTitle();
            }
        }
    }

    internal static byte[] MakeCover(string path) {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException();
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException();
        var info = codec.Info;
        if ((long)info.Width * info.Height > 24000000 ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
            throw new InvalidDataException();
        using var source = SKBitmap.Decode(codec) ?? throw new InvalidDataException();
        using var target = new SKBitmap(512, 512);
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.White);
        float size = Math.Min(source.Width, source.Height);
        var crop = SKRect.Create((source.Width - size) / 2, (source.Height - size) / 2, size, size);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, crop, SKRect.Create(512, 512), new SKSamplingOptions(SKFilterMode.Linear));
        using var encoded = target.Encode(SKEncodedImageFormat.Jpeg, 88);
        return encoded.ToArray();
    }

    void OnCancel(object? sender, RoutedEventArgs e) => Close();

    void OnConfirm(object? sender, RoutedEventArgs e) {
        if (!Confirm.IsEnabled || string.IsNullOrWhiteSpace(ProjectName.Text)) return;
        string Credit(TextBox box) => ByRole.IsChecked == true ? box.Text?.Trim() ?? "" : "";
        Result = (ProjectName.Text.Trim(), new ProjectAlbum {
            author = Author.Text?.Trim() ?? "", template = template,
            coverJpeg = Pick.IsVisible ? artwork : "",
            composer = Credit(Composer), lyricist = Credit(Lyricist), arranger = Credit(Arranger),
            tuning = Credit(Tuning), mixing = Credit(Mixing), vocals = Credit(Vocals)
        });
        Close();
    }

    protected override void OnClosed(EventArgs e) {
        ++request;
        Photo.Source = null;
        preview?.Dispose();
        base.OnClosed(e);
    }
}
