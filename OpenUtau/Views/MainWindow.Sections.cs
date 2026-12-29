using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using OpenUtau.App.ViewModels;
using OpenUtau.Core;
using OpenUtau.Core.Editing;
using OpenUtau.Core.Ustx;
using ReactiveUI;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    static string SectionText(string id) => ThemeManager.GetString("section." + id);

    void SetupSections() {
        SetupChords();
        SectionBar.Activated += (item, menu) => {
            if (menu) ShowSectionMenu(SectionBar, item);
            else SelectSection(item);
        };
        RefreshSections();
    }

    void RefreshSections() {
        var doc = DocManager.Inst;
        var items = doc.Project.sections;
        bool visible = items.Length != 0;
        SectionHeader.IsVisible = SectionBar.IsVisible = visible;
        SectionBar.Update(items, doc.rangeStartTick, doc.rangeEndTick);
        RefreshChords(doc);
        VScrollBar.Margin = new Thickness(0, 50 + (visible ? 24 : 0) + (ChordBar.IsVisible ? 24 : 0), 0, 0);
    }

    internal static (int Start, int End, bool Selected) SectionRange(UProject project, int tick, int left, int right) {
        if (left >= 0 && right > left) return (left, right, true);
        project.timeAxis.TickPosToBarBeat(Math.Max(0, tick), out int bar, out _, out _);
        return (project.timeAxis.BarBeatToTickPos(bar, 0), project.timeAxis.BarBeatToTickPos(bar + 4, 0), false);
    }

    void AddSectionMenuItems() {
        var doc = DocManager.Inst;
        bool range = doc.rangeEndTick > doc.rangeStartTick;
        viewModel.TimelineContextMenuItems.Add(new MenuItemViewModel {
            Header = SectionText(range ? "save" : "four"),
            Command = ReactiveCommand.Create(() => NameSection(null)),
        });
        if (doc.Project.sections.Length > 0) {
            viewModel.TimelineContextMenuItems.Add(new MenuItemViewModel {
                Header = SectionText("title"),
                Items = doc.Project.sections.Select(item => new MenuItemViewModel {
                    Header = RangeLabel(item),
                    Command = ReactiveCommand.Create(() => SelectSection(item)),
                }).ToList(),
            });
        }
    }

    string RangeLabel(USection item) {
        DocManager.Inst.Project.timeAxis.TickPosToBarBeat(item.Start, out int bar, out int beat, out _);
        return $"{bar + 1}.{beat + 1}    {item.Name}";
    }

    void OpenSections(object? sender, RoutedEventArgs args) => ShowSectionMenu(SectionsButton, null);

    void ShowSectionMenu(Control owner, USection? active) {
        var doc = DocManager.Inst;
        var menu = new ContextMenu();
        MenuItem Item(string text, Action action) {
            var entry = new MenuItem { Header = text };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
            return entry;
        }
        bool selected = doc.rangeEndTick > doc.rangeStartTick;
        active ??= doc.Project.sections.FirstOrDefault(s => s.Start == doc.rangeStartTick && s.End == doc.rangeEndTick)
            ?? doc.Project.sections.LastOrDefault(s => s.Start <= doc.playPosTick && s.End > doc.playPosTick);
        Item(SectionText(selected ? "save" : "four"), () => NameSection(null));
        if (active is { } section) {
            menu.Items.Add(new Separator());
            Item(RangeLabel(section), () => SelectSection(section));
            Item(SectionText("rename"), () => NameSection(section));
            if (selected && (section.Start != doc.rangeStartTick || section.End != doc.rangeEndTick))
                Item(SectionText("resize"), () => ChangeSection(section, section with {
                    Start = doc.rangeStartTick, End = doc.rangeEndTick,
                }));
            Item(SectionText("append"), () => TransferSection(section, false, true));
            Item(SectionText("copy"), () => TransferSection(section, false, false));
            Item(SectionText("move"), () => TransferSection(section, true, false));
            Item(SectionText("remove"), () => ChangeSection(section, null));
        }
        if (doc.Project.sections.Length != 0 && owner == SectionsButton) {
            menu.Items.Add(new Separator());
            foreach (var item in doc.Project.sections)
                Item(RangeLabel(item), () => SelectSection(item));
        }
        menu.Open(owner);
    }

    void NameSection(USection? source) {
        var doc = DocManager.Inst;
        var project = doc.Project;
        var range = SectionRange(project, doc.playPosTick, doc.rangeStartTick, doc.rangeEndTick);
        var dialog = new TypeInDialog { Title = SectionText(source != null ? "rename" : range.Selected ? "save" : "four") };
        dialog.SetPrompt(SectionText("prompt"));
        dialog.SetText(source?.Name ?? $"{SectionText("title")} {project.sections.Length + 1}");
        dialog.onFinish = value => {
            var name = value.Trim();
            if (doc.Project != project || string.IsNullOrEmpty(name) || name.Any(char.IsControl) || name == source?.Name) return;
            ChangeSection(source, source != null ? source with { Name = name } : USection.Create(name, range.Start, range.End));
        };
        dialog.ShowDialog(this);
    }

    void ChangeSection(USection? source, USection? target) {
        var doc = DocManager.Inst;
        if (doc.HasOpenUndoGroup || source != null && !doc.Project.sections.Contains(source)) return;
        var sections = doc.Project.sections.Where(s => s.Id != source?.Id);
        if (target != null) sections = sections.Append(target);
        var command = new SetSectionsCommand(doc.Project, sections);
        doc.StartUndoGroup("section.undo");
        doc.ExecuteCmd(command);
        doc.EndUndoGroup();
        if (target != null && source == null) SelectSection(target);
    }

    void SelectSection(USection section) {
        var doc = DocManager.Inst;
        if (doc.Project.sections.Contains(section)) AuditionRange(section.Start, section.End);
    }

    void AuditionRange(int start, int end) {
        var doc = DocManager.Inst;
        if (PlaybackManager.Inst.IsRecording) return;
        var playback = viewModel.PlaybackViewModel;
        bool resume = playback.IsPlaying;
        if (resume) playback.Stop();
        doc.ExecuteCmd(new SetRangeSelectionNotification(start, end));
        playback.MovePlayPos(start);
        var tracks = viewModel.TracksViewModel;
        if (start < tracks.TickOffset || start >= tracks.TickOffset + tracks.ViewportTicks)
            tracks.TickOffset = Math.Clamp(start - tracks.ViewportTicks * .08, 0, tracks.HScrollBarMax);
        if (resume) playback.PlayOrPause();
    }

    void TransferSection(USection section, bool move, bool append) {
        var doc = DocManager.Inst;
        if (doc.HasOpenUndoGroup || PlaybackManager.Inst.IsRecording) return;
        SectionTransfer plan;
        try {
            plan = SectionTransfer.Plan(doc.Project, section,
                append ? SectionTransfer.AppendPosition(doc.Project, section) : doc.playPosTick, move);
        } catch (Exception ex) {
            var message = ex is InvalidOperationException && ex.Message.StartsWith("section.", StringComparison.Ordinal)
                ? ThemeManager.GetString(ex.Message) : ex.Message;
            _ = MessageBox.Show(this, message, SectionText("title"), MessageBox.MessageBoxButtons.Ok);
            return;
        }
        var playback = viewModel.PlaybackViewModel;
        bool resume = playback.IsPlaying;
        if (resume) playback.Stop();
        doc.StartUndoGroup(move ? "section.move" : "section.copy");
        try {
            foreach (var command in plan.Commands) doc.ExecuteCmd(command);
        } finally { doc.EndUndoGroup(); }
        viewModel.TracksViewModel.DeselectParts();
        foreach (var copy in plan.Copies) viewModel.TracksViewModel.SelectPart(copy);
        SelectSection(plan.Result);
        if (resume) playback.PlayOrPause();
    }
}
