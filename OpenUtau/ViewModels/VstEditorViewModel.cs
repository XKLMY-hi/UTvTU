using System;
using System.Threading.Tasks;
using OpenUtau.Core.Vst;
using ReactiveUI.Fody.Helpers;
using Serilog;

namespace OpenUtau.App.ViewModels;

public class VstEditorViewModel : ViewModelBase {
    readonly VstEffect? fx;
    readonly Func<bool>? current;

    public bool HasPlugin => fx != null;
    public string DisplayName => fx?.Entry.Name ?? "";
    public string TypeLabel => fx?.Entry.Type.ToString() ?? "";
    public string Vendor { get; } = "";
    public string SubCategories { get; } = "";
    public string PathDisplay => fx?.Entry.Path ?? "";
    [Reactive] public string StatusText { get; private set; }
    [Reactive] public bool CanRetry { get; private set; }

    public VstEditorViewModel() {
        StatusText = ThemeManager.GetString("vsteditor.noplugin");
    }

    public VstEditorViewModel(VstEffect fx, Func<bool> current, string? failure) {
        this.fx = fx;
        this.current = current;
        var entry = fx.Entry;
        Vendor = !string.IsNullOrWhiteSpace(entry.Vendor) ? entry.Vendor : ThemeManager.GetString("vsteditor.novendor");
        SubCategories = entry.SubCategories.Count > 0
            ? string.Join(" · ", entry.SubCategories) : ThemeManager.GetString("vsteditor.nocategory");
        StatusText = Failure(failure ?? fx.EditorError);
        CanRetry = true;
    }

    static string Failure(string? reason) => string.IsNullOrWhiteSpace(reason)
        ? ThemeManager.GetString("vsteditor.nogui") : reason;

    public async Task<bool> RetryAsync(IntPtr owner) {
        if (!CanRetry || fx == null) return false;
        CanRetry = false;
        if (current?.Invoke() != true) {
            StatusText = ThemeManager.GetString("vsteditor.stale");
            return false;
        }
        try {
            StatusText = ThemeManager.GetString("vsteditor.loading");
            if (await fx.OpenNativeEditorAsync(owner)) return true;
            StatusText = Failure(fx.EditorError);
        } catch (Exception ex) {
            StatusText = Failure(ex.Message);
            Log.Error(ex, "[VstEditor] Failed for {Plugin}", fx.DisplayName);
        }
        CanRetry = true;
        return false;
    }
}
