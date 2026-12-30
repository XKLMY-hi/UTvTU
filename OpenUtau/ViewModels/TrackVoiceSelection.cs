using System;
using OpenUtau.Api;
using OpenUtau.App.Editing;
using OpenUtau.Core;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;
using Serilog;

namespace OpenUtau.App.ViewModels;

/// <summary>Voice selection is a track edit, regardless of which view initiated it.</summary>
internal static class TrackVoiceSelection {
    public static Phonemizer? PhonemizerFor(USinger singer) {
        static Phonemizer? TryCreate(string? id) {
            if (string.IsNullOrWhiteSpace(id)) return null;
            try {
                return PhonemizerFactory.Get(id)?.Create();
            } catch (Exception e) {
                Log.Error(e, "Failed to load phonemizer {Phonemizer}", id);
                return null;
            }
        }

        if (!string.IsNullOrEmpty(singer.Id) &&
            Preferences.Default.SingerPhonemizers.TryGetValue(singer.Id, out var preferred) &&
            TryCreate(preferred) is { } phonemizer) return phonemizer;
        return TryCreate(singer.DefaultPhonemizer);
    }

    public static void Remember(USinger? singer) {
        if (string.IsNullOrEmpty(singer?.Id) || !singer.Found) return;
        var recent = Preferences.Default.RecentSingers;
        if (recent.Count is > 0 and <= 16 && recent[0] == singer.Id) return;
        recent.Remove(singer.Id);
        recent.Insert(0, singer.Id);
        if (recent.Count > 16) recent.RemoveRange(16, recent.Count - 16);
        Preferences.Save();
    }

    // A synchronous view rebuild can detach the initiating control mid-command. Its job is
    // to confirm the destination before entry. Finish the edit only on that same document.
    public static bool Select(UProject project, UTrack track, USinger? singer) {
        var doc = DocManager.Inst;
        bool Current() => ReferenceEquals(doc.Project, project) && project.tracks.Contains(track);
        if (!Current()) return false;
        bool assignSound = track.Sound == null || !track.UsesSinger;
        if (!assignSound && track.Singer == singer) return true;
        using (var edit = new DocumentEditGesture(project, "command.track.singer")) {
            if (!edit.CanExecute) return false;
            if (assignSound) {
                if (!TrackSoundEditing.Assign(project, track, UTrackSound.Singer, edit, singer?.LocalizedName)) return false;
            } else if (!TrackSoundEditing.UpdateTitle(project, track, singer?.LocalizedName, edit)) return false;
            if (track.Singer == singer) return true;
            var phonemizer = singer != null ? PhonemizerFor(singer) : null;
            if (!Current() || !edit.Execute(new TrackChangeSingerCommand(project, track,
                    singer ?? USinger.CreateMissing(string.Empty)))) return false;
            if (phonemizer != null && (!Current() || !edit.Execute(
                new TrackChangePhonemizerCommand(project, track, phonemizer)))) return false;
            // TrackChangeSingerCommand validates compatible renderers and retains the old
            // settings for undo. Only an incompatible selection needs an explicit reset.
            if (singer is { Found: true } &&
                (track.RendererSettings.Renderer is Core.Render.SineRenderer ||
                 track.RendererSettings.Renderer?.SingerType != singer.SingerType)) {
                var settings = new URenderSettings { renderer = Core.Render.Renderers.GetDefaultRenderer(singer.SingerType) };
                if (!Current() || !edit.Execute(new TrackChangeRenderSettingCommand(project, track, settings))) return false;
            }
            if (!Current() || !edit.CanExecute) return false;
            doc.ExecuteCmd(new VoiceColorRemappingNotification(track.TrackNo, true));
        }
        if (!Current()) return false;
        Remember(singer);
        MessageBus.Current.SendMessage(new PianorollRefreshEvent("Part"));
        MessageBus.Current.SendMessage(new TracksRefreshEvent());
        return true;
    }
}
