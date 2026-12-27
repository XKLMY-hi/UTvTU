using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using OpenUtau.App;
using OpenUtau.App.ViewModels;
using OpenUtau.App.Views;
using OpenUtau.Core.Theming;
using OpenUtau.Theming;
using Xunit;

namespace OpenUtau.Test.App {
    /// <summary>
    /// 偏好设置契约（全屏视图，设计稿 6-Preferences）：
    /// 检查实际工作区导航、NEXT 配色和可编辑分组。
    /// </summary>
    [Collection("Theme")]   // 会初始化颜色池，与其它主题用例串行
    public class PreferencesViewTests {
        private static string ReadXaml() =>
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Views", "PreferencesView.axaml"));

        private static List<string> KeysOf(string xaml, string kind) =>
            Regex.Matches(xaml, "\\{" + kind + " ([A-Za-z0-9_.\\-]+)\\}")
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();

        [AvaloniaFact]
        public void PreferencesView_UsesDesignGeometry() {
            string xaml = ReadXaml();
            Assert.Contains("ColumnDefinitions=\"218,*\"", xaml);   // 左导航 218
            Assert.Contains("Margin=\"24\"", xaml);                 // 内容内边距 24
            Assert.Contains("FontSize=\"20\"", xaml);
            Assert.Contains("Selector=\"Border.settingsSection\"", xaml);
            Assert.DoesNotContain("supportCard", xaml);
            Assert.DoesNotContain("Classes=\"card\"", xaml);
            Assert.Contains("SecondaryColumnWidth=\"340\"", xaml);
            Assert.Contains("<Setter Property=\"Height\" Value=\"{DynamicResource Next.ControlHeight}\"/>", xaml);
            // 选中项的颜色和图形均有区分。
            Assert.Contains("Selector=\"Border.segmented\"", xaml);
            Assert.Contains("WorkspaceSegmentTheme", xaml);
            Assert.Contains("<c:AdaptiveColumns x:Name=\"PagePlayback\"", xaml);
            Assert.Contains("RowDefinitions=\"56,*\"", xaml); // U4 settings app bar
            Assert.Contains("x:Name=\"SettingsSearch\"", xaml);
            Assert.Contains("Next.Selection", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Styles", "WorkspacePages.axaml")));
            Assert.DoesNotContain("OnPageTab", xaml);
            Assert.Contains("OnEditCustomTheme", xaml);
        }

        [AvaloniaFact]
        public void PreferencesView_UsesActionablePages() {
            string xaml = ReadXaml();
            foreach (string nav in new[] {
                "NavAudio", "NavLibrary", "NavPlayback", "NavAppearance", "NavEditor", "NavPlugins", "NavGeneral", "NavAbout",
            }) {
                Assert.Contains($"x:Name=\"{nav}\"", xaml);
            }
            Assert.DoesNotContain("prefs.midi.empty", xaml);
            Assert.Contains("x:Name=\"ResetButton\"", xaml);        // 恢复默认设置
            Assert.Contains("PlusInfo.VersionString", xaml);        // 版本行（唯一格式串来源）
            Assert.Contains("prefs.about.credit", xaml);            // 关于页页尾署名
            // 底部操作条：单个「关闭」按钮（不再有 应用/完成 两个）
            Assert.Contains("OnCloseClicked", xaml);
            Assert.DoesNotContain("OnApplyClicked", xaml);
            Assert.DoesNotContain("OnDoneClicked", xaml);
            Assert.Contains("x:Name=\"PageAbout\"", xaml);
        }

        [AvaloniaFact]
        public void PreferencesView_ColorsOnlyFromPool() {
            string xaml = ReadXaml();
            foreach (string legacy in new[] { "PlusSurface", "PlusBrush", "SystemControl", "AccentBrush", "NeutralAccent" }) {
                Assert.DoesNotContain(legacy, xaml);
            }
            Assert.DoesNotMatch("#[0-9A-Fa-f]{6}", xaml);
            Assert.DoesNotContain("{DynamicResource md3.", xaml);
        }

        [AvaloniaFact]
        public void PreferencesView_AllResourceKeys_Resolve() {
            ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, false);
            Application app = Application.Current!;
            string xaml = ReadXaml();
            var missing = new List<string>();
            foreach (string key in KeysOf(xaml, "DynamicResource")) {
                if (!app.TryFindResource(key, app.ActualThemeVariant, out _)) {
                    missing.Add(key);
                }
            }
            Assert.True(missing.Count == 0, "未解析的资源键：" + string.Join(", ", missing));
            // 视图内自定义的键（如 cultureNameConverter）在同文件声明，不走应用资源
            var local = Regex.Matches(xaml, "x:Key=\"([^\"]+)\"")
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            var staticMissing = KeysOf(xaml, "StaticResource")
                .Where(k => !local.Contains(k) && !app.TryFindResource(k, out _))
                .ToList();
            Assert.True(staticMissing.Count == 0, "未解析的静态键：" + string.Join(", ", staticMissing));
        }

        [AvaloniaFact]
        public void PreferencesView_Instantiates_WithNavSwitching() {
            ColorPool.Initialize(ColorPool.DefaultSeed, Md3SchemeVariant.TonalSpot, false);
            var view = new PreferencesView();
            Assert.NotNull(view);
            Assert.Null(view.Host);
        }

        [Fact]
        public void AppearanceUsesNextPreviewWithoutLegacyColorControls() {
            string xaml = ReadXaml();
            Assert.Contains("Next.NoteSelected", xaml);
            foreach (var old in new[] { "SettingsTab", "ThemeTab", "KeysTab", "Button.swatch", "AccentSwatches", "ThemeSchemeIndex", "ThemeContrastIndex",
                "CustomThemeSeed", "ThemeSourceIndex", "prefs.color.", "md3.tertiary-container" }) {
                Assert.DoesNotContain(old, xaml);
            }
        }
    }
}
