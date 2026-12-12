using System.Collections.Generic;

namespace UTvTU.Next.Editor;

public sealed record Track(string Name, string Singer, bool Mute, bool Solo);
public sealed record Clip(int Track, string Name, int Position, int Duration, bool Audio);
public sealed record Arrangement(string Title, IReadOnlyList<Track> Tracks, IReadOnlyList<Clip> Clips, int EndTick);
public readonly record struct Transport(int Tick, double Milliseconds, double Bpm, int Bar, int Beat, int Remainder,
    int Beats, int Unit, bool Playing);
public enum Edit { AddTrack, Mute, Solo, Undo, Redo }
public enum FileAction { New, Open, Save, SaveAs, Close }

public interface IProjectSession {
    bool Dirty { get; }
    Arrangement Snapshot();
    void Execute(Edit edit, int track = -1);
    Transport Position();
    int BarStart(int bar);
    void PlayPause();
    void Stop();
    void Seek(int tick);
}
