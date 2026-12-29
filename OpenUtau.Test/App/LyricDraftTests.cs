using System;
using System.IO;
using System.Linq;
using Avalonia.Headless.XUnit;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using Xunit;

namespace OpenUtau.Test.App;

public sealed partial class StudioHomeTests {
    [AvaloniaFact]
    public void LyricDraftLongPasteDoesNotCopyEverySubstring() {
        var word = new string('a', 24000);
        SplitLyrics.Split("あabきゃb");
        long before = GC.GetAllocatedBytesForCurrentThread();
        var split = SplitLyrics.Split(word);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        log.WriteLine($"24k character paste: {bytes} B");
        Assert.Equal(word, Assert.Single(split));
        Assert.InRange(bytes, 0, 4_000_000);
        Assert.Equal(new[] { "あ", "ab", "きゃ", "b" }, SplitLyrics.Split("あabきゃb"));
    }

    [AvaloniaFact]
    public void LyricDraftGroupsLanguageTokensHintsAndPreservesUnfinishedInput() {
        var tokens = new[] { "じゅ", "う", "光", "日[hi]", "one two", "we\"re", "", "rock", "가", "+~" };
        var joined = LyricDraft.Join(tokens);
        foreach (var split in Enum.GetValues<LyricSplit>()) {
            Assert.Equal(tokens, LyricDraft.Tokens(joined, split, out var incomplete));
            Assert.False(incomplete);
        }
        Assert.Equal(new[] { "じゅ", "う", "光[ひ かり]", "word", "two words", "가" },
            LyricDraft.Tokens("じゅう光[ひ かり] word \"two words\" 가", LyricSplit.Smart, out var unfinished));
        Assert.False(unfinished);
        Assert.Equal(new[] { "中文", "かな" }, LyricDraft.Tokens("中文 かな", LyricSplit.Spaces, out _));
        Assert.Equal("あ か +", LyricDraft.ConvertText("a ka +", LyricSplit.Smart, new HiraganaLyricsHelper(), false));
        var hinted = LyricDraft.ConvertText("ka +", LyricSplit.Smart, new HiraganaLyricsHelper(), true);
        Assert.Equal(new[] { "ka[か]", "+" }, LyricDraft.Tokens(hinted, LyricSplit.Smart, out _));
        var (project, _, lead, _) = Voices();
        var draft = new LyricDraft(project, lead, []);
        var revision = Doc.Revision;
        foreach (var text in new[] { "あ い \"う", "あ い う[foo" }) {
            draft.Preview(text, LyricSplit.Smart);
            Assert.True(draft.Incomplete);
            Assert.False(draft.Apply());
            Assert.Equal(text, draft.Text);
        }
        draft.Preview("あ \"\" う", LyricSplit.Smart);
        Assert.Equal(1, draft.Blanks);
        Assert.False(draft.Apply());
        draft.Preview("あいうえお", LyricSplit.Smart);
        Assert.Equal(2, draft.Cells.Count(c => c.Extra));
        Assert.False(draft.CanApply);
        draft.Preview("あ", LyricSplit.Smart);
        Assert.Equal(2, draft.Blanks);
        Assert.Equal(revision, Doc.Revision);
        draft.Reset();
        Assert.False(draft.IsDirty);
        Assert.True(draft.Apply());
        Assert.Equal(revision, Doc.Revision);
    }

    [AvaloniaFact]
    public void LyricDraftLocksItsSelectionAndRejectsConflictingEdits() {
        var (project, _, lead, _) = Voices();
        var notes = lead.notes.ToArray();
        string original = notes[1].lyric;
        var draft = new LyricDraft(project, lead, [notes[0], notes[2]]);
        Assert.Equal(LyricScope.Selection, draft.Scope);
        Assert.Equal(2, draft.Required);
        draft.Preview("ひか", LyricSplit.Smart);
        draft.SetRange(LyricScope.FromFirst, true);
        Assert.Equal("ひか", draft.Text);
        Assert.Equal(1, draft.Blanks);
        draft.SetRange(LyricScope.Selection, true);
        History(new RenameTrackCommand(project, project.tracks[1], "New name"));
        Assert.True(draft.CanApply);
        History(new ChangeNoteLyricCommand(lead, notes[0], "external"));
        Assert.False(draft.Apply());
        Assert.Equal("external", notes[0].lyric);
        Doc.Undo();
        Assert.True(draft.CanApply);
        Doc.StartUndoGroup("other");
        Assert.False(draft.Apply());
        Assert.True(Doc.HasOpenUndoGroup);
        Doc.EndUndoGroup();
        Assert.True(draft.Apply());
        Assert.Equal(new[] { "ひ", original, "か" }, lead.notes.Select(n => n.lyric));
        Doc.Undo();
        Assert.True(draft.CanApply);
        lead.position++;
        Assert.False(draft.CanApply);
        lead.position--;
        var target = notes[2];
        lead.notes.Remove(target);
        lead.notes.Add(target.Clone());
        Assert.False(draft.Apply());
        Assert.Equal("ひか", draft.Text);
    }

    [AvaloniaFact]
    public void LyricDraftWritesOneUtvStepIncludingRedoAfterReopen() {
        var project = OpenUtau.Core.Format.Ustx.Create();
        var part = new UVoicePart { trackNo = 0, position = 480, Duration = 1920 };
        string[] before = ["old", "+~", "words", "now"];
        for (int i = 0; i < before.Length; i++) {
            var n = project.CreateNote(60 + i, i * 240, 240);
            n.lyric = before[i];
            part.notes.Add(n);
        }
        project.parts.Add(part);
        var path = UtvProject.CreateCopy(Path.Combine(folder.FullName, "lyrics"), project);
        Formats.LoadProject([path]);
        UVoicePart OpenPart() => Assert.IsType<UVoicePart>(Assert.Single(Doc.Project.parts));
        string[] Current() => OpenPart().notes.Select(n => n.lyric).ToArray();
        var draft = new LyricDraft(Doc.Project, OpenPart(), []);
        Assert.Equal(3, draft.Required);
        Assert.False(draft.IsDirty);
        draft.Preview("じゅう", LyricSplit.Smart);
        Assert.False(draft.Apply());
        draft.Preview("じゅうき", LyricSplit.Smart);
        Assert.True(draft.Cells[1].Preserved);
        Assert.Equal(before, Current());
        Assert.True(draft.Apply());
        string[] after = ["じゅ", "+~", "う", "き"];
        Assert.Equal(after, Current());
        UtvProject.SaveExisting(path, Doc.Project);
        Formats.LoadProject([path]);
        Assert.Equal((1, 0, 0), Doc.GetUtvCopyCounts());
        Assert.Equal(after, Current());
        Doc.Undo();
        Assert.Equal(before, Current());
        UtvProject.SaveExisting(path, Doc.Project);
        Formats.LoadProject([path]);
        Assert.Equal((0, 1, 0), Doc.GetUtvCopyCounts());
        Doc.Redo();
        Assert.Equal(after, Current());
        Assert.False(draft.Apply());
    }
}
