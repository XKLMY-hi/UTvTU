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
    byte[]? jpeg;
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
        Opened += (_, _) => {
            if (WindowHost.Content == this) {
                Form.Margin = new Thickness(28);
                OpenUtau.Theming.WorkspaceTheme.Attach(WindowHost, this);
            }
            ProjectName.Focus();
        };
        Sleeve.AddHandler(DragDrop.DragOverEvent, (_, e) => {
            e.DragEffects = e.DataTransfer.TryGetFiles()?.Any() == true ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        Sleeve.AddHandler(DragDrop.DropEvent, OnDrop);
        UpdateTitle();
        SelectTemplate(0);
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
        ErrorHint.IsVisible = false;
        Templates.IsVisible = !upload;
        Pick.IsVisible = upload;
        Photo.Source = upload ? preview : null;
        BuiltIn.Opacity = upload ? .6 : 1;
        Upload.Opacity = upload ? 1 : .6;
    }

    void OnBuiltIn(object? sender, RoutedEventArgs e) => ShowUpload(false);

    async void OnUpload(object? sender, RoutedEventArgs e) {
        ShowUpload(true);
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
        ShowUpload(true);
        int version = request;
        Details.IsEnabled = Confirm.IsEnabled = false;
        try {
            byte[] bytes = await Task.Run(() => MakeCover(path));
            if (IsClosed || version != request) return;
            using var input = new MemoryStream(bytes);
            var next = new Bitmap(input);
            Photo.Source = next;
            preview?.Dispose();
            preview = next;
            jpeg = bytes;
        } catch (Exception ex) {
            Serilog.Log.Warning(ex, "Cannot load project cover");
            if (version == request) ErrorHint.IsVisible = true;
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
            coverJpeg = Photo.Source != null && jpeg != null ? Convert.ToBase64String(jpeg) : "",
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
