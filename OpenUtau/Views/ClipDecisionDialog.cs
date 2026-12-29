using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

internal enum DraftPurpose { Save, Render, Replace, Exit }
internal enum DraftChoice { Return, Apply, Continue }

/// <summary>A closing gesture always goes back to the editor. Only an explicit
/// button can drop a draft or save/render the applied part of a project.</summary>
internal sealed class ClipDecisionDialog : WorkspaceToolView {
    internal DraftChoice Choice { get; private set; }
    internal Button Back { get; }
    internal Button Proceed { get; }
    internal Button Apply { get; }

    internal ClipDecisionDialog(DraftPurpose purpose, string source, string apply, bool canApply) {
        static string Text(string key) => ThemeManager.GetString("studio.dock." + key);
        Title = Text("draft");
        Width = 518;
        string body = purpose switch {
            DraftPurpose.Save => "beforeSave",
            DraftPurpose.Render => "beforeRender",
            DraftPurpose.Exit => "beforeExit",
            _ => "beforeChange",
        };
        string proceed = purpose switch {
            DraftPurpose.Save => "projectOnly",
            DraftPurpose.Render => "renderOnly",
            _ => "drop",
        };
        Button Action(string title, string style, DraftChoice choice) {
            var button = new Button { Content = title, Classes = { "dialogAction", style } };
            button.Click += (_, _) => { Choice = choice; Close(); };
            return button;
        }
        Back = Action(Text("review"), "text", DraftChoice.Return);
        Proceed = Action(Text(proceed), "tonal", DraftChoice.Continue);
        Apply = Action(apply, "primary", DraftChoice.Apply);
        Apply.IsEnabled = canApply;
        if (!canApply) ToolTip.SetTip(Apply, Text("fixFirst"));
        Content = new StackPanel {
            Spacing = 12,
            Children = {
                new TextBlock { Text = source, FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = Text(body), TextWrapping = TextWrapping.Wrap, Classes = { "toolHint" } },
                new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 6,
                    Children = { Back, Proceed, Apply } },
            },
        };
    }
}
