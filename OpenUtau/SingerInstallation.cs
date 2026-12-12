using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using Serilog;

namespace OpenUtau.App;

internal static class SingerInstallation {
    internal static async Task InstallAsync(Window parent) {
        var file = await FilePicker.OpenFileAboutSinger(
            parent, "menu.tools.singer.install", FilePicker.ArchiveFiles);
        if (file == null) {
            return;
        }
        try {
            if (file.EndsWith(Core.Vogen.VogenSingerInstaller.FileExt)) {
                Core.Vogen.VogenSingerInstaller.Install(file);
                return;
            }
            if (file.EndsWith(PackageManager.OudepExt)) {
                await PackageManager.Inst.InstallFromFileAsync(file);
                return;
            }

            var setup = new SingerSetupDialog() {
                DataContext = new SingerSetupViewModel() {
                    ArchiveFilePath = file,
                },
            };
            _ = setup.ShowDialog(parent);
        } catch (Exception e) {
            Log.Error(e, $"Failed to install singer {file}");
            _ = await MessageBox.ShowError(parent, new MessageCustomizableException($"Failed to install singer {file}", $"<translate:errors.failed.installsinger>: {file}", e));
        }
    }
}
