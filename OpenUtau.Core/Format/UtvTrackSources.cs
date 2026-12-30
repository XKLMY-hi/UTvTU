using System;
using System.IO;
using System.Text.Json.Serialization;
using OpenUtau.Core.Render;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core.Format;

internal sealed partial class UtvHistory {
    internal enum TrackSourceKind { Singer, Phonemizer, Renderer, Sound }

    // Store IDs only. Availability, process paths and loaded instances are machine-local.
    internal sealed record TrackSourceState(
        string? Singer, string Phonemizer, string? Renderer, string? Resampler, string? Wavtool,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UTrackSound? Sound = null) {
        internal static TrackSourceState Read(UTrack track) {
            string? singer = track.Singer?.Id ?? track.Singer?.Name;
            var settings = track.RendererSettings;
            return new(string.IsNullOrEmpty(singer) ? null : singer, track.Phonemizer.Id,
                settings.renderer, settings.resampler, settings.wavtool, track.Sound);
        }

        internal bool IsValid() {
            static bool ValidID(string? id) => id == null || id.Length <= 4096 && !id.Contains('\0');
            return Sound?.IsValid() != false && !string.IsNullOrWhiteSpace(Phonemizer) && ValidID(Phonemizer) && ValidID(Singer) &&
                ValidID(Resampler) && ValidID(Wavtool) && Renderer is null or Renderers.CLASSIC or
                    Renderers.WORLDLINE_R or Renderers.WORLDLINE_R2 or Renderers.WORLDLINE_R11 or
                    Renderers.DIFFSINGER or Renderers.VOGEN or Renderers.ENUNU or Renderers.VOICEVOX or Renderers.UTVOCAL;
        }

        internal USinger? FindSinger() => Singer == null ? null :
            SingerManager.Inst.Singers.TryGetValue(Singer, out var bank) ? bank : USinger.CreateMissing(Singer);

        internal URenderSettings Settings() => new() { renderer = Renderer, resampler = Resampler, wavtool = Wavtool };
    }

    internal sealed record TrackSourceEdit(Guid Id, TrackSourceKind Kind, TrackSourceState Before, TrackSourceState After) {
        internal bool CanPersist() =>
            Id != Guid.Empty && Before?.IsValid() == true && After?.IsValid() == true &&
            (Kind == TrackSourceKind.Sound || Before.Sound == After.Sound) && (Kind switch {
                TrackSourceKind.Sound => (Before with { Sound = After.Sound }) == After,
                // A change of singer can implicitly choose a different renderer.
                TrackSourceKind.Singer => Before.Phonemizer == After.Phonemizer,
                TrackSourceKind.Phonemizer => (Before with { Phonemizer = After.Phonemizer }) == After,
                TrackSourceKind.Renderer => Before.Singer == After.Singer && Before.Phonemizer == After.Phonemizer,
                _ => false
            });

        internal TrackSourceState Verify(TrackSourceState current, bool forward) {
            if (!CanPersist() || current != (forward ? Before : After))
                throw new InvalidDataException("UTV voice or renderer history differs from the project.");
            return forward ? After : Before;
        }

        // Rebind only at actual replay. Merely opening a project must not load a plug-in
        // from its undo queue. Use the regular commands so all editor subscriptions fire.
        internal UCommand Restore(UProject project, UTrack track) => Kind switch {
            TrackSourceKind.Sound => new SetTrackSoundCommand(project, track, Before.Sound, After.Sound),
            TrackSourceKind.Singer => new TrackChangeSingerCommand(project, track,
                Before.FindSinger, After.FindSinger, Before.Settings(), After.Settings()),
            TrackSourceKind.Phonemizer => new TrackChangePhonemizerCommand(project, track,
                Before.Phonemizer, After.Phonemizer),
            TrackSourceKind.Renderer => new TrackChangeRenderSettingCommand(project, track,
                Before.Settings(), After.Settings()),
            _ => throw new InvalidDataException("Invalid UTV track source command.")
        };
    }
}
