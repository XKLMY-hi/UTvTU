using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;

namespace OpenUtau.App.Editing;

internal enum LyricScope { Selection, FromFirst, Part }
internal enum LyricSplit { Smart, Spaces }

/// <summary>
/// A lyric draft is a mapping to a frozen set of note identities. Preview never
/// opens a document gesture, triggers synthesis or contributes an undo step.
/// </summary>
internal sealed class LyricDraft {
    readonly record struct Source(UNote Note, int Position, int Duration, string Word, string? Phonemizer) {
        public bool Continuation => Word.StartsWith('+');
        public bool Changed => Position != Note.position || Duration != Note.duration ||
            Word != Note.lyric || Phonemizer != Note.PhonemizerOverride;
    }

    internal readonly record struct Cell(UNote? Target, string? Word, bool Preserved) {
        public bool Extra => Target == null;
        public bool Blank => string.IsNullOrWhiteSpace(Word);
    }

    readonly UProject project;
    readonly UTrack track;
    readonly USinger? singer;
    readonly string phonemizer;
    readonly int partStart;
    readonly Source[] all;
    readonly Source[] selected;
    Source[] targets = [];
    string originalText = "";

    public UVoicePart Part { get; }
    public string TrackName => track.TrackName;
    public string Phonemizer => track.PhonemizerTag;
    public bool HasSelection => selected.Length > 0;
    public bool HasTies => targets.Any(t => t.Continuation);
    public bool KeepTies { get; private set; } = true;
    public LyricScope Scope { get; private set; }
    public LyricSplit Split { get; private set; }
    public string Text { get; private set; } = "";
    public Cell[] Cells { get; private set; } = [];
    public int Required { get; private set; }
    public int Provided { get; private set; }
    public int Blanks { get; private set; }
    public bool Incomplete { get; private set; }
    public bool IsDirty { get; private set; }
    public bool Matches => !Incomplete && Blanks == 0 && Provided == Required && Required != 0;
    public bool CanApply => Matches && IsCurrent && !DocManager.Inst.HasOpenUndoGroup;

    public LyricDraft(UProject project, UVoicePart part, IEnumerable<UNote> selection) {
        this.project = project;
        Part = part;
        partStart = part.position;
        track = project.tracks[part.trackNo];
        singer = track.Singer;
        phonemizer = track.Phonemizer.Id;
        var picked = new HashSet<UNote>(selection);
        all = part.notes.Select(n => new Source(n, n.position, n.duration, n.lyric, n.PhonemizerOverride)).ToArray();
        selected = all.Where(n => picked.Contains(n.Note)).ToArray();
        // Explicit boundaries take precedence over script-specific splitting
        // for phonemizers whose lyrics are words.
        var language = track.Phonemizer.Language?.ToLowerInvariant().Split('-', '_')[0];
        Split = language is "en" or "de" or "fr" or "es" or "it" or "pt" or "ru" or "uk"
            ? LyricSplit.Spaces : LyricSplit.Smart;
        SetRange(HasSelection ? LyricScope.Selection : LyricScope.Part, true);
    }

    public void SetRange(LyricScope scope, bool keepTies) {
        if (scope != LyricScope.Part && !HasSelection) return;
        Scope = scope;
        KeepTies = keepTies;
        targets = scope switch {
            LyricScope.Selection => selected,
            LyricScope.FromFirst => all.SkipWhile(n => n.Note != selected[0].Note).ToArray(),
            _ => all,
        };
        originalText = Join(targets.Where(n => !KeepTies || !n.Continuation).Select(n => n.Word));
        Preview(IsDirty ? Text : originalText, Split);
    }

    public void Reset() => Preview(originalText, Split);

    public void Preview(string text, LyricSplit split) {
        Text = text;
        Split = split;
        var input = Tokens(text, split, out bool incomplete);
        Incomplete = incomplete;
        Provided = input.Count;
        Required = targets.Count(n => !KeepTies || !n.Continuation);
        var cells = new Cell[targets.Length + Math.Max(0, Provided - Required)];
        int at = 0, used = 0;
        IsDirty = text != originalText;
        Blanks = 0;
        foreach (var item in targets) {
            bool preserved = KeepTies && item.Continuation;
            string? word = preserved ? item.Word : used < input.Count ? input[used++] : null;
            var cell = new Cell(item.Note, word, preserved);
            if (!preserved && cell.Blank) Blanks++;
            IsDirty |= item.Word != word;
            cells[at++] = cell;
        }
        while (used < input.Count) cells[at++] = new Cell(null, input[used++], false);
        Cells = cells;
    }

    public bool IsCurrent {
        get {
            if (project != DocManager.Inst.Project || !project.parts.Contains(Part) ||
                partStart != Part.position || (uint)Part.trackNo >= (uint)project.tracks.Count ||
                track != project.tracks[Part.trackNo] || track.Singer != singer || track.Phonemizer.Id != phonemizer)
                return false;
            if (Scope == LyricScope.Selection) {
                foreach (var item in targets) {
                    if (item.Changed || !Part.notes.TryGetValue(item.Note, out var found) || found != item.Note)
                        return false;
                }
                return true;
            }
            int index = 0;
            foreach (var note in Part.notes) {
                if (Scope == LyricScope.FromFirst && note.position < targets[0].Position) continue;
                if (index == targets.Length || targets[index].Note != note || targets[index].Changed) return false;
                index++;
            }
            return index == targets.Length;
        }
    }

    public bool Apply() {
        if (!CanApply) return false;
        var changed = Cells.Where(c => !c.Preserved && c.Target!.lyric != c.Word).ToArray();
        if (changed.Length == 0) return true;
        using var edits = new DocumentEditGesture(project, "command.note.lyric");
        return edits.Execute(new ChangeNoteLyricCommand(Part,
            changed.Select(c => c.Target!).ToArray(), changed.Select(c => c.Word!).ToArray()));
    }

    // SplitLyrics handles mixed writing systems, including contracted Japanese
    // kana. Preserve quoted syllables, embedded quotes and [phonetic hints].
    internal static List<string> Tokens(string text, LyricSplit split, out bool incomplete) {
        var result = new List<string>();
        var token = new StringBuilder();
        bool quote = false, hint = false, literal = false;
        void Flush() {
            if (literal || token.Length > 0) {
                string value = token.ToString();
                if (literal || split == LyricSplit.Spaces) result.Add(value);
                else result.AddRange(SplitLyrics.Split(value));
            }
            token.Clear();
            literal = false;
        }
        for (int i = 0; i < text.Length; i++) {
            char c = text[i];
            if (quote) {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { token.Append('"'); i++; }
                else if (c == '"') { quote = false; Flush(); }
                else token.Append(c);
            } else if (hint) {
                token.Append(c);
                if (c == ']') { hint = false; Flush(); }
            } else if (c == '"') {
                Flush();
                quote = literal = true;
            } else if (c == '[') {
                Flush();
                if (result.Count > 0 && !result[^1].Contains('[')) {
                    token.Append(result[^1]);
                    result.RemoveAt(result.Count - 1);
                }
                literal = hint = true;
                token.Append(c);
            } else if (char.IsWhiteSpace(c)) {
                Flush();
            } else {
                token.Append(c);
            }
        }
        incomplete = quote || hint;
        Flush();
        return result;
    }

    internal static string Join(IEnumerable<string> tokens) =>
        string.Join(" ", tokens.Select(token => token.IndexOfAny(['"', '[', ']']) < 0
            ? SplitLyrics.Join([token]) : "\"" + token.Replace("\"", "\"\"") + "\""));

    internal static string ConvertText(string text, LyricSplit split, ILyricsHelper helper, bool brackets) {
        var tokens = Tokens(text, split, out bool incomplete);
        if (incomplete) throw new FormatException();
        return Join(tokens.Select(word => {
            if (string.IsNullOrWhiteSpace(word) || word.StartsWith('+') || word.Contains('[')) return word;
            string value = helper.Convert(word);
            if (string.IsNullOrWhiteSpace(value)) return word;
            return brackets ? $"{word}[{value}]" : value;
        }));
    }
}
