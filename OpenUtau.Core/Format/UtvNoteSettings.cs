using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format {
    internal sealed partial class UtvHistory {
        // Duration changes since history v12 also carry vibrato length. Keep a single simulated
        // length during validation, including across a preset, a resize and a length drag.
        sealed record VibratoState(float Length, float Period, float Depth, float FadeIn, float FadeOut,
                float Shift, float Drift, float VolumeLink) {
            internal static VibratoState Of(UVibrato v) =>
                new(v.length, v.period, v.depth, v.@in, v.@out, v.shift, v.drift, v.volLink);
            internal UVibrato Restore() => new() {
                length = Length, period = Period, depth = Depth, @in = FadeIn, @out = FadeOut,
                shift = Shift, drift = Drift, volLink = VolumeLink
            };
            internal static VibratoState Read(string value) {
                var state = JsonSerializer.Deserialize<VibratoState>(value);
                if (state == null || state != Of(state.Restore()))
                    throw new InvalidDataException("Invalid UTV vibrato parameters.");
                return state;
            }
        }

        static string ReadSetting(ParameterKind kind, UNote note) => kind switch {
            ParameterKind.Performance => JsonSerializer.Serialize(note.Performance),
            ParameterKind.Tuning => JsonSerializer.Serialize(note.tuning),
            ParameterKind.Phonemizer => JsonSerializer.Serialize(note.PhonemizerOverride),
            ParameterKind.Vibrato => JsonSerializer.Serialize(VibratoState.Of(note.vibrato)),
            // Opening an alias editor creates a transient empty override. Validation removes it.
            ParameterKind.Phonemes => JsonSerializer.Serialize(note.phonemeOverrides
                .Where(o => !o.IsEmpty).OrderBy(o => o.index), parameterJson),
            _ => throw new InvalidDataException("Unknown UTV note setting."),
        };

        static Action<UNote> DecodeSetting(ParameterKind kind, string value) {
            switch (kind) {
                case ParameterKind.Performance:
                    var performance = JsonSerializer.Deserialize<NotePerformance?>(value)?.Checked();
                    return note => note.Performance = performance;
                case ParameterKind.Tuning:
                    int cents = JsonSerializer.Deserialize<int>(value);
                    return note => note.tuning = cents;
                case ParameterKind.Phonemizer:
                    var name = JsonSerializer.Deserialize<string?>(value);
                    return note => note.PhonemizerOverride = name;
                case ParameterKind.Vibrato:
                    var vibrato = VibratoState.Read(value);
                    return note => note.vibrato = vibrato.Restore();
                case ParameterKind.Phonemes:
                    var overrides = JsonSerializer.Deserialize<UPhonemeOverride[]>(value, parameterJson);
                    if (overrides == null || overrides.Any(o => o == null || o.index < 0 || o.IsEmpty) ||
                            overrides.Select(o => o.index).Distinct().Count() != overrides.Length)
                        throw new InvalidDataException("Invalid UTV phoneme overrides.");
                    return note => note.phonemeOverrides = overrides.Select(o => o.Clone()).ToList();
                default: throw new InvalidDataException("Unknown UTV note setting.");
            }
        }

        bool ExecuteNoteSetting(UCommand cmd) {
            if (cmd is not NoteCommand command || command.Notes.Length == 0) return false;
            ParameterKind? kind = cmd switch {
                SetNotePerformanceCommand => ParameterKind.Performance,
                ChangeNoteTuningCommand => ParameterKind.Tuning,
                ChangeNotePhonemizerCommand => ParameterKind.Phonemizer,
                SetVibratoCommand or VibratoFadeInCommand or VibratoFadeOutCommand or VibratoDepthCommand or
                VibratoPeriodCommand or VibratoShiftCommand or VibratoDriftCommand or VibratoVolumeLinkCommand => ParameterKind.Vibrato,
                PhonemeOffsetCommand or PhonemePreutterCommand or PhonemeOverlapCommand or
                PhonemeAttackTimeCommand or PhonemeReleaseTimeCommand or ClearPhonemeTimingCommand or
                ChangePhonemeAliasCommand => ParameterKind.Phonemes,
                _ => null,
            };
            if (kind == null) return false;
            var affected = command.Notes.Distinct().ToArray();
            var part = PartId(command.Part);
            var before = affected.Select(n => ReadSetting(kind.Value, n)).ToArray();
            cmd.Execute();
            var edits = affected.Select((note, i) => new ParameterEdit(
                new ParameterTarget(kind.Value, part, "", NoteId(note)), before[i], ReadSetting(kind.Value, note))).ToArray();
            steps.Add(cmd, new Step(part, 0, 0, [], Parameters: edits));
            return true;
        }

        sealed class SettingReplay : NoteCommand, IRestoredNoteEdit {
            public UVoicePart AffectedPart => Part;
            readonly Action<UNote>[] before;
            readonly Action<UNote>[] after;

            internal SettingReplay(UVoicePart part, UNote[] notes, ParameterEdit[] edits) : base(part, notes) {
                before = edits.Select(e => DecodeSetting(e.Target.Kind, e.Before)).ToArray();
                after = edits.Select(e => DecodeSetting(e.Target.Kind, e.After)).ToArray();
            }

            void Apply(Action<UNote>[] apply) {
                lock (Part) {
                    for (int i = 0; i < Notes.Length; i++) apply[i](Notes[i]);
                }
            }

            public override void Execute() => Apply(after);
            public override void Unexecute() => Apply(before);
            public override string ToString() => "Edit note properties";
        }
    }
}
