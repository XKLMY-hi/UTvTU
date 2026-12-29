using System;
using OpenUtau.Core.Ustx;

namespace OpenUtau.Core;

// Immutable values keep the dialog, the live model and undo history independent.
// Artwork is a separate change: correcting a credit must not duplicate a JPEG.
internal sealed record ProjectCredits(int Template, string Author, string Composer, string Lyricist,
    string Arranger, string Tuning, string Mixing, string Vocals) {
    internal static ProjectCredits? From(ProjectAlbum? album) => album == null ? null :
        new(album.template, album.author, album.composer, album.lyricist, album.arranger,
            album.tuning, album.mixing, album.vocals);

    internal ProjectAlbum ToAlbum(string cover) => new() {
        template = Template, author = Author, composer = Composer, lyricist = Lyricist, arranger = Arranger,
        tuning = Tuning, mixing = Mixing, vocals = Vocals, coverJpeg = cover,
    };
}

internal sealed record ProjectInfo(string Name, ProjectCredits? Credits) {
    internal static ProjectInfo From(UProject project) => new(project.name, ProjectCredits.From(project.album));
}

internal sealed record CoverChange(string Before, string After);

public sealed class SetProjectInfoCommand : ProjectCommand {
    internal readonly ProjectInfo Before, After;
    internal readonly CoverChange? Cover;
    public bool HasChanges => Before != After || Cover != null;

    public SetProjectInfoCommand(UProject project, string title, ProjectAlbum album) : base(project) {
        ArgumentNullException.ThrowIfNull(album);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Before = ProjectInfo.From(project);
        After = new(title.Trim(), ProjectCredits.From(album));
        string previous = project.album?.coverJpeg ?? "";
        string next = album.coverJpeg ?? "";
        if (previous != next) Cover = new(previous, next);
    }

    internal SetProjectInfoCommand(UProject project, ProjectInfo before, ProjectInfo after, CoverChange? cover)
        : base(project) => (Before, After, Cover) = (before, after, cover);

    public override bool AffectsSynthesis => false;
    public override ValidateOptions ValidateOptions => new() { SkipTiming = true, SkipPhonemizer = true };
    public override void Execute() => Apply(After, Cover?.After);
    public override void Unexecute() => Apply(Before, Cover?.Before);

    void Apply(ProjectInfo info, string? cover) {
        project.name = info.Name;
        project.album = info.Credits?.ToAlbum(cover ?? project.album?.coverJpeg ?? "");
    }

    public override string ToString() => "Edit project details";
}
